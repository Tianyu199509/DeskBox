using System.Buffers;
using System.Diagnostics;
using System.IO.Compression;
using DeskBox.Platform;
using DeskBox.Services.Distribution;

namespace DeskBox.Services.Backup;

// The public ZIP name appears only after the bytes reached disk, the archive
// was read back and the live profile was rechecked. No unverified checkpoint
// can advance a version marker or displace an older backup.
internal static class UpgradeCheckpointWriter
{
    internal static async Task<bool> WriteAsync(UpgradeCheckpointSource inputs, string destination,
        Func<string, bool> include, Func<Stream, Task> writeManifest, int manifestLimit,
        UpgradeFileDigests? cache, CancellationToken cancellation, Action<string>? progress)
    {
        var timer = Stopwatch.StartNew();
        string temp = Path.Combine(Path.GetDirectoryName(destination)!, $".upgrade-{Guid.NewGuid():N}.tmp");
        var buffer = ArrayPool<byte>.Shared.Rent(UpgradeCheckpointIo.BufferSize);
        try
        {
            bool allowStored = HasRoomForStoredEntries(destination, inputs);
            // Large archives use two bounded blocks. Commit completed ranges
            // while the next files are read, hashed and compressed. Small
            // profiles avoid the worker and the 8 MiB of temporary memory.
            bool batch = inputs.Bytes >= 4L * CheckpointWriteStream.BlockSize && Environment.ProcessorCount > 1;
            using var file = UpgradeCheckpointFileOps.CreatePending(temp,
                UpgradeCheckpointIo.BufferSize, writeThrough: batch);
            using var manifest = new MemoryStream();
            using (var blocks = batch ? new CheckpointWriteStream(file) : null)
            using (var zip = new ZipArchive((Stream?)blocks ?? file, ZipArchiveMode.Create, leaveOpen: true))
            {
                using var sample = new MemoryStream();
                foreach (var item in inputs.Files)
                {
                    cancellation.ThrowIfCancellationRequested();
                    App.MarkStartupProgress();
                    if (item.ProjectedSettings is { } settings)
                    {
                        using var entry = zip.CreateEntry("data/" + item.Name, CompressionLevel.Fastest).Open();
                        entry.Write(settings);
                    }
                    else
                    {
                        using var source = UpgradeCheckpointFileOps.OpenSource(item.Path);
                        byte[] digest = UpgradeCheckpointIo.Write(source, zip, item, buffer, sample, allowStored, cancellation);
                        item.Seal(source, digest);
                    }
                    blocks?.EndEntry();
                }

                await writeManifest(manifest).ConfigureAwait(false);
                // Existing readers deliberately bound the uncompressed JSON.
                // Never publish a ZIP they cannot restore.
                if (manifest.Length > manifestLimit) return false;
                using var header = zip.CreateEntry("manifest.json", CompressionLevel.Fastest).Open();
                manifest.WriteTo(header);
            }

            // Both ZIP finalization and the last outstanding write have
            // completed. Retain the final barrier before the full readback.
            file.Flush(flushToDisk: true);
            long writeMs = timer.ElapsedMilliseconds;
            progress?.Invoke("written");
            cancellation.ThrowIfCancellationRequested();
            UpgradeCheckpointIo.Verify(file, inputs, manifest.GetBuffer().AsSpan(0, (int)manifest.Length),
                buffer, cancellation);
            long verifyMs = timer.ElapsedMilliseconds - writeMs;
            progress?.Invoke("verified");
            inputs.Verify(include, cancellation);
            long sourceMs = timer.ElapsedMilliseconds - writeMs - verifyMs;
            cancellation.ThrowIfCancellationRequested();
            UpgradeCheckpointFileOps.RequirePath(file.SafeFileHandle, temp);
            UpgradeCheckpointFileOps.Publish(file.SafeFileHandle, destination);
            if (cache != null)
                foreach (var item in inputs.Files) item.Remember(cache);
            App.Log($"[UpgradeCheckpoint] files={inputs.Files.Length} bytes={inputs.Bytes} " +
                $"writeMs={writeMs} verifyMs={verifyMs} sourceMs={sourceMs} journalEntries={cache?.Count ?? 0}");
            return true;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
        }
    }

    private static bool HasRoomForStoredEntries(string destination, UpgradeCheckpointSource source)
    {
        try
        {
            long free = new DriveInfo(Path.GetPathRoot(destination)!).AvailableFreeSpace;
            return free >= source.Bytes + (64L * 1024 * 1024) + source.Files.Length * 1024L;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return false;
        }
    }
}
