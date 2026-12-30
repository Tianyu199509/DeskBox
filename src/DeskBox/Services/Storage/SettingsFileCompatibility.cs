using System.Buffers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;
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
    internal const string PresentationCompanion = "settings-presentation.v1";
    private static JsonTypeInfo<SettingsCompatibilityFields> FullType => SettingsJsonContext.Default.SettingsCompatibilityFields;
    private static JsonTypeInfo<SettingsPresentationFields> PresentationType => SettingsJsonContext.Default.SettingsPresentationFields;
    private const int MaximumBytes = 1024 * 1024;

    // The previous test build has the same executable and in-memory schema
    // versions. Still checkpoint it once before changing the on-disk contract.
    internal static string CheckpointBuild(string build) =>
        $"{build}/{SettingsMigrationPipeline.CurrentSchemaVersion}/compat1";

    internal readonly record struct Document(bool Projected = false, bool NeedsProjection = false,
        bool LegacyRewrite = false, bool EarlierPresentation = false)
    {
        internal bool NeedsRecovery => LegacyRewrite || EarlierPresentation;
    }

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
            bool previous = CanProject(settings) && IsEarlierPresentation(root);
            return new(Projected: CanProject(settings), NeedsProjection: previous, EarlierPresentation: previous);
        }
        if (CanProject(settings))
        {
            SettingsCompatibilityFields.RestoreProjectedBaseline(settings);
            return new(NeedsProjection: true, EarlierPresentation: IsEarlierPresentation(root));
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
        "musicAutoLyricsFolders" or "musicIgnoredLyricsFolders" or "searchPopupAutoHide" ||
        IsPresentationKey(name);

    private static bool IsPresentationKey(string name) => name is
        "searchOpenOnSingleClick" or "searchPopupFollowPointer" or "searchResultDensity" or
        "searchSolidFollowOpacity" or "widgetBackgroundImageTransparency";

    // Only a complete projected disk file with none of the five new fields
    // qualifies. An explicit value (including false or zero) always wins.
    internal static bool IsEarlierPresentation(JsonElement root) =>
        root.TryGetProperty("schemaVersion", out var schema) && schema.ValueKind == JsonValueKind.Number &&
        schema.TryGetInt32(out var version) &&
        (root.TryGetProperty(WriterKey, out var writer)
            ? version == ReaderSchema && ReadWriterVersion(writer) == WriterSchema
            : version == WriterSchema) &&
        root.TryGetProperty("searchPopupAutoHide", out _) &&
        root.TryGetProperty("desktopAutoOrganizationMasterEnabled", out _) &&
        root.TryGetProperty("musicSourceMode", out _) &&
        root.TryGetProperty("clipboardRecordingEnabled", out _) &&
        !root.EnumerateObject().Any(p => IsPresentationKey(p.Name));

    // Atomic replacement by released writers preserves creation time,
    // not the file ID. Bind the extension to the physical *directory* ID,
    // file birth time and this Windows user. A channel copy or a restored
    // data directory must not reactivate an old public-desktop permission.
    private static (string File, string Prefix) Identify(string path, string name)
    {
        string primary = StoreMigrationPaths.Physical(path);
        ManagedPath.CheckTree(primary);
        string directory = Path.GetDirectoryName(primary)!;
        string file = Path.Combine(directory, name);
        ManagedPath.RejectLink(file);
        using var handle = ManagedPath.OpenDirectory(directory, follow: false);
        var id = ManagedPath.Identity(handle);
        long birth = File.GetCreationTimeUtc(primary).ToFileTimeUtc();
        if (birth <= 0) throw new IOException("Unknown settings file identity.");
        string scope = name == Companion ? "DeskBox.Settings.v1" : "DeskBox.Presentation.v1";
        return (file, $"{scope}|{Environment.MachineName}|{id.Volume:X}:{id.High:X}:{id.Low:X}|{birth:X}\n");
    }

    internal static Task<bool> TryRecoverAsync(string path, AppSettings settings, bool presentationOnly = false) => Task.Run(() =>
    {
        try
        {
            RestoreMissing(path, settings, presentationOnly);
            return true;
        }
        catch (Exception ex) when (Unavailable(ex))
        {
            App.Log($"[Settings] Extension read deferred hr=0x{ex.HResult:X8}");
            return false;
        }
    });

    private static bool RestoreMissing(string path, AppSettings settings, bool presentationOnly)
    {
        // A v24 writer owns the old extension too. It can replace that file
        // after editing auto-hide, even though it has never seen the new fields.
        var fields = presentationOnly ? null : Read(path, Companion, FullType);
        var presentation = Read(path, PresentationCompanion, PresentationType);
        fields?.MergeInto(settings);
        presentation?.RestorePresentation(settings);
        return fields is not null || presentation is not null;
    }

    // During a handoff the source may have last been written by v22. Only
    // the source directory can authenticate its extension. Fold the missing
    // fields into the private staging copy before changing any paths, keeping
    // unrelated keys and the source itself byte-for-byte untouched.
    internal static void CompleteStagedCopy(string from, string stage)
    {
        if (!File.Exists(Path.Combine(from, Companion)) && !File.Exists(Path.Combine(from, PresentationCompanion))) return;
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
        if (!ResilientJsonStore.TryReadSchemaVersion(json, out int schema) ||
            schema is not (ReaderSchema or WriterSchema)) return json;
        using var parsed = JsonDocument.Parse(json);
        bool presentationOnly = IsEarlierPresentation(parsed.RootElement);
        if (!presentationOnly && (schema != ReaderSchema || parsed.RootElement.TryGetProperty(WriterKey, out _)))
            return json;
        var document = JsonNode.Parse(json)!.AsObject();
        var settings = document.Deserialize(SettingsJsonContext.Default.AppSettings);
        if (settings is null || !Inspect(json, settings).NeedsRecovery ||
            !RestoreMissing(source, settings, presentationOnly) || File.ReadAllText(source) != json) return json;
        var values = JsonSerializer.SerializeToNode(SettingsCompatibilityFields.Capture(settings), FullType)!.AsObject();
        foreach (var (name, value) in values)
            if (presentationOnly ? IsPresentationKey(name) : IsExtensionKey(name))
                document[name] = value?.DeepClone();
        if (!presentationOnly)
        {
            document["desktopAutoOrganizationEnabled"] = settings.LegacyPersonalDesktopEnabled;
            document[WriterKey] = WriterSchema;
        }
        return document.ToJsonString();
    }

    // A failure to retire the v22 compatibility record must keep the primary
    // at v24. Convert the already encoded snapshot instead of reading the
    // live graph again after the asynchronous mirror checks.
    internal static ArrayBufferWriter<byte> NativePayload(
        ArrayBufferWriter<byte> projected, SettingsCompatibilityFields fields)
    {
        var document = JsonNode.Parse(projected.WrittenSpan)!.AsObject();
        if (!document.Remove(WriterKey)) throw new InvalidDataException("Expected a projected settings snapshot.");
        document["schemaVersion"] = WriterSchema;
        document["desktopAutoOrganizationBaselineUtc"] = fields.DesktopAutoOrganizationBaselineUtc;
        var result = new ArrayBufferWriter<byte>(projected.WrittenCount);
        using var writer = new Utf8JsonWriter(result, new JsonWriterOptions { Indented = true });
        document.WriteTo(writer);
        writer.Flush();
        return result;
    }

    // A busy display mirror can be left alone only if the complete primary
    // already contains these exact five values. A legacy rewrite, missing
    // field or explicit reset still requires normal reconciliation.
    private static bool MatchesPrimary(string path, SettingsPresentationFields desired)
    {
        string primary = StoreMigrationPaths.Physical(path);
        ManagedPath.CheckTree(primary);
        using var stream = new FileStream(primary, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        using var document = JsonDocument.Parse(stream);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("schemaVersion", out var schema) || schema.ValueKind != JsonValueKind.Number ||
            !schema.TryGetInt32(out var version)) return false;
        bool current = root.TryGetProperty(WriterKey, out var marker)
            ? version == ReaderSchema && ReadWriterVersion(marker) == WriterSchema
            : version == WriterSchema;
        return current && root.TryGetProperty("searchOpenOnSingleClick", out _) &&
            root.TryGetProperty("searchPopupFollowPointer", out _) &&
            root.TryGetProperty("searchResultDensity", out _) &&
            root.TryGetProperty("searchSolidFollowOpacity", out _) &&
            root.TryGetProperty("widgetBackgroundImageTransparency", out _) &&
            root.Deserialize(PresentationType) == desired;
    }

    // Retire an obsolete extension BEFORE publishing a different consent.
    // An interrupted write must never leave a live, previously enabled
    // public-desktop switch beside a settings file that revoked it.
    internal sealed class Pending : IDisposable
    {
        private readonly List<(string Retired, string Name)> _retired = [];
        private bool _committed;
        private bool _priorComplete;
        internal bool CanProject { get; private set; } = true;
        private bool _writeFull = true;
        private bool _writePresentation = true;

        internal async Task PrepareMirrorsAsync(string path, SettingsCompatibilityFields fields)
        {
            var presentation = fields.PresentationOnly();
            try
            {
                _writePresentation = await PrepareMirrorAsync(path, PresentationCompanion, presentation,
                    PresentationType, SettingsPresentationFields.Defaults).ConfigureAwait(false);
            }
            catch (IOException ex) when (ex.HResult is unchecked((int)0x80070020) or unchecked((int)0x80070021))
            {
                if (!MatchesPrimary(path, presentation)) throw;
                _writePresentation = false;
            }

            try
            {
                _writeFull = await PrepareMirrorAsync(path, Companion, fields, FullType).ConfigureAwait(false);
            }
            catch (Exception ex) when (Unavailable(ex))
            {
                // v22 must not be allowed to rewrite the primary with stale
                // consent. Earlier v24 readers still need the display mirror.
                App.Log($"[Settings] Retaining native settings schema hr=0x{ex.HResult:X8}");
                CanProject = false;
                _writeFull = false;
            }
        }

        private async Task<bool> PrepareMirrorAsync<T>(string path, string name, T desired,
            JsonTypeInfo<T> type, T? omitted = null) where T : class
        {
            var previous = Read(path, name, type);
            if (desired.Equals(previous ?? omitted)) return false;
            if (previous is not null && !_priorComplete)
            {
                // After multiple legacy saves a mirror may be the only copy.
                // Fold both prior values in before retiring either mirror.
                string json = await File.ReadAllTextAsync(path).ConfigureAwait(false);
                string prior = CompleteForTransfer(path, json);
                if (prior != json)
                    await ResilientJsonStore.SaveAsync(path, prior).ConfigureAwait(false);
                _priorComplete = true;
            }
            if (Exists(path, name))
                _retired.Add((LocalStateFileOps.SetAside(Identify(path, name).File), name));
            return true;
        }

        internal async Task CompleteAsync(string path, SettingsCompatibilityFields? fields)
        {
            _committed = true;
            if (fields is not null && (_writeFull || _writePresentation))
                await MirrorAsync(path, fields, _writeFull, _writePresentation).ConfigureAwait(false);
        }

        public void Dispose()
        {
            foreach (var (retired, name) in _retired)
            {
                if (_committed) LocalStateFileOps.TryDelete(retired);
                else
                {
                    try { LocalStateFileOps.RestoreAside(retired, name); }
                    catch (Exception ex) when (Unavailable(ex))
                    {
                        App.Log($"[Settings] Extension rollback failed hr=0x{ex.HResult:X8}");
                    }
                }
            }
        }
    }

    internal static Task<Pending> PrepareAsync(string path, SettingsCompatibilityFields? fields) => Task.Run(async () =>
    {
        var pending = new Pending();
        // A fresh primary has no file identity. Old local mirrors are never
        // consulted for that profile, and are replaced after the first save.
        if (fields is null || ManagedPath.Attributes(path) is null) return pending;
        try
        {
            await pending.PrepareMirrorsAsync(path, fields).ConfigureAwait(false);
            return pending;
        }
        catch
        {
            pending.Dispose();
            throw;
        }
    });

    internal static Task MirrorAsync(string path, SettingsCompatibilityFields fields,
        bool writeFull = true, bool writePresentation = true) => Task.Run(() =>
    {
        if (writeFull) Mirror(path, Companion, fields, FullType);
        var presentation = fields.PresentationOnly();
        // When the full mirror could not be retired, an explicit default
        // here is needed to override its obsolete presentation on downgrade.
        if (writePresentation && (!writeFull || presentation != SettingsPresentationFields.Defaults ||
            File.Exists(Path.Combine(Path.GetDirectoryName(path)!, PresentationCompanion))))
            Mirror(path, PresentationCompanion, presentation, PresentationType);
    });

    private static void Mirror<T>(string path, string name, T fields, JsonTypeInfo<T> type) where T : class
    {
        try
        {
            if (fields.Equals(Read(path, name, type))) return;
            var (file, prefix) = Identify(path, name);
            var json = JsonSerializer.Serialize(fields, type);
            var protectedText = DpapiSecretProtector.ProtectUtf8ToBase64(prefix + json);
            if (protectedText.Length is 0 or > MaximumBytes) throw new InvalidDataException();
            LocalStateFileOps.WriteBytesAtomically(file, Encoding.ASCII.GetBytes(protectedText));
        }
        catch (Exception ex) when (Unavailable(ex))
        {
            // The primary has already committed. The mirror is optional.
            App.Log($"[Settings] Extension unavailable hr=0x{ex.HResult:X8}");
        }
    }

    private static bool Exists(string path, string name) =>
        ManagedPath.Attributes(Path.Combine(Path.GetDirectoryName(path)!, name)) is not null;

    private static T? Read<T>(string path, string name, JsonTypeInfo<T> type) where T : class
    {
        if (!Exists(path, name)) return null;
        var (file, prefix) = Identify(path, name);
        using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        if (stream.Length is 0 or > MaximumBytes) return null;
        using var reader = new StreamReader(stream, Encoding.ASCII);
        try
        {
            var decoded = DpapiSecretProtector.UnprotectBase64ToUtf8(reader.ReadToEnd());
            return decoded.StartsWith(prefix, StringComparison.Ordinal)
                ? JsonSerializer.Deserialize(decoded.AsSpan(prefix.Length), type) : null;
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
