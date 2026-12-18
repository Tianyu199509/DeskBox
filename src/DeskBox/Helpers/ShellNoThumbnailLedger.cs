using System.Buffers;
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using DeskBox.Platform;
using DeskBox.Services;

namespace DeskBox.Helpers;

internal readonly record struct FileThumbnailStamp(
    long FileSize,
    long LastWriteTimeUtcTicks,
    bool IsCloudUnhydrated)
{
    public bool IsValid => FileSize >= 0 && LastWriteTimeUtcTicks > 0;
}

/// <summary>
/// Bounded, NativeAOT-safe persistent negative cache for local non-media files
/// whose registered Shell thumbnail handler deterministically reported no
/// embedded thumbnail. Keyed by 128-bit normalized-path digest and validated
/// against <see cref="FileThumbnailStamp"/> (size, UTC write time, and cloud
/// placeholder hydration bit) so file edits or OneDrive hydration automatically
/// invalidate stale entries without opening file streams.
/// </summary>
internal sealed class ShellNoThumbnailLedger
{
    public const int MaxEntries = 4096;

    private const uint FileMagic = 0x4E54_4C31; // "NTL1"
    private const uint FileVersion = 2;
    private const int HeaderByteLength = 16;
    private const int RecordByteLength = 40;
    private const ulong FlagCloudUnhydrated = 1UL << 0;
    private static readonly TimeSpan DebouncedFlushDelay = TimeSpan.FromMilliseconds(2000);

    private readonly record struct PathDigest(ulong Lo, ulong Hi);

    private sealed class LedgerEntry(PathDigest digest, FileThumbnailStamp stamp)
    {
        public PathDigest Digest { get; } = digest;
        public FileThumbnailStamp Stamp { get; set; } = stamp;
        public LinkedListNode<LedgerEntry>? Node { get; set; }
    }

    public static ShellNoThumbnailLedger Current { get; } = new(customFilePath: null);

    private readonly object _gate = new();
    private readonly object _flushIoLock = new();
    private readonly string? _customFilePath;
    private readonly Func<string, (bool Exists, FileThumbnailStamp Stamp)>? _stampProbe;
    private readonly Dictionary<PathDigest, LedgerEntry> _entries = new();
    private readonly LinkedList<LedgerEntry> _lru = new();

    private string? _loadedBackingFilePath;
    private bool _dirty;
    private ulong _mutationGeneration;
    private int _flushScheduled;

    internal ShellNoThumbnailLedger(
        string? customFilePath,
        Func<string, (bool Exists, FileThumbnailStamp Stamp)>? stampProbe = null)
    {
        _customFilePath = string.IsNullOrWhiteSpace(customFilePath)
            ? null
            : Path.GetFullPath(customFilePath.Trim());
        _stampProbe = stampProbe;
    }

    internal int EntryCount
    {
        get
        {
            lock (_gate)
            {
                EnsureLoadedLocked();
                return _entries.Count;
            }
        }
    }

    internal static bool ShouldTrackPath(string? normalizedPath)
    {
        if (string.IsNullOrWhiteSpace(normalizedPath) ||
            normalizedPath.StartsWith(@"\\", StringComparison.Ordinal))
        {
            return false;
        }

        string extension = Path.GetExtension(normalizedPath);
        if (string.IsNullOrWhiteSpace(extension))
        {
            return false;
        }

        return !IconHelper.IsMediaFile(normalizedPath) &&
               !WicBuiltInThumbnailDecoder.TryGetBuiltInDecoderId(normalizedPath, out _);
    }

    internal bool HasKnownNoThumbnail(
        string? path,
        FileThumbnailStamp? knownStamp = null,
        bool allowDiskProbe = true)
    {
        string normalizedPath = NormalizeLedgerPath(path);
        if (!ShouldTrackPath(normalizedPath))
        {
            return false;
        }

        PathDigest digest = ComputePathDigest(normalizedPath);
        if (!allowDiskProbe)
        {
            // A warm lookup must neither open the ledger nor wait for a cold
            // load. Leave stale snapshots for the cold path to reconcile.
            if (knownStamp is not { IsValid: true } warmStamp || !Monitor.TryEnter(_gate)) return false;
            try
            {
                return _loadedBackingFilePath is not null &&
                       string.Equals(_loadedBackingFilePath, ResolveConfiguredBackingPath(), StringComparison.OrdinalIgnoreCase) &&
                       _entries.TryGetValue(digest, out var warmEntry) && warmEntry.Stamp == warmStamp;
            }
            finally { Monitor.Exit(_gate); }
        }

        lock (_gate)
        {
            EnsureLoadedLocked();
            if (!_entries.TryGetValue(digest, out LedgerEntry? entry))
            {
                return false;
            }

            if (knownStamp is { IsValid: true } suppliedStamp)
            {
                if (entry.Stamp == suppliedStamp)
                {
                    MoveToFrontLocked(entry);
                    return true;
                }

                RemoveEntryLocked(entry);
                MarkDirtyAndScheduleFlushLocked();
                return false;
            }
        }

        bool existsOnDisk = TryCaptureStamp(normalizedPath, out FileThumbnailStamp diskStamp);
        lock (_gate)
        {
            EnsureLoadedLocked();
            if (!_entries.TryGetValue(digest, out LedgerEntry? current))
            {
                return false;
            }

            if (existsOnDisk && diskStamp.IsValid && current.Stamp == diskStamp)
            {
                MoveToFrontLocked(current);
                return true;
            }

            RemoveEntryLocked(current);
            MarkDirtyAndScheduleFlushLocked();
            return false;
        }
    }

    internal void RecordNoThumbnail(string? path, FileThumbnailStamp? knownStamp = null)
    {
        string normalizedPath = NormalizeLedgerPath(path);
        if (!ShouldTrackPath(normalizedPath))
        {
            return;
        }

        FileThumbnailStamp stamp;
        if (knownStamp is { IsValid: true } suppliedStamp)
        {
            stamp = suppliedStamp;
        }
        else if (!TryCaptureStamp(normalizedPath, out stamp) || !stamp.IsValid)
        {
            return;
        }

        PathDigest digest = ComputePathDigest(normalizedPath);
        lock (_gate)
        {
            EnsureLoadedLocked();
            if (_entries.TryGetValue(digest, out LedgerEntry? existing))
            {
                bool changed = existing.Stamp != stamp;
                existing.Stamp = stamp;
                MoveToFrontLocked(existing);
                if (changed)
                {
                    MarkDirtyAndScheduleFlushLocked();
                }

                return;
            }

            PutEntryAtFrontLocked(digest, stamp);
            TrimToCapacityLocked();
            MarkDirtyAndScheduleFlushLocked();
        }
    }

    internal void Invalidate(string? path)
    {
        string normalizedPath = NormalizeLedgerPath(path);
        if (string.IsNullOrWhiteSpace(normalizedPath))
        {
            return;
        }

        PathDigest digest = ComputePathDigest(normalizedPath);
        lock (_gate)
        {
            EnsureLoadedLocked();
            if (_entries.TryGetValue(digest, out LedgerEntry? existing))
            {
                RemoveEntryLocked(existing);
                MarkDirtyAndScheduleFlushLocked();
            }
        }
    }

    internal void Clear()
    {
        lock (_gate)
        {
            EnsureLoadedLocked();
            if (_entries.Count == 0)
            {
                return;
            }

            _entries.Clear();
            _lru.Clear();
            MarkDirtyAndScheduleFlushLocked();
        }
    }

    internal void FlushIfDirty()
    {
        byte[]? serializedSnapshot = null;
        string? backingFilePath = null;
        ulong capturedGeneration = 0;

        lock (_gate)
        {
            EnsureLoadedLocked();
            if (!_dirty || string.IsNullOrWhiteSpace(_loadedBackingFilePath))
            {
                return;
            }

            backingFilePath = _loadedBackingFilePath;
            capturedGeneration = _mutationGeneration;
            serializedSnapshot = SerializeEntriesLocked();
        }

        lock (_flushIoLock)
        {
            try
            {
                string physicalTarget = ResolvePhysicalBackingPath(backingFilePath);
                ShellNoThumbnailLedgerStorageInterop.CommitBinaryFileAtomically(physicalTarget, serializedSnapshot);

                lock (_gate)
                {
                    if (_mutationGeneration == capturedGeneration &&
                        string.Equals(_loadedBackingFilePath, backingFilePath, StringComparison.OrdinalIgnoreCase))
                    {
                        _dirty = false;
                    }
                }
            }
            catch (Exception ex)
            {
                App.LogVerbose($"[ShellNoThumbnailLedger] Flush failed: {ex.Message}");
            }
        }
    }

    internal static bool TryCaptureFileStampOnDisk(string? path, out FileThumbnailStamp stamp)
    {
        string normalized = NormalizeLedgerPath(path);
        return ShellNoThumbnailLedgerStorageInterop.TryCaptureFileStampOnDisk(normalized, out stamp);
    }

    internal static string NormalizeLedgerPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return string.Empty;
        }

        string stripped = DriveMediaInterop.StripExtendedPathPrefix(path.Trim());
        if (stripped.Length == 0)
        {
            return string.Empty;
        }

        try
        {
            return Path.TrimEndingDirectorySeparator(Path.GetFullPath(stripped));
        }
        catch
        {
            return Path.TrimEndingDirectorySeparator(stripped.Replace('/', '\\'));
        }
    }

    private bool TryCaptureStamp(string normalizedPath, out FileThumbnailStamp stamp)
    {
        if (_stampProbe is not null)
        {
            (bool exists, FileThumbnailStamp probed) = _stampProbe(normalizedPath);
            stamp = probed;
            return exists && probed.IsValid;
        }

        return TryCaptureFileStampOnDisk(normalizedPath, out stamp);
    }

    private string ResolveConfiguredBackingPath()
    {
        if (_customFilePath is not null)
        {
            return _customFilePath;
        }

        return Path.Combine(
            DeskBoxDataPathService.Current.DataDirectory,
            "cache",
            "no-thumb-ledger.bin");
    }

    private static string ResolvePhysicalBackingPath(string path)
    {
        string resolved = Win32Helper.ResolveUnvirtualizedPhysicalPath(path);
        return string.IsNullOrWhiteSpace(resolved) ? path : resolved;
    }

    private void EnsureLoadedLocked()
    {
        string targetBackingPath = ResolveConfiguredBackingPath();
        if (string.Equals(_loadedBackingFilePath, targetBackingPath, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        _loadedBackingFilePath = targetBackingPath;
        _entries.Clear();
        _lru.Clear();
        _dirty = false;
        _mutationGeneration++;

        try
        {
            string physicalPath = ResolvePhysicalBackingPath(targetBackingPath);
            if (!File.Exists(physicalPath))
            {
                return;
            }

            using var stream = new FileStream(
                physicalPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                bufferSize: 4096,
                FileOptions.SequentialScan);
            long length = stream.Length;
            long maxExpectedLength = HeaderByteLength + ((long)MaxEntries * RecordByteLength);
            if (length < HeaderByteLength || length > maxExpectedLength)
            {
                _dirty = true;
                ScheduleFlushLocked();
                return;
            }

            byte[] buffer = ArrayPool<byte>.Shared.Rent((int)length);
            try
            {
                Span<byte> data = buffer.AsSpan(0, (int)length);
                stream.ReadExactly(data);

                uint magic = BinaryPrimitives.ReadUInt32LittleEndian(data[..4]);
                uint version = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(4, 4));
                int count = BinaryPrimitives.ReadInt32LittleEndian(data.Slice(8, 4));
                long expectedBytes = HeaderByteLength + ((long)count * RecordByteLength);
                if (magic != FileMagic ||
                    version != FileVersion ||
                    count < 0 ||
                    count > MaxEntries ||
                    length != expectedBytes)
                {
                    _dirty = true;
                    ScheduleFlushLocked();
                    return;
                }

                // Stored oldest-to-newest so inserting at front restores exact MRU order.
                int offset = HeaderByteLength;
                for (int i = 0; i < count; i++, offset += RecordByteLength)
                {
                    ReadOnlySpan<byte> record = data.Slice(offset, RecordByteLength);
                    ulong lo = BinaryPrimitives.ReadUInt64LittleEndian(record[..8]);
                    ulong hi = BinaryPrimitives.ReadUInt64LittleEndian(record.Slice(8, 8));
                    long fileSize = BinaryPrimitives.ReadInt64LittleEndian(record.Slice(16, 8));
                    long utcTicks = BinaryPrimitives.ReadInt64LittleEndian(record.Slice(24, 8));
                    ulong flags = BinaryPrimitives.ReadUInt64LittleEndian(record.Slice(32, 8));

                    var stamp = new FileThumbnailStamp(
                        fileSize,
                        utcTicks,
                        (flags & FlagCloudUnhydrated) != 0);
                    if (!stamp.IsValid)
                    {
                        continue;
                    }

                    var digest = new PathDigest(lo, hi);
                    if (_entries.TryGetValue(digest, out LedgerEntry? existing))
                    {
                        existing.Stamp = stamp;
                        MoveToFrontLocked(existing);
                    }
                    else
                    {
                        PutEntryAtFrontLocked(digest, stamp);
                    }
                }

                TrimToCapacityLocked();
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }
        catch (Exception ex)
        {
            _entries.Clear();
            _lru.Clear();
            App.LogVerbose($"[ShellNoThumbnailLedger] Load self-healed empty state: {ex.Message}");
        }
    }

    private byte[] SerializeEntriesLocked()
    {
        int count = _entries.Count;
        byte[] output = new byte[HeaderByteLength + (count * RecordByteLength)];
        Span<byte> span = output;
        BinaryPrimitives.WriteUInt32LittleEndian(span[..4], FileMagic);
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(4, 4), FileVersion);
        BinaryPrimitives.WriteInt32LittleEndian(span.Slice(8, 4), count);
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(12, 4), 0u);

        int offset = HeaderByteLength;
        for (LinkedListNode<LedgerEntry>? node = _lru.Last;
             node is not null;
             node = node.Previous)
        {
            LedgerEntry entry = node.Value;
            Span<byte> record = span.Slice(offset, RecordByteLength);
            BinaryPrimitives.WriteUInt64LittleEndian(record[..8], entry.Digest.Lo);
            BinaryPrimitives.WriteUInt64LittleEndian(record.Slice(8, 8), entry.Digest.Hi);
            BinaryPrimitives.WriteInt64LittleEndian(record.Slice(16, 8), entry.Stamp.FileSize);
            BinaryPrimitives.WriteInt64LittleEndian(record.Slice(24, 8), entry.Stamp.LastWriteTimeUtcTicks);
            ulong flags = entry.Stamp.IsCloudUnhydrated ? FlagCloudUnhydrated : 0UL;
            BinaryPrimitives.WriteUInt64LittleEndian(record.Slice(32, 8), flags);
            offset += RecordByteLength;
        }

        return output;
    }

    private void PutEntryAtFrontLocked(PathDigest digest, FileThumbnailStamp stamp)
    {
        var entry = new LedgerEntry(digest, stamp);
        entry.Node = _lru.AddFirst(entry);
        _entries[digest] = entry;
    }

    private void MoveToFrontLocked(LedgerEntry entry)
    {
        if (entry.Node is { } node && !ReferenceEquals(node, _lru.First))
        {
            _lru.Remove(node);
            _lru.AddFirst(node);
        }
    }

    private void RemoveEntryLocked(LedgerEntry entry)
    {
        _entries.Remove(entry.Digest);
        if (entry.Node is { } node)
        {
            _lru.Remove(node);
            entry.Node = null;
        }
    }

    private void TrimToCapacityLocked()
    {
        while (_entries.Count > MaxEntries && _lru.Last is { } oldest)
        {
            RemoveEntryLocked(oldest.Value);
        }
    }

    private void MarkDirtyAndScheduleFlushLocked()
    {
        _dirty = true;
        _mutationGeneration++;
        ScheduleFlushLocked();
    }

    private void ScheduleFlushLocked()
    {
        if (Interlocked.CompareExchange(ref _flushScheduled, 1, 0) != 0)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(DebouncedFlushDelay).ConfigureAwait(false);
                FlushIfDirty();
            }
            finally
            {
                Interlocked.Exchange(ref _flushScheduled, 0);
                bool stillDirty;
                lock (_gate)
                {
                    stillDirty = _dirty;
                }

                if (stillDirty && Interlocked.CompareExchange(ref _flushScheduled, 1, 0) == 0)
                {
                    try
                    {
                        await Task.Delay(DebouncedFlushDelay).ConfigureAwait(false);
                        FlushIfDirty();
                    }
                    finally
                    {
                        Interlocked.Exchange(ref _flushScheduled, 0);
                    }
                }
            }
        });
    }

    private static PathDigest ComputePathDigest(string normalizedPath)
    {
        string upper = normalizedPath.ToUpperInvariant();
        int maxByteCount = Encoding.UTF8.GetMaxByteCount(upper.Length);
        Span<byte> hash = stackalloc byte[32];
        if (maxByteCount <= 1024)
        {
            Span<byte> utf8Buffer = stackalloc byte[1024];
            int written = Encoding.UTF8.GetBytes(upper, utf8Buffer);
            SHA256.HashData(utf8Buffer[..written], hash);
        }
        else
        {
            byte[] rented = ArrayPool<byte>.Shared.Rent(maxByteCount);
            try
            {
                int written = Encoding.UTF8.GetBytes(upper, rented);
                SHA256.HashData(rented.AsSpan(0, written), hash);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }

        return new PathDigest(
            BinaryPrimitives.ReadUInt64LittleEndian(hash[..8]),
            BinaryPrimitives.ReadUInt64LittleEndian(hash.Slice(8, 8)));
    }
}
