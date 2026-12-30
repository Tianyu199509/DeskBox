using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using DeskBox.Platform;
using DeskBox.Services;

namespace DeskBox.Helpers;

/// <summary>
/// Disposable acceleration for verified application resources only. Nothing
/// in this directory is authoritative. Documents, photos, provider output
/// with no file identity, and cloud/UNC resources never enter it.
/// </summary>
internal sealed class IconArtworkStore(string directory, int capacity = 384, long limit = 12 * 1024 * 1024)
{
    private readonly object _gate = new();
    private int _changes;
    private int _queuedWrites;
    internal void QueueWrite(string key, byte[] bytes)
    {
        if (!IsSmallPng(bytes)) return;
        if (Interlocked.Increment(ref _queuedWrites) > 8)
        {
            Interlocked.Decrement(ref _queuedWrites);
            return;
        }
        _ = Task.Run(() =>
        {
            try { Write(key, bytes); }
            finally { Interlocked.Decrement(ref _queuedWrites); }
        });
    }

    private const int MaxBytes = 85_000;
    private const int Digest = 32;
    internal static readonly Lazy<IconArtworkStore> Current = new(() =>
        new(Path.Combine(DeskBoxDataPathService.Current.DataDirectory, "cache", "app-icons-v1")));

    internal static bool Eligible(string source, string target, string key)
    {
        if (!Path.IsPathFullyQualified(source) || !Path.IsPathFullyQualified(target) ||
            source.StartsWith(@"\\", StringComparison.Ordinal) || target.StartsWith(@"\\", StringComparison.Ordinal) ||
            !key.Contains('#') || key.Contains(Guid.Empty.ToString("N"), StringComparison.Ordinal)) return false;
        return Path.GetExtension(target).ToLowerInvariant() is ".exe" or ".dll" or ".ico" &&
            Path.GetExtension(source).ToLowerInvariant() is ".exe" or ".ico" or ".lnk";
    }

    private string Location(string key) => Path.Combine(directory,
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key))) + ".dbi");

    private static bool IsSmallPng(ReadOnlySpan<byte> data) =>
        data.Length is >= 33 and <= MaxBytes &&
        BinaryPrimitives.ReadUInt64BigEndian(data) == 0x89504E470D0A1A0A &&
        BinaryPrimitives.ReadUInt32BigEndian(data[16..]) is > 0 and <= 512 &&
        BinaryPrimitives.ReadUInt32BigEndian(data[20..]) is > 0 and <= 512;

    internal byte[]? Read(string key)
    {
        try
        {
            var file = new FileInfo(Location(key));
            if (!file.Exists || file.Length is <= Digest or > MaxBytes + Digest ||
                file.LastWriteTimeUtc < DateTime.UtcNow.AddDays(-14) ||
                (file.Attributes & FileAttributes.ReparsePoint) != 0) return null;
            using var input = file.Open(FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            var bytes = new byte[checked((int)file.Length - Digest)];
            input.ReadExactly(bytes);
            Span<byte> hash = stackalloc byte[Digest];
            input.ReadExactly(hash);
            return IsSmallPng(bytes) && hash.SequenceEqual(SHA256.HashData(bytes)) ? bytes : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or OverflowException) { return null; }
    }

    internal void Write(string key, byte[] bytes)
    {
        if (!IsSmallPng(bytes)) return;
        lock (_gate)
        {
            try
            {
                var root = Directory.CreateDirectory(directory);
                if ((root.Attributes & FileAttributes.ReparsePoint) != 0) return;
                var data = new byte[bytes.Length + Digest];
                bytes.CopyTo(data, 0);
                SHA256.HashData(bytes, data.AsSpan(bytes.Length));
                LocalStateFileOps.WriteBytesAtomically(Location(key), data);
                if (_changes++ % Math.Min(capacity, 16) == 0)
                    Prune(root);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }

    private void Prune(DirectoryInfo root)
    {
        long used = 0;
        int count = 0;
        // Reserve space for writes between sweeps so the disk budget is
        // never exceeded during a long run of distinct shortcuts.
        int reserve = Math.Min(capacity, 16) - 1;
        foreach (var entry in root.EnumerateFiles("*.dbi").OrderByDescending(f => f.LastWriteTimeUtc))
        {
            if ((entry.Attributes & FileAttributes.ReparsePoint) != 0 ||
                entry.Name.Length != 68 || entry.Name.AsSpan(0, 64).ContainsAnyExcept("0123456789ABCDEF")) continue;
            used += entry.Length;
            if (++count > capacity - reserve || used > limit - reserve * (MaxBytes + Digest) || entry.LastWriteTimeUtc < DateTime.UtcNow.AddDays(-14))
                LocalStateFileOps.TryDelete(entry.FullName);
        }
    }
}
