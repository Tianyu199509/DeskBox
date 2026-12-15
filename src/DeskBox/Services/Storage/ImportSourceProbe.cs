namespace DeskBox.Services;

internal enum ImportSourceStatus { Pending, Available, Missing, Denied, Unavailable }

internal sealed record ImportSourceSelection(DroppedFilePath[] Files, int SkippedCount);

internal sealed class ImportSourceProbe(Func<string, ImportSourceStatus> read, int timeoutMs = 10000)
{
    internal static ImportSourceProbe Shared { get; } = new(ReadStatus);
    // A timed-out filesystem call retains its slot until Windows returns.
    private readonly SemaphoreSlim _slots = new(8, 8);

    internal static ImportSourceStatus ReadStatus(string path)
    {
        try
        {
            _ = File.GetAttributes(path);
            return ImportSourceStatus.Available;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return ImportSourceStatus.Missing;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException) { return ImportSourceStatus.Denied; }
        catch (Exception ex) when (ex is IOException or ArgumentException or NotSupportedException)
        {
            return ImportSourceStatus.Unavailable;
        }
    }

    internal Task<ImportSourceSelection> SelectAsync(string[] snapshot, CancellationToken cancellation) =>
        Task.Run(async () =>
        {
            var paths = new List<string>(snapshot.Length);
            var seen = new HashSet<string>(snapshot.Length, StringComparer.OrdinalIgnoreCase);
            int invalid = 0;
            foreach (string raw in snapshot)
            {
                cancellation.ThrowIfCancellationRequested();
                if (string.IsNullOrWhiteSpace(raw)) continue;
                try
                {
                    string path = Path.GetFullPath(raw);
                    if (seen.Add(path)) paths.Add(path);
                }
                catch (Exception ex) when (ex is IOException or ArgumentException or NotSupportedException)
                {
                    invalid++;
                }
            }

            var states = new ImportSourceStatus[paths.Count];
            await ProbeAsync(paths, states, cancellation).ConfigureAwait(false);
            cancellation.ThrowIfCancellationRequested();
            var files = new List<DroppedFilePath>(paths.Count);
            for (int i = 0; i < paths.Count; i++)
                if (states[i] == ImportSourceStatus.Available)
                    files.Add(new DroppedFilePath(paths[i], Path.GetFileName(paths[i]), ForceManagedCopy: false));
            return new ImportSourceSelection(files.ToArray(), invalid + paths.Count - files.Count);
        }, cancellation);

    // One task per worker, not per file. The deadline applies to a stalled
    // batch, so a large selection that keeps making progress is never cut off.
    private async Task ProbeAsync(List<string> paths, ImportSourceStatus[] states, CancellationToken cancellation)
    {
        int next = -1;
        int completed = 0;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        var token = stop.Token;
        async Task Worker()
        {
            await _slots.WaitAsync(token).ConfigureAwait(false);
            try
            {
                while (!token.IsCancellationRequested)
                {
                    int i = Interlocked.Increment(ref next);
                    if (i >= paths.Count) return;
                    var result = read(paths[i]);
                    if (token.IsCancellationRequested) return;
                    states[i] = result;
                    Interlocked.Increment(ref completed);
                }
            }
            finally { _slots.Release(); }
        }

        var workers = new Task[Math.Min(4, paths.Count)];
        for (int i = 0; i < workers.Length; i++)
            workers[i] = Task.Run(Worker, token);
        var pending = Task.WhenAll(workers);
        int last = 0;
        while (true)
        {
            try
            {
                await pending.WaitAsync(TimeSpan.FromMilliseconds(timeoutMs), cancellation).ConfigureAwait(false);
                return;
            }
            catch (TimeoutException)
            {
                if (pending.IsCompleted) { await pending.ConfigureAwait(false); return; }
                int count = Volatile.Read(ref completed);
                if (count == last)
                {
                    stop.Cancel();
                    return;
                }
                last = count;
            }
        }
    }
}
