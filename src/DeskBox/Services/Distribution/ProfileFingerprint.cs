using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DeskBox.Platform;

namespace DeskBox.Services.Distribution;

// Compare configuration and independent stores at a handoff boundary, not
// mtimes on every launch. Never walk mapped folders, links or generated caches.
internal static class ProfileFingerprint
{
    private static readonly HashSet<string> VolatileSettings = new(StringComparer.OrdinalIgnoreCase)
    {
        "lastRunVersion", "lastUpdateCheckAt", "lastUpdateNotificationVersion",
        "lastUpdateCheckAtUtc", "lastAutomaticBackupAt", "lastReleaseNotesVersion",
        "settingsWindowPlacement", "desktopAutoOrganizationBaselineUtc",
        "desktopPublicShortcutsBaselineUtc", "desktopShortcutAutoUpdateBaselineUtc"
    };

    internal static string Compute(string data, UpgradeFileDigests? verified = null)
    {
        using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        if (Directory.Exists(data)) Visit(data);
        return Convert.ToHexString(digest.GetHashAndReset());

        void Visit(string folder)
        {
            foreach (string entry in Directory.EnumerateFileSystemEntries(folder).Order(StringComparer.OrdinalIgnoreCase))
            {
                string name = Path.GetFileName(entry);
                bool top = folder == data;
                if (top && name.ToLowerInvariant() is "cache" or "local-cache" or "sync" or "device.id" or
                    SettingsFileCompatibility.Companion or SettingsFileCompatibility.PresentationCompanion or
                    "desktop-public-review.json" or "desktop-organization-suppressions.json" or "shortcut-update-backups")
                    continue;
                ManagedPath.RejectLink(entry);
                if (Directory.Exists(entry)) { Visit(entry); continue; }
                string relative = Path.GetRelativePath(data, entry);
                if (!DeskBoxDataBackupService.IsAttachmentPath(relative) &&
                    (name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase) ||
                     name.EndsWith(".json.bak", StringComparison.OrdinalIgnoreCase) && File.Exists(entry[..^4]))) continue;
                digest.AppendData(Encoding.UTF8.GetBytes(relative + "\0"));
                using var file = new FileStream(entry, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
                if (top && name.Equals("settings.json", StringComparison.OrdinalIgnoreCase))
                {
                    try
                    {
                        using var parsed = JsonDocument.Parse(file);
                        using var stream = new MemoryStream();
                        using (var writer = new Utf8JsonWriter(stream))
                        {
                            writer.WriteStartObject();
                            foreach (var property in parsed.RootElement.EnumerateObject().OrderBy(p => p.Name, StringComparer.Ordinal))
                                if (!VolatileSettings.Contains(property.Name)) property.WriteTo(writer);
                            writer.WriteEndObject();
                        }
                        digest.AppendData(SHA256.HashData(stream.GetBuffer().AsSpan(0, (int)stream.Length)));
                        continue;
                    }
                    catch (Exception ex) when (ex is JsonException or InvalidOperationException) { file.Position = 0; }
                }
                // Settings use the normalized representation above, never
                // the raw settings hash from an upgrade archive.
                var prior = verified != null && !(top && name.Equals("settings.json", StringComparison.OrdinalIgnoreCase))
                    ? verified.Find(relative, file.SafeFileHandle) : null;
                digest.AppendData(prior ?? SHA256.HashData(file));
            }
        }
    }

    internal static ProfileRevision Observe(string root, UpgradeFileDigests? verified = null)
    {
        // Legacy sources do not receive any writes. Their stable fallback ID
        // is replaced by a durable stamp the first time they become primary.
        string path = StoreMigrationPaths.Physical(root).ToUpperInvariant();
        ProfileRevision stamp = ProfileDocuments.Stamp(root) ?? new ProfileRevision
        {
            ProfileId = new Guid(SHA256.HashData(Encoding.UTF8.GetBytes(path)).AsSpan(0, 16)).ToString("N")
        };
        string digest = Compute(Path.Combine(root, "data"), verified);
        return stamp.Digest == digest ? stamp :
            stamp with { Revision = checked(stamp.Revision + 1), Digest = digest };
    }
}
