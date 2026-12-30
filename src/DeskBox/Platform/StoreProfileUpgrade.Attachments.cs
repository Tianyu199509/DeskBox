using System.Text.Json;
using DeskBox.Services;

namespace DeskBox.Platform;

internal static partial class StoreProfileUpgrade
{
    // 1.6.2 could publish JSON before a locked attachment was copied.
    // Only an interrupted LocalCache migration from the selected Store
    // profile is evidence to repair. Never merge the two databases.
    internal static void RepairInterruptedAttachments(string oldRoot, string cacheRoot,
        string target, string targetRecovery, string logicalData, string? cacheAlias = null)
    {
        string receipt = Path.Combine(target, ".store-attachments-checked.v1");
        string data = Path.Combine(target, "data");
        string cache = Path.Combine(cacheRoot, "data");
        string oldData = Path.Combine(oldRoot, "data");
        TryOptional(() =>
        {
            if (!ReceiptMatches(Path.Combine(target, SelectedProfile), oldRoot) ||
                ReceiptMatches(receipt, oldRoot)) return;
            CheckAncestors(oldRoot);
            if (!Exists(Path.Combine(oldRoot, StoreUserAssetMigrationFileOps.MigrationInProgressMarkerFileName)))
                return;
            CheckAncestors(data);
            if (!HasProfileFiles(data)) return;

            bool completed = true;
            string archive = Path.Combine(targetRecovery, "legacy-cache", "data");
            bool archived = ReceiptMatches(Path.Combine(target, CacheReceipt), cacheRoot, cacheAlias);

            void Fill(string relative)
            {
                if (!TryOptional(() =>
                {
                    string dest = Path.Combine(data, relative);
                    CheckAncestors(dest);
                    if (Exists(dest)) return;
                    string file = Path.Combine(cache, relative);
                    CheckAncestors(file);
                    if (!Exists(file) && archived)
                    {
                        file = Path.Combine(archive, relative);
                        CheckAncestors(file);
                    }
                    if (!Exists(file))
                    {
                        completed = false;
                        App.Log("[StoreMigration] Referenced attachment is still unavailable.");
                        return;
                    }
                    Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                    CopyFile(file, dest, false);
                })) completed = false;
            }

            void Inspect(string document, string owner)
            {
                if (!TryOptional(() =>
                {
                    string file = Path.Combine(data, document);
                    CheckAncestors(file);
                    if (!Exists(file)) return;
                    using var json = JsonDocument.Parse(ReadRequired(file));
                    foreach (string relative in ManagedReferences(json.RootElement, owner, [data, oldData, cache, logicalData, Path.Combine(cacheAlias ?? cacheRoot, "data")]))
                        Fill(relative);
                })) completed = false;
            }

            try
            {
                Inspect(Path.Combine("quick-capture", "quick-capture.json"), "quick-capture");
                string widgets = Path.Combine(data, "widgets");
                if (Exists(widgets))
                {
                    foreach (string folder in Directory.EnumerateDirectories(widgets))
                    {
                        string owner = Path.Combine("widgets", Path.GetFileName(folder));
                        Inspect(Path.Combine(owner, "todo.json"), owner);
                    }
                }
                if (completed) WriteMarker(receipt, oldRoot);
            }
            catch (JsonException ex) { App.Log($"[StoreMigration] Attachment repair deferred: {ex.Message}"); }
        });
    }

    private static IEnumerable<string> ManagedReferences(JsonElement root, string owner, string[] roots)
    {
        static string? Text(JsonElement obj, string key) =>
            obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(key, out var node)
            && node.ValueKind == JsonValueKind.String ? node.GetString() : null;

        string? Relative(string? absolute, string? hint, string folder)
        {
            string? rel = hint?.Replace('/', '\\');
            if (string.IsNullOrWhiteSpace(rel) && !string.IsNullOrEmpty(absolute) && Path.IsPathFullyQualified(absolute))
                foreach (string rootPath in roots)
                {
                    rel = AttachmentStorageService.TryComputeDataRelativePath(absolute, rootPath)?.Replace('/', '\\');
                    if (rel != null) break;
                }
            if (string.IsNullOrEmpty(rel) ||
                !rel.StartsWith(Path.Combine(owner, folder) + "\\", StringComparison.OrdinalIgnoreCase) ||
                rel.Split('\\').Any(p => p.Length == 0 || p.EndsWith('.') || p.EndsWith(' ') ||
                    p.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)) return null;
            return rel;
        }

        if (root.ValueKind != JsonValueKind.Object) yield break;
        foreach (string name in new[] { "items", "recentItems" })
        {
            if (!root.TryGetProperty(name, out var items) || items.ValueKind != JsonValueKind.Array) continue;
            foreach (var item in items.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                if (owner == "quick-capture" && Relative(Text(item, "imagePath"), null, "images") is { } image)
                    yield return image;
                if (!item.TryGetProperty("attachments", out var attachments) ||
                    attachments.ValueKind != JsonValueKind.Array) continue;
                foreach (var attachment in attachments.EnumerateArray())
                {
                    if (Text(attachment, "storageMode") != "managed") continue;
                    if (Relative(Text(attachment, "filePath"), Text(attachment, "managedRelativePath"), "attachments") is { } file)
                        yield return file;
                }
            }
        }
    }
}
