using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using DeskBox.Models;

namespace DeskBox.Services;

// Independent write authorities. Treat a consent switch, its scope and the
// time from which it is effective as one indivisible choice.
internal readonly record struct SettingsHostPreferences(
    [property: JsonRequired] bool SyncShortcuts,
    [property: JsonRequired] string ExportRoot,
    [property: JsonRequired] RecordingChoice Recording,
    [property: JsonRequired] bool BackupHistory,
    [property: JsonRequired] DesktopChoice Desktop,
    [property: JsonRequired] ShortcutChoice Shortcut)
{
    internal static SettingsHostPreferences Read(AppSettings settings)
    {
        var file = settings.FileWidget;
        var clipboard = settings.Clipboard;
        var desktop = settings.DesktopOrganization;
        return new(file.SyncMappedWidgetShortcuts, file.CustomWidgetExportRootPath ?? "",
            new(clipboard.ClipboardRecordingEnabled, clipboard.ClipboardRecordingPinnedByUser,
                clipboard.ClipboardStandaloneRecordingAllowed),
            clipboard.ClipboardIncludeInAutomaticBackup,
            new(desktop.DesktopAutoOrganizationEnabled, desktop.DesktopAutoOrganizePersonal,
                desktop.DesktopAutoOrganizePublicShortcuts, desktop.DesktopAutoOrganizationBaselineUtc,
                desktop.DesktopPublicShortcutsBaselineUtc),
            new(desktop.DesktopShortcutAutoUpdateEnabled, desktop.DesktopShortcutAutoUpdateBaselineUtc));
    }
}

internal readonly record struct RecordingChoice(
    [property: JsonRequired] bool Enabled,
    [property: JsonRequired] bool Pinned,
    [property: JsonRequired] bool Standalone);

internal readonly record struct DesktopChoice(
    [property: JsonRequired] bool Enabled,
    [property: JsonRequired] bool Personal,
    [property: JsonRequired] bool Public,
    [property: JsonRequired] DateTimeOffset? PersonalFrom,
    [property: JsonRequired] DateTimeOffset? PublicFrom);

internal readonly record struct ShortcutChoice(
    [property: JsonRequired] bool Enabled,
    [property: JsonRequired] DateTimeOffset? From);

// Resident changes are independent of the last accepted host transaction.
// Compare local edits per group, so a locally resumed and then paused
// recorder cannot be restarted by retrying an undelivered settings edit.
internal readonly record struct HostPreferenceVersions(
    [property: JsonRequired] long Sync,
    [property: JsonRequired] long Export,
    [property: JsonRequired] long Recording,
    [property: JsonRequired] long Backup,
    [property: JsonRequired] long Desktop,
    [property: JsonRequired] long Shortcut)
{
    internal HostPreferenceVersions Observe(SettingsHostPreferences before, SettingsHostPreferences after) =>
        new(before.SyncShortcuts == after.SyncShortcuts ? Sync : Sync + 1,
            before.ExportRoot == after.ExportRoot ? Export : Export + 1,
            before.Recording == after.Recording ? Recording : Recording + 1,
            before.BackupHistory == after.BackupHistory ? Backup : Backup + 1,
            before.Desktop == after.Desktop ? Desktop : Desktop + 1,
            before.Shortcut == after.Shortcut ? Shortcut : Shortcut + 1);
}

internal readonly record struct HostPreferenceStatus(
    [property: JsonRequired] HostPreferenceVersions Versions,
    [property: JsonRequired] SettingsHostPreferences Choices);

// A revision exists only for the lifetime of the resident writer. The host
// learns it from the boot snapshot, then proposes a fresh revision on each
// protected write. Even a full return to the original values changes it.
internal readonly record struct HostPreferenceCommit(Guid Previous, Guid Next)
{
    private const string RevisionKey = "hostPreferenceRevision";
    internal const string VersionsKey = "hostPreferenceVersions";
    private const string Protocol = "preferences-v2";
    internal const string Status = Protocol + "?";

    internal static string IncludeRevision(string snapshot, Guid revision, HostPreferenceVersions versions)
    {
        var root = JsonNode.Parse(snapshot)!.AsObject();
        root[RevisionKey] = revision.ToString("N");
        root[VersionsKey] = JsonSerializer.SerializeToNode(versions, SettingsJsonContext.Default.HostPreferenceVersions);
        return root.ToJsonString();
    }

    internal static (Guid, HostPreferenceVersions) ReadRevision(string snapshot)
    {
        using var doc = JsonDocument.Parse(snapshot);
        if (!doc.RootElement.TryGetProperty(RevisionKey, out var value) ||
            value.ValueKind != JsonValueKind.String || !Guid.TryParseExact(value.GetString(), "N", out var id) ||
            !doc.RootElement.TryGetProperty(VersionsKey, out var versions)) return default;
        try { return (id, versions.Deserialize(SettingsJsonContext.Default.HostPreferenceVersions)); }
        catch (JsonException) { return default; }
    }

    // A legacy reader expects JSON after the numeric echo id. A versioned
    // frame must fail closed there, never look like a normal snapshot.
    internal string Frame(string json) => $"{Protocol}\n{Previous:N}\n{Next:N}\n{json}";

    internal static bool TryUnwrap(ref string body, out HostPreferenceCommit? commit)
    {
        commit = null;
        if (!body.StartsWith(Protocol, StringComparison.Ordinal)) return true;
        string[] parts = body.Split('\n', 4);
        if (parts.Length != 4 || parts[0] != Protocol ||
            !Guid.TryParseExact(parts[1], "N", out var previous) || previous == Guid.Empty ||
            !Guid.TryParseExact(parts[2], "N", out var next) || next == Guid.Empty || previous == next)
            return false;
        commit = new(previous, next);
        body = parts[3];
        return true;
    }

    internal static string Describe(long commitId, Guid revision, HostPreferenceStatus live) =>
        $"{commitId}\n{Protocol}\n{revision:N}\n" +
        SettingsIpcPayload.Encode(live, SettingsJsonContext.Default.HostPreferenceStatus);

    internal static bool TryReadStatus(long commitId, string? response, out Guid revision, out HostPreferenceStatus live)
    {
        revision = default;
        live = default;
        string[]? parts = response?.Split('\n', 4);
        if (parts is not { Length: 4 } || parts[0] != commitId.ToString() || parts[1] != Protocol ||
            !Guid.TryParseExact(parts[2], "N", out revision) || revision == Guid.Empty) return false;
        try
        {
            if (SettingsIpcPayload.DecodeStruct(parts[3], SettingsJsonContext.Default.HostPreferenceStatus)
                is not { Choices.ExportRoot: not null } status) return false;
            live = status;
            return true;
        }
        catch (JsonException) { return false; }
    }
}

// Carry the editor's last acknowledged values alongside the usual snapshot
// only on an actual change. No new settings.json keys or migrations. Legacy
// snapshots and previews have no authority over these settings.
internal sealed record SettingsHostEdits(SettingsHostPreferences Before, SettingsHostPreferences After,
    HostPreferenceVersions? Versions = null)
{
    private const string Marker = "hostPreferenceBase";

    internal bool ChangesExport => Before.ExportRoot != After.ExportRoot;

    // A resident can change a preference twice before the first request
    // reaches its writer. Equality of the final value cannot authorize
    // that stale request. Only groups edited by the host need a match.
    internal bool HasCurrentOrigins(HostPreferenceVersions current) =>
        Versions is { } known &&
        (Before.SyncShortcuts == After.SyncShortcuts || known.Sync == current.Sync) &&
        (!ChangesExport || known.Export == current.Export) &&
        (Before.Recording == After.Recording || known.Recording == current.Recording) &&
        (Before.BackupHistory == After.BackupHistory || known.Backup == current.Backup) &&
        (Before.Desktop == After.Desktop || known.Desktop == current.Desktop) &&
        (Before.Shortcut == After.Shortcut || known.Shortcut == current.Shortcut);

    // A receipt can confirm only the groups this request actually edited.
    // If the user first touched another group while waiting, a concurrent
    // resident edit of that group has no known ordering relative to the
    // draft. Leave a disagreeing draft pending for explicit reconciliation.
    internal bool CanRebaseDraft(SettingsHostPreferences draft, HostPreferenceStatus observed)
    {
        if (Versions is not { } known) return false;
        var current = observed.Versions;
        var live = observed.Choices;
        static bool Compatible<T>(T before, T sent, T next, T durable) where T : IEquatable<T> =>
            !before.Equals(sent) || sent.Equals(next) || next.Equals(durable);
        return (known.Sync == current.Sync ||
                Compatible(Before.SyncShortcuts, After.SyncShortcuts, draft.SyncShortcuts, live.SyncShortcuts)) &&
               (known.Export == current.Export ||
                Compatible(Before.ExportRoot, After.ExportRoot, draft.ExportRoot, live.ExportRoot)) &&
               (known.Recording == current.Recording ||
                Compatible(Before.Recording, After.Recording, draft.Recording, live.Recording)) &&
               (known.Backup == current.Backup ||
                Compatible(Before.BackupHistory, After.BackupHistory, draft.BackupHistory, live.BackupHistory)) &&
               (known.Desktop == current.Desktop ||
                Compatible(Before.Desktop, After.Desktop, draft.Desktop, live.Desktop)) &&
               (known.Shortcut == current.Shortcut ||
                Compatible(Before.Shortcut, After.Shortcut, draft.Shortcut, live.Shortcut));
    }

    // A refused attempt normally leaves the previous baseline intact.
    // Returning a changed control to its original value is a second
    // explicit edit, though. Keep that intent if the resident value was
    // changed independently while the first request was outstanding.
    internal SettingsHostPreferences BaselineAfterRefusal(SettingsHostPreferences draft,
        HostPreferenceVersions known, HostPreferenceVersions current) =>
        new(Origin(Before.SyncShortcuts, After.SyncShortcuts, draft.SyncShortcuts, known.Sync != current.Sync),
            Origin(Before.ExportRoot, After.ExportRoot, draft.ExportRoot, known.Export != current.Export),
            Origin(Before.Recording, After.Recording, draft.Recording, known.Recording != current.Recording),
            Origin(Before.BackupHistory, After.BackupHistory, draft.BackupHistory, known.Backup != current.Backup),
            Origin(Before.Desktop, After.Desktop, draft.Desktop, known.Desktop != current.Desktop),
            Origin(Before.Shortcut, After.Shortcut, draft.Shortcut, known.Shortcut != current.Shortcut));

    private static T Origin<T>(T before, T attempted, T draft, bool residentChanged) where T : IEquatable<T>
    {
        if (before.Equals(draft)) return attempted;
        // An untouched attempt has been superseded in this group. Mirror
        // its resident choice while retaining later edits to other groups.
        return residentChanged && attempted.Equals(draft) ? draft : before;
    }

    internal string Attach(string json)
    {
        var root = JsonNode.Parse(json)!.AsObject();
        root[Marker] = JsonSerializer.SerializeToNode(Before, SettingsJsonContext.Default.SettingsHostPreferences);
        if (Versions is { } versions)
            root[HostPreferenceCommit.VersionsKey] = JsonSerializer.SerializeToNode(versions,
                SettingsJsonContext.Default.HostPreferenceVersions);
        return root.ToJsonString();
    }

    internal static bool TryRead(string json, AppSettings parsed, out SettingsHostEdits? edits)
    {
        edits = null;
        if (!json.Contains(Marker, StringComparison.Ordinal)) return true;
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (!root.TryGetProperty(Marker, out var previous)) return true;
        if (parsed.SchemaVersion != SettingsMigrationPipeline.CurrentSchemaVersion ||
            root.TryGetProperty(SettingsFileCompatibility.WriterKey, out _) ||
            previous.ValueKind != JsonValueKind.Object || !CompleteGraph(root))
            return false;

        try
        {
            var before = previous.Deserialize(SettingsJsonContext.Default.SettingsHostPreferences);
            if (before.ExportRoot is null) return false;
            HostPreferenceVersions? versions = root.TryGetProperty(HostPreferenceCommit.VersionsKey, out var stamp)
                ? stamp.Deserialize(SettingsJsonContext.Default.HostPreferenceVersions) : null;
            edits = new(before, SettingsHostPreferences.Read(parsed), versions);
            return true;
        }
        catch (JsonException) { return false; }
    }

    // The two opt-in clipboard fields are omitted when false. All other
    // values must be present, including null cutoffs, so a partial document
    // never silently requests the DTO's defaults.
    private static bool CompleteGraph(JsonElement root) =>
        root.TryGetProperty("syncMappedWidgetShortcuts", out _) &&
        root.TryGetProperty("customWidgetExportRootPath", out var path) && path.ValueKind == JsonValueKind.String &&
        root.TryGetProperty("clipboardRecordingEnabled", out _) &&
        root.TryGetProperty("clipboardRecordingPinnedByUser", out _) &&
        root.TryGetProperty("desktopAutoOrganizationMasterEnabled", out _) &&
        root.TryGetProperty("desktopAutoOrganizePersonal", out _) &&
        root.TryGetProperty("desktopAutoOrganizePublicShortcuts", out _) &&
        root.TryGetProperty("desktopAutoOrganizationBaselineUtc", out _) &&
        root.TryGetProperty("desktopPublicShortcutsBaselineUtc", out _) &&
        root.TryGetProperty("desktopShortcutAutoUpdateEnabled", out _) &&
        root.TryGetProperty("desktopShortcutAutoUpdateBaselineUtc", out _);

    internal bool Matches(SettingsHostPreferences live)
    {
        // Refuse a conflicting edit to the same path or consent group. Booleans always
        // equal either the previous value or the new value when changed.
        return Compatible(live.ExportRoot, Before.ExportRoot, After.ExportRoot) &&
               Compatible(live.Recording, Before.Recording, After.Recording) &&
               Compatible(live.Desktop, Before.Desktop, After.Desktop) &&
               Compatible(live.Shortcut, Before.Shortcut, After.Shortcut);

        static bool Compatible<T>(T live, T before, T after) where T : IEquatable<T> =>
            before.Equals(after) || live.Equals(before) || live.Equals(after);
    }

    internal static void PreserveCurrentChoices(
        SettingsHostPreferences live, AppSettings candidate, SettingsHostEdits? edits,
        HostPreferenceStatus? staged, HostPreferenceVersions current = default)
    {
        // Before writing, copy the choices the host did not edit. After
        // writing, copy only newer changes made in the main process while
        // waiting for disk, including an explicit return to the original
        // value. Keep writer normalizations (e.g. disabling a deleted rule's
        // last target) in both the file and the live graph.
        var start = staged?.Choices ?? edits?.Before ?? live;
        var end = staged.HasValue ? live : edits?.After ?? live;
        var origin = staged?.Versions ?? default;
        bool TakeLive<T>(T a, T b, bool edited) where T : IEquatable<T> =>
            staged.HasValue ? edited || !a.Equals(b) : a.Equals(b);
        if (TakeLive(start.SyncShortcuts, end.SyncShortcuts, origin.Sync != current.Sync))
            candidate.FileWidget.SyncMappedWidgetShortcuts = live.SyncShortcuts;
        if (TakeLive(start.ExportRoot, end.ExportRoot, origin.Export != current.Export))
            candidate.FileWidget.CustomWidgetExportRootPath = live.ExportRoot;
        if (TakeLive(start.Recording, end.Recording, origin.Recording != current.Recording))
        {
            candidate.Clipboard.ClipboardRecordingEnabled = live.Recording.Enabled;
            candidate.Clipboard.ClipboardRecordingPinnedByUser = live.Recording.Pinned;
            candidate.Clipboard.ClipboardStandaloneRecordingAllowed = live.Recording.Standalone;
        }
        if (TakeLive(start.BackupHistory, end.BackupHistory, origin.Backup != current.Backup))
            candidate.Clipboard.ClipboardIncludeInAutomaticBackup = live.BackupHistory;
        var desktop = candidate.DesktopOrganization;
        if (TakeLive(start.Desktop, end.Desktop, origin.Desktop != current.Desktop))
        {
            desktop.DesktopAutoOrganizationEnabled = live.Desktop.Enabled;
            desktop.DesktopAutoOrganizePersonal = live.Desktop.Personal;
            desktop.DesktopAutoOrganizePublicShortcuts = live.Desktop.Public;
            desktop.DesktopAutoOrganizationBaselineUtc = live.Desktop.PersonalFrom;
            desktop.DesktopPublicShortcutsBaselineUtc = live.Desktop.PublicFrom;
        }
        if (TakeLive(start.Shortcut, end.Shortcut, origin.Shortcut != current.Shortcut))
        {
            desktop.DesktopShortcutAutoUpdateEnabled = live.Shortcut.Enabled;
            desktop.DesktopShortcutAutoUpdateBaselineUtc = live.Shortcut.From;
        }
    }
}
