using System.Buffers;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DeskBox.Platform;
using DeskBox.Services.Distribution;

namespace DeskBox.Services.Backup;

// A checkpoint is taken before the host creates live writers. A change
// between inventory, schema checks, writing and verification is an error.
internal sealed class UpgradeCheckpointSource
{
    internal sealed class Item(string name, string path, long length)
    {
        internal string Name { get; } = name;
        internal string Path { get; } = path;
        internal long Length { get; } = length;
        internal byte[] Digest { get; private set; } = [];
        // Source checks always use Length and Digest. Only settings.json can
        // have different archive bytes after a verified v22 handoff.
        internal byte[]? ProjectedSettings { get; private set; }
        internal long ArchiveLength => ProjectedSettings?.LongLength ?? Length;
        internal byte[] ArchiveDigest => _projectedDigest ?? Digest;
        private byte[]? _projectedDigest;
        private UpgradeFileVersion? _version;
        private byte[]? _baseline;

        internal void ProjectSettings(FileStream source, string complete, CancellationToken cancellation)
        {
            // Pin the exact bytes used to produce the merged settings, even
            // on volumes that do not expose a reliable change journal.
            source.Position = 0;
            Seal(source, Hash(source, cancellation));
            ProjectedSettings = Encoding.UTF8.GetBytes(complete);
            _projectedDigest = SHA256.HashData(ProjectedSettings);
        }

        internal void Capture(CancellationToken cancellation, bool useJournal = true)
        {
            using var input = UpgradeCheckpointFileOps.OpenSource(Path);
            if (input.Length != Length) throw Changed();
            _version = UpgradeFileVersion.TryRead(input.SafeFileHandle);
            if (!useJournal && _version is { } actual) _version = actual with { Usn = 0 };
            if (_version is not { CanReuse: true }) _baseline = Hash(input, cancellation);
        }

        internal void Seal(FileStream input, byte[] digest)
        {
            var version = UpgradeFileVersion.TryRead(input.SafeFileHandle);
            if (input.Length != Length || digest.Length != SHA256.HashSizeInBytes ||
                (_version != null && version?.Identity != _version.Value.Identity) ||
                (_baseline != null ? !_baseline.AsSpan().SequenceEqual(digest) : _version == null || version != _version))
                throw Changed();
            // Never start reusing journal proofs halfway through a capture.
            _baseline = null;
            Digest = digest;
        }

        internal void Verify(CancellationToken cancellation)
        {
            using var current = UpgradeCheckpointFileOps.OpenSource(Path);
            if (current.Length != Length || Digest.Length != SHA256.HashSizeInBytes) throw Changed();
            if (_version is { } before)
            {
                var now = UpgradeFileVersion.TryRead(current.SafeFileHandle);
                if (now?.Identity != before.Identity) throw Changed();
                if (before.CanReuse && now is { CanReuse: true })
                {
                    if (now != before) throw Changed();
                    return;
                }
                _version = null;
            }
            if (!Digest.AsSpan().SequenceEqual(Hash(current, cancellation))) throw Changed();
        }

        private byte[] Hash(FileStream source, CancellationToken cancellation)
        {
            // No stable change sequence: re-read the full payload. A backdated
            // same-size write cannot be detected from file metadata alone.
            var buffer = ArrayPool<byte>.Shared.Rent(UpgradeCheckpointIo.BufferSize);
            try { return UpgradeCheckpointIo.Hash(source, Length, buffer, cancellation); }
            finally { ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }
        }

        internal void Remember(UpgradeFileDigests cache)
        {
            if (_version is { CanReuse: true } version && DeskBoxDataBackupService.IsAttachmentPath(Name))
                cache.Remember(Name.Replace('/', System.IO.Path.DirectorySeparatorChar), version, Digest);
        }
    }

    private readonly string _data;
    private readonly List<Item> _settingsExtensions = [];
    private readonly Dictionary<string, Item> _items = new(StringComparer.OrdinalIgnoreCase);
    internal long Bytes { get; private set; }
    internal bool NeedsRaw { get; private set; }
    internal Item[] Files { get; }

    internal UpgradeCheckpointSource(string data, Func<string, bool> include, CancellationToken cancellation)
    {
        _data = data;
        foreach (var (file, name) in Walk(cancellation))
        {
            if (UnpairedSidecar(file, name)) NeedsRaw = true;
            if (!include(name)) continue;
            if (!_items.TryAdd(name, new Item(name, file.FullName, file.Length)))
                throw new InvalidDataException("Conflicting names in the profile.");
            Bytes = checked(Bytes + file.Length);
        }
        Files = _items.Values.OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase).ToArray();
        CheckFiles(x => x.Capture(cancellation), cancellation);
    }

    internal void CompleteSettings(CancellationToken cancellation)
    {
        if (!_items.TryGetValue("settings.json", out var primary)) return;
        if (!File.Exists(Path.Combine(_data, SettingsFileCompatibility.Companion)) &&
            !File.Exists(Path.Combine(_data, SettingsFileCompatibility.PresentationCompanion))) return;
        using var source = UpgradeCheckpointFileOps.OpenSource(primary.Path);
        using var reader = new StreamReader(source, Encoding.UTF8, true, leaveOpen: true);
        string json = reader.ReadToEnd();
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object) return;
        bool earlier = SettingsFileCompatibility.IsEarlierPresentation(root);
        if (!earlier && (root.TryGetProperty(SettingsFileCompatibility.WriterKey, out _) ||
            !root.TryGetProperty("schemaVersion", out var schema) || schema.ValueKind != JsonValueKind.Number ||
            !schema.TryGetInt32(out int version) || version != SettingsFileCompatibility.ReaderSchema)) return;

        // Hold the matching local mirrors while deriving the portable JSON.
        // Only the selected display fields accompany an earlier v24 file.
        using var extension = earlier ? null : PinMirror(SettingsFileCompatibility.Companion, cancellation);
        using var presentation = PinMirror(SettingsFileCompatibility.PresentationCompanion, cancellation);
        if (extension is null && presentation is null) return;
        string complete = SettingsFileCompatibility.CompleteForTransfer(primary.Path, json);
        if (complete == json) return;
        primary.ProjectSettings(source, complete, cancellation);
        Bytes = checked(Bytes - primary.Length + primary.ArchiveLength);
    }

    private FileStream? PinMirror(string name, CancellationToken cancellation)
    {
        var file = new FileInfo(Path.Combine(_data, name));
        if (!file.Exists) return null;
        var lease = UpgradeCheckpointFileOps.OpenSource(file.FullName);
        try
        {
            var item = new Item(name, file.FullName, file.Length);
            item.Capture(cancellation);
            item.Seal(lease, SHA256.HashData(lease));
            _settingsExtensions.Add(item);
            return lease;
        }
        catch
        {
            lease.Dispose();
            throw;
        }
    }

    internal void Verify(Func<string, bool> include, CancellationToken cancellation)
    {
        CheckFiles(x => x.Verify(cancellation), cancellation);
        foreach (var extension in _settingsExtensions) extension.Verify(cancellation);
        // Re-enumerate last so additions/removals during the verification
        // pass cannot be hidden by a previously captured list.
        int count = 0;
        foreach (var (file, name) in Walk(cancellation))
        {
            if (UnpairedSidecar(file, name)) throw Changed();
            if (!include(name)) continue;
            if (!_items.TryGetValue(name, out var item) || item.Name != name || item.Length != file.Length)
                throw Changed();
            count++;
        }
        if (count != Files.Length) throw Changed();
    }

    private void CheckFiles(Action<Item> check, CancellationToken cancellation)
    {
        // Only independent file probes run concurrently. Keep a fixed upper
        // bound even for high-core machines and join before any publication.
        if (Files.Length < 128 || Environment.ProcessorCount < 3)
        {
            foreach (var file in Files)
            {
                cancellation.ThrowIfCancellationRequested();
                check(file);
                App.MarkStartupProgress();
            }
            return;
        }
        var options = new ParallelOptions
        {
            CancellationToken = cancellation,
            MaxDegreeOfParallelism = Math.Min(4, Environment.ProcessorCount - 1)
        };
        try
        {
            Parallel.ForEach(Files, options, file =>
            {
                check(file);
                App.MarkStartupProgress();
            });
        }
        catch (AggregateException ex)
        {
            // Preserve the startup error classification (redirect, sharing,
            // access denied) that the sequential path would report.
            ExceptionDispatchInfo.Throw(ex.Flatten().InnerExceptions[0]);
        }
    }

    private static IOException Changed() => new("The profile changed during upgrade protection. No settings were updated.");

    private static bool UnpairedSidecar(FileInfo file, string name) =>
        name.EndsWith(".json.bak", StringComparison.OrdinalIgnoreCase) &&
        !DeskBoxDataBackupService.IsAttachmentPath(name) && !File.Exists(file.FullName[..^4]);

    private IEnumerable<(FileInfo File, string Name)> Walk(CancellationToken cancellation)
    {
        var pending = new Stack<DirectoryInfo>();
        pending.Push(new DirectoryInfo(_data));
        while (pending.TryPop(out var dir))
        {
            cancellation.ThrowIfCancellationRequested();
            using var lease = dir.FullName == _data
                ? UpgradeCheckpointFileOps.PinDirectory(dir.FullName)
                : UpgradeCheckpointFileOps.PinChild(dir.FullName);
            foreach (FileSystemInfo entry in dir.EnumerateFileSystemInfos())
            {
                cancellation.ThrowIfCancellationRequested();
                App.MarkStartupProgress();
                if ((entry.Attributes & FileAttributes.ReparsePoint) != 0)
                    throw new ManagedPathException("A data entry is redirected.");
                if (entry is DirectoryInfo child) pending.Push(child);
                else if (entry is FileInfo file)
                    yield return (file, System.IO.Path.GetRelativePath(_data, entry.FullName).Replace('\\', '/'));
            }
        }
    }
}
