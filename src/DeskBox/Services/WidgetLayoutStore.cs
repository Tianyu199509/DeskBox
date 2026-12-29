using System.Text.Json;
using System.Text.Json.Serialization;
using DeskBox.Models;
using DeskBox.Services;

namespace DeskBox.Core.Persistence;

[JsonSourceGenerationOptions(
    GenerationMode = JsonSourceGenerationMode.Metadata,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UseStringEnumConverter = true,
    WriteIndented = true)]
[JsonSerializable(typeof(LayeredPlacementBackup[]), TypeInfoPropertyName = "LayeredPlacements")]
[JsonSerializable(
    typeof(WidgetLayoutDocument),
    TypeInfoPropertyName = "WidgetLayoutDocument")]
[JsonSerializable(
    typeof(WidgetLayoutSettingsSlice),
    TypeInfoPropertyName = "WidgetLayoutSettingsSlice")]
internal sealed partial class WidgetLayoutJsonContext : JsonSerializerContext
{
}

/// <summary>
/// Serialized shape of widget-layout.json. The envelope carries its own
/// schema counter — independent of the settings schema, so future
/// device-domain migrations register against this file rather than the
/// settings pipeline — while the payload stays the typed slice so a new
/// member joins the file automatically.
/// </summary>
internal sealed class WidgetLayoutDocument
{
    [JsonIgnore]
    internal bool PredatesAdaptiveLayout { get; set; }

    public int SchemaVersion { get; set; } = WidgetLayoutStore.CurrentSchemaVersion;

    // required, not defaulted: a document without a `layout` key must fail
    // deserialization and take the quarantine path, never pass as a valid
    // empty layout that would strip the surviving settings keys.
    public required WidgetLayoutSettingsSlice Layout { get; set; }
}

/// <summary>
/// Outcome of <see cref="WidgetLayoutStore.LoadAsync"/>: the authoritative
/// slice to copy into AppSettings.WidgetLayout, plus the authority flag that
/// decides whether settings.json stops carrying the layout keys.
/// </summary>
public sealed class WidgetLayoutLoadResult
{
    public required WidgetLayoutSettingsSlice Data { get; init; }

    /// <inheritdoc cref="WidgetLayoutStore.IsAuthoritative"/>
    public required bool Authoritative { get; init; }

    /// <summary>A temporary fallback is available for display only. Reload before editing.</summary>
    internal bool ReadIncomplete { get; init; }

    /// <summary>
    /// File data needed structural fix-ups (null-filled collections, a stale
    /// schema stamp) — the caller should persist once it finishes adopting.
    /// </summary>
    public bool NeedsPersist { get; init; }
}

/// <summary>
/// Device-domain store for the widget layout (<see cref="WidgetLayoutSettingsSlice"/>):
/// widget configs, groups, per-topology layouts, deletion tombstones and
/// group-navigation defaults. This is device-layer data — machine-local and
/// deliberately outside every sync projection. Owns widget-layout.json beside
/// settings.json and adopts the legacy settings keys on first load,
/// fail-closed: settings.json keeps carrying those keys until this store
/// reports <see cref="IsAuthoritative"/>, so an interrupted migration loses
/// nothing and the next launch retries.
/// </summary>
public sealed partial class WidgetLayoutStore
{
    internal const int CurrentSchemaVersion = 3;

    private readonly string _layoutPath;
    private int _loadedSchemaVersion = CurrentSchemaVersion;
    private bool _readIncomplete;

    public WidgetLayoutStore(string? layoutPath = null)
    {
        _layoutPath = layoutPath ?? Path.Combine(
            DeskBoxDataPathService.Current.DataDirectory,
            "widget-layout.json");
    }

    /// <summary>
    /// True once widget-layout.json is the durable home of the layout — the
    /// file loaded this session, or the adoption write succeeded. While false
    /// the settings writer must keep emitting the layout keys into
    /// settings.json (on disk and on save) so the data survives to a retry.
    /// </summary>
    public bool IsAuthoritative { get; private set; }

    /// <summary>
    /// Writing a partial read could overwrite a newer primary with its backup.
    /// A future schema also stays read-only to preserve its unknown fields.
    /// </summary>
    internal bool CanWrite => !_readIncomplete && _loadedSchemaVersion <= CurrentSchemaVersion;

    /// <summary>The schema version stamped on the loaded file, for diagnostics.</summary>
    internal int LoadedSchemaVersion => _loadedSchemaVersion;

    /// <summary>
    /// Structural validation shared by every reader of widget-layout.json.
    /// Fail closed on "parses but is not a layout document": `null`, `{}`
    /// or `{"layout":null}` must not be adopted as an authoritative empty
    /// layout — that would empty the desktop and strip the surviving
    /// settings keys on the next save. Throwing routes the file through
    /// the same quarantine/backup path as torn JSON.
    /// </summary>
    internal static WidgetLayoutDocument ParseLayoutDocument(string json)
    {
        try
        {
            WidgetLayoutDocument? document = JsonSerializer.Deserialize(
                json,
                WidgetLayoutJsonContext.Default.WidgetLayoutDocument);
            if (document?.Layout is { })
            {
                // Older writers omit the preference entirely. An explicit false
                // in a modern document must never be interpreted as a rollback.
                document.PredatesAdaptiveLayout = !document.Layout.AdaptiveDisplayLayout &&
                    !json.Contains("\"adaptiveDisplayLayout\"", StringComparison.OrdinalIgnoreCase);
                return document;
            }

            if (ResilientJsonStore.TryReadSchemaVersion(json, out int emptyRawSchemaVersion) &&
                emptyRawSchemaVersion > CurrentSchemaVersion)
            {
                return new WidgetLayoutDocument
                {
                    SchemaVersion = emptyRawSchemaVersion,
                    Layout = new WidgetLayoutSettingsSlice()
                };
            }

            throw new InvalidDataException("widget-layout.json is structurally empty.");
        }
        catch (JsonException) when (
            ResilientJsonStore.TryReadSchemaVersion(json, out int rawSchemaVersion) &&
            rawSchemaVersion > CurrentSchemaVersion)
        {
            // A future build may add new enum values (e.g. a new WidgetKind).
            // Return a read-only placeholder stamped with the future schemaVersion
            // so ResilientJsonStore never quarantines or overwrites the user's file.
            return new WidgetLayoutDocument
            {
                SchemaVersion = rawSchemaVersion,
                Layout = new WidgetLayoutSettingsSlice()
            };
        }
    }

    /// <summary>
    /// settings.json wire names owned by this store — the facade keys that
    /// stop being written once the store is authoritative. Derived from the
    /// slice's own serialization so a new member joins the strip set
    /// automatically; the ownership contract tests pin the exact set.
    /// </summary>
    internal static IReadOnlySet<string> SettingsWireKeys { get; } =
        JsonSerializer.SerializeToNode(
                new WidgetLayoutSettingsSlice(),
                WidgetLayoutJsonContext.Default.WidgetLayoutSettingsSlice)!
            .AsObject()
            .Select(pair => pair.Key)
            .ToHashSet(StringComparer.Ordinal);

    /// <summary>
    /// Loads the durable store. When widget-layout.json exists it wins — any
    /// legacy keys still inside settings.json are stale by definition. When
    /// it does not, the legacy seed is adopted and written BEFORE the caller
    /// may strip the settings keys, so the layout survives every crash window
    /// of the migration itself.
    /// </summary>
    public async Task<WidgetLayoutLoadResult> LoadAsync(
        WidgetLayoutSettingsSlice legacySeed,
        bool allowRollbackQuarantineRecovery = false)
    {
        ArgumentNullException.ThrowIfNull(legacySeed);

        // ResilientJsonStore owns the corruption protocol: an unreadable
        // primary is quarantined as .corrupt-<timestamp>, the .bak backup is
        // tried next and restored as primary, and only a total miss falls
        // through — the same protection settings.json gave these fields.
        ResilientJsonLoadResult<WidgetLayoutDocument> result =
            await ResilientJsonStore.LoadWithResultAsync(
                _layoutPath,
                static json => ParseLayoutDocument(json),
                static () => new WidgetLayoutDocument { Layout = new WidgetLayoutSettingsSlice() },
                "WidgetLayout");

        _readIncomplete = result.ReadIncomplete;
        if (_readIncomplete)
        {
            // Never run adoption or rollback recovery on a backup seen while
            // the current file is inaccessible, even if it looks like v1.
            IsAuthoritative = false;
            var fallback = result.Source == ResilientJsonLoadSource.Backup ? result.Value.Layout : legacySeed;
            if (result.Source == ResilientJsonLoadSource.Backup) NormalizeStructure(fallback);
            return new WidgetLayoutLoadResult
            {
                Data = fallback,
                Authoritative = false,
                ReadIncomplete = true
            };
        }

        if (result.Source is ResilientJsonLoadSource.Primary or ResilientJsonLoadSource.Backup)
        {
            WidgetLayoutSettingsSlice layout = result.Value.Layout ?? new WidgetLayoutSettingsSlice();
            // If v1.5.9 ran a second time after quarantining a 1.6.x layout,
            // Launch 2 wrote an empty schemaVersion=1 widget-layout.json.
            // Recover the single newest post-1.6.0 quarantine once and consume it.
            if (allowRollbackQuarantineRecovery &&
                result.Value.SchemaVersion == 1 &&
                !HasRecoverableLayoutState(layout) &&
                !HasRecoverableLayoutState(legacySeed) &&
                TryRecoverValidQuarantinedLayout(
                    _layoutPath,
                    out WidgetLayoutDocument? rollbackRecoveredDoc,
                    out string? rollbackQuarantinePath) &&
                rollbackRecoveredDoc is not null)
            {
                WidgetLayoutSettingsSlice recoveredLayout = rollbackRecoveredDoc.Layout ?? new WidgetLayoutSettingsSlice();
                _loadedSchemaVersion = rollbackRecoveredDoc.SchemaVersion;
                bool normalized = NormalizeStructure(recoveredLayout);
                IsAuthoritative = await TrySaveSeedAsync(recoveredLayout);
                if (IsAuthoritative)
                {
                    TryDeleteConsumedQuarantineFile(rollbackQuarantinePath);
                }

                return new WidgetLayoutLoadResult
                {
                    Data = recoveredLayout,
                    Authoritative = IsAuthoritative,
                    NeedsPersist = normalized || rollbackRecoveredDoc.SchemaVersion < CurrentSchemaVersion
                };
            }

            _loadedSchemaVersion = result.Value.SchemaVersion;
            IsAuthoritative = true;
            bool normalizedLayout = NormalizeStructure(layout);
            if (result.Source == ResilientJsonLoadSource.Primary && CanWrite &&
                result.Value.PredatesAdaptiveLayout && _loadedSchemaVersion == CurrentSchemaVersion)
                normalizedLayout |= await TryRestoreLayeredPlacementsAsync(layout);
            return new WidgetLayoutLoadResult
            {
                Data = layout,
                Authoritative = true,
                // An older stamp is lifted to current on the next save; a
                // NEWER one is left alone entirely (see CanWrite).
                NeedsPersist = normalizedLayout ||
                               result.Value.SchemaVersion < CurrentSchemaVersion
            };
        }

        if (result.Source is ResilientJsonLoadSource.DefaultAfterFailure)
        {
            // The primary was unreadable AND the backup could not recover; the
            // corrupt file was quarantined as .corrupt-<timestamp>. Writing a
            // fresh file now could stamp a stripped/empty slice over the only
            // forensic copy. Stay non-authoritative: the caller keeps routing
            // layout through the settings keys, and once the quarantine file
            // is removed the DefaultMissing path below adopts again.
            return new WidgetLayoutLoadResult
            {
                Data = legacySeed,
                Authoritative = false
            };
        }

        // DefaultMissing: before adopting an empty seed on a verified 1.6.0+
        // profile, recover the single newest post-1.6.0 quarantine once (#1258)
        // and consume it so deleted widgets can never resurrect weeks later.
        if (allowRollbackQuarantineRecovery &&
            !HasRecoverableLayoutState(legacySeed) &&
            TryRecoverValidQuarantinedLayout(
                _layoutPath,
                out WidgetLayoutDocument? recoveredDoc,
                out string? consumedQuarantinePath) &&
            recoveredDoc is not null)
        {
            WidgetLayoutSettingsSlice recoveredLayout = recoveredDoc.Layout ?? new WidgetLayoutSettingsSlice();
            _loadedSchemaVersion = recoveredDoc.SchemaVersion;
            bool normalized = NormalizeStructure(recoveredLayout);
            IsAuthoritative = await TrySaveSeedAsync(recoveredLayout);
            if (IsAuthoritative)
            {
                TryDeleteConsumedQuarantineFile(consumedQuarantinePath);
            }

            return new WidgetLayoutLoadResult
            {
                Data = recoveredLayout,
                Authoritative = IsAuthoritative,
                NeedsPersist = normalized || recoveredDoc.SchemaVersion < CurrentSchemaVersion
            };
        }

        // DefaultMissing: no layout file — adopt the (already migrated and
        // normalized) legacy slice as the initial document.
        IsAuthoritative = await TrySaveSeedAsync(legacySeed);
        return new WidgetLayoutLoadResult
        {
            Data = legacySeed,
            Authoritative = IsAuthoritative
        };
    }

    private static bool HasRecoverableLayoutState(WidgetLayoutSettingsSlice? layout) =>
        layout is not null &&
        ((layout.Widgets?.Count ?? 0) > 0 || (layout.WidgetGroups?.Count ?? 0) > 0);

    private static void TryDeleteConsumedQuarantineFile(string? quarantinePath)
    {
        if (string.IsNullOrEmpty(quarantinePath))
        {
            return;
        }

        try
        {
            File.Delete(quarantinePath);
        }
        catch
        {
        }
    }

    private static bool TryRecoverValidQuarantinedLayout(
        string layoutPath,
        out WidgetLayoutDocument? recovered,
        out string? matchedPath)
    {
        recovered = null;
        matchedPath = null;
        try
        {
            string? directory = Path.GetDirectoryName(layoutPath);
            string fileName = Path.GetFileName(layoutPath);
            if (string.IsNullOrEmpty(directory) || !Directory.Exists(directory))
            {
                return false;
            }

            string[] candidates = Directory.GetFiles(directory, $"{fileName}.corrupt-*");
            if (candidates.Length == 0)
            {
                return false;
            }

            Array.Sort(candidates, static (a, b) => string.CompareOrdinal(b, a));
            // Inspect ONLY the single newest quarantine candidate: never reach
            // past a newer genuinely torn file into older historical quarantines.
            string newestCandidate = candidates[0];
            string raw = File.ReadAllText(newestCandidate);
            WidgetLayoutDocument parsed = ParseLayoutDocument(raw);
            if (parsed.SchemaVersion >= 2 &&
                parsed.SchemaVersion <= CurrentSchemaVersion &&
                HasRecoverableLayoutState(parsed.Layout))
            {
                App.Log($"[WidgetLayout] Recovered valid quarantined layout from '{Path.GetFileName(newestCandidate)}'");
                recovered = parsed;
                matchedPath = newestCandidate;
                return true;
            }
        }
        catch
        {
        }

        return false;
    }

    /// <summary>
    /// Persists via <see cref="ResilientJsonStore"/> using the caller's
    /// temp-file writer. The writer is supplied by SettingsService so the
    /// slice serializes under the same lock that gives settings.json its
    /// coherent-snapshot contract — one save commits one consistent pair of
    /// files.
    /// </summary>
    public Task SaveAsync(Func<string, Task> writeTempFileAsync) =>
        CanWrite
            ? ResilientJsonStore.SaveAsync(_layoutPath, writeTempFileAsync)
            : Task.FromException(new InvalidOperationException("The widget layout is read-only."));

    /// <summary>
    /// Same load-bearing semantics as <c>SettingsService.SaveCheckedAsync</c>:
    /// a silent failure must never let a caller treat the layout file as
    /// durable when no commit happened.
    /// </summary>
    public async Task<bool> SaveCheckedAsync(Func<string, Task> writeTempFileAsync)
    {
        if (!CanWrite)
        {
            App.Log(_readIncomplete
                ? "[WidgetLayout] Reload the complete layout before saving."
                : $"[WidgetLayout] Refusing to overwrite a schema " +
                $"{_loadedSchemaVersion} file (this build understands " +
                $"{CurrentSchemaVersion}); leaving it pristine.");
            // Honest answer: nothing was committed, so the caller must not
            // treat the in-memory slice as durable.
            return false;
        }

        bool primaryExistedBeforeCommit = File.Exists(_layoutPath);
        try
        {
            await SaveAsync(writeTempFileAsync);
            _primaryExistedBeforeLastCommit = primaryExistedBeforeCommit;
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            App.Log($"[WidgetLayout] Save failed: {ex}");
            return false;
        }
    }

    /// <summary>
    /// Undoes this store's most recent commit so a composite save that
    /// failed on its second file leaves no half-persisted pair: the
    /// durable layout returns to exactly its pre-commit bytes.
    /// </summary>
    internal void RevertLastCommit()
    {
        if (_primaryExistedBeforeLastCommit is not { } hadPrimary)
        {
            return;
        }

        ResilientJsonStore.RevertLastCommit(_layoutPath, hadPrimary);
        _primaryExistedBeforeLastCommit = null;
    }

    private bool? _primaryExistedBeforeLastCommit;

    private Task<bool> TrySaveSeedAsync(WidgetLayoutSettingsSlice seed) =>
        SaveCheckedAsync(tempPath => WriteSeedTempFileAsync(tempPath, seed));

    private static async Task WriteSeedTempFileAsync(string tempPath, WidgetLayoutSettingsSlice seed)
    {
        await using var stream = new FileStream(
            tempPath, FileMode.Create, FileAccess.Write, FileShare.None);
        await JsonSerializer.SerializeAsync(
            stream,
            new WidgetLayoutDocument { Layout = seed },
            WidgetLayoutJsonContext.Default.WidgetLayoutDocument);
        stream.Flush(flushToDisk: true);
    }

    /// <summary>
    /// Structural fix-ups only: explicit JSON nulls on collection members are
    /// lifted back to the slice's non-null contract so downstream normalizers
    /// never see them. Semantic defaults (styles, tombstone pruning) stay in
    /// the SettingsService normalize passes, which run on the adopted data.
    /// </summary>
    private static bool NormalizeStructure(WidgetLayoutSettingsSlice layout)
    {
        bool changed = false;
        if (layout.FeatureWidgetEnabledStates is null)
        {
            layout.FeatureWidgetEnabledStates = [];
            changed = true;
        }
        if (layout.Widgets is null)
        {
            layout.Widgets = [];
            changed = true;
        }
        if (layout.WidgetGroups is null)
        {
            layout.WidgetGroups = [];
            changed = true;
        }
        if (layout.WidgetTopologyLayouts is null)
        {
            layout.WidgetTopologyLayouts = [];
            changed = true;
        }
        if (layout.DeletedWidgetIds is null)
        {
            layout.DeletedWidgetIds = [];
            changed = true;
        }
        return changed;
    }
}
