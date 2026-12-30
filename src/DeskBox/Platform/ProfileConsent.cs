using System.Text;
using System.Text.Json.Nodes;
using DeskBox.Services;

namespace DeskBox.Platform;

// Applied only to a private restore stage. Undo receipts and pending commands
// authorize actions against this machine; a portable archive cannot grant them.
internal static class ProfileConsent
{
    // A custom automatic-backup folder may itself roam between machines.
    // Its path alone cannot establish that desktop operations were authorized
    // here. No such proof is emitted for a manual or scoped cloud export.
    private static string LocalApproval(string hash) => $"DeskBox.Desktop.v1|{Environment.MachineName}|{hash}";

    internal static string? CreateLocalApproval(string kind, string? settingsHash)
    {
        if (kind is not ("automatic" or "pre-restore") || string.IsNullOrEmpty(settingsHash)) return null;
        return DpapiSecretProtector.TryProtectUtf8ToBase64(LocalApproval(settingsHash), out var proof)
            ? proof : string.Empty;
    }

    internal static bool MatchesLocalApproval(string? proof, string? settingsHash)
    {
        if (string.IsNullOrEmpty(proof) || proof.Length > 16384 || string.IsNullOrEmpty(settingsHash)) return false;
        try { return DpapiSecretProtector.UnprotectBase64ToUtf8(proof) == LocalApproval(settingsHash); }
        catch (Exception ex) when (ex is System.Security.Cryptography.CryptographicException or FormatException or ArgumentException)
        {
            return false;
        }
    }

    private static readonly string[] LocalWork =
    [
        SettingsFileCompatibility.Companion, SettingsFileCompatibility.PresentationCompanion,
        "desktop-public-review.json", "desktop-organization-suppressions.json",
        "desktop-organization-recovery.json", "desktop-icon-positions.json"
    ];

    internal static void PrepareRestore(string data, bool portable, DateTimeOffset now)
    {
        foreach (string name in LocalWork)
            SetAside(name);
        if (portable)
        {
            SetAside("desktop-organization-history.json");
            SetAside("shortcut-update-backups");
        }

        foreach (string name in new[] { "settings.json", "settings.json.bak" })
        {
            string path = Path.Combine(data, name);
            if (!File.Exists(path)) continue;
            ManagedPath.RejectLink(path);
            if (JsonNode.Parse(File.ReadAllText(path)) is not JsonObject json)
                throw new InvalidDataException("Expected a settings object.");
            bool changed = false;
            void Put(string key, JsonNode? value)
            {
                foreach (string existing in json.Select(pair => pair.Key).Where(k =>
                    k.Equals(key, StringComparison.OrdinalIgnoreCase)).ToList())
                    json.Remove(existing);
                json[key] = value;
                changed = true;
            }
            if (portable)
            {
                Put("desktopAutoOrganizationEnabled", false);
                Put("desktopAutoOrganizationMasterEnabled", false);
                Put("desktopAutoOrganizePersonal", true);
                Put("desktopAutoOrganizePublicShortcuts", false);
                Put("desktopShortcutAutoUpdateEnabled", false);
                Put("recentOrganizationHistory", new JsonArray());
            }
            if (portable || json.Any(e => e.Key.StartsWith("desktopAuto", StringComparison.OrdinalIgnoreCase)
                || e.Key.StartsWith("desktopShortcut", StringComparison.OrdinalIgnoreCase)))
            {
                foreach (string key in new[] { "desktopAutoOrganizationBaselineUtc", "desktopPublicShortcutsBaselineUtc",
                    "desktopShortcutAutoUpdateBaselineUtc" })
                    Put(key, portable ? null : JsonValue.Create(now));
            }
            if (changed) File.WriteAllText(path, json.ToJsonString(), new UTF8Encoding(false));
        }

        void SetAside(string name)
        {
            foreach (var file in new[] { name, name + ".bak" })
            {
                string path = Path.Combine(data, file);
                if (!File.Exists(path) && !Directory.Exists(path)) continue;
                ManagedPath.RejectLink(path);
                string kept = Path.Combine(data, "local-cache", "inactive-receipts", Guid.NewGuid().ToString("N"));
                ManagedPath.CheckTree(StoreMigrationPaths.Physical(kept));
                Directory.CreateDirectory(kept);
                if (Directory.Exists(path)) Directory.Move(path, Path.Combine(kept, file));
                else File.Move(path, Path.Combine(kept, file));
            }
        }
    }
}
