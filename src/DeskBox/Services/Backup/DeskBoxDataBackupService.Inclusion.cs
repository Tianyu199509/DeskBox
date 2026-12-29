using DeskBox.Core.Persistence;

namespace DeskBox.Services;

public sealed partial class DeskBoxDataBackupService
{
    /// <summary>
    /// ResilientJsonStore sidecars only ever sit next to a DeskBox *.json
    /// store: "&lt;store&gt;.json.bak" and
    /// "&lt;store&gt;.json.corrupt-&lt;timestamp&gt;-&lt;guid&gt;". Scoped to
    /// that exact namespace so user files under attachments/ (which keep
    /// their original names) are never filtered out.
    /// </summary>
    private static bool IsInternalStoreRecoveryArtifact(string relativePath) =>
        relativePath.EndsWith(".json.bak", StringComparison.OrdinalIgnoreCase) ||
        relativePath.Contains(".future-v", StringComparison.OrdinalIgnoreCase) ||
        relativePath.Contains(".json.corrupt-", StringComparison.OrdinalIgnoreCase);

    private static bool IsStudioHistoryArchivePath(string relativePath)
    {
        const string prefix = "custom-widgets/";
        var tail = relativePath.AsSpan(prefix.Length);
        int slash = tail.IndexOf('/');
        return slash > 0 && tail[(slash + 1)..].StartsWith("studio-history/", StringComparison.OrdinalIgnoreCase);
    }

    private static bool ShouldIncludeInBackup(
        string relativePath,
        bool includeClipboard = true,
        string backupKind = "automatic")
    {
        if (relativePath.Equals(SettingsFileCompatibility.Companion, StringComparison.OrdinalIgnoreCase) ||
            relativePath.Equals(SettingsFileCompatibility.PresentationCompanion, StringComparison.OrdinalIgnoreCase) ||
            relativePath.StartsWith("local-cache/inactive-receipts/", StringComparison.OrdinalIgnoreCase) ||
            relativePath.StartsWith("local-cache/merged-todo/", StringComparison.OrdinalIgnoreCase) ||
            relativePath.Equals("desktop-public-review.json", StringComparison.OrdinalIgnoreCase) ||
            relativePath.Equals("desktop-organization-suppressions.json", StringComparison.OrdinalIgnoreCase))
            return false;
        bool isManualExport = string.Equals(backupKind, "manual", StringComparison.OrdinalIgnoreCase);
        if (isManualExport &&
            (string.Equals(relativePath, "widget-permissions.key", StringComparison.OrdinalIgnoreCase) ||
             string.Equals(relativePath, "widget-permissions.json", StringComparison.OrdinalIgnoreCase) ||
             string.Equals(relativePath, "widget-secrets.json", StringComparison.OrdinalIgnoreCase) ||
             string.Equals(relativePath, "ai-credentials.json", StringComparison.OrdinalIgnoreCase) ||
             string.Equals(relativePath, "clipboard/hmac-key.bin", StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }

        if (!includeClipboard && relativePath.StartsWith("clipboard/", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        // Exclude disposable caches, derived thumbnails/exports, device.id, and device-local sync cursors.
        if (relativePath.StartsWith("quick-capture/thumbnails/", StringComparison.OrdinalIgnoreCase) ||
            relativePath.StartsWith("quick-capture/exports/", StringComparison.OrdinalIgnoreCase) ||
            relativePath.StartsWith("clipboard/thumbnails/", StringComparison.OrdinalIgnoreCase) ||
            relativePath.StartsWith("clipboard/exports/", StringComparison.OrdinalIgnoreCase) ||
            relativePath.StartsWith("cache/", StringComparison.OrdinalIgnoreCase) ||
            relativePath.Equals("local-cache/layout-learning-v1.json", StringComparison.OrdinalIgnoreCase) ||
            relativePath.StartsWith("sync/", StringComparison.OrdinalIgnoreCase) ||
            relativePath.StartsWith("custom-widgets/_studio-draft/", StringComparison.OrdinalIgnoreCase) ||
            relativePath.StartsWith("custom-widgets/__studio_template_", StringComparison.OrdinalIgnoreCase) ||
            (relativePath.StartsWith("custom-widgets/", StringComparison.OrdinalIgnoreCase) &&
             (IsStudioHistoryArchivePath(relativePath) ||
              relativePath.EndsWith("/studio-chat.json", StringComparison.OrdinalIgnoreCase) ||
              relativePath.EndsWith("/studio-draft.json", StringComparison.OrdinalIgnoreCase))) ||
            string.Equals(relativePath, "weather-cache.json", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(relativePath, "device.id", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        // Managed attachments are user data with their ORIGINAL filenames —
        // no extension or sidecar heuristic may ever drop them (a user file
        // literally named "config.json.bak" or "file.tmp" must still be
        // backed up, or restore leaves dangling attachment metadata).
        if (IsAttachmentPath(relativePath))
        {
            return true;
        }

        // Exclude .tmp files, ResilientJsonStore sidecars, style-restore journals, and session offer markers.
        if (relativePath.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase) ||
            relativePath.Contains(".style-restore.", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(relativePath, RecoveryOfferStore.MarkerFileName, StringComparison.OrdinalIgnoreCase) ||
            IsInternalStoreRecoveryArtifact(relativePath))
        {
            return false;
        }

        return true;
    }

    /// <summary>
    /// Managed attachment directories hold user files under their original
    /// names — "attachments/" as a path segment anywhere under the data
    /// root marks user content (widgets/&lt;id&gt;/attachments/,
    /// quick-capture/attachments/, ...), which must never be filtered by
    /// extension or store-sidecar heuristics.
    /// </summary>
    internal static bool IsAttachmentPath(string relativePath)
    {
        string normalized = relativePath.Replace('\\', '/');
        return normalized.StartsWith("attachments/", StringComparison.OrdinalIgnoreCase) ||
               normalized.Contains("/attachments/", StringComparison.OrdinalIgnoreCase);
    }
}
