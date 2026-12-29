using System.IO.Compression;
using System.Security.Cryptography;

namespace DeskBox.Services.Backup;

// Synchronous, bounded I/O on the startup worker. One reusable buffer for
// the entire archive avoids an 80 KiB allocation for every small attachment.
internal static class UpgradeCheckpointIo
{
    internal const int BufferSize = 128 * 1024;
    private const int ProgressInterval = 32 * 1024 * 1024;

    internal static byte[] Write(Stream source, ZipArchive zip, UpgradeCheckpointSource.Item item,
        byte[] buffer, MemoryStream sample, bool allowStored, CancellationToken cancellation)
    {
        int first = ReadBlock(source, buffer, item.Length);
        var level = allowStored && IsIncompressible(buffer.AsSpan(0, first), sample)
            ? CompressionLevel.NoCompression : CompressionLevel.Fastest;
        using var destination = zip.CreateEntry("data/" + item.Name, level).Open();
        return CopyAndHash(source, destination, item.Length, buffer, first, cancellation);
    }

    internal static byte[] Hash(Stream source, long length, byte[] buffer, CancellationToken cancellation) =>
        CopyAndHash(source, null, length, buffer, ReadBlock(source, buffer, length), cancellation);

    private static int ReadBlock(Stream source, byte[] buffer, long remaining)
    {
        int count = (int)Math.Min(BufferSize, remaining);
        source.ReadExactly(buffer.AsSpan(0, count));
        return count;
    }

    private static byte[] CopyAndHash(Stream source, Stream? destination, long expected, byte[] buffer,
        int count, CancellationToken cancellation)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        int progress = 0;
        long remaining = expected;
        while (count != 0)
        {
            cancellation.ThrowIfCancellationRequested();
            hash.AppendData(buffer, 0, count);
            destination?.Write(buffer, 0, count);
            remaining -= count;
            progress += count;
            if (progress >= ProgressInterval)
            {
                App.MarkStartupProgress();
                progress = 0;
            }
            count = ReadBlock(source, buffer, remaining);
        }
        if (remaining != 0 || source.ReadByte() != -1)
            throw new InvalidDataException("Checkpoint payload length mismatch.");
        return hash.GetHashAndReset();
    }

    // Test the actual bytes rather than guessing from a user's extension.
    // ZIP method 0 (stored) is part of the existing restore format. Keep
    // deflate for small documents and when available space is uncertain.
    private static bool IsIncompressible(ReadOnlySpan<byte> first, MemoryStream sample)
    {
        const int probeSize = 4096;
        if (first.Length < 16 * 1024) return false;
        sample.SetLength(0);
        using (var deflate = new DeflateStream(sample, CompressionLevel.Fastest, leaveOpen: true))
            deflate.Write(first[..probeSize]);
        return sample.Length >= probeSize;
    }

    internal static void Verify(Stream file, UpgradeCheckpointSource source, ReadOnlySpan<byte> manifest,
        byte[] buffer, CancellationToken cancellation)
    {
        file.Position = 0;
        using var zip = new ZipArchive(file, ZipArchiveMode.Read, leaveOpen: true);
        if (zip.Entries.Count != source.Files.Length + 1)
            throw new InvalidDataException("Incomplete checkpoint directory.");
        var header = zip.Entries[^1];
        if (header.FullName != "manifest.json" || header.Length != manifest.Length)
            throw new InvalidDataException("Invalid checkpoint manifest.");
        using (var reader = header.Open())
        {
            while (!manifest.IsEmpty)
            {
                int count = ReadBlock(reader, buffer, manifest.Length);
                if (!manifest[..count].SequenceEqual(buffer.AsSpan(0, count)))
                    throw new InvalidDataException("Checkpoint manifest changed.");
                manifest = manifest[count..];
            }
            if (reader.ReadByte() != -1) throw new InvalidDataException("Checkpoint manifest grew.");
        }
        for (int i = 0; i < source.Files.Length; i++)
        {
            cancellation.ThrowIfCancellationRequested();
            App.MarkStartupProgress();
            var entry = zip.Entries[i];
            var item = source.Files[i];
            if (entry.FullName != "data/" + item.Name || entry.Length != item.ArchiveLength)
                throw new InvalidDataException("Checkpoint entry does not match its source.");
            using var data = entry.Open();
            if (!item.ArchiveDigest.AsSpan().SequenceEqual(Hash(data, item.ArchiveLength, buffer, cancellation)))
                throw new InvalidDataException("Checkpoint payload verification failed.");
        }
    }
}
