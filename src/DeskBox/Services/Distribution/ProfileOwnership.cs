using System.Security.Cryptography;
using System.Text;
using DeskBox.Platform;

namespace DeskBox.Services.Distribution;

// Physical location, account and the retained copy itself must still agree.
// A sibling's unavailable disk is never proof that a location is unused.
internal static class ProfileOwnership
{
    internal const string Retirement = ".retained-profile.v1";

    internal static string? Conflict(string candidate, bool store, string local, string user, bool allowRegistry)
    {
        var registry = ChannelRegistry.ForUser(user);
        var catalog = registry.Read();
        string[] reserved =
        [
            registry.DirectoryPath,
            AppDataRootBootstrapStore.GetAnchorRootPath(!store, local, user),
            AppDataRootBootstrapStore.MigrationRoot(!store, local, user, allowRegistry, requireAvailable: false),
            store ? catalog.DirectRoot ?? "" : catalog.StoreRoot ?? "",
            catalog.SteamRoot ?? "",
            Path.Combine(user, "DeskBox", DeskBoxDataPathService.LegacyStoreDurableSubdirectoryName),
            Path.Combine(user, "DeskBox", DeskBoxDataPathService.LegacyStoreDurableRecoverySubdirectoryName),
            Path.Combine(user, DeskBoxDataPathService.StoreDurableRecoveryDirectoryName),
            Path.Combine(local, "DeskBox-Recovery")
        ];
        var physical = StoreMigrationPaths.Physical(candidate);
        return reserved.FirstOrDefault(other => !string.IsNullOrWhiteSpace(other) &&
            FileService.PathsOverlap(physical, StoreMigrationPaths.Physical(other)));
    }

    // A receipt binds both locations and the file-system object. A retry
    // may encounter fewer files, but must never adopt a new file or a link.
    private static string Key(string old, string active)
    {
        if (FileService.TryCaptureSourceIdentity(old) is not { FileId: { } id } receipt)
            throw new IOException("Unable to identify retained profile.");
        var binding = $"{ChannelRegistry.UserSid}\n{StoreMigrationPaths.Physical(active).ToUpperInvariant()}\n" +
                      $"{receipt.VolumeSerialNumber:X16}-{id.High:X16}-{id.Low:X16}";
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(binding)));
    }

    private static IEnumerable<string> Inventory(string root, Dictionary<string, FileService.FileTransferSourceIdentity>? files = null)
    {
        foreach (string name in new[] { "data", "backups", "cache" })
        {
            string path = Path.Combine(root, name);
            ManagedPath.RejectLink(path);
            if (!Directory.Exists(path)) continue;
            foreach (string file in Entries(path)) yield return file;
        }

        IEnumerable<string> Entries(string path)
        {
            foreach (string child in Directory.EnumerateFileSystemEntries(path))
            {
                ManagedPath.RejectLink(child);
                if (FileService.TryCaptureSourceIdentity(child) is not { FileId: { } id } stamp)
                    throw new IOException("Unable to verify retained profile content.");
                bool folder = Directory.Exists(child);
                string name = Path.GetRelativePath(root, child).ToUpperInvariant();
                string identity = $"{name}\0{stamp.VolumeSerialNumber:X16}-{id.High:X16}-{id.Low:X16}";
                if (!folder)
                {
                    files?.Add(child, stamp);
                    identity += $"-{stamp.Length:X16}-{stamp.LastWriteTimeUtc.Ticks:X16}";
                }
                yield return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity)));
                if (folder)
                    foreach (string nested in Entries(child)) yield return nested;
            }
        }
    }

    internal static void Retire(string? old, string active)
    {
        if (old == null) return;
        ManagedPath.CheckTree(StoreMigrationPaths.Physical(old));
        string marker = Path.Combine(old, Retirement);
        ManagedPath.RejectLink(marker);
        ManagedPath.RejectLink(marker + ".bak");
        string receipt = string.Join('\n', Inventory(old).Prepend(Key(old, active)));
        Task.Run(() => ResilientJsonStore.SaveAsync(marker, receipt)).GetAwaiter().GetResult();
    }

    internal static bool MayClean(string old, string active, bool store, string local, string user, bool allowRegistry) =>
        TryGetVerifiedFiles(old, active, store, local, user, allowRegistry, out _);

    internal static bool TryGetVerifiedFiles(string old, string active, bool store, string local, string user, bool allowRegistry,
        out Dictionary<string, FileService.FileTransferSourceIdentity> files)
    {
        files = new(StringComparer.OrdinalIgnoreCase);
        try
        {
            if (FileService.PathsOverlap(old, active) || Conflict(old, store, local, user, allowRegistry) != null ||
                ProfileTransfer.HasUnfinishedWork(old)) return false;
            string marker = Path.Combine(old, Retirement);
            ManagedPath.CheckTree(StoreMigrationPaths.Physical(marker));
            if (!File.Exists(marker)) return false;
            ProfileSession.ValidateOwner(old);
            using var reader = File.OpenText(marker);
            if (reader.ReadLine() != Key(old, active)) return false;
            var known = new HashSet<string>(StringComparer.Ordinal);
            while (reader.ReadLine() is { } hash) known.Add(hash);
            return Inventory(old, files).All(known.Contains);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            App.Log($"[Profile] Cleanup requires a verified, unused copy: {ex.Message}");
            return false;
        }
    }
}
