using System.Buffers;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using DeskBox.Platform;

namespace DeskBox.Services.ShellIntegration;

internal enum ShellCommandResult
{
    Completed, AlreadyCompleted, Rejected, NotStartedTransient, Partial, Unknown
}

/// <summary>
/// Receives Explorer context-menu commands over the session-scoped current-user named pipe
/// (<c>\\.\pipe\DeskBox_Shell_Ipc_{InstanceScope}_S{sessionId}</c>) and drains cold-start
/// fallback queue envelopes from <c>pending-shell-imports/*.json</c> in creation-time order.
/// </summary>
public sealed class ShellContextMenuCommandServer : IAsyncDisposable
{
    private const int MaxPayloadBytes = 512 * 1024;
    private const int ConcurrentAcceptLoops = 2;
    private static readonly TimeSpan StaleTempFileAge = TimeSpan.FromMinutes(10);
    private static readonly byte[] AckBytes = "ok\n"u8.ToArray();

    private readonly string _pipeName;
    private readonly Func<ShellContextMenuCommandEnvelope, CancellationToken, Task<ShellCommandResult>> _commandHandler;
    private readonly Action<string>? _log;
    private readonly SemaphoreSlim _drainGate = new(1, 1);
    // Only the command reader accesses this recent delivery history.
    private readonly Queue<Guid> _recentRequests = new();
    private readonly Dictionary<Guid, ShellCommandResult> _seenRequests = [];
    private sealed record Command(ShellContextMenuCommandEnvelope Envelope, TaskCompletionSource<ShellCommandResult>? Receipt = null);
    private readonly Channel<Command> _commandChannel =
        Channel.CreateBounded<Command>(new BoundedChannelOptions(64)
        {
            SingleReader = true,
            SingleWriter = false,
            // TryWrite declines a full queue. Explorer handles a missing ACK
            // by writing its existing durable pending-import file.
            FullMode = BoundedChannelFullMode.Wait,
        });
    private readonly CancellationTokenSource _cts = new();
    private readonly List<Task> _workers = [];
    private int _started;
    private int _disposed;

    public ShellContextMenuCommandServer(
        string pipeName,
        Func<ShellContextMenuCommandEnvelope, CancellationToken, Task> commandHandler,
        Action<string>? log = null)
        : this(pipeName, AdaptHandler(commandHandler), log) { }

    private static Func<ShellContextMenuCommandEnvelope, CancellationToken, Task<ShellCommandResult>> AdaptHandler(
        Func<ShellContextMenuCommandEnvelope, CancellationToken, Task> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        return async (envelope, ct) =>
        {
            await handler(envelope, ct).ConfigureAwait(false);
            return ShellCommandResult.Completed;
        };
    }

    internal ShellContextMenuCommandServer(
        string pipeName,
        Func<ShellContextMenuCommandEnvelope, CancellationToken, Task<ShellCommandResult>> commandHandler,
        Action<string>? log = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pipeName);
        ArgumentNullException.ThrowIfNull(commandHandler);
        _pipeName = pipeName;
        _commandHandler = commandHandler;
        _log = log;
        _workers.Add(Task.Run(() => RunDispatchLoopAsync(_cts.Token)));
    }

    public string PipeName => _pipeName;

    public void Start()
    {
        if (Interlocked.Exchange(ref _started, 1) != 0)
        {
            return;
        }


        for (int i = 0; i < ConcurrentAcceptLoops; i++)
        {
            _workers.Add(Task.Run(() => RunAcceptLoopAsync(_cts.Token)));
        }
    }

    public static IReadOnlyList<string> ResolvePendingQueueDirectories(
        DeskBoxDataPathService dataPaths,
        string? localAppDataOverride = null)
    {
        ArgumentNullException.ThrowIfNull(dataPaths);

        return ResolvePendingQueueDirectoriesCore(
            dataPaths.RootPath,
            dataPaths.DefaultProductionRootPath,
            dataPaths.IsDevelopmentRoot,
            dataPaths.IsMicrosoftStoreRoot,
            localAppDataOverride);
    }

    internal static IReadOnlyList<string> ResolvePendingQueueDirectoriesCore(
        string? rootPath,
        string? defaultProductionRootPath,
        bool isDevelopmentRoot,
        bool isMicrosoftStoreRoot,
        string? localAppDataOverride = null)
    {
        var dirs = new List<string>(3);
        void AddUnique(string? root)
        {
            if (string.IsNullOrWhiteSpace(root))
            {
                return;
            }

            string dir = Path.GetFullPath(
                Path.Combine(root, ShellContextMenuConstants.PendingImportsSubdirectoryName));
            if (!dirs.Contains(dir, StringComparer.OrdinalIgnoreCase))
            {
                dirs.Add(dir);
            }
        }

        AddUnique(rootPath);
        if (!isDevelopmentRoot)
        {
            AddUnique(defaultProductionRootPath);
            if (!isMicrosoftStoreRoot)
            {
                string localAppData = !string.IsNullOrWhiteSpace(localAppDataOverride)
                    ? localAppDataOverride
                    : Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                if (!string.IsNullOrWhiteSpace(localAppData))
                {
                    AddUnique(Path.Combine(localAppData, "DeskBox"));
                }
            }
        }

        return dirs;
    }

    public async Task<int> DrainPendingQueueDirectoriesAsync(
        IEnumerable<string> queueDirectories,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(queueDirectories);

        await _drainGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try { return await DrainFilesAsync(queueDirectories, cancellationToken).ConfigureAwait(false); }
        finally { _drainGate.Release(); }
    }

    private async Task<int> DrainFilesAsync(IEnumerable<string> queueDirectories, CancellationToken cancellationToken)
    {
        var candidateFiles = new List<FileInfo>();
        var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (string dir in queueDirectories)
        {
            if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir))
            {
                continue;
            }

            try
            {
                var directoryInfo = new DirectoryInfo(dir);
                if (!string.Equals(directoryInfo.Name, ShellContextMenuConstants.PendingImportsSubdirectoryName,
                        StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                foreach (FileInfo file in directoryInfo.EnumerateFiles("*.json", SearchOption.TopDirectoryOnly))
                {
                    if (seenPaths.Add(file.FullName))
                    {
                        candidateFiles.Add(file);
                    }
                }

                // The shell extension renames its .tmp to .json within milliseconds and
                // deletes the temp file itself when that rename fails, so a .tmp that is
                // still here is an orphan from a dllhost that died mid-write. The age
                // threshold only guards against racing a write that is in flight right
                // now; a locked orphan is simply left for the next drain.
                foreach (FileInfo tempFile in directoryInfo.EnumerateFiles("*.tmp", SearchOption.TopDirectoryOnly))
                {
                    if (DateTime.UtcNow - tempFile.LastWriteTimeUtc >= StaleTempFileAge)
                    {
                        ShellIntegrationFileOps.TryDeletePendingQueueFile(tempFile.FullName);
                    }
                }
            }
            catch (Exception ex)
            {
                _log?.Invoke($"[ShellMenu] Failed to enumerate pending queue '{dir}': {ex.Message}");
            }
        }

        if (candidateFiles.Count == 0)
        {
            return 0;
        }

        candidateFiles.Sort(static (left, right) =>
        {
            int cmp = left.CreationTimeUtc.CompareTo(right.CreationTimeUtc);
            return cmp != 0 ? cmp : string.Compare(left.FullName, right.FullName, StringComparison.OrdinalIgnoreCase);
        });

        int processed = 0;
        foreach (FileInfo file in candidateFiles)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ShellContextMenuCommandEnvelope? envelope = null;
            try
            {
                if (!file.Exists || file.Length <= 0 || file.Length > MaxPayloadBytes)
                {
                    ShellIntegrationFileOps.TryDeletePendingQueueFile(file.FullName);
                    continue;
                }

                byte[] raw = await File.ReadAllBytesAsync(file.FullName, cancellationToken).ConfigureAwait(false);
                envelope = TryParseCommandEnvelope(raw);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _log?.Invoke($"[ShellMenu] Failed to read queued shell command '{file.FullName}': {ex.Message}");
                continue;
            }

            if (envelope is null)
            {
                ShellIntegrationFileOps.TryDeletePendingQueueFile(file.FullName);
                continue;
            }

            try
            {
                // Claim before dispatch. A crash after file movement leaves a diagnostic
                // record outside the *.json input set rather than replaying the selection.
                string claimed = file.FullName + ".processing";
                ShellIntegrationFileOps.RenamePendingQueueFile(file.FullName, claimed);
                var receipt = new TaskCompletionSource<ShellCommandResult>(TaskCreationOptions.RunContinuationsAsynchronously);
                try
                {
                    await _commandChannel.Writer.WriteAsync(new Command(envelope, receipt), cancellationToken).ConfigureAwait(false);
                }
                catch
                {
                    // Admission failed before the command could have touched any files.
                    ShellIntegrationFileOps.RenamePendingQueueFile(claimed, file.FullName);
                    throw;
                }
                var outcome = await receipt.Task.WaitAsync(_cts.Token).ConfigureAwait(false);
                if (outcome == ShellCommandResult.Completed) processed++;
                if (outcome is ShellCommandResult.Completed or ShellCommandResult.AlreadyCompleted or ShellCommandResult.Rejected)
                    ShellIntegrationFileOps.TryDeletePendingQueueFile(claimed);
                else
                    ShellIntegrationFileOps.RenamePendingQueueFile(claimed, claimed + "." + outcome);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _log?.Invoke($"[ShellMenu] Queued command '{envelope.Action}' failed: {ex.Message}");
            }
        }

        return processed;
    }

    public static ShellContextMenuCommandEnvelope? TryParseCommandEnvelope(ReadOnlySpan<byte> utf8Payload)
    {
        ReadOnlySpan<byte> trimmed = TrimAsciiWhitespaceAndBom(utf8Payload);
        if (trimmed.IsEmpty || trimmed.Length > MaxPayloadBytes)
        {
            return null;
        }

        try
        {
            ShellContextMenuCommandEnvelope? envelope = JsonSerializer.Deserialize(
                trimmed,
                ShellContextMenuJsonContext.Default.ShellContextMenuCommandEnvelope);
            if (envelope is null || string.IsNullOrWhiteSpace(envelope.Action))
            {
                return null;
            }

            return envelope;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private async Task RunAcceptLoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            NamedPipeServerStream? server = null;
            try
            {
                server = SingleInstanceAndActivationInterop.TryCreateMediumIntegrityCurrentUserPipeServer(
                    _pipeName,
                    maxInstances: 8,
                    bufferSize: 64 * 1024,
                    log: _log,
                    firstInstance: false);
                if (server is null)
                {
                    await Task.Delay(TimeSpan.FromSeconds(2), cancellationToken).ConfigureAwait(false);
                    continue;
                }

                await server.WaitForConnectionAsync(cancellationToken).ConfigureAwait(false);
                NamedPipeServerStream connected = server;
                server = null;
                _ = HandleClientConnectionAsync(connected, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                server?.Dispose();
                break;
            }
            catch (Exception ex)
            {
                server?.Dispose();
                _log?.Invoke($"[ShellMenu] Pipe accept error: {ex.Message}");
                try
                {
                    await Task.Delay(250, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }
    }

    private async Task HandleClientConnectionAsync(
        NamedPipeServerStream pipe,
        CancellationToken cancellationToken)
    {
        using (pipe)
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(5));

            byte[]? rented = null;
            try
            {
                rented = ArrayPool<byte>.Shared.Rent(16 * 1024);
                using var ms = new MemoryStream();
                while (ms.Length <= MaxPayloadBytes)
                {
                    int read = await pipe.ReadAsync(rented.AsMemory(0, rented.Length), timeoutCts.Token)
                        .ConfigureAwait(false);
                    if (read <= 0)
                    {
                        break;
                    }

                    int newlineIdx = Array.IndexOf(rented, (byte)'\n', 0, read);
                    if (newlineIdx >= 0)
                    {
                        ms.Write(rented, 0, newlineIdx);
                        break;
                    }

                    ms.Write(rented, 0, read);
                }

                if (ms.Length > MaxPayloadBytes)
                {
                    return;
                }

                if (!ms.TryGetBuffer(out ArraySegment<byte> segment))
                {
                    segment = new ArraySegment<byte>(ms.ToArray());
                }

                ShellContextMenuCommandEnvelope? envelope = TryParseCommandEnvelope(segment);
                if (envelope is null) return;
                if (_commandChannel.Writer.TryWrite(new Command(envelope)))
                {
                    await pipe.WriteAsync(AckBytes, timeoutCts.Token).ConfigureAwait(false);
                    await pipe.FlushAsync(timeoutCts.Token).ConfigureAwait(false);
                }
                else Interlocked.Increment(ref BackgroundWorkDiagnostics.DeclinedShellCommands);
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException)
            {
            }
            catch (Exception ex)
            {
                _log?.Invoke($"[ShellMenu] Client handling error: {ex.Message}");
            }
            finally
            {
                if (rented is not null)
                {
                    ArrayPool<byte>.Shared.Return(rented);
                }
            }
        }
    }

    private async Task RunDispatchLoopAsync(CancellationToken cancellationToken)
    {
        try
        {
            await foreach (Command command in _commandChannel.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                var envelope = command.Envelope;
                if (envelope.RequestId is Guid seen && _seenRequests.TryGetValue(seen, out var previous))
                {
                    Interlocked.Increment(ref BackgroundWorkDiagnostics.DuplicateShellCommands);
                    command.Receipt?.TrySetResult(previous == ShellCommandResult.Completed
                        ? ShellCommandResult.AlreadyCompleted : previous);
                    continue;
                }

                ShellCommandResult result;
                try
                {
                    result = await _commandHandler(envelope, cancellationToken).ConfigureAwait(false);
                    if (result == ShellCommandResult.NotStartedTransient && !cancellationToken.IsCancellationRequested)
                    {
                        await Task.Delay(250, cancellationToken).ConfigureAwait(false);
                        result = await _commandHandler(envelope, cancellationToken).ConfigureAwait(false);
                    }
                }
                catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
                {
                    result = ShellCommandResult.Unknown;
                    _log?.Invoke($"[ShellMenu] Command '{envelope.Action}' failed: {ex.Message}");
                }

                if (envelope.RequestId is Guid id)
                {
                    _seenRequests[id] = result;
                    _recentRequests.Enqueue(id);
                    if (_recentRequests.Count > 4096) _seenRequests.Remove(_recentRequests.Dequeue());
                }
                if (result != ShellCommandResult.Completed)
                    _log?.Invoke($"[ShellMenu] action={envelope.Action} request={envelope.RequestId} outcome={result}");
                command.Receipt?.TrySetResult(result);
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private static ReadOnlySpan<byte> TrimAsciiWhitespaceAndBom(ReadOnlySpan<byte> span)
    {
        if (span.Length >= 3 && span[0] == 0xEF && span[1] == 0xBB && span[2] == 0xBF)
        {
            span = span[3..];
        }

        int start = 0;
        while (start < span.Length && span[start] is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n')
        {
            start++;
        }

        int end = span.Length;
        while (end > start && span[end - 1] is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n')
        {
            end--;
        }

        return span[start..end];
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _commandChannel.Writer.TryComplete();
        await _cts.CancelAsync().ConfigureAwait(false);
        if (_workers.Count > 0)
        {
            try
            {
                await Task.WhenAny(Task.WhenAll(_workers), Task.Delay(1500)).ConfigureAwait(false);
            }
            catch
            {
            }
        }

        _cts.Dispose();
    }
}
