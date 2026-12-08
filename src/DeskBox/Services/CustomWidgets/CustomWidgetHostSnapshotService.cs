using System.Globalization;
using DeskBox.Models;
using DeskBox.Platform;
using DeskBox.Services.CustomWidgetCapabilities;

namespace DeskBox.Services;

public sealed record CustomWidgetMusicSnapshot(
    bool HasSession,
    bool IsPlaying,
    string Status,
    string Title,
    string Artist,
    string Album,
    string SourceApp,
    string CoverPath,
    int PositionSeconds,
    int DurationSeconds,
    string PositionText,
    string DurationText,
    int ProgressPercent)
{
    internal long CoverRevision { get; init; }

    public static readonly CustomWidgetMusicSnapshot Empty = new(
        HasSession: false,
        IsPlaying: false,
        Status: "idle",
        Title: string.Empty,
        Artist: string.Empty,
        Album: string.Empty,
        SourceApp: string.Empty,
        CoverPath: string.Empty,
        PositionSeconds: 0,
        DurationSeconds: 0,
        PositionText: "00:00",
        DurationText: "00:00",
        ProgressPercent: 0);

    public string ResolveToken(string path) => path switch
    {
        "hasSession" => HasSession ? "true" : "false",
        "isPlaying" => IsPlaying ? "true" : "false",
        "status" => Status,
        "title" => Title,
        "artist" => Artist,
        "album" => Album,
        "sourceApp" => SourceApp,
        "coverPath" => CoverPath,
        "positionSeconds" => PositionSeconds.ToString(CultureInfo.InvariantCulture),
        "durationSeconds" => DurationSeconds.ToString(CultureInfo.InvariantCulture),
        "positionText" => PositionText,
        "durationText" => DurationText,
        "progressPercent" => ProgressPercent.ToString(CultureInfo.InvariantCulture),
        _ => string.Empty
    };
}

public sealed record CustomWidgetTodoSnapshot(
    int TotalCount,
    int PendingCount,
    int CompletedCount,
    int TodayPendingCount,
    int TodayCompletedCount,
    int OverdueCount,
    int ImportantPendingCount,
    int CompletionPercent,
    string NextTaskTitle,
    string NextTaskDueText,
    string Summary,
    IReadOnlyList<CustomWidgetRecord> Records)
{
    public static readonly CustomWidgetTodoSnapshot Empty = new(
        TotalCount: 0,
        PendingCount: 0,
        CompletedCount: 0,
        TodayPendingCount: 0,
        TodayCompletedCount: 0,
        OverdueCount: 0,
        ImportantPendingCount: 0,
        CompletionPercent: 0,
        NextTaskTitle: string.Empty,
        NextTaskDueText: string.Empty,
        Summary: "0/0 (0%)",
        Records: []);

    public string ResolveToken(string path) => path switch
    {
        "totalCount" => TotalCount.ToString(CultureInfo.InvariantCulture),
        "pendingCount" => PendingCount.ToString(CultureInfo.InvariantCulture),
        "completedCount" => CompletedCount.ToString(CultureInfo.InvariantCulture),
        "todayPendingCount" => TodayPendingCount.ToString(CultureInfo.InvariantCulture),
        "todayCompletedCount" => TodayCompletedCount.ToString(CultureInfo.InvariantCulture),
        "overdueCount" => OverdueCount.ToString(CultureInfo.InvariantCulture),
        "importantPendingCount" => ImportantPendingCount.ToString(CultureInfo.InvariantCulture),
        "completionPercent" => CompletionPercent.ToString(CultureInfo.InvariantCulture),
        "nextTaskTitle" => NextTaskTitle,
        "nextTaskDueText" => NextTaskDueText,
        "summary" => Summary,
        _ => string.Empty
    };
}

/// <summary>
/// Controlled, read-only, privacy-safe snapshot bridge exposing DeskBox host state
/// (<c>$music.*</c> via Windows SMTC and <c>$todo.*</c> via <see cref="TodoWidgetStore"/>)
/// to Custom Widgets without coupling widget instances to live mutable ViewModels.
/// </summary>
public static class CustomWidgetHostSnapshotService
{
    public const string FallbackTodoWidgetId = "todo-default";

    private static Func<string, Task>? s_refreshTodoWidgetAsync;
    private static TodoLiveWidgetMutationBridge? s_liveTodoMutationBridge;

    public static void RegisterTodoWidgetRefresher(Func<string, Task>? refreshTodoWidgetAsync)
    {
        Volatile.Write(ref s_refreshTodoWidgetAsync, refreshTodoWidgetAsync);
    }

    internal static void RegisterTodoLiveMutationBridge(TodoLiveWidgetMutationBridge? bridge)
    {
        Volatile.Write(ref s_liveTodoMutationBridge, bridge);
    }

    public static bool HasHeadlessDefaultTodoStore(string? widgetsRootOverride = null)
    {
        string widgetsRoot = ResolveWidgetsRoot(widgetsRootOverride);
        return HasTodoStoreFile(widgetsRoot, FallbackTodoWidgetId);
    }

    public static bool HasStoreFileAtPath(string? storeFilePath)
    {
        return !string.IsNullOrWhiteSpace(storeFilePath) &&
               (File.Exists(storeFilePath) || File.Exists(ResilientJsonStore.GetBackupPath(storeFilePath)));
    }

    internal static string ResolveWidgetsRootForSettings(SettingsService? settingsService)
    {
        return settingsService is not null && !string.IsNullOrWhiteSpace(settingsService.DataDirectoryPath)
            ? Path.Combine(settingsService.DataDirectoryPath, "widgets")
            : ResolveWidgetsRoot(null);
    }

    private static bool HasTodoStoreFile(string widgetsRoot, string widgetId)
    {
        string storeFile = Path.Combine(widgetsRoot, widgetId, "todo.json");
        return File.Exists(storeFile) || File.Exists(ResilientJsonStore.GetBackupPath(storeFile));
    }

    public static Task<bool> AddTodoFromCustomWidgetAsync(
        SettingsService? settingsService,
        string title,
        string? dueIso,
        string? priority,
        string? widgetsDataRootOverride = null)
    {
        return TodoCapabilityMutations.AddAsync(
            settingsService,
            title,
            dueIso,
            priority,
            widgetsDataRootOverride,
            ResolveActiveTodoWidgets,
            NotifyTodoWidgetRefreshedAsync,
            Volatile.Read(ref s_liveTodoMutationBridge));
    }

    public static Task<bool> ToggleTodoFromCustomWidgetAsync(
        SettingsService? settingsService,
        string itemId,
        string? widgetsDataRootOverride = null)
    {
        return TodoCapabilityMutations.ToggleAsync(
            settingsService,
            itemId,
            widgetsDataRootOverride,
            ResolveActiveTodoWidgets,
            NotifyTodoWidgetRefreshedAsync,
            Volatile.Read(ref s_liveTodoMutationBridge));
    }

    public static Task<bool> RemoveTodoFromCustomWidgetAsync(
        SettingsService? settingsService,
        string itemId,
        string? widgetsDataRootOverride = null)
    {
        return TodoCapabilityMutations.RemoveAsync(
            settingsService,
            itemId,
            widgetsDataRootOverride,
            ResolveActiveTodoWidgets,
            NotifyTodoWidgetRefreshedAsync,
            Volatile.Read(ref s_liveTodoMutationBridge));
    }

    public static Task<bool> CycleTodoPriorityFromCustomWidgetAsync(
        SettingsService? settingsService,
        string itemId,
        string? widgetsDataRootOverride = null)
    {
        return TodoCapabilityMutations.CyclePriorityAsync(
            settingsService,
            itemId,
            widgetsDataRootOverride,
            ResolveActiveTodoWidgets,
            NotifyTodoWidgetRefreshedAsync,
            Volatile.Read(ref s_liveTodoMutationBridge));
    }

    public static Task<int> ClearCompletedTodosFromCustomWidgetAsync(
        SettingsService? settingsService,
        string? dueIsoFilter,
        string? widgetsDataRootOverride = null)
    {
        return TodoCapabilityMutations.ClearCompletedAsync(
            settingsService,
            dueIsoFilter,
            widgetsDataRootOverride,
            ResolveActiveTodoWidgets,
            NotifyTodoWidgetRefreshedAsync,
            Volatile.Read(ref s_liveTodoMutationBridge));
    }

    public static Task<bool> UpdateTodoFromCustomWidgetAsync(
        SettingsService? settingsService,
        string itemId,
        string? title,
        string? dueIso,
        string? priority,
        string? widgetsDataRootOverride = null)
    {
        return TodoCapabilityMutations.UpdateAsync(
            settingsService,
            itemId,
            title,
            dueIso,
            priority,
            widgetsDataRootOverride,
            ResolveActiveTodoWidgets,
            NotifyTodoWidgetRefreshedAsync,
            Volatile.Read(ref s_liveTodoMutationBridge));
    }

    public static Task<int> RolloverOverdueTodosFromCustomWidgetAsync(
        SettingsService? settingsService,
        string? targetDueIso = null,
        string? widgetsDataRootOverride = null)
    {
        return TodoCapabilityMutations.RolloverOverdueAsync(
            settingsService,
            targetDueIso,
            widgetsDataRootOverride,
            ResolveActiveTodoWidgets,
            NotifyTodoWidgetRefreshedAsync,
            Volatile.Read(ref s_liveTodoMutationBridge));
    }

    internal static string ResolveWidgetsRoot(string? widgetsDataRootOverride)
    {
        return string.IsNullOrWhiteSpace(widgetsDataRootOverride)
            ? Path.Combine(DeskBoxDataPathService.Current.DataDirectory, "widgets")
            : widgetsDataRootOverride;
    }

    private static async Task NotifyTodoWidgetRefreshedAsync(string widgetId)
    {
        Func<string, Task>? refresher = Volatile.Read(ref s_refreshTodoWidgetAsync);
        if (refresher is null || string.IsNullOrWhiteSpace(widgetId))
        {
            return;
        }

        try
        {
            await refresher(widgetId).ConfigureAwait(false);
        }
        catch
        {
        }
    }

    public static IDisposable SubscribeMusicChanged(EventHandler handler) => CustomWidgetMusicSource.Shared.Subscribe(handler);

    public static Task<CustomWidgetMusicSnapshot> CaptureMusicSnapshotAsync(CancellationToken ct = default) =>
        CustomWidgetMusicSource.Shared.ReadAsync(ct: ct);

    public static IDisposable SubscribeTodoChanged(Action handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        void OnStoreChanged(string _, string __) => handler();
        TodoWidgetStore.StoreChanged += OnStoreChanged;
        return new CallbackSubscription(() => TodoWidgetStore.StoreChanged -= OnStoreChanged);
    }

    public static async Task<CustomWidgetTodoSnapshot> CaptureTodoSnapshotAsync(
        SettingsService? settingsService = null,
        int maxItems = 20,
        string? widgetsDataRootOverride = null,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        int boundedMax = Math.Clamp(maxItems, 1, 200);
        string widgetsRoot = string.IsNullOrWhiteSpace(widgetsDataRootOverride)
            ? ResolveWidgetsRootForSettings(settingsService)
            : widgetsDataRootOverride;

        if (!Directory.Exists(widgetsRoot))
        {
            return CustomWidgetTodoSnapshot.Empty;
        }

        List<(string Id, string ListName)> candidateWidgets = ResolveActiveTodoWidgets(settingsService, widgetsRoot);
        if (candidateWidgets.Count == 0)
        {
            return CustomWidgetTodoSnapshot.Empty;
        }

        var allItems = new List<(TodoItem Item, string WidgetId, string ListName)>();
        foreach ((string widgetId, string listName) in candidateWidgets)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                string storeFile = Path.Combine(widgetsRoot, widgetId, "todo.json");
                if (!File.Exists(storeFile) && !File.Exists(ResilientJsonStore.GetBackupPath(storeFile)))
                {
                    continue;
                }

                var store = new TodoWidgetStore(widgetsRoot, widgetId);
                TodoWidgetData data = await store.LoadReadOnlySnapshotAsync().ConfigureAwait(false);
                if (data.Items is { Count: > 0 })
                {
                    foreach (TodoItem item in data.Items)
                    {
                        if (!item.IsDeleted && !string.IsNullOrWhiteSpace(item.Text))
                        {
                            allItems.Add((item, widgetId, listName));
                        }
                    }
                }
            }
            catch
            {
            }
        }

        if (allItems.Count == 0)
        {
            return CustomWidgetTodoSnapshot.Empty;
        }

        DateTimeOffset nowLocal = DateTimeOffset.Now;
        DateOnly today = DateOnly.FromDateTime(nowLocal.DateTime);
        allItems.RemoveAll(entry => TodoRecurrenceService.IsDeferredOccurrence(entry.Item, nowLocal.Date));
        if (allItems.Count == 0)
        {
            return CustomWidgetTodoSnapshot.Empty;
        }

        int totalCount = allItems.Count;
        int pendingCount = 0;
        int completedCount = 0;
        int todayPendingCount = 0;
        int todayCompletedCount = 0;
        int overdueCount = 0;
        int importantPendingCount = 0;

        foreach ((TodoItem item, _, _) in allItems)
        {
            bool isDueToday = item.DueDate.HasValue &&
                              DateOnly.FromDateTime(item.DueDate.Value.ToLocalTime().DateTime) == today;
            bool isCompletedToday = item.IsCompleted &&
                                    item.CompletedAt.HasValue &&
                                    DateOnly.FromDateTime(item.CompletedAt.Value.ToLocalTime().DateTime) == today;

            if (item.IsCompleted)
            {
                completedCount++;
                if (isDueToday || isCompletedToday)
                {
                    todayCompletedCount++;
                }
            }
            else
            {
                pendingCount++;
                if (item.IsImportant)
                {
                    importantPendingCount++;
                }

                if (isDueToday)
                {
                    todayPendingCount++;
                }

                if (IsItemOverdue(item, nowLocal, today))
                {
                    overdueCount++;
                }
            }
        }

        int completionPercent = totalCount > 0
            ? Math.Clamp((int)Math.Round(completedCount * 100.0 / totalCount), 0, 100)
            : 0;

        List<(TodoItem Item, string WidgetId, string ListName)> ordered = allItems
            .OrderBy(static x => x.Item.IsCompleted ? 1 : 0)
            .ThenBy(x => !x.Item.IsCompleted && IsItemOverdue(x.Item, nowLocal, today) ? 0 : 1)
            .ThenBy(static x => !x.Item.IsCompleted && x.Item.IsImportant ? 0 : 1)
            .ThenBy(static x => x.Item.DueDate ?? DateTimeOffset.MaxValue)
            .ThenBy(static x => x.Item.SortOrder)
            .ToList();

        TodoItem? nextPending = ordered.FirstOrDefault(static x => !x.Item.IsCompleted).Item;
        string nextTaskTitle = nextPending is not null ? TruncateText(nextPending.Text.Trim(), 120) : string.Empty;
        string nextTaskDueText = nextPending is not null ? FormatDueText(nextPending) : string.Empty;
        string summary = $"{completedCount}/{totalCount} ({completionPercent}%)";

        var records = new List<CustomWidgetRecord>(Math.Min(boundedMax, ordered.Count));
        foreach ((TodoItem item, string widgetId, string listName) in ordered.Take(boundedMax))
        {
            bool overdue = !item.IsCompleted && IsItemOverdue(item, nowLocal, today);
            int totalSteps = item.Steps?.Count ?? 0;
            int doneSteps = totalSteps > 0 ? item.Steps!.Count(static s => s.IsCompleted) : 0;
            string stepsSummary = totalSteps > 0
                ? string.Create(CultureInfo.InvariantCulture, $"{doneSteps}/{totalSteps}")
                : string.Empty;
            string cleanTitle = TruncateText(item.Text.Trim(), 160);
            string dueText = FormatDueText(item);
            string dueIso = item.DueDate.HasValue
                ? DateOnly.FromDateTime(item.DueDate.Value.ToLocalTime().DateTime).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
                : string.Empty;
            string doneStr = item.IsCompleted ? "true" : "false";
            string importantStr = item.IsImportant ? "true" : "false";

            var fields = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["id"] = item.Id,
                ["title"] = cleanTitle,
                ["text"] = cleanTitle,
                ["done"] = doneStr,
                ["isCompleted"] = doneStr,
                ["important"] = importantStr,
                ["isImportant"] = importantStr,
                ["priority"] = TodoCapabilityMutations.ResolvePriorityString(item),
                ["color"] = TodoItem.GetColorMarkerHex(item.ColorMarker),
                ["colorName"] = TodoItem.NormalizeColorMarker(item.ColorMarker) ?? string.Empty,
                ["dueDate"] = dueText,
                ["dueIso"] = dueIso,
                ["dueText"] = dueText,
                ["widgetId"] = widgetId,
                ["listName"] = listName,
                ["isOverdue"] = overdue ? "true" : "false",
                ["stepsSummary"] = stepsSummary
            };
            records.Add(new CustomWidgetRecord
            {
                Id = item.Id,
                Fields = fields
            });
        }

        return new CustomWidgetTodoSnapshot(
            TotalCount: totalCount,
            PendingCount: pendingCount,
            CompletedCount: completedCount,
            TodayPendingCount: todayPendingCount,
            TodayCompletedCount: todayCompletedCount,
            OverdueCount: overdueCount,
            ImportantPendingCount: importantPendingCount,
            CompletionPercent: completionPercent,
            NextTaskTitle: nextTaskTitle,
            NextTaskDueText: nextTaskDueText,
            Summary: summary,
            Records: records);
    }

    private static List<(string Id, string ListName)> ResolveActiveTodoWidgets(SettingsService? settingsService, string widgetsRoot)
    {
        var ids = new List<(string Id, string ListName)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (settingsService is not null)
        {
            try
            {
                bool nativeTodoFeatureEnabled = FeatureWidgetSettings.IsEnabled(
                    settingsService.Settings,
                    WidgetKind.Todo);
                var deletedIds = new HashSet<string>(
                    settingsService.Settings.WidgetLayout.DeletedWidgetIds ?? [],
                    StringComparer.OrdinalIgnoreCase);
                IReadOnlyList<WidgetConfig> configured = settingsService.Settings.WidgetLayout.Widgets;

                if (nativeTodoFeatureEnabled)
                {
                    foreach (WidgetConfig cfg in configured)
                    {
                        if (cfg.WidgetKind == WidgetKind.Todo &&
                            !cfg.IsDisabled &&
                            !string.IsNullOrWhiteSpace(cfg.Id) &&
                            !deletedIds.Contains(cfg.Id) &&
                            seen.Add(cfg.Id))
                        {
                            ids.Add((cfg.Id, cfg.Name?.Trim() ?? string.Empty));
                        }
                    }

                    if (ids.Count > 0)
                    {
                        return ids;
                    }
                }

                if (HasTodoStoreFile(widgetsRoot, FallbackTodoWidgetId) &&
                    seen.Add(FallbackTodoWidgetId))
                {
                    ids.Add((FallbackTodoWidgetId, string.Empty));
                }

                foreach (WidgetConfig cfg in configured)
                {
                    if (cfg.WidgetKind == WidgetKind.Todo &&
                        !string.IsNullOrWhiteSpace(cfg.Id) &&
                        !deletedIds.Contains(cfg.Id) &&
                        HasTodoStoreFile(widgetsRoot, cfg.Id) &&
                        seen.Add(cfg.Id))
                    {
                        ids.Add((cfg.Id, cfg.Name?.Trim() ?? string.Empty));
                    }
                }

                if (ids.Count > 0)
                {
                    return ids;
                }
            }
            catch
            {
            }
        }

        try
        {
            if (HasTodoStoreFile(widgetsRoot, FallbackTodoWidgetId) &&
                seen.Add(FallbackTodoWidgetId))
                {
                    ids.Add((FallbackTodoWidgetId, string.Empty));
                }

            foreach (string subDir in Directory.EnumerateDirectories(widgetsRoot))
            {
                string folderName = Path.GetFileName(subDir);
                if (string.IsNullOrWhiteSpace(folderName))
                {
                    continue;
                }

                if (HasTodoStoreFile(widgetsRoot, folderName) &&
                    seen.Add(folderName))
                {
                    ids.Add((folderName, string.Empty));
                }
            }
        }
        catch
        {
        }

        return ids;
    }

    private static bool IsItemOverdue(TodoItem item, DateTimeOffset nowLocal, DateOnly today)
    {
        if (item.IsCompleted || !item.DueDate.HasValue)
        {
            return false;
        }

        DateTimeOffset dueLocal = item.DueDate.Value.ToLocalTime();
        if (item.HasDueTime)
        {
            return dueLocal < nowLocal;
        }

        return DateOnly.FromDateTime(dueLocal.DateTime) < today;
    }

    private static string FormatDueText(TodoItem item)
    {
        if (!item.DueDate.HasValue)
        {
            return string.Empty;
        }

        DateTime local = item.DueDate.Value.ToLocalTime().DateTime;
        return item.HasDueTime
            ? local.ToString("MM-dd HH:mm", CultureInfo.InvariantCulture)
            : local.ToString("MM-dd", CultureInfo.InvariantCulture);
    }

    internal static string FormatMediaClock(TimeSpan span)
    {
        if (span <= TimeSpan.Zero)
        {
            return "00:00";
        }

        return span.TotalHours >= 1.0
            ? string.Create(CultureInfo.InvariantCulture, $"{(int)span.TotalHours:D2}:{span.Minutes:D2}:{span.Seconds:D2}")
            : string.Create(CultureInfo.InvariantCulture, $"{span.Minutes:D2}:{span.Seconds:D2}");
    }

    private static string TruncateText(string value, int maxChars) =>
        value.Length <= maxChars ? value : value[..maxChars];

    public static string GetSmtcCoverCacheDirectory() =>
        Path.Combine(DeskBoxDataPathService.Current.RootPath, "cache", "smtc-covers");

    private sealed class CallbackSubscription(Action onDispose) : IDisposable
    {
        private Action? _onDispose = onDispose;

        public void Dispose()
        {
            Interlocked.Exchange(ref _onDispose, null)?.Invoke();
        }
    }
}
