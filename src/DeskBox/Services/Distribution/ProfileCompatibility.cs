using System.Text.Json;
using DeskBox.Models;
using DeskBox.Core.Persistence;
using DeskBox.Platform;

namespace DeskBox.Services.Distribution;

internal sealed class ProfileVersionException(string document, int version, int supported)
    : IOException($"Unsupported DeskBox data format ({document} {version}, supported {supported}).")
{
    internal string Document { get; } = document;
    internal int Version { get; } = version;
    internal int Supported { get; } = supported;
}

// Check the documents independently, before constructing any live writer. Do
// not let a valid settings.json mask a newer split store (or vice versa).
internal static class ProfileCompatibility
{
    internal static void RequireSupported(string data, int settingsLimit = SettingsMigrationPipeline.CurrentSchemaVersion)
    {
        try { CheckDocuments(data, settingsLimit); }
        catch (ManagedPathException ex)
        {
            ex.Data["StoreRedirect"] = true;
            throw;
        }
    }

    private static void CheckDocuments(string data, int settingsLimit)
    {
        if (string.IsNullOrEmpty(data)) throw new ArgumentException(nameof(data));
        ManagedPath.CheckTree(StoreMigrationPaths.Physical(data));
        if (ManagedPath.Attributes(data) is not { } attr) return;
        if (!attr.HasFlag(FileAttributes.Directory)) throw new InvalidDataException("Expected an application data directory.");
        Check(Path.Combine(data, "settings.json"), settingsLimit, "settings");
        Check(Path.Combine(data, "widget-layout.json"), WidgetLayoutStore.CurrentSchemaVersion, "layout");
        Check(Path.Combine(data, "desktop-organization-history.json"), 1, "history");
        Check(Path.Combine(data, "quick-capture", "quick-capture.json"), 4, "quick capture");
        Check(Path.Combine(data, "clipboard", "clipboard.json"), 1, "clipboard");
        Check(Path.Combine(data, "glance", "glance.json"), GlanceWidgetData.CurrentVersion, "glance");
        string widgets = Path.Combine(data, "widgets");
        ManagedPath.RejectLink(widgets);
        if (Directory.Exists(widgets))
        {
            foreach (string folder in Directory.EnumerateDirectories(widgets))
            {
                ManagedPath.RejectLink(folder);
                Check(Path.Combine(folder, "todo.json"), 4, "todo");
            }
        }
        string glance = Path.Combine(data, "glance", "widgets");
        ManagedPath.RejectLink(glance);
        if (Directory.Exists(glance))
        {
            foreach (string path in Directory.EnumerateFiles(glance, "*.json*"))
            {
                if (path.EndsWith(".json", StringComparison.OrdinalIgnoreCase)) Check(path, GlanceWidgetData.CurrentVersion, "glance");
                else if (path.EndsWith(".json.bak", StringComparison.OrdinalIgnoreCase) && !File.Exists(path[..^4]))
                    Check(path[..^4], GlanceWidgetData.CurrentVersion, "glance");
            }
        }
    }

    internal static void Check(string path, int limit, string label)
    {
        ManagedPath.RejectLink(Path.GetDirectoryName(path)!);
        foreach (string candidate in new[] { path, path + ".bak" })
        {
            ManagedPath.RejectLink(candidate);
            if (ManagedPath.Attributes(candidate) is null) continue;
            try
            {
                using var stream = new FileStream(candidate, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
                using var json = JsonDocument.Parse(stream);
                if (json.RootElement.ValueKind != JsonValueKind.Object) continue;
                foreach (var p in json.RootElement.EnumerateObject())
                {
                    if (label == "settings" && p.NameEquals(SettingsFileCompatibility.WriterKey))
                    {
                        if (p.Value.ValueKind != JsonValueKind.Number ||
                            !p.Value.TryGetInt32(out int writer) || writer < SettingsFileCompatibility.WriterSchema)
                            throw new InvalidDataException("Invalid settings writer version.");
                        if (writer > limit) throw new ProfileVersionException(label, writer, limit);
                        continue;
                    }
                    if (!p.Name.Equals("schemaVersion", StringComparison.OrdinalIgnoreCase) &&
                        !p.Name.Equals("version", StringComparison.OrdinalIgnoreCase)) continue;
                    if (p.Value.ValueKind == JsonValueKind.Number && p.Value.TryGetInt32(out int version) && version > limit)
                        throw new ProfileVersionException(label, version, limit);
                }
                // A valid primary is authoritative. An unreadable backup must
                // not make an otherwise healthy profile unavailable.
                return;
            }
            catch (JsonException) { /* Recoverable corruption is handled by the store's own loader. */ }
        }
    }
}
