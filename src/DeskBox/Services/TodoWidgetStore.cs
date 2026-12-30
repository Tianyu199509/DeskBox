using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using DeskBox.Models;

namespace DeskBox.Services;

[JsonSourceGenerationOptions(
    GenerationMode = JsonSourceGenerationMode.Metadata,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UseStringEnumConverter = true,
    DefaultBufferSize = 65536,
    WriteIndented = true)]
[JsonSerializable(
    typeof(TodoWidgetData),
    TypeInfoPropertyName = "StoreData")]
[JsonSerializable(
    typeof(TodoItem),
    TypeInfoPropertyName = "TodoItem")]
[JsonSerializable(typeof(TodoNoteOrigins), TypeInfoPropertyName = "NoteOrigins")]
internal sealed partial class TodoJsonContext : JsonSerializerContext
{
}

public sealed partial class TodoWidgetStore
{
    private readonly record struct FileStamp(DateTime LastWriteTimeUtc, long Length);
    private sealed record CachedTodoStoreSnapshot(
        FileStamp Primary,
        FileStamp? Origins,
        TodoWidgetData Snapshot,
        bool HasFutureSchema,
        bool EditingReady);

    // Multiple readers and editors can construct independent stores. Serialize
    // the primary commit, companion maintenance and cache publication together.
    // Bounded stripes avoid retaining paths from temporary backup/staging roots.
    private static readonly SemaphoreSlim[] s_storeGates =
        Enumerable.Range(0, 32).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    private static int GateIndex(string storePath) =>
        (int)((uint)StringComparer.OrdinalIgnoreCase.GetHashCode(
            NormalizeStoreCacheKey(storePath)) % (uint)s_storeGates.Length);

    private static SemaphoreSlim GateFor(string storePath) => s_storeGates[GateIndex(storePath)];

    private static readonly object s_snapshotCacheLock = new();
    private static readonly Dictionary<string, CachedTodoStoreSnapshot> s_snapshotCache =
        new(StringComparer.OrdinalIgnoreCase);

    private readonly string _storePath;
    private readonly string _widgetId;

    public static event Action<string, string>? StoreChanged;

    public TodoWidgetStore(string widgetId)
        : this(
            Path.Combine(
                DeskBoxDataPathService.Current.DataDirectory,
                "widgets"),
            widgetId)
    {
    }

    internal TodoWidgetStore(string widgetsDataRoot, string widgetId)
    {
        if (string.IsNullOrWhiteSpace(widgetId))
        {
            throw new ArgumentException("Widget id cannot be empty.", nameof(widgetId));
        }

        string safeWidgetId = SanitizeWidgetId(widgetId);
        _widgetId = safeWidgetId;
        string dataDir = Path.Combine(widgetsDataRoot, safeWidgetId);
        Directory.CreateDirectory(dataDir);
        _storePath = Path.Combine(dataDir, "todo.json");
    }

    internal string StorePath => _storePath;

    internal string AttachmentDirectory => Path.Combine(Path.GetDirectoryName(_storePath)!, "attachments");

    public async Task<TodoWidgetData> LoadAsync()
    {
        TodoWidgetData snapshot = await LoadSnapshotAsync(forEditing: false).ConfigureAwait(false);
        return CloneData(snapshot);
    }

    internal async Task<TodoWidgetData> LoadForEditingAsync() =>
        CloneData(await LoadSnapshotAsync(forEditing: true).ConfigureAwait(false));

    internal Task<TodoWidgetData> LoadReadOnlySnapshotAsync() =>
        LoadSnapshotAsync(forEditing: false, allowFallback: true);

    private async Task<TodoWidgetData> LoadSnapshotAsync(bool forEditing, bool allowFallback = false)
    {
        var gate = GateFor(_storePath);
        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            _requiresReload = false;
            TodoWidgetData snapshot = await LoadUnderGateAsync(forEditing).ConfigureAwait(false);
            if (!allowFallback) RequireCurrentSnapshot();
            return snapshot;
        }
        catch
        {
            _requiresReload = true;
            throw;
        }
        finally { gate.Release(); }
    }

    private async Task<TodoWidgetData> LoadUnderGateAsync(bool forEditing, bool retryRestoredPrimary = true)
    {
        string cacheKey = NormalizeStoreCacheKey(_storePath);
        FileStamp? primary = ReadStamp(_storePath);
        FileStamp? origins = ReadStamp(NoteOriginsPath);
        if (primary.HasValue)
        {
            lock (s_snapshotCacheLock)
            {
                if (s_snapshotCache.TryGetValue(cacheKey, out CachedTodoStoreSnapshot? cached) &&
                    cached.Primary == primary && cached.Origins == origins &&
                    (!forEditing || cached.EditingReady))
                {
                    // The write guard is a per-instance field while this cache is
                    // static: a later store for the same path must inherit the
                    // read-only state here, or its SaveAsync would overwrite the
                    // newer-schema document the cached snapshot stands in for.
                    _hasFutureSchema = cached.HasFutureSchema;
                    return cached.Snapshot;
                }
            }
        }
        else
        {
            AttachmentRecoveryGuard.BeforeMissingList(_storePath, AttachmentDirectory);
            if (!File.Exists(ResilientJsonStore.GetBackupPath(_storePath)))
            {
                InvalidateSnapshotCache(_storePath);
                _hasFutureSchema = false;
                return Normalize(new TodoWidgetData());
            }
        }

        string? inferredDataDirectory = TryInferDataDirectoryFromStorePath(_storePath);
        bool unparseableFuture = false;
        List<TodoItem>? originalRows = null;
        bool isV4 = false;
        var result = await ResilientJsonStore.LoadWithResultAsync(
            _storePath,
            json => ResilientJsonStore.DeserializeWithFutureSchemaFallback(
                _storePath,
                json,
                currentVersion: 4,
                raw => JsonSerializer.Deserialize(ResolveAdoptionPaths(raw, _storePath), TodoJsonContext.Default.StoreData),
                static d => d.Version,
                parsed =>
                {
                    var fields = parsed is { Version: >= 4 }
                        ? InspectStoredItems(json, origins.HasValue) : default;
                    isV4 = fields.IsV4;
                    // Keep the pre-repair list to detect ambiguous task IDs.
                    // An old writer strips the field from the entire document.
                    originalRows = isV4 && origins.HasValue && !fields.HasOrigins
                        ? parsed?.Items : null;
                    return Normalize(
                        parsed,
                        forceDowngradeDueTimeRecovery: fields.RecoverDueTime,
                        currentDataDirectory: inferredDataDirectory);
                },
                static ver => new TodoWidgetData { Version = ver },
                out unparseableFuture),
            () => Normalize(new TodoWidgetData(), currentDataDirectory: inferredDataDirectory),
            nameof(TodoWidgetStore)).ConfigureAwait(false);
        TodoWidgetData loaded = result.Value;
        // Even an additive future schema can reference managed attachments
        // through fields unknown to this editor. Never save or sweep from it.
        _hasFutureSchema = unparseableFuture || loaded.Version > 4;
        if (retryRestoredPrimary && result.Source == ResilientJsonLoadSource.Backup &&
            ReadStamp(_storePath) is { } restored && restored != primary)
        {
            // A successful recovery may itself restore an old v4 writer's
            // document. Re-read the committed primary before trusting its IDs.
            InvalidateSnapshotCache(_storePath);
            return await LoadUnderGateAsync(forEditing, retryRestoredPrimary: false)
                .ConfigureAwait(false);
        }
        if (result.Source != ResilientJsonLoadSource.Primary || primary is null ||
            primary != ReadStamp(_storePath))
        {
            // Never reconcile a temporary fallback snapshot against the live
            // index or cache a backup under an unreadable primary's stamp.
            InvalidateSnapshotCache(_storePath);
            // Corrupt files already quarantined by the resilient store leave
            // no live bytes. A still-present primary or backup is different:
            // the editor must not overwrite it or sweep its attachments.
            _requiresReload = result.Source is ResilientJsonLoadSource.Primary or ResilientJsonLoadSource.Backup ||
                File.Exists(_storePath) || File.Exists(ResilientJsonStore.GetBackupPath(_storePath));
            return loaded;
        }

        if (isV4 && !_hasFutureSchema &&
            !await ReconcileNoteOriginsAsync(
                loaded, originalRows, forEditing, primary.Value, origins).ConfigureAwait(false))
        {
            // A transient lock on the companion must not cache a missing
            // association for the lifetime of an unchanged primary.
            InvalidateSnapshotCache(_storePath);
            return loaded;
        }

        UpdateSnapshotCacheAfterLoad(primary, loaded, _hasFutureSchema, forEditing);
        return loaded;
    }

    private bool _hasFutureSchema;
    private bool _requiresReload;
    internal bool RequiresReload => _requiresReload;
    internal bool IsReadOnly => _hasFutureSchema || _requiresReload;

    private void RequireCurrentSnapshot()
    {
        if (_requiresReload)
            throw new IOException("The current task list could not be read. Reload it before editing.");
    }

    public Task SaveAsync(TodoWidgetData data) => SaveCoreAsync(data, owned: false);

    // Only for callers transferring exclusive ownership of a deep copy. The
    // deserialized read-only cache can adopt it, avoiding a second full graph.
    internal Task SaveOwnedSnapshotAsync(TodoWidgetData snapshot) =>
        Task.Run(() => SaveCoreAsync(snapshot, owned: true));

    private async Task SaveCoreAsync(TodoWidgetData data, bool owned)
    {
        var gate = GateFor(_storePath);
        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            RequireCurrentSnapshot();
            if (_hasFutureSchema || data.Version > 4)
            {
                App.Log($"[TodoWidgetStore] Skipping write to preserve newer schema document '{_storePath}'.");
                return;
            }
            await SaveUnderGateAsync(data, owned).ConfigureAwait(false);
        }
        finally { gate.Release(); }

        try { StoreChanged?.Invoke(_storePath, _widgetId); }
        catch (Exception error) { App.Log($"[Todo] Post-commit notification failed hr=0x{error.HResult:X8}"); }
    }

    private async Task SaveUnderGateAsync(TodoWidgetData data, bool owned)
    {
        data = Normalize(data, currentDataDirectory: TryInferDataDirectoryFromStorePath(_storePath));
        data.Version = 4;
        var document = ForLegacyReaders(data);
        // Stream the UTF-8 directly into the temp file instead of paying the
        // transient whole-document string on every save.
        await ResilientJsonStore.SaveAsync(
            _storePath,
            async tempPath =>
            {
                await using var stream = new FileStream(
                    tempPath,
                    FileMode.Create,
                    FileAccess.Write,
                    FileShare.None);
                await JsonSerializer.SerializeAsync(
                    stream,
                    document,
                    TodoJsonContext.Default.StoreData);
            }).ConfigureAwait(false);

        FileStamp? primary = ReadStamp(_storePath);
        if (primary.HasValue &&
            !await ReconcileNoteOriginsAsync(
                data, null, true, primary.Value, ReadStamp(NoteOriginsPath)).ConfigureAwait(false))
        {
            InvalidateSnapshotCache(_storePath);
            return;
        }
        UpdateSnapshotCacheAfterLoad(primary, owned ? data : CloneData(data), false, true);
    }

    // v3 (1.5.9) removes every empty title before checking isDeleted. Put a
    // constant, content-free marker on disk only so a downgrade cannot discard
    // deletion history. v4 strips the marker on read and caches empty stubs.
    private static TodoWidgetData ForLegacyReaders(TodoWidgetData data)
    {
        List<TodoItem>? rows = null;
        for (int i = 0; i < data.Items.Count; i++)
        {
            TodoItem row = data.Items[i];
            if (!row.IsDeleted) continue;
            rows ??= new List<TodoItem>(data.Items);
            var marker = CloneItem(row);
            StripTombstonePayload(marker);
            marker.Text = "[deleted]";
            rows[i] = marker;
        }
        return rows is null ? data : new TodoWidgetData { Version = data.Version, Items = rows };
    }

    private static (bool IsV4, bool HasOrigins, bool RecoverDueTime) InspectStoredItems(
        string json, bool checkOrigins)
    {
        try
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object ||
                !doc.RootElement.TryGetProperty("items", out JsonElement items) ||
                items.ValueKind != JsonValueKind.Array)
            {
                return default;
            }

            bool isV4 = doc.RootElement.TryGetProperty("version", out JsonElement version) &&
                version.ValueKind == JsonValueKind.Number && version.TryGetInt32(out int number) && number == 4;
            bool hasAnyDueDateItem = false;
            bool hasDueTime = false;
            bool hasOrigins = false;
            foreach (JsonElement item in items.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                if (checkOrigins) hasOrigins |= item.TryGetProperty("convertedFromNoteId", out _);
                hasDueTime |= item.TryGetProperty("hasDueTime", out _);
                if (hasDueTime && (!checkOrigins || hasOrigins)) break;

                if (!hasDueTime && item.TryGetProperty("dueDate", out JsonElement dueDate) &&
                    dueDate.ValueKind == JsonValueKind.String)
                {
                    hasAnyDueDateItem = true;
                }
            }

            return (isV4, hasOrigins, hasAnyDueDateItem && !hasDueTime);
        }
        catch
        {
            return default;
        }
    }

    private static TodoWidgetData Normalize(
        TodoWidgetData? data,
        bool forceDowngradeDueTimeRecovery = false,
        string? currentDataDirectory = null)
    {
        bool migrateLegacyDueTime = (data is not null && data.Version < 4) || forceDowngradeDueTimeRecovery;
        bool treatMidnightAsAllDay = forceDowngradeDueTimeRecovery && data is { Version: >= 4 };
        data ??= new TodoWidgetData();
        data.Version = Math.Max(4, data.Version);
        data.Items ??= [];

        int fallbackSortOrder = 0;
        foreach (var item in data.Items.Where(item => item is not null))
        {
            if (string.IsNullOrWhiteSpace(item.Id))
            {
                item.Id = Guid.NewGuid().ToString("N");
            }

            // Sync-layer field: local records all originate from this device.
            // Records imported with another device_id keep it (last-writer
            // semantics are resolved by the future sync projection).
            item.DeviceId ??= DeviceIdentity.Id;

            if (item.IsDeleted)
            {
                StripTombstonePayload(item);
                if (item.CreatedAt == default)
                {
                    item.CreatedAt = DateTimeOffset.UtcNow;
                }

                if (item.UpdatedAt == default)
                {
                    item.UpdatedAt = item.CreatedAt;
                }

                if (item.SortOrder < 0)
                {
                    item.SortOrder = fallbackSortOrder;
                }

                fallbackSortOrder++;
                continue;
            }

            item.Text = item.Text?.Trim() ?? string.Empty;
            item.ColorMarker = TodoItem.NormalizeColorMarker(item.ColorMarker);
            NormalizeItemDueDateAndTimeFlag(item, migrateLegacyDueTime, treatMidnightAsAllDay);
            item.Recurrence = TodoRecurrence.Normalize(item.Recurrence, item.DueDate);
            if (!item.HasDueTime && item.Recurrence?.AnchorDueDate is { } allDayAnchor)
            {
                item.Recurrence.AnchorDueDate = NormalizeAllDayDueDate(allDayAnchor);
            }
            item.RecurrenceSeriesId = TodoRecurrenceService.NormalizeSeriesId(item.RecurrenceSeriesId);
            // Notes may contain Markdown where trailing spaces and indentation
            // are meaningful, so only collapse an entirely blank document.
            item.Notes = string.IsNullOrWhiteSpace(item.Notes) ? null : item.Notes;
            item.Steps ??= [];
            item.Attachments ??= [];
            if (item.Steps.Count != 0) NormalizeSteps(item.Steps);
            if (item.Attachments.Count != 0)
                AttachmentStorageService.NormalizeAttachments(item.Attachments, currentDataDirectory);
            item.ReminderOffsetMinutes = TodoReminderOptions.NormalizeOffsetMinutes(item.ReminderOffsetMinutes);
            item.GeneratedNextItemId = string.IsNullOrWhiteSpace(item.GeneratedNextItemId)
                ? null
                : item.GeneratedNextItemId.Trim();
            if (item.CreatedAt == default)
            {
                item.CreatedAt = DateTimeOffset.UtcNow;
            }

            if (item.UpdatedAt == default)
            {
                item.UpdatedAt = item.CreatedAt;
            }

            if (item.IsCompleted)
            {
                item.CompletedAt ??= item.UpdatedAt == default ? item.CreatedAt : item.UpdatedAt;
            }
            else
            {
                item.CompletedAt = null;
            }

            if (item.DueDate is null)
            {
                item.Recurrence = null;
                item.RecurrenceSeriesId = null;
                item.IsGeneratedOccurrence = false;
                item.ReminderLastNotifiedAt = null;
                item.ReminderDismissedForDueDate = null;
                item.SnoozedUntil = null;
                item.SnoozeLastNotifiedAt = null;
            }
            else if (item.IsCompleted)
            {
                item.SnoozedUntil = null;
                item.SnoozeLastNotifiedAt = null;
            }
            else if (item.ReminderDismissedForDueDate is { } dismissedForDueDate &&
                     !DateTimeOffset.Equals(dismissedForDueDate, item.DueDate.Value))
            {
                item.ReminderLastNotifiedAt = null;
                item.ReminderDismissedForDueDate = null;
                item.SnoozedUntil = null;
                item.SnoozeLastNotifiedAt = null;
            }

            if (!item.IsCompleted || item.Recurrence is null)
            {
                item.GeneratedNextItemId = null;
            }

            if (item.Recurrence is null)
            {
                item.RecurrenceSeriesId = null;
                item.IsGeneratedOccurrence = false;
            }

            if (item.SortOrder < 0)
            {
                item.SortOrder = fallbackSortOrder;
            }

            fallbackSortOrder++;
        }

        // The editor already emits a dense, ordered snapshot. Keep the full
        // repair path for legacy ordering, duplicate IDs and invalid records.
        if (!IsOrderedSnapshot(data.Items))
            data.Items = data.Items
                .Where(item => item is not null && (item.IsDeleted || !string.IsNullOrWhiteSpace(item.Text)))
                .DistinctBy(item => item.Id, StringComparer.Ordinal)
                .OrderBy(item => item.SortOrder)
                .ThenByDescending(item => item.UpdatedAt)
                .ToList();

        BackfillGeneratedOccurrenceFlags(data.Items);
        NormalizeRecurrenceSeriesIds(data.Items);
        NormalizeSortOrders(data.Items);
        return data;
    }

    public Task ClearAsync()
    {
        return SaveAsync(new TodoWidgetData());
    }

    /// <summary>
    /// Deletes every persisted artifact of a widget's todo data: the store
    /// file, its resilient backup, the attachments directory, and the widget
    /// directory itself when it becomes empty. Callers invoke this when the
    /// widget is removed (WidgetManager.RemoveWidgetAsync and the duplicate
    /// cleanup in ResetFeatureWidgetAsync) so deleting a todo widget leaves
    /// no orphaned data behind, mirroring GlanceWidgetStore.
    /// </summary>
    public static Task DeleteForWidgetAsync(string widgetId) =>
        DeleteForWidgetAsync(
            Path.Combine(
                DeskBoxDataPathService.Current.DataDirectory,
                "widgets"),
            widgetId);

    internal static async Task DeleteForWidgetAsync(string widgetsDataRoot, string widgetId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(widgetId);
        string safeWidgetId = SanitizeWidgetId(widgetId);
        string dataDir = Path.Combine(widgetsDataRoot, safeWidgetId);
        string storePath = Path.Combine(dataDir, "todo.json");
        var gate = GateFor(storePath);
        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            InvalidateSnapshotCache(storePath);
            TryDeleteFile(storePath);
            TryDeleteFile(ResilientJsonStore.GetBackupPath(storePath));
            TryDeleteFile(Path.Combine(dataDir, NoteOriginsFileName));
            TryDeleteDirectory(Path.Combine(dataDir, "attachments"));
            TryDeleteDirectoryIfEmpty(dataDir);
        }
        finally { gate.Release(); }
        StoreChanged?.Invoke(storePath, safeWidgetId);
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception ex)
        {
            App.Log($"[TodoWidgetStore] Failed to delete '{path}': {ex.Message}");
        }
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch (Exception ex)
        {
            App.Log($"[TodoWidgetStore] Failed to delete directory '{path}': {ex.Message}");
        }
    }

    private static void TryDeleteDirectoryIfEmpty(string path)
    {
        try
        {
            if (Directory.Exists(path) && !Directory.EnumerateFileSystemEntries(path).Any())
            {
                Directory.Delete(path);
            }
        }
        catch (Exception ex)
        {
            App.Log($"[TodoWidgetStore] Failed to remove empty directory '{path}': {ex.Message}");
        }
    }

    private static void NormalizeItemDueDateAndTimeFlag(
        TodoItem item,
        bool migrateLegacyDueTime,
        bool treatMidnightAsAllDay = false)
    {
        if (item.DueDate is not { } dueDate)
        {
            item.HasDueTime = false;
            return;
        }

        if (migrateLegacyDueTime)
        {
            DateTimeOffset localDue = dueDate.ToLocalTime();
            bool isLegacyEndOfDay = localDue.Hour == 23 && localDue.Minute == 59 && localDue.Second == 0;
            bool isDowngradedMidnightAllDay = treatMidnightAsAllDay &&
                localDue.Hour == 0 && localDue.Minute == 0 && localDue.Second == 0;
            if (isLegacyEndOfDay || isDowngradedMidnightAllDay)
            {
                DateTimeOffset legacyDueDate = dueDate;
                DateTimeOffset normalizedDueDate = NormalizeAllDayDueDate(localDue);
                item.HasDueTime = false;
                item.DueDate = normalizedDueDate;
                if (item.ReminderDismissedForDueDate is { } dismissedForDue &&
                    DateTimeOffset.Equals(dismissedForDue, legacyDueDate))
                {
                    item.ReminderDismissedForDueDate = normalizedDueDate;
                }
                if (item.Recurrence?.AnchorDueDate is { } legacyAnchor)
                {
                    DateTimeOffset localAnchor = legacyAnchor.ToLocalTime();
                    if ((localAnchor.Hour == 23 && localAnchor.Minute == 59 && localAnchor.Second == 0) ||
                        (treatMidnightAsAllDay && localAnchor.Hour == 0 && localAnchor.Minute == 0 && localAnchor.Second == 0))
                    {
                        item.Recurrence.AnchorDueDate = NormalizeAllDayDueDate(localAnchor);
                    }
                }
            }
            else
            {
                item.HasDueTime = true;
            }

            return;
        }

        if (!item.HasDueTime)
        {
            item.DueDate = NormalizeAllDayDueDate(dueDate);
        }
    }

    internal static DateTimeOffset NormalizeAllDayDueDate(DateTimeOffset dueDate)
    {
        DateTimeOffset local = dueDate.ToLocalTime();
        return new DateTimeOffset(new DateTime(local.Year, local.Month, local.Day, 0, 0, 0, DateTimeKind.Local));
    }

    private static void NormalizeSteps(List<TodoStep> steps)
    {
        int sortOrder = 0;
        foreach (TodoStep step in steps.Where(step => step is not null))
        {
            step.Id = string.IsNullOrWhiteSpace(step.Id) ? Guid.NewGuid().ToString("N") : step.Id.Trim();
            step.Text = step.Text?.Trim() ?? string.Empty;
            step.SortOrder = sortOrder++;
        }

        steps.RemoveAll(step => step is null || string.IsNullOrWhiteSpace(step.Text));
        for (int index = 0; index < steps.Count; index++)
        {
            steps[index].SortOrder = index;
        }
    }

    private static string? TryInferDataDirectoryFromStorePath(string storePath)
    {
        try
        {
            string? widgetDir = Path.GetDirectoryName(Path.GetFullPath(storePath));
            string? widgetsRoot = string.IsNullOrWhiteSpace(widgetDir) ? null : Path.GetDirectoryName(widgetDir);
            if (!string.IsNullOrWhiteSpace(widgetsRoot) &&
                string.Equals(Path.GetFileName(widgetsRoot), "widgets", StringComparison.OrdinalIgnoreCase))
            {
                return Path.GetDirectoryName(widgetsRoot);
            }
        }
        catch
        {
        }

        return null;
    }

    private static void BackfillGeneratedOccurrenceFlags(List<TodoItem> items)
    {
        HashSet<string>? generatedIds = null;
        foreach (TodoItem item in items)
        {
            if (!item.IsDeleted && !string.IsNullOrWhiteSpace(item.GeneratedNextItemId))
            {
                generatedIds ??= new HashSet<string>(StringComparer.Ordinal);
                generatedIds.Add(item.GeneratedNextItemId);
            }
        }

        if (generatedIds is null)
        {
            return;
        }

        foreach (TodoItem item in items)
        {
            if (!item.IsDeleted && generatedIds.Contains(item.Id))
            {
                item.IsGeneratedOccurrence = true;
            }
        }
    }

    private static void NormalizeRecurrenceSeriesIds(List<TodoItem> items)
    {
        var recurringItems = items
            .Where(item => item.Recurrence is not null)
            .ToList();
        if (recurringItems.Count == 0)
        {
            return;
        }

        var itemsById = recurringItems.ToDictionary(item => item.Id, StringComparer.Ordinal);
        // Traverse each edge in both directions without scanning every
        // occurrence for each node. Lookup preserves original predecessor
        // order, including in older lists with more than one predecessor.
        var predecessors = recurringItems
            .Where(item => !string.IsNullOrWhiteSpace(item.GeneratedNextItemId))
            .ToLookup(item => item.GeneratedNextItemId!, StringComparer.Ordinal);
        var visitedIds = new HashSet<string>(StringComparer.Ordinal);

        foreach (var item in recurringItems)
        {
            if (!visitedIds.Add(item.Id))
            {
                continue;
            }

            var component = new List<TodoItem>();
            var queue = new Queue<TodoItem>();
            queue.Enqueue(item);

            while (queue.Count > 0)
            {
                TodoItem current = queue.Dequeue();
                component.Add(current);

                if (!string.IsNullOrWhiteSpace(current.GeneratedNextItemId) &&
                    itemsById.TryGetValue(current.GeneratedNextItemId, out TodoItem? nextItem) &&
                    visitedIds.Add(nextItem.Id))
                {
                    queue.Enqueue(nextItem);
                }

                foreach (var previousItem in predecessors[current.Id])
                {
                    if (visitedIds.Add(previousItem.Id))
                    {
                        queue.Enqueue(previousItem);
                    }
                }
            }

            string seriesId = component
                .Select(entry => TodoRecurrenceService.NormalizeSeriesId(entry.RecurrenceSeriesId))
                .FirstOrDefault(seriesId => !string.IsNullOrWhiteSpace(seriesId))
                ?? Guid.NewGuid().ToString("N");

            foreach (var componentItem in component)
            {
                componentItem.RecurrenceSeriesId = seriesId;
            }
        }
    }

    private static bool IsOrderedSnapshot(List<TodoItem> items)
    {
        var ids = new HashSet<string>(items.Count, StringComparer.Ordinal);
        for (int i = 0; i < items.Count; i++)
        {
            var row = items[i];
            if (row is null || (!row.IsDeleted && string.IsNullOrWhiteSpace(row.Text)) ||
                row.SortOrder != i || !ids.Add(row.Id)) return false;
        }
        return true;
    }

    private static void NormalizeSortOrders(List<TodoItem> items)
    {
        for (int index = 0; index < items.Count; index++)
        {
            items[index].SortOrder = index;
        }
    }

    internal static string SanitizeWidgetId(string widgetId)
    {
        string trimmed = widgetId.Trim();
        char[] invalidChars = Path.GetInvalidFileNameChars();
        var safeChars = trimmed.Select(ch => invalidChars.Contains(ch) ? '_' : ch).ToArray();
        string safe = new(safeChars);
        // "." and ".." survive the invalid-character sweep but still resolve to
        // the widget directory's parent, so they are no safer than an empty id.
        return string.IsNullOrWhiteSpace(safe) || safe is "." or ".."
            ? Guid.NewGuid().ToString("N")
            : safe;
    }

    /// <summary>
    /// Adopts an orphaned todo store for a freshly created Todo widget.
    ///
    /// Orphaned widget directories under data/widgets/&lt;id&gt;/ arise when a
    /// cloud restore lands a source widget id that does not exist on this
    /// device (the "unmapped" branch — data is preserved on disk but no
    /// widget reads it). Without adoption that data stays invisible forever:
    /// a Todo widget created later gets a NEW id and reads an empty store.
    ///
    /// Claimed-id exclusion is what makes this safe: a directory whose id is
    /// a live widget or sits in DeletedWidgetIds belongs to something the
    /// user still has — or deliberately deleted (deletion tombstones the id
    /// AND removes the directory; the tombstone also covers leftover
    /// directories that survived with extra files). Only directories whose
    /// id this device never owned are eligible, which is exactly the set a
    /// cross-device restore produces.
    /// </summary>
    /// <returns>The adopted source widget id, or null when nothing was
    /// adoptable. Best-effort — never throws.</returns>
    public static async Task<string?> TryAdoptOrphanedStoreAsync(
        string widgetsDataRoot,
        string targetWidgetId,
        IReadOnlySet<string> claimedWidgetIds,
        CancellationToken cancellationToken = default)
    {
        try
        {
            if (!Directory.Exists(widgetsDataRoot))
            {
                return null;
            }

            string targetId = SanitizeWidgetId(targetWidgetId);
            var candidates = new List<(string Directory, DateTime LastWriteUtc)>();

            foreach (string dir in Directory.EnumerateDirectories(widgetsDataRoot))
            {
                cancellationToken.ThrowIfCancellationRequested();
                string dirId = Path.GetFileName(dir);
                if (string.IsNullOrWhiteSpace(dirId) ||
                    string.Equals(dirId, targetId, StringComparison.OrdinalIgnoreCase) ||
                    claimedWidgetIds.Contains(dirId))
                {
                    continue;
                }

                string storePath = Path.Combine(dir, "todo.json");
                if (!File.Exists(storePath))
                {
                    continue;
                }

                candidates.Add((dir, File.GetLastWriteTimeUtc(storePath)));
            }

            string targetDir = Path.Combine(widgetsDataRoot, targetId);
            // Validate each primary under the same gates as publication. An
            // incompatible or permanently damaged list cannot hide older ones.
            foreach (var (candidateDir, _) in candidates
                .OrderBy(c => Path.GetFileName(c.Directory).Equals(
                    CustomWidgetHostSnapshotService.FallbackTodoWidgetId, StringComparison.OrdinalIgnoreCase))
                .ThenByDescending(c => c.LastWriteUtc))
            {
                if (!await AdoptUnderGatesAsync(candidateDir, targetDir, cancellationToken, () =>
                {
                    // A concurrently populated destination must fail closed.
                    bool hadEmptyTarget = Directory.Exists(targetDir);
                    if (hadEmptyTarget) Directory.Delete(targetDir);
                    try { Directory.Move(candidateDir, targetDir); }
                    catch
                    {
                        if (hadEmptyTarget && !Directory.Exists(targetDir)) Directory.CreateDirectory(targetDir);
                        throw;
                    }
                }).ConfigureAwait(false)) continue;

                string adoptedId = Path.GetFileName(candidateDir);
                try { StoreChanged?.Invoke(Path.Combine(targetDir, "todo.json"), targetId); }
                catch (Exception ex) { App.Log($"[Todo] Post-adoption notification failed hr=0x{ex.HResult:X8}"); }
                App.Log(
                    $"[TodoWidgetStore] Adopted orphaned todo store '{adoptedId}' for new widget '{targetId}'.");
                return adoptedId;
            }
            return null;
        }
        catch (Exception ex)
        {
            App.Log($"[TodoWidgetStore] Orphaned store adoption failed: {ex.Message}");
            return null;
        }
    }

    private static TodoWidgetData ReadAdoptionData(JsonObject document)
    {
        if (document["items"] is not JsonArray)
            throw new InvalidDataException("A task list requires an items array.");
        return JsonSerializer.Deserialize(document, TodoJsonContext.Default.StoreData)
            ?? throw new InvalidDataException("Empty task list.");
    }

    internal static void StripTombstonePayload(TodoItem item)
    {
        item.Text = string.Empty;
        item.IsCompleted = false;
        item.IsImportant = false;
        item.ColorMarker = null;
        item.DueDate = null;
        item.HasDueTime = false;
        item.Recurrence = null;
        item.RecurrenceSeriesId = null;
        item.GeneratedNextItemId = null;
        item.IsGeneratedOccurrence = false;
        item.Steps = [];
        item.Notes = null;
        item.LinkedNoteIds = null;
        item.ConvertedFromNoteId = null;
        item.ChecklistSourceFingerprint = null;
        item.Attachments = [];
        item.CompletedAt = null;
        item.ReminderOffsetMinutes = null;
        item.ReminderLastNotifiedAt = null;
        item.ReminderDismissedForDueDate = null;
        item.SnoozedUntil = null;
        item.SnoozeLastNotifiedAt = null;
    }

    internal static TodoWidgetData CloneData(TodoWidgetData data)
    {
        return new TodoWidgetData
        {
            Version = data.Version,
            Items = (data.Items ?? []).Select(CloneItem).ToList()
        };
    }

    internal static TodoItem CloneItem(TodoItem item) => item.CloneForStorage();

    private static string NormalizeStoreCacheKey(string storePath) =>
        Path.GetFullPath(storePath);

    private static FileStamp? ReadStamp(string path)
    {
        var file = new FileInfo(path);
        return file.Exists ? new(file.LastWriteTimeUtc, file.Length) : null;
    }

    private void UpdateSnapshotCacheAfterLoad(
        FileStamp? primary,
        TodoWidgetData immutableSnapshot,
        bool hasFutureSchema,
        bool editingReady)
    {
        string cacheKey = NormalizeStoreCacheKey(_storePath);
        FileStamp? origins = ReadStamp(NoteOriginsPath);
        FileStamp? current = ReadStamp(_storePath);
        lock (s_snapshotCacheLock)
        {
            if (primary.HasValue && primary == current)
            {
                s_snapshotCache[cacheKey] = new CachedTodoStoreSnapshot(
                    primary.Value,
                    origins,
                    immutableSnapshot,
                    hasFutureSchema,
                    editingReady);
            }
            else
            {
                s_snapshotCache.Remove(cacheKey);
            }
        }
    }

    private static void InvalidateSnapshotCache(string storePath)
    {
        string cacheKey = NormalizeStoreCacheKey(storePath);
        lock (s_snapshotCacheLock)
        {
            s_snapshotCache.Remove(cacheKey);
        }
    }

    internal static int ClearSnapshotCache()
    {
        lock (s_snapshotCacheLock)
        {
            int count = s_snapshotCache.Count;
            s_snapshotCache.Clear();
            return count;
        }
    }
}
