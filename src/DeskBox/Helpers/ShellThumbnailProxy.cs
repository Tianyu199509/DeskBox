using System.Diagnostics;
using DeskBox.Platform;
using DeskBox.Services;

namespace DeskBox.Helpers;

/// <summary>
/// Isolated, idle-expiring Shell workers. Ordinary icons and third-party
/// previews have separate queues and crash domains. DESKBOX_DISABLE_ICON_BATCH
/// retains compatibility with the single-shot extractor.
/// </summary>
internal static class ShellThumbnailProxy
{
    internal enum ShellImageMode
    {
        Thumbnail,
        Icon,
        IconWithOverlays,
        Webp
    }

    private readonly record struct BitmapPayloadInfo(
        int Width,
        int Height,
        int SignedHeight,
        int PixelOffset,
        int MinX,
        int MinY,
        int MaxX,
        int MaxY,
        byte PeakAlpha)
    {
        public int VisibleWidth => MaxX - MinX + 1;
        public int VisibleHeight => MaxY - MinY + 1;
    }

    internal const string ExecutableName = "DeskBox.ThumbnailProxy.exe";
    private const int MaximumPayloadBytes = 2 * 1024 * 1024;
    private const long FailureRetryDelayMilliseconds = 30_000;
    private const long IconFailureRetryDelayMilliseconds = 800;
    private static readonly TimeSpan ExtractionTimeout =
        TimeSpan.FromMilliseconds(2500);
    private const uint BatchProtocolMagic = 0x4458_4231;
    private const uint BatchProtocolVersion = 1;
    // One isolated STA streams the batch in manifest order.
    private const int MaximumBatchRequests = 8;
    private static readonly TimeSpan BatchFrameTimeout =
        TimeSpan.FromMilliseconds(3000);
    private static readonly TimeSpan BatchExtractionTimeout =
        TimeSpan.FromMilliseconds(15000);
    // Safety net so a caller can never hang on a lost or crashed dispatcher;
    // every batch normally resolves within BatchExtractionTimeout.
    private static readonly TimeSpan BatchWaiterSafetyTimeout =
        TimeSpan.FromMilliseconds(16500);
    private static readonly bool s_batchExtractionDisabled =
        Environment.GetEnvironmentVariable("DESKBOX_DISABLE_ICON_BATCH") == "1";
    private static readonly ExtractionLane s_icons = new(96, TimeSpan.FromSeconds(30));
    private static readonly ExtractionLane s_previews = new(32, TimeSpan.FromSeconds(12));
    // Recommendation waves behind the initial viewport share the regular
    // icon cache. Carry their priority across the asynchronous resolvers.
    private static readonly AsyncLocal<(bool Prefetch, CancellationToken Interest)> s_demand = new();

    internal static Task StartPrefetch(Func<Task> start) => WithDemand(true, default, start);

    internal static T WithDemand<T>(bool prefetch, CancellationToken interest, Func<T> start)
    {
        var previous = s_demand.Value;
        s_demand.Value = (prefetch, interest);
        try { return start(); }
        finally { s_demand.Value = previous; }
    }

    private static readonly SemaphoreSlim s_singleProcessSlots = new(8, 8);
    private static ShellAssociationCache s_associations = new();
    private static ShellAssociationCache Associations => Volatile.Read(ref s_associations);
    internal static readonly ProxyHealth InstalledProxy = new(Path.Combine(AppContext.BaseDirectory, ExecutableName));

    internal sealed class ProxyHealth(string executablePath)
    {
        internal string ExecutablePath => executablePath;
        private int _unavailable;
        private int _lastFailure;
        internal int LastFailure => Volatile.Read(ref _lastFailure);
        internal bool Unavailable => Volatile.Read(ref _unavailable) != 0;
        internal event Action? Recovered;

        internal void ReportFailure(Exception error)
        {
            Volatile.Write(ref _lastFailure, error is System.ComponentModel.Win32Exception native ? native.NativeErrorCode : error.HResult);
            if (Interlocked.Exchange(ref _unavailable, 1) != 0) return;
            App.Log($"[ShellThumbnailProxy] Unavailable channel={AppDistributionService.Current.ChannelName} " +
                $"architecture={System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture} " +
                $"error=0x{error.HResult:X8} native={LastFailure}");
            _ = Task.Run(RecoverAsync);
        }

        private async Task RecoverAsync()
        {
            int delaySeconds = 2;
            do
            {
                await Task.Delay(TimeSpan.FromSeconds(delaySeconds)).ConfigureAwait(false);
                delaySeconds = Math.Min(delaySeconds * 2, 60);
            }
            while (!File.Exists(executablePath) || !await ProbeAsync().ConfigureAwait(false));

            Volatile.Write(ref _unavailable, 0);
            App.Log("[ShellThumbnailProxy] Installed proxy recovered after successful self-test.");
            Recovered?.Invoke();
        }

        private async Task<bool> ProbeAsync()
        {
            using var probe = new Process
            {
                StartInfo = new ProcessStartInfo(executablePath, "--self-test")
                {
                    UseShellExecute = false, RedirectStandardOutput = true, CreateNoWindow = true
                }
            };
            try
            {
                if (!probe.Start()) return false;
                using var timeout = new CancellationTokenSource(ExtractionTimeout);
                // A successful self-test writes a fixed 154-byte BMP, below the pipe capacity.
                await probe.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
                return probe.ExitCode == 0 &&
                    IsVisibleBitmapPayload(await ReadBoundedOutputAsync(probe.StandardOutput.BaseStream, 4096));
            }
            catch (Exception)
            {
                TryKill(probe);
                return false;
            }
        }
    }

    internal sealed record ProxyBatchRequest(
        ShellImageMode Mode,
        string Path,
        int Size,
        TaskCompletionSource<ExtractionResult> Completion)
    {
        internal ShellAssociationCache Registration { get; } = Associations;
        internal FileArtworkVersion? Source { get; init; }
        internal long ExpiresAt { get; init; }
        internal CancellationToken Interest { get; set; }
        internal LinkedListNode<ProxyBatchRequest>? PendingNode { get; set; }
        internal void Defer() => Completion.TrySetResult(new(null, Transient: true));
    }

    // Capacity covers queued and currently extracting keys. Duplicate callers
    // share the same deadline and the same transient/no-thumbnail outcome.
    internal sealed class BatchQueue(int capacity)
    {
        private readonly object _gate = new();
        private readonly LinkedList<ProxyBatchRequest> _visible = new();
        private readonly LinkedList<ProxyBatchRequest> _prefetch = new();
        private int Count => _visible.Count + _prefetch.Count + _inFlight;
        private int _inFlight;
        private readonly Dictionary<string, ProxyBatchRequest> _active = new(StringComparer.OrdinalIgnoreCase);

        private static string Key(ShellImageMode mode, int size, string path) => $"{mode}:{size}:{path}";

        internal ProxyBatchRequest? Admit(ShellImageMode mode, int size, string path, long now,
            bool prefetch = false, CancellationToken interest = default, FileArtworkVersion? source = null)
        {
            lock (_gate)
            {
                string key = Key(mode, size, path);
                // A save-by-replacement can beat the directory watcher.
                // Never let the replacement join its predecessor's request.
                if (_active.TryGetValue(key, out var prior) && prior.Source != source)
                    DiscardQueued(prior);
                if (_active.TryGetValue(key, out var existing))
                {
                    Interlocked.Increment(ref BackgroundWorkDiagnostics.MergedThumbnailRequests);
                    if (!prefetch) existing.Interest = interest;
                    if (!prefetch && existing.PendingNode is { } node && ReferenceEquals(node.List, _prefetch))
                    {
                        _prefetch.Remove(node);
                        _visible.AddLast(node);
                    }
                    return existing;
                }
                if (Count >= capacity)
                {
                    Interlocked.Increment(ref BackgroundWorkDiagnostics.DeclinedThumbnailRequests);
                    if (prefetch || _prefetch.First is not { } displaced) return null;
                    DiscardQueued(displaced.Value);
                }
                var request = new ProxyBatchRequest(mode, path, size, new(TaskCreationOptions.RunContinuationsAsynchronously))
                {
                    Source = source,
                    Interest = interest,
                    ExpiresAt = now + (long)BatchWaiterSafetyTimeout.TotalMilliseconds
                };
                _active.Add(key, request);
                request.PendingNode = (prefetch ? _prefetch : _visible).AddLast(request);
                BackgroundWorkDiagnostics.ObserveThumbnailCount(Count);
                return request;
            }
        }

        internal void TakeBatch(List<ProxyBatchRequest> batch, long now, int limit = MaximumBatchRequests)
        {
            lock (_gate)
            {
                while (batch.Count < limit && (_visible.First ?? _prefetch.First) is { } node)
                {
                    var request = node.Value;
                    bool demote = ReferenceEquals(node.List, _visible) && request.Interest.IsCancellationRequested;
                    node.List!.Remove(node);
                    if (demote)
                    {
                        // A different surface might have joined the upstream
                        // bitmap task. Demote old demand instead of cancelling it.
                        request.PendingNode = _prefetch.AddLast(node.Value);
                        continue;
                    }
                    request.PendingNode = null;
                    if (now >= request.ExpiresAt)
                    {
                        Interlocked.Increment(ref BackgroundWorkDiagnostics.ExpiredThumbnailRequests);
                        DiscardQueued(request);
                        continue;
                    }
                    batch.Add(request);
                    _inFlight++;
                }
            }
        }

        internal void Finish(ProxyBatchRequest request)
        {
            lock (_gate)
            {
                _inFlight--;
                string key = Key(request.Mode, request.Size, request.Path);
                if (_active.TryGetValue(key, out var current) && ReferenceEquals(current, request))
                    _active.Remove(key);
            }
        }

        internal void Invalidate(string? path = null)
        {
            lock (_gate)
            {
                foreach (var pair in _active.ToArray())
                {
                    if (path is not null && !StringComparer.OrdinalIgnoreCase.Equals(pair.Value.Path, path)) continue;
                    DiscardQueued(pair.Value);
                }
            }
        }

        private void DiscardQueued(ProxyBatchRequest request)
        {
            if (request.PendingNode is { } node)
            {
                node.List!.Remove(node);
                request.PendingNode = null;
            }
            request.Completion.TrySetResult(ExtractionResult.Busy);
            _active.Remove(Key(request.Mode, request.Size, request.Path));
        }

        internal bool HasPending { get { lock (_gate) { return _visible.Count + _prefetch.Count > 0; } } }
    }

    internal readonly record struct ExtractionResult(
        byte[]? Bytes,
        bool Transient = false,
        bool Deferred = false,
        bool ConfirmedNoThumbnail = false,
        bool Restricted = false)
    {
        internal static ExtractionResult Busy => new(null, Transient: true, Deferred: true);
        internal static ExtractionResult OnlineOnly => new(null, Deferred: true, Restricted: true);
    }

    public static async Task<bool> HasRegisteredThumbnailProviderAsync(string path)
    {
        if (TryGetCachedRegisteredThumbnailProvider(path, out bool cached))
        {
            return cached;
        }

        string extension = Path.GetExtension(path);
        var snapshot = Associations;
        return await snapshot.ResolveAsync(extension) is not null && ReferenceEquals(snapshot, Associations);
    }

    internal static bool TryGetCachedRegisteredThumbnailProvider(
        string path,
        out bool hasRegisteredProvider)
    {
        string extension = Path.GetExtension(path);
        if (string.IsNullOrWhiteSpace(extension) ||
            IsExcludedExtension(extension))
        {
            hasRegisteredProvider = false;
            return true;
        }

        bool known = Associations.TryRead(extension, out var identity);
        hasRegisteredProvider = identity is not null;
        return known;
    }

    internal static string? GetCachedProviderIdentity(string path) =>
        Associations.TryRead(Path.GetExtension(path), out var identity) ? identity : null;

    internal static bool IsExcludedThumbnailExtension(string extension) =>
        IsExcludedExtension(extension);

    public static async Task<byte[]?> TryLoadAsync(
        string path,
        int requestedSize)
    {
        return (await LoadThumbnailForDisplayAsync(path, requestedSize)).Bytes;
    }

    internal static Task<ExtractionResult> LoadThumbnailForDisplayAsync(string path, int requestedSize,
        FileArtworkVersion? source = null) =>
        ExtractAsync(path, requestedSize, ShellImageMode.Thumbnail, source ?? FileArtworkVersion.TryRead(path));

    // The candidate already went through native-frame selection. Applying
    // the down-selection a second time to its reference can change the size.
    internal static Task<ExtractionResult> ReadReferenceFrameAsync(string path, int size) =>
        ExtractAsync(path, size, ShellImageMode.Icon);

    // This command uses our private decoder, not an Explorer provider. Never
    // consult or populate the Shell negative cache and never join an STA batch.
    internal static Task<ExtractionResult> DecodeWebpAsync(string physicalPath, int size) =>
        InstalledProxy.Unavailable
            ? Task.FromResult(new ExtractionResult(null, Transient: true))
            : ExtractViaSingleProcessAsync(InstalledProxy.ExecutablePath, physicalPath,
                Math.Clamp(size, 24, 256), ShellImageMode.Webp);

    internal static async Task<ExtractionResult> TryLoadIconAsync(
        string path,
        int requestedSize,
        bool includeOverlays = false)
    {
        var mode = includeOverlays ? ShellImageMode.IconWithOverlays : ShellImageMode.Icon;
        var first = await ExtractAsync(path, requestedSize, mode);
        if (first.Bytes is not { } bytes || !IsLikelyPaddedIconPayload(bytes)) return first;

        // Sample a smaller native frame through the SAME overlay route. A logo
        // with intentional margins shrinks with its canvas; Shell padding does not.
        foreach (int size in IconBitmapQuality.NativeFrameSizes)
        {
            if (size >= requestedSize) continue;
            var sample = await ExtractAsync(path, size, mode);
            if (sample.Restricted) return sample;
            if (sample.Bytes is not { } frame) continue;
            var selected = SelectNativeFrame(bytes, frame);
            if (selected is not null) return new(selected);
        }
        return first;
    }

    internal static byte[]? SelectNativeFrame(byte[] original, byte[] candidate)
    {
        if (!TryReadVisibleBitmapPayload(original, out var large) ||
            !TryReadVisibleBitmapPayload(candidate, out var small) ||
            small.Width >= large.Width || small.Height >= large.Height) return null;
        large = ResolveArtworkBounds(original, large);
        small = ResolveArtworkBounds(candidate, small);
        // Compare both axes so that a different aspect ratio or a Shell overlay
        // alone cannot establish that the base artwork is the same size.
        if (!IconBitmapQuality.HasStableArtwork(large.VisibleWidth, large.VisibleHeight, small.VisibleWidth, small.VisibleHeight))
            return null;
        if (IconBitmapQuality.HasExcessMargins(small.Width, small.Height, small.VisibleWidth, small.VisibleHeight))
            return NormalizeIconPayload(original);
        return candidate;
    }

    private static async Task<ExtractionResult> ExtractAsync(
        string path,
        int requestedSize,
        ShellImageMode mode,
        FileArtworkVersion? source = null)
    {
        if (mode == ShellImageMode.Thumbnail && source is not { IsCloudUnhydrated: false })
            return source.HasValue ? ExtractionResult.OnlineOnly : ExtractionResult.Busy;
        string normalizedPath = NormalizePath(path);
        var registration = Associations;
        var ledger = ShellNoThumbnailLedger.Current;
        long ledgerRevision = ledger.Revision;
        FileThumbnailStamp? stamp = source is { } file ? FileThumbnailStamp.ForHandler(file) : null;
        if (mode == ShellImageMode.Thumbnail && ledger.HasKnownNoThumbnail(normalizedPath, stamp))
        {
            return new(null, ConfirmedNoThumbnail: true);
        }

        int normalizedSize = Math.Clamp(requestedSize, 24, 512);
        if (registration.Failures.IsCoolingDown(normalizedPath, mode, normalizedSize, Environment.TickCount64))
        {
            return new(null, Transient: true);
        }

        string executablePath = Path.Combine(
            AppContext.BaseDirectory,
            ExecutableName);
        if (InstalledProxy.Unavailable) return new(null, Transient: true);
        try
        {
            _ = File.GetAttributes(executablePath);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            InstalledProxy.ReportFailure(error);
            return new(null, Transient: true);
        }

        ExtractionResult result = s_batchExtractionDisabled
            ? await ExtractViaSingleProcessAsync(
                executablePath,
                normalizedPath,
                normalizedSize,
                mode)
            : await ExtractViaBatchAsync(
                executablePath,
                normalizedPath,
                normalizedSize,
                mode, source);

        // Invalidation may race a completed single-shot worker or a batch
        // continuation already posted before the queue was discarded.
        if (!ReferenceEquals(registration, Associations)) return ExtractionResult.Busy;
        // The STA checks residency again immediately before invoking the Shell.
        // This is neither a failed handler nor evidence for the negative ledger.
        if (result.Restricted) return result;
        if (source is { } requested && FileArtworkVersion.TryRead(normalizedPath) != requested)
            return DriveMediaInterop.HasUnhydratedCloudAttributesOnDisk(normalizedPath)
                ? ExtractionResult.OnlineOnly : ExtractionResult.Busy;
        if (result.Transient) return result;
        byte[]? output = result.Bytes;
        if (output is null || !IsVisibleBitmapPayload(output))
        {
            registration.Failures.Record(normalizedPath, mode, normalizedSize, Environment.TickCount64);
            if (mode == ShellImageMode.Thumbnail && result.ConfirmedNoThumbnail &&
                !ledger.RecordNoThumbnail(normalizedPath, stamp, expectedRevision: ledgerRevision))
                return new(null, Transient: true);

            App.LogVerbose($"[ShellThumbnailProxy] No usable image mode={mode} size={normalizedSize}");
            return result.ConfirmedNoThumbnail ? result : new(null, Transient: true);
        }

        if (mode == ShellImageMode.Thumbnail)
        {
            ledger.Invalidate(normalizedPath, expectedRevision: ledgerRevision);
        }

        registration.Failures.Forget(normalizedPath, mode, normalizedSize);
        return new(output);
    }

    /// <summary>
    /// Legacy single-request path: one proxy process per extraction. Kept as
    /// the fallback for <c>DESKBOX_DISABLE_ICON_BATCH=1</c> and for A/B
    /// comparison against the batched dispatcher.
    /// </summary>
    private static async Task<ExtractionResult> ExtractViaSingleProcessAsync(
        string executablePath,
        string normalizedPath,
        int normalizedSize,
        ShellImageMode mode)
    {
        // The legacy single-process mode also needs an admission bound.
        if (!s_singleProcessSlots.Wait(0)) return ExtractionResult.Busy;
        try { return await RunSingleProcessAsync(executablePath, normalizedPath, normalizedSize, mode); }
        finally { s_singleProcessSlots.Release(); }
    }

    private static async Task<ExtractionResult> RunSingleProcessAsync(
        string executablePath, string normalizedPath, int normalizedSize, ShellImageMode mode)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = executablePath,
            WorkingDirectory = AppContext.BaseDirectory,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        if (mode == ShellImageMode.Webp)
            startInfo.ArgumentList.Add("--webp");
        else if (mode is ShellImageMode.Icon or ShellImageMode.IconWithOverlays)
        {
            startInfo.ArgumentList.Add(
                mode == ShellImageMode.IconWithOverlays
                    ? "--icon-with-overlays"
                    : "--icon-only");
        }

        startInfo.ArgumentList.Add(normalizedPath);
        startInfo.ArgumentList.Add(normalizedSize.ToString(
            System.Globalization.CultureInfo.InvariantCulture));

        using var process = new Process { StartInfo = startInfo };
        try
        {
            if (!process.Start())
            {
                return new(null, Transient: true);
            }
        }
        catch (Exception ex)
        {
            InstalledProxy.ReportFailure(ex);
            App.Log($"[ShellThumbnailProxy] Start failed mode={mode} error=0x{ex.HResult:X8}");
            return new(null, Transient: true);
        }

        Task<byte[]> outputTask = ReadBoundedOutputAsync(
            process.StandardOutput.BaseStream,
            MaximumPayloadBytes);
        Task<string> errorTask = process.StandardError.ReadToEndAsync();
        var timeout = mode == ShellImageMode.Webp ? TimeSpan.FromSeconds(8) : ExtractionTimeout;
        using var timeoutSource = new CancellationTokenSource(timeout);
        try
        {
            await process.WaitForExitAsync(timeoutSource.Token);
        }
        catch (OperationCanceledException)
        {
            TryKill(process);
            await ObserveExitAsync(process);
            await ObserveOutputAsync(outputTask, errorTask);
            App.Log(
                $"[ShellThumbnailProxy] Extraction timed out " +
                $"timeoutMs={timeout.TotalMilliseconds:0} " +
                $"mode={mode} size={normalizedSize}");
            return new(null, Transient: true);
        }

        byte[] output;
        string error;
        try
        {
            output = await outputTask;
            error = await errorTask;
        }
        catch (Exception ex)
        {
            TryKill(process);
            App.Log(
                $"[ShellThumbnailProxy] Invalid proxy output " +
                $"mode={mode} size={normalizedSize} error=0x{ex.HResult:X8}");
            return new(null, Transient: true);
        }

        if (process.ExitCode != 0)
        {
            // Code 5 is an explicit codec "no thumbnail"; older proxies report
            // generic extraction failures as 4 and cannot supply durable evidence.
            App.LogVerbose(
                $"[ShellThumbnailProxy] Proxy exited {process.ExitCode} " +
                $"mode={mode} size={normalizedSize} stderrLength={error.Length}");
            if (mode == ShellImageMode.Webp)
                return new(null, Transient: process.ExitCode is not (5 or 7),
                    ConfirmedNoThumbnail: process.ExitCode == 5, Restricted: process.ExitCode == 7);
            if (process.ExitCode == 7) return ExtractionResult.OnlineOnly;
            return new(null, Transient: process.ExitCode != 4 && process.ExitCode != 5,
                ConfirmedNoThumbnail: process.ExitCode == 5);
        }

        return new(output);
    }

    private static async Task<ExtractionResult> ExtractViaBatchAsync(
        string executablePath, string normalizedPath, int normalizedSize, ShellImageMode mode, FileArtworkVersion? source)
    {
        var lane = mode == ShellImageMode.Thumbnail ? s_previews : s_icons;
        var request = lane.Queue.Admit(mode, normalizedSize, normalizedPath, Environment.TickCount64,
            s_demand.Value.Prefetch, s_demand.Value.Interest, source);
        if (request is null) return ExtractionResult.Busy;
        lane.Start(executablePath);
        long remaining = request.ExpiresAt - Environment.TickCount64;
        if (remaining <= 0) return ExtractionResult.Busy;
        try
        {
            return await request.Completion.Task.WaitAsync(TimeSpan.FromMilliseconds(remaining)).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            return ExtractionResult.Busy;
        }
    }

    // Each lane owns a single reader. One manifest per streaming turn lets a
    // newly visible item overtake speculative work after the current frame.
    private sealed class ExtractionLane(int capacity, TimeSpan idle)
    {
        internal readonly BatchQueue Queue = new(capacity);
        private readonly object _gate = new();
        private Process? _worker;
        private ShellAssociationCache? _workerRegistration;
        private Timer? _timer;
        private long _idleUntil;
        private int _served;
        private bool _running;
        private bool _legacy;
        private bool _retire;

        internal void Start(string executable)
        {
            lock (_gate)
            {
                if (_running) return;
                _running = true;
                _timer?.Change(Timeout.Infinite, Timeout.Infinite);
            }
            _ = Task.Run(() => PumpAsync(executable));
        }

        private async Task PumpAsync(string executable)
        {
            try
            {
                var batch = new List<ProxyBatchRequest>(MaximumBatchRequests);
                while (true)
                {
                    batch.Clear();
                    Queue.TakeBatch(batch, Environment.TickCount64, _legacy ? MaximumBatchRequests : 1);
                    if (batch.Count == 0) break;
                    try
                    {
                        await DispatchAsync(executable, batch).ConfigureAwait(false);
                    }
                    finally
                    {
                        foreach (var request in batch)
                        {
                            request.Defer();
                            Queue.Finish(request);
                        }
                    }
                }
            }
            catch (Exception error)
            {
                App.Log($"[ShellThumbnailProxy] Dispatcher stopped error=0x{error.HResult:X8}");
            }
            finally
            {
                lock (_gate)
                {
                    _running = false;
                    if (_retire) CloseWorker();
                    if (_worker is not null)
                    {
                        _idleUntil = Environment.TickCount64 + (long)idle.TotalMilliseconds;
                        _timer ??= new Timer(_ => Release(onlyExpired: true));
                        _timer.Change(idle, Timeout.InfiniteTimeSpan);
                    }
                }
                if (Queue.HasPending) Start(executable);
            }
        }

        internal void Release(bool onlyExpired = false)
        {
            lock (_gate)
            {
                if (onlyExpired && _running) return;
                long remaining = _idleUntil - Environment.TickCount64;
                if (onlyExpired && remaining > 0)
                {
                    _timer?.Change(TimeSpan.FromMilliseconds(remaining), Timeout.InfiniteTimeSpan);
                    return;
                }
                if (_running) _retire = true;
                else CloseWorker();
            }
        }

        private void CloseWorker()
        {
            _retire = false;
            Process? process = _worker;
            _worker = null;
            _workerRegistration = null;
            _served = 0;
            if (process is null) return;
            try { process.StandardInput.Close(); } catch { }
            _ = ReapAsync(process);
        }

        private static async Task ReapAsync(Process process)
        {
            try
            {
                using var timeout = new CancellationTokenSource(500);
                await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            }
            catch { TryKill(process); }
            finally { process.Dispose(); }
        }

        private static Process Launch(string executable, bool legacy)
        {
            var info = new ProcessStartInfo(executable)
            {
                WorkingDirectory = AppContext.BaseDirectory, UseShellExecute = false,
                RedirectStandardInput = true, RedirectStandardOutput = true,
                RedirectStandardError = true, CreateNoWindow = true
            };
            info.ArgumentList.Add(legacy ? "--extract-batch" : "--extract-stream");
            var process = Process.Start(info) ?? throw new IOException("Unable to launch image worker.");
            // Never retain an unbounded diagnostic stream for a resident provider.
            _ = DrainErrorsAsync(process);
            return process;
        }

        private static async Task DrainErrorsAsync(Process process)
        {
            try
            {
                var buffer = new char[512];
                int count;
                while ((count = await process.StandardError.ReadAsync(buffer.AsMemory()).ConfigureAwait(false)) != 0)
                {
                    App.LogVerbose($"[ShellThumbnailProxy] Worker stderrLength={count}");
                }
            }
            catch (Exception) { /* Worker was retired. */ }
        }

        private async Task DispatchAsync(string executable, List<ProxyBatchRequest> batch)
        {
            var fulfilled = new bool[batch.Count];
            using var deadline = new CancellationTokenSource(_legacy ? BatchExtractionTimeout : BatchFrameTimeout);
            try
            {
                // A resident STA can still hold the previous provider DLL.
                if (_worker is not null && (!ReferenceEquals(_workerRegistration, batch[0].Registration) ||
                    _worker.HasExited)) CloseWorker();
                var process = _worker ??= Launch(executable, _legacy);
                _workerRegistration = batch[0].Registration;
                // Windows anonymous pipes can block even when the read token
                // is cancelled. Terminating this worker releases both pipes.
                using var kill = deadline.Token.Register(() => TryKill(process));
                WriteBatchManifest(process.StandardInput.BaseStream, batch, leaveOpen: !_legacy);
                var errors = await ReadBatchFramesAsync(process.StandardOutput.BaseStream,
                    batch, fulfilled, deadline.Token, BatchFrameTimeout).ConfigureAwait(false);
                if (fulfilled.Contains(false)) throw new EndOfStreamException("Image worker closed its pipe.");
                if (errors != 0)
                    App.LogVerbose($"[ShellThumbnailProxy] Extraction failures={errors}/{batch.Count} mode={batch[0].Mode}");
                _served += batch.Count;
                if (_legacy || _served >= 512 || (_served % 32 == 0 && ExceedsBudget(process)))
                    CloseWorker();
            }
            catch (Exception error)
            {
                int current = Array.IndexOf(fulfilled, false);
                if (_worker is null && error is System.ComponentModel.Win32Exception) InstalledProxy.ReportFailure(error);
                if (_worker is { } failed) TryKill(failed);
                // An older binary doesn't recognize --extract-stream. Replay
                // once via v1 only before the first response, never on a hang.
                bool fallback = !_legacy && !deadline.IsCancellationRequested && _served == 0 && current == 0 &&
                    error is IOException && _worker is not null;
                CloseWorker();
                if (fallback)
                {
                    _legacy = true;
                    await DispatchAsync(executable, batch).ConfigureAwait(false);
                    return;
                }
                if (current >= 0)
                {
                    var request = batch[current];
                    request.Registration.Failures.Record(request.Path, request.Mode, request.Size, Environment.TickCount64);
                }
                App.Log($"[ShellThumbnailProxy] Worker failed error=0x{error.HResult:X8}");
            }
        }

        private static bool ExceedsBudget(Process worker)
        {
            try { worker.Refresh(); return worker.PrivateMemorySize64 > 96L * 1024 * 1024; }
            catch { return true; }
        }
    }

    internal static void ReleaseIdleWorkers()
    {
        s_icons.Release();
        s_previews.Release();
    }

    /// <summary>
    /// Single-use callers send EOF. A worker reads exactly one manifest
    /// per turn and keeps the same pipe for the next one.
    /// </summary>
    internal static void WriteBatchManifest(
        Stream stream,
        IReadOnlyList<ProxyBatchRequest> batch, bool leaveOpen = false)
    {
        using var writer = new System.IO.BinaryWriter(
            stream,
            System.Text.Encoding.UTF8,
            leaveOpen: leaveOpen);
        writer.Write(BatchProtocolMagic);
        writer.Write(BatchProtocolVersion);
        writer.Write((uint)batch.Count);
        foreach (ProxyBatchRequest request in batch)
        {
            writer.Write(BatchModeValue(request.Mode));
            writer.Write((uint)request.Size);
            byte[] pathBytes = System.Text.Encoding.Unicode.GetBytes(request.Path);
            writer.Write((uint)pathBytes.Length);
            writer.Write(pathBytes);
        }

        writer.Flush();
    }

    private static uint BatchModeValue(ShellImageMode mode) => mode switch
    {
        ShellImageMode.Thumbnail => 0,
        ShellImageMode.Icon => 1,
        ShellImageMode.IconWithOverlays => 2,
        _ => throw new ArgumentOutOfRangeException(nameof(mode)),
    };

    /// <summary>
    /// Reads result frames from a batch proxy until every request resolved,
    /// the proxy exits early, or the caller's cancellation kills the batch.
    /// The reader accepts any frame order for compatibility. Completed frames
    /// survive a subsequent handler failure or timeout.
    /// Counts extraction errors separately from a provider confirming there is no preview.
    /// </summary>
    internal static async Task<int> ReadBatchFramesAsync(
        Stream stream,
        IReadOnlyList<ProxyBatchRequest> batch,
        bool[] fulfilled,
        CancellationToken cancellationToken,
        TimeSpan? perFrameTimeout = null,
        List<string>? failedItems = null)
    {
        byte[] header = new byte[12];
        int remaining = batch.Count;
        int failedCount = 0;
        while (remaining > 0)
        {
            using CancellationTokenSource? frameTimeoutSource =
                perFrameTimeout is { } frameTimeout
                    ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken)
                    : null;
            frameTimeoutSource?.CancelAfter(perFrameTimeout!.Value);
            CancellationToken readToken = frameTimeoutSource?.Token ?? cancellationToken;

            int headerBytes = await stream.ReadAtLeastAsync(
                header,
                header.Length,
                throwOnEndOfStream: false,
                readToken).ConfigureAwait(false);
            if (headerBytes == 0)
            {
                // The proxy exited before writing every frame; the dispatcher
                // fails the requests that never received one.
                break;
            }

            if (headerBytes != header.Length)
            {
                throw new InvalidDataException(
                    "The thumbnail proxy returned a truncated batch frame header.");
            }

            uint index = BitConverter.ToUInt32(header, 0);
            uint status = BitConverter.ToUInt32(header, 4);
            uint length = BitConverter.ToUInt32(header, 8);
            if (index >= (uint)batch.Count || fulfilled[index])
            {
                throw new InvalidDataException(
                    $"The thumbnail proxy returned an invalid batch frame index {index}.");
            }

            if (status == 0 ? length < 138 || length > MaximumPayloadBytes : length != 0)
            {
                throw new InvalidDataException(
                    "The thumbnail proxy batch payload size was outside its limit.");
            }

            byte[] payload = new byte[length];
            if (length > 0)
            {
                await stream.ReadExactlyAsync(payload, readToken)
                    .ConfigureAwait(false);
            }

            fulfilled[index] = true;
            remaining--;
            if (status == 0)
            {
                batch[(int)index].Completion.TrySetResult(new(payload));
            }
            else
            {
                ProxyBatchRequest request = batch[(int)index];
                if (status == 3)
                {
                    request.Completion.TrySetResult(ExtractionResult.OnlineOnly);
                    continue;
                }
                bool confirmedAbsence = status == 2 && request.Mode == ShellImageMode.Thumbnail;
                if (!confirmedAbsence)
                {
                    failedCount++;
                    failedItems?.Add($"#{index} {request.Mode} {request.Size}px");
                }
                request.Completion.TrySetResult(new(null, ConfirmedNoThumbnail: confirmedAbsence));
            }
        }

        return failedCount;
    }

    internal static long ThumbnailRetryAt(string path, int size) =>
        Associations.Failures.RetryAt(NormalizePath(path), ShellImageMode.Thumbnail, size);

    internal static void InvalidateIconRequest(string path)
    {
        string normalizedPath = NormalizePath(path);
        s_icons.Queue.Invalidate(normalizedPath);
        Associations.Failures.Invalidate(normalizedPath);
    }

    public static void Invalidate(string path)
    {
        string normalizedPath = NormalizePath(path);
        InvalidateIconRequest(normalizedPath);
        s_previews.Queue.Invalidate(normalizedPath);
        ShellNoThumbnailLedger.Current.Invalidate(normalizedPath);
    }

    public static void ClearTransientFailures()
    {
        Associations.Failures.Clear();
    }

    internal static void InvalidateAssociations()
    {
        // A late registry lookup must not repopulate a new association map.
        Interlocked.Exchange(ref s_associations, new());
        s_icons.Queue.Invalidate();
        s_previews.Queue.Invalidate();
    }

    private static bool IsExcludedExtension(string extension) =>
        extension.Equals(".exe", StringComparison.OrdinalIgnoreCase) ||
        extension.Equals(".dll", StringComparison.OrdinalIgnoreCase) ||
        extension.Equals(".ico", StringComparison.OrdinalIgnoreCase) ||
        extension.Equals(".lnk", StringComparison.OrdinalIgnoreCase) ||
        extension.Equals(".url", StringComparison.OrdinalIgnoreCase);

    internal static async Task<byte[]> ReadBoundedOutputAsync(
        Stream stream,
        int maximumBytes)
    {
        // The native proxy emits one BMP with its total length in the file
        // header. Read directly into the final array to avoid MemoryStream's
        // growth buffers and the additional full-size ToArray copy.
        byte[] header = new byte[14];
        int headerBytes = await stream.ReadAtLeastAsync(
            header,
            header.Length,
            throwOnEndOfStream: false).ConfigureAwait(false);
        if (headerBytes == 0)
        {
            return [];
        }

        if (headerBytes != header.Length ||
            header[0] != (byte)'B' || header[1] != (byte)'M')
        {
            throw new InvalidDataException(
                "The thumbnail proxy returned an invalid bitmap header.");
        }

        uint declaredSize = BitConverter.ToUInt32(header, 2);
        if (declaredSize < 138 || declaredSize > maximumBytes)
        {
            throw new InvalidDataException(
                "The thumbnail proxy payload size was outside its limit.");
        }

        byte[] output = new byte[(int)declaredSize];
        header.CopyTo(output, 0);
        await stream.ReadExactlyAsync(
            output.AsMemory(header.Length)).ConfigureAwait(false);
        if (await stream.ReadAsync(header.AsMemory(0, 1)).ConfigureAwait(false) != 0)
        {
            throw new InvalidDataException(
                "The thumbnail proxy returned data beyond its bitmap payload.");
        }

        return output;
    }

    internal static bool IsVisibleBitmapPayload(byte[] bytes)
    {
        return TryReadVisibleBitmapPayload(bytes, out _);
    }

    internal static bool IsLikelyPaddedIconPayload(byte[] bytes)
    {
        if (!TryReadVisibleBitmapPayload(
                bytes,
                out BitmapPayloadInfo payload))
        {
            return false;
        }

        BitmapPayloadInfo artwork = ResolveArtworkBounds(bytes, payload);
        return IconBitmapQuality.IsLikelyPadded(
            payload.Width,
            payload.Height,
            artwork.VisibleWidth,
            artwork.VisibleHeight);
    }

    /// <summary>
    /// Resolves the bounds that read as visible artwork. Pixels below
    /// <see cref="IconBitmapQuality.SignificantAlphaThreshold"/> are ignored so
    /// the near-invisible border the Shell paints around a small icon frame it
    /// centered inside a larger canvas cannot make a padded canvas look full.
    /// Payloads whose every pixel is that faint keep their non-transparent
    /// bounds, which preserves the pre-existing behavior for them.
    /// </summary>
    private static BitmapPayloadInfo ResolveArtworkBounds(
        byte[] bytes,
        BitmapPayloadInfo payload)
    {
        byte threshold = IconBitmapQuality.SignificantAlphaThreshold(
            payload.PeakAlpha);
        if (payload.PeakAlpha < threshold)
        {
            return payload;
        }

        int rowByteCount = checked(payload.Width * 4);
        int minX = payload.Width;
        int minY = payload.Height;
        int maxX = -1;
        int maxY = -1;
        for (int y = 0; y < payload.Height; y++)
        {
            int rowStart = checked(payload.PixelOffset + (y * rowByteCount));
            for (int x = 0; x < payload.Width; x++)
            {
                if (bytes[rowStart + (x * 4) + 3] < threshold)
                {
                    continue;
                }

                minX = Math.Min(minX, x);
                maxX = Math.Max(maxX, x);
                minY = Math.Min(minY, y);
                maxY = Math.Max(maxY, y);
            }
        }

        if (maxX < minX || maxY < minY)
        {
            return payload;
        }

        return payload with
        {
            MinX = minX,
            MinY = minY,
            MaxX = maxX,
            MaxY = maxY
        };
    }

    /// <summary>
    /// Crops the transparent border from a Shell icon only when the visible
    /// artwork is clearly a small glyph inside a Jumbo canvas. The normalized
    /// payload remains a 32-bit top-down BMP so the caller can decode it through
    /// the same BitmapImage path as an unmodified proxy result.
    /// </summary>
    internal static byte[]? NormalizeIconPayload(byte[] bytes)
    {
        if (!TryReadVisibleBitmapPayload(
                bytes,
                out BitmapPayloadInfo payload))
        {
            return null;
        }

        BitmapPayloadInfo artwork = ResolveArtworkBounds(bytes, payload);
        if (!IconBitmapQuality.IsLikelyPadded(
                payload.Width,
                payload.Height,
                artwork.VisibleWidth,
                artwork.VisibleHeight))
        {
            return bytes;
        }

        try
        {
            int cropWidth = artwork.VisibleWidth;
            int cropHeight = artwork.VisibleHeight;
            int rowByteCount = checked(cropWidth * 4);
            int pixelByteCount = checked(rowByteCount * cropHeight);
            int outputSize = checked(payload.PixelOffset + pixelByteCount);
            byte[] normalized = new byte[outputSize];
            Buffer.BlockCopy(
                bytes,
                0,
                normalized,
                0,
                payload.PixelOffset);
            WriteInt32(normalized, 2, outputSize);
            WriteInt32(normalized, 18, cropWidth);
            WriteInt32(normalized, 22, -cropHeight);
            WriteInt32(normalized, 34, pixelByteCount);

            int sourceRowByteCount = checked(payload.Width * 4);
            for (int y = 0; y < cropHeight; y++)
            {
                int sourceY = payload.SignedHeight < 0
                    ? artwork.MinY + y
                    : artwork.MaxY - y;
                int sourceOffset = checked(
                    payload.PixelOffset +
                    (sourceY * sourceRowByteCount) +
                    (artwork.MinX * 4));
                int destinationOffset = checked(
                    payload.PixelOffset + (y * rowByteCount));
                Buffer.BlockCopy(
                    bytes,
                    sourceOffset,
                    normalized,
                    destinationOffset,
                    rowByteCount);
            }

            return normalized;
        }
        catch (Exception ex)
        {
            App.LogVerbose(
                $"[ShellThumbnailProxy] Icon payload crop failed: {ex.Message}");
            return null;
        }
    }

    private static bool TryReadVisibleBitmapPayload(
        byte[] bytes,
        out BitmapPayloadInfo payload)
    {
        payload = default;
        if (bytes.Length < 138 || bytes[0] != (byte)'B' || bytes[1] != (byte)'M')
        {
            return false;
        }

        uint declaredSize = BitConverter.ToUInt32(bytes, 2);
        uint pixelOffset = BitConverter.ToUInt32(bytes, 10);
        uint dibHeaderSize = BitConverter.ToUInt32(bytes, 14);
        int signedHeight = BitConverter.ToInt32(bytes, 22);
        ushort bitsPerPixel = BitConverter.ToUInt16(bytes, 28);
        long absoluteHeight = Math.Abs((long)signedHeight);
        int parsedWidth = BitConverter.ToInt32(bytes, 18);
        if (declaredSize != bytes.Length ||
            dibHeaderSize < 40 ||
            parsedWidth <= 0 ||
            absoluteHeight <= 0 ||
            absoluteHeight > int.MaxValue ||
            bitsPerPixel != 32 ||
            pixelOffset < 54 ||
            pixelOffset >= bytes.Length)
        {
            return false;
        }

        long pixelByteCount = (long)parsedWidth * absoluteHeight * 4;
        if (pixelByteCount > bytes.Length - pixelOffset)
        {
            return false;
        }

        int pixelStart = checked((int)pixelOffset);
        int rowByteCount = checked(parsedWidth * 4);
        int parsedHeight = (int)absoluteHeight;
        int minX = parsedWidth;
        int minY = parsedHeight;
        int maxX = -1;
        int maxY = -1;
        byte peakAlpha = 0;
        for (int y = 0; y < parsedHeight; y++)
        {
            int rowStart = checked(pixelStart + (y * rowByteCount));
            for (int x = 0; x < parsedWidth; x++)
            {
                byte alpha = bytes[rowStart + (x * 4) + 3];
                if (alpha == 0)
                {
                    continue;
                }

                peakAlpha = Math.Max(peakAlpha, alpha);
                minX = Math.Min(minX, x);
                maxX = Math.Max(maxX, x);
                minY = Math.Min(minY, y);
                maxY = Math.Max(maxY, y);
            }
        }

        if (maxX < minX || maxY < minY)
        {
            return false;
        }

        payload = new BitmapPayloadInfo(
            parsedWidth,
            parsedHeight,
            signedHeight,
            checked((int)pixelOffset),
            minX,
            minY,
            maxX,
            maxY,
            peakAlpha);
        return true;
    }

    private static void WriteInt32(byte[] bytes, int offset, int value)
    {
        BitConverter.GetBytes(value).CopyTo(bytes, offset);
    }

    internal static long GetFailureRetryDelayMilliseconds(ShellImageMode mode) =>
        mode == ShellImageMode.Thumbnail
            ? FailureRetryDelayMilliseconds
            : IconFailureRetryDelayMilliseconds;

    private static string NormalizePath(string path)
    {
        try
        {
            return Path.GetFullPath(path);
        }
        catch
        {
            return path.Trim();
        }
    }

    private static void TryKill(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch
        {
        }
    }

    private static async Task ObserveExitAsync(Process process)
    {
        try
        {
            await process.WaitForExitAsync();
        }
        catch
        {
        }
    }

    private static async Task ObserveOutputAsync(
        Task<byte[]> outputTask,
        Task<string> errorTask)
    {
        try
        {
            await Task.WhenAll(outputTask, errorTask);
        }
        catch
        {
        }
    }
}
