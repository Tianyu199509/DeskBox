using DeskBox.Helpers;

namespace DeskBox.Services;

internal enum ImportSourceStatus { Available, Missing, Denied, Unavailable, TimedOut }

internal sealed record ImportSourceSelection(DroppedFilePath[] Files, int SkippedCount);

internal sealed class ImportSourceProbe(Func<string, ImportSourceStatus> read, int timeoutMs = 10000)
{
    internal static ImportSourceProbe Shared { get; } = new(ReadStatus);
    private readonly BoundedPathProbe<ImportSourceStatus> _checks = new();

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
        catch (UnauthorizedAccessException) { return ImportSourceStatus.Denied; }
        catch (Exception ex) when (ex is IOException or ArgumentException or NotSupportedException)
        {
            return ImportSourceStatus.Unavailable;
        }
    }

    internal Task<ImportSourceSelection> SelectAsync(string[] snapshot, CancellationToken cancellation) =>
        Task.Run(async () =>
        {
            var paths = new List<string>(snapshot.Length);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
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

            // Bound the batch independently of the process-wide limit. Write
            // by index so completion order never changes the user's ordering.
            var states = new ImportSourceStatus[paths.Count];
            var options = new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = cancellation };
            await Parallel.ForEachAsync(Enumerable.Range(0, paths.Count), options, async (i, token) =>
            {
                string path = paths[i];
                states[i] = await _checks.RunAsync(path, () => read(path),
                    ImportSourceStatus.TimedOut, timeoutMs, token).ConfigureAwait(false);
            }).ConfigureAwait(false);

            cancellation.ThrowIfCancellationRequested();
            var files = new List<DroppedFilePath>(paths.Count);
            for (int i = 0; i < paths.Count; i++)
                if (states[i] == ImportSourceStatus.Available)
                    files.Add(new DroppedFilePath(paths[i], Path.GetFileName(paths[i]), ForceManagedCopy: false));
            return new ImportSourceSelection(files.ToArray(), invalid + paths.Count - files.Count);
        }, cancellation);
}
