using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using DeskBox.Models;
using DeskBox.Platform;

namespace DeskBox.Services;

// The durable document contains all settings. A v22 writer can edit the shared
// values but drops fields it does not know. Only that rewrite can use the
// local extension, never a fresh profile, an IPC snapshot or a recovery file.
internal static class SettingsFileCompatibility
{
    internal const int ReaderSchema = 22;
    internal const int WriterSchema = 24;
    internal const string WriterKey = "settingsWriterSchema";
    internal const string Companion = "settings-extensions.v1";
    private const int MaximumBytes = 1024 * 1024;

    // The previous test build has the same executable and in-memory schema
    // versions. Still checkpoint it once before changing the on-disk contract.
    internal static string CheckpointBuild(string build) =>
        $"{build}/{SettingsMigrationPipeline.CurrentSchemaVersion}/compat1";

    internal readonly record struct Document(bool Projected = false, bool NeedsProjection = false,
        bool LegacyRewrite = false);

    // Do not extend the compatibility promise to a future migration without
    // reviewing its fields and the semantics of the older reader.
    internal static bool CanProject(AppSettings settings) =>
        settings.SchemaVersion == WriterSchema && SettingsMigrationPipeline.CurrentSchemaVersion == WriterSchema;

    internal static Document Inspect(string json, AppSettings settings)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (root.TryGetProperty(WriterKey, out var marker))
        {
            // Unknown writers are subject to the normal forward write guard.
            settings.SchemaVersion = Math.Max(settings.SchemaVersion, ReadWriterVersion(marker));
            if (CanProject(settings)) SettingsCompatibilityFields.RestoreProjectedBaseline(settings);
            return new(Projected: CanProject(settings));
        }
        if (CanProject(settings))
        {
            SettingsCompatibilityFields.RestoreProjectedBaseline(settings);
            return new(NeedsProjection: true);
        }

        // Only a complete legacy serialization, not a partial import with
        // absent fields, is evidence of an old writer.
        return new(LegacyRewrite: settings.SchemaVersion == ReaderSchema &&
            root.TryGetProperty("desktopAutoOrganizationEnabled", out _) &&
            root.TryGetProperty("desktopAutoOrganizationBaselineUtc", out _) &&
            root.TryGetProperty("musicLocalLyricsFolder", out _) &&
            root.TryGetProperty("clipboardRecordingEnabled", out _) &&
            !root.EnumerateObject().Any(p => IsExtensionKey(p.Name)));
    }

    private static int ReadWriterVersion(JsonElement marker) =>
        marker.ValueKind == JsonValueKind.Number && marker.TryGetInt32(out int version) &&
        version >= WriterSchema ? version : int.MaxValue;

    internal static bool IsFutureDocument(string json, out int version)
    {
        ResilientJsonStore.TryReadSchemaVersion(json, out version);
        if (version > SettingsMigrationPipeline.CurrentSchemaVersion) return true;
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty(WriterKey, out var marker))
                version = Math.Max(version, ReadWriterVersion(marker));
        }
        catch (JsonException) { return false; }
        return version > SettingsMigrationPipeline.CurrentSchemaVersion;
    }

    internal static bool IsExtensionKey(string name) => name is
        "desktopAutoOrganizationMasterEnabled" or "desktopAutoOrganizePersonal" or
        "desktopAutoOrganizePublicShortcuts" or "desktopPublicShortcutsBaselineUtc" or
        "musicSourceMode" or "musicSpectrumIntensity" or "musicPinnedSourceAppId" or
        "musicAutoLyricsFolders" or "musicIgnoredLyricsFolders" or "searchPopupAutoHide";

    // Atomic replacement by released writers preserves creation time,
    // not the file ID. Bind the extension to the physical *directory* ID,
    // file birth time and this Windows user. A channel copy or a restored
    // data directory must not reactivate an old public-desktop permission.
    private static (string File, string Prefix) Identify(string path)
    {
        string primary = StoreMigrationPaths.Physical(path);
        ManagedPath.CheckTree(primary);
        string directory = Path.GetDirectoryName(primary)!;
        string file = Path.Combine(directory, Companion);
        ManagedPath.RejectLink(file);
        using var handle = ManagedPath.OpenDirectory(directory, follow: false);
        var id = ManagedPath.Identity(handle);
        long birth = File.GetCreationTimeUtc(primary).ToFileTimeUtc();
        if (birth <= 0) throw new IOException("Unknown settings file identity.");
        return (file, $"DeskBox.Settings.v1|{Environment.MachineName}|{id.Volume:X}:{id.High:X}:{id.Low:X}|{birth:X}\n");
    }

    internal static Task<bool> TryRecoverAsync(string path, AppSettings settings) => Task.Run(() =>
    {
        try
        {
            string companion = Path.Combine(Path.GetDirectoryName(path)!, Companion);
            if (ManagedPath.Attributes(companion) is null) return true;
            var (file, prefix) = Identify(path);
            var fields = Read(file, prefix);
            fields?.MergeInto(settings);
            return true;
        }
        catch (Exception ex) when (Unavailable(ex))
        {
            App.Log($"[Settings] Extension read deferred hr=0x{ex.HResult:X8}");
            return false;
        }
    });

    // During a handoff the source may have last been written by v22. Only
    // the source directory can authenticate its extension. Fold the missing
    // fields into the private staging copy before changing any paths, keeping
    // unrelated keys and the source itself byte-for-byte untouched.
    internal static void CompleteStagedCopy(string from, string stage)
    {
        if (!File.Exists(Path.Combine(from, Companion))) return;
        string source = Path.Combine(from, "settings.json");
        string target = Path.Combine(stage, "settings.json");
        if (!File.Exists(source) || !File.Exists(target)) return;
        ManagedPath.CheckTree(StoreMigrationPaths.Physical(target));
        string json = File.ReadAllText(target);
        string complete = CompleteForTransfer(source, json);
        if (complete != json)
            LocalStateFileOps.WriteBytesAtomically(target, Encoding.UTF8.GetBytes(complete));
    }

    internal static string CompleteForTransfer(string source, string json)
    {
        if (!ResilientJsonStore.TryReadSchemaVersion(json, out int schema) || schema != ReaderSchema)
            return json;
        var document = JsonNode.Parse(json)!.AsObject();
        if (document.ContainsKey(WriterKey)) return json;
        var settings = document.Deserialize(SettingsJsonContext.Default.AppSettings);
        if (settings is null || !Inspect(json, settings).LegacyRewrite) return json;
        var (file, prefix) = Identify(source);
        if (Read(file, prefix) is not { } fields || File.ReadAllText(source) != json) return json;
        fields.MergeInto(settings);
        var values = JsonSerializer.SerializeToNode(SettingsCompatibilityFields.Capture(settings),
            SettingsJsonContext.Default.SettingsCompatibilityFields)!.AsObject();
        foreach (var (name, value) in values)
            if (IsExtensionKey(name)) document[name] = value?.DeepClone();
        document["desktopAutoOrganizationEnabled"] = settings.LegacyPersonalDesktopEnabled;
        document[WriterKey] = WriterSchema;
        return document.ToJsonString();
    }

    // Retire an obsolete extension BEFORE publishing a different consent.
    // An interrupted write must never leave a live, previously enabled
    // public-desktop switch beside a settings file that revoked it.
    internal sealed class Pending(string? retired = null, bool unchanged = false,
        bool canProject = true) : IDisposable
    {
        private bool _committed;
        internal bool CanProject => canProject;

        internal async Task CompleteAsync(string path, SettingsCompatibilityFields? fields)
        {
            _committed = true;
            if (!unchanged && fields is not null)
                await MirrorAsync(path, fields).ConfigureAwait(false);
        }

        public void Dispose()
        {
            if (retired is null) return;
            if (_committed) LocalStateFileOps.TryDelete(retired);
            else
            {
                try { LocalStateFileOps.RestoreAside(retired, Companion); }
                catch (Exception ex) when (Unavailable(ex))
                {
                    App.Log($"[Settings] Extension rollback failed hr=0x{ex.HResult:X8}");
                }
            }
        }
    }

    internal static Task<Pending> PrepareAsync(string path, SettingsCompatibilityFields? fields) => Task.Run(async () =>
    {
        if (fields is null) return new Pending();
        try
        {
            string file = Path.Combine(Path.GetDirectoryName(path)!, Companion);
            if (ManagedPath.Attributes(file) == null) return new Pending();
            var identity = Identify(path);
            var previous = Read(identity.File, identity.Prefix);
            if (previous == fields) return new Pending(unchanged: true);
            if (previous is not null)
            {
                // After two saves by v22 the companion can be the only copy
                // of the new fields. Commit the *prior* state first, so even
                // process termination during retirement preserves every edit.
                string json = await File.ReadAllTextAsync(path).ConfigureAwait(false);
                string prior = CompleteForTransfer(path, json);
                if (prior != json)
                    await ResilientJsonStore.SaveAsync(path, prior).ConfigureAwait(false);
            }
            return new Pending(LocalStateFileOps.SetAside(identity.File));
        }
        catch (Exception ex) when (Unavailable(ex))
        {
            App.Log($"[Settings] Retaining native settings schema hr=0x{ex.HResult:X8}");
            return new Pending(canProject: false);
        }
    });

    internal static Task MirrorAsync(string path, SettingsCompatibilityFields fields) => Task.Run(() =>
    {
        try
        {
            var (file, prefix) = Identify(path);
            if (Read(file, prefix) == fields) return;
            var json = JsonSerializer.Serialize(fields, SettingsJsonContext.Default.SettingsCompatibilityFields);
            var protectedText = DpapiSecretProtector.ProtectUtf8ToBase64(prefix + json);
            if (protectedText.Length is 0 or > MaximumBytes) throw new InvalidDataException();
            LocalStateFileOps.WriteBytesAtomically(file, Encoding.ASCII.GetBytes(protectedText));
        }
        catch (Exception ex) when (Unavailable(ex))
        {
            // The primary has already committed; an optional mirror cannot
            // roll back a durable layout or quarantine the user's settings.
            App.Log($"[Settings] Extension unavailable hr=0x{ex.HResult:X8}");
        }
    });

    private static SettingsCompatibilityFields? Read(string file, string prefix)
    {
        if (!File.Exists(file)) return null;
        using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        if (stream.Length is 0 or > MaximumBytes) return null;
        using var reader = new StreamReader(stream, Encoding.ASCII);
        try
        {
            var decoded = DpapiSecretProtector.UnprotectBase64ToUtf8(reader.ReadToEnd());
            return decoded.StartsWith(prefix, StringComparison.Ordinal)
                ? JsonSerializer.Deserialize(decoded.AsSpan(prefix.Length),
                    SettingsJsonContext.Default.SettingsCompatibilityFields) : null;
        }
        catch (Exception ex) when (ex is JsonException or CryptographicException or FormatException)
        {
            return null;
        }
    }

    private static bool Unavailable(Exception ex) => ex is IOException or UnauthorizedAccessException
        or CryptographicException or FormatException or ArgumentException or JsonException or InvalidDataException
        or NotSupportedException or System.Security.SecurityException;
}
