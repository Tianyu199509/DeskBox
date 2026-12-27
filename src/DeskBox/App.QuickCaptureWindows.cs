using DeskBox.Models;
using DeskBox.Platform;
using DeskBox.Services;
using DeskBox.Views;

namespace DeskBox;

public partial class App
{
    private QuickCaptureWindowCoordinator? _quickCaptureWindowCoordinator;

    internal QuickCaptureWindowCoordinator EnsureQuickCaptureWindowCoordinator()
    {
        return _quickCaptureWindowCoordinator ??= new QuickCaptureWindowCoordinator(
            QuickCaptureService,
            SettingsService,
            ThemeService,
            LocalizationService);
    }

    public void OpenQuickCapturePopoutWindow(
        string itemId,
        bool startAlwaysOnTop = false,
        bool startEditing = false)
    {
        if (string.IsNullOrWhiteSpace(itemId))
        {
            return;
        }

        EnsureQuickCaptureWindowCoordinator().OpenOrActivatePopout(
            itemId,
            startAlwaysOnTop,
            startEditing);
    }

    private void ConfigureCaptureKeys(Services.GlobalHotkeyService service)
    {
        if (WidgetManager is not { } manager) return;
        manager.CaptureHotkeys = service;
        service.CaptureRequested = async kind =>
        {
            if (kind == Models.WidgetKind.QuickCapture) ShowQuickJotWindow();
            else if (kind == Models.WidgetKind.Todo)
                await manager.CreateTodoWidgetAsync(focusNewInput: true, revealPeers: false);
        };
    }

    public void ShowQuickJotWindow()
    {
        IntPtr prev = Win32Helper.GetForegroundWindow();
        EnsureQuickCaptureWindowCoordinator().ShowQuickJot(prev);
    }

    private void AppendQuickCapturePopoutWindowHandles(List<IntPtr> handles)
    {
        _quickCaptureWindowCoordinator?.AppendNonTopmostHandles(handles);
    }

    private SearchEngineService CreateConfiguredSearchEngineService()
    {
        return new SearchEngineService(
            SettingsService,
            LocalizationService,
            _everythingSearchService!,
            QuickCaptureService,
            clipboardItemsProvider: GetClipboardItemsForSearchAsync,
            frecencyBoostProvider: _searchHistoryService is { } history
                ? history.GetFrecencyBoost
                : null,
            clipboardPreviewImageResolver: clip =>
                ClipboardRuntimePolicy.IsHistoryInUse(SettingsService.Settings)
                    ? EnsureClipboardHistoryService().ResolveThumbnailPath(clip)
                    : null,
            clipboardProgressiveOcrTrigger: TriggerClipboardSearchOcrAsync)
        {
            History = _searchHistoryService
        };
    }

    private CancellationTokenSource? _globalSearchClipboardOcrCts;
    private int _globalSearchClipboardOcrRunning;

    internal void CancelGlobalSearchClipboardOcr()
    {
        if (Interlocked.Exchange(ref _globalSearchClipboardOcrCts, null) is { } cts)
        {
            try
            {
                cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }

    private static int CountPendingSearchOcrImages(IReadOnlyList<ClipboardHistoryItem> items)
    {
        int count = 0;
        for (int i = 0; i < items.Count; i++)
        {
            if (ClipboardHistoryService.IsEligibleForProgressiveSearchOcr(items[i]))
            {
                count++;
            }
        }

        return count;
    }

    private Task TriggerClipboardSearchOcrAsync(CancellationToken unusedSearchToken)
    {
        _ = unusedSearchToken;
        if (IsShuttingDown ||
            !ClipboardOcrService.IsSupported ||
            !ClipboardRuntimePolicy.IsHistoryInUse(SettingsService.Settings))
        {
            return Task.CompletedTask;
        }

        if (Volatile.Read(ref _globalSearchClipboardOcrRunning) == 1)
        {
            return Task.CompletedTask;
        }

        CancelGlobalSearchClipboardOcr();
        var cts = new CancellationTokenSource();
        CancellationToken token = cts.Token;
        _globalSearchClipboardOcrCts = cts;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(350, token).ConfigureAwait(false);
                if (IsShuttingDown ||
                    token.IsCancellationRequested ||
                    _searchPopupWindow is not { IsPopupVisible: true })
                {
                    return;
                }

                if (Interlocked.CompareExchange(ref _globalSearchClipboardOcrRunning, 1, 0) != 0)
                {
                    return;
                }

                try
                {
                    ClipboardHistoryService service = EnsureClipboardHistoryService();
                    while (!IsShuttingDown &&
                           !token.IsCancellationRequested &&
                           _searchPopupWindow is { IsPopupVisible: true })
                    {
                        int beforePending = CountPendingSearchOcrImages(service.Items);
                        if (beforePending == 0)
                        {
                            break;
                        }

                        _ = await service
                            .ScanPendingImagesForSearchAsync(maxImages: 14, token)
                            .ConfigureAwait(false);
                        int afterPending = CountPendingSearchOcrImages(service.Items);
                        if (afterPending == 0 || afterPending >= beforePending)
                        {
                            break;
                        }
                    }
                }
                finally
                {
                    Volatile.Write(ref _globalSearchClipboardOcrRunning, 0);
                }
            }
            catch (OperationCanceledException)
            {
            }
            finally
            {
                _ = Interlocked.CompareExchange(ref _globalSearchClipboardOcrCts, null, cts);
                cts.Dispose();
            }
        });

        return Task.CompletedTask;
    }

    private async Task<IReadOnlyList<ClipboardHistoryItem>> GetClipboardItemsForSearchAsync(
        CancellationToken cancellationToken)
    {
        if (IsShuttingDown ||
            !ClipboardRuntimePolicy.IsHistoryInUse(SettingsService.Settings))
        {
            return [];
        }

        cancellationToken.ThrowIfCancellationRequested();
        return await EnsureClipboardHistoryService().GetItemsAsync().ConfigureAwait(false);
    }

    private async Task HandleQuickCaptureSearchActionAsync(string actionId)
    {
        if (string.IsNullOrWhiteSpace(actionId))
        {
            return;
        }

        if (string.Equals(actionId, "quick-jot", StringComparison.Ordinal))
        {
            ShowQuickJotWindow();
            return;
        }

        const string openSettingsPrefix = "open-settings:";
        if (actionId.StartsWith(openSettingsPrefix, StringComparison.Ordinal))
        {
            string target = actionId[openSettingsPrefix.Length..].Trim();
            if (!string.IsNullOrWhiteSpace(target))
            {
                ShowSettings(target);
            }
            return;
        }

        if (actionId.StartsWith(SearchWebAndUrlEvaluator.OpenUrlActionPrefix, StringComparison.Ordinal))
        {
            string targetUrl = actionId[SearchWebAndUrlEvaluator.OpenUrlActionPrefix.Length..].Trim();
            _ = SearchWebAndUrlEvaluator.TryLaunchSafeExternalUriAsync(targetUrl);
            return;
        }

        if (actionId.StartsWith(SearchWebAndUrlEvaluator.WebSearchActionPrefix, StringComparison.Ordinal))
        {
            string searchUrl = actionId[SearchWebAndUrlEvaluator.WebSearchActionPrefix.Length..].Trim();
            _ = SearchWebAndUrlEvaluator.TryLaunchSafeExternalUriAsync(searchUrl);
            return;
        }

        const string copyCalcPrefix = "copy-calc:";
        if (actionId.StartsWith(copyCalcPrefix, StringComparison.Ordinal))
        {
            string calcText = actionId[copyCalcPrefix.Length..];
            if (!string.IsNullOrEmpty(calcText))
            {
                await CopyPlainTextToSystemClipboardAsync(calcText);
            }
            return;
        }

        const string clipboardCopyPrefix = "clipboard-copy:";
        if (actionId.StartsWith(clipboardCopyPrefix, StringComparison.Ordinal))
        {
            string clipId = actionId[clipboardCopyPrefix.Length..].Trim();
            if (!string.IsNullOrWhiteSpace(clipId) &&
                ClipboardRuntimePolicy.IsHistoryInUse(SettingsService.Settings))
            {
                ClipboardHistoryService clipService = EnsureClipboardHistoryService();
                IReadOnlyList<ClipboardHistoryItem> items = await clipService.GetItemsAsync();
                ClipboardHistoryItem? matched = items.FirstOrDefault(
                    x => string.Equals(x.Id, clipId, StringComparison.Ordinal));
                if (matched is not null)
                {
                    await clipService.CopyItemToClipboardAsync(matched);
                }
            }
            return;
        }

        const string quickTodoOpenPrefix = "quick-todo-open:";
        if (actionId.StartsWith(quickTodoOpenPrefix, StringComparison.Ordinal))
        {
            string todoText = actionId[quickTodoOpenPrefix.Length..].Trim();
            if (!string.IsNullOrWhiteSpace(todoText))
            {
                await QuickCreateTodoFromSearchAsync(todoText, openAfterSave: true);
            }
            return;
        }

        const string quickTodoPrefix = "quick-todo:";
        if (actionId.StartsWith(quickTodoPrefix, StringComparison.Ordinal))
        {
            string todoText = actionId[quickTodoPrefix.Length..].Trim();
            if (!string.IsNullOrWhiteSpace(todoText))
            {
                await QuickCreateTodoFromSearchAsync(todoText, openAfterSave: false);
            }
            return;
        }

        const string quickNoteOpenPrefix = "quick-note-open:";
        if (actionId.StartsWith(quickNoteOpenPrefix, StringComparison.Ordinal))
        {
            string body = actionId[quickNoteOpenPrefix.Length..].Trim();
            if (!string.IsNullOrWhiteSpace(body))
            {
                await QuickCreateNoteFromSearchAsync(body, openAfterSave: true);
            }
            return;
        }

        const string quickNotePrefix = "quick-note:";
        if (actionId.StartsWith(quickNotePrefix, StringComparison.Ordinal))
        {
            string body = actionId[quickNotePrefix.Length..].Trim();
            if (!string.IsNullOrWhiteSpace(body))
            {
                await QuickCreateNoteFromSearchAsync(body, openAfterSave: false);
            }
        }
    }

    private static async Task CopyPlainTextToSystemClipboardAsync(string value)
    {
        try
        {
            var dataPackage = new Windows.ApplicationModel.DataTransfer.DataPackage();
            dataPackage.SetText(value);
            if (await Platform.ClipboardAccess.TryWriteAsync(dataPackage))
                DeskBoxClipboardWriteScope.MarkText(value);
            else
                Log("[Search] Clipboard unavailable.");
        }
        catch (Exception ex)
        {
            Log($"[Search] Failed to copy calculation result to clipboard: {ex.Message}");
        }
    }

    private Task QuickCreateTodoFromSearchAsync(string todoText, bool openAfterSave = false)
    {
        var schedule = Helpers.TodoNaturalDateParser.Parse(todoText, DateTimeOffset.Now, SettingsService.Settings.Todo);
        if (!schedule.CanSave && schedule.Visible)
        {
            // Finish closing the selected result before reopening the unresolved draft.
            UiDispatcherQueue.TryEnqueue(() => OpenSearchPopupWithQuery("+ " + todoText));
            return Task.CompletedTask;
        }
        return SaveSearchTodoAsync(schedule, openAfterSave);
    }

    private async Task SaveSearchTodoAsync(Helpers.TodoSchedule schedule, bool openAfterSave)
    {
        var result = await CreateTodoItemWithResultFromTextAsync(schedule.Title, schedule);
        if (!result.Succeeded)
        {
            return;
        }

        if (SettingsService.Settings.Search.SearchSaveHistory)
        {
            EnsureSearchHistoryService()?.RecordResult(new Models.SearchResultItem
            {
                Kind = Models.SearchResultKind.Todo,
                Title = result.NormalizedText,
                Subtitle = LocalizationService.T("Search.Tab.Todo"),
                TodoWidgetId = result.WidgetId,
                TodoItemId = result.ItemId
            });
        }

        if (openAfterSave)
        {
            if (WidgetManager is not null && !string.IsNullOrWhiteSpace(result.WidgetId))
            {
                await WidgetManager.ShowTodoReminderTargetAsync(
                    result.WidgetId,
                    result.ItemId,
                    preferTodayFilter: false);
            }
            return;
        }

        TryShowSearchQuickCreateHudForTodo(result.NormalizedText, result.WidgetId, result.ItemId);
    }

    private async Task QuickCreateNoteFromSearchAsync(string body, bool openAfterSave = false)
    {
        if (QuickCaptureService is null ||
            string.IsNullOrWhiteSpace(body) ||
            !FeatureWidgetSettings.IsEnabled(SettingsService.Settings, WidgetKind.QuickCapture))
        {
            return;
        }

        TextContentFormat format = string.Equals(
            SettingsService.NormalizeQuickCaptureFormat(
                SettingsService.Settings.QuickCapture.QuickCaptureDefaultFormat),
            SettingsService.QuickCaptureFormatPlainText,
            StringComparison.Ordinal)
            ? TextContentFormat.PlainText
            : TextContentFormat.Markdown;
        var writeResult = await QuickCaptureService.AddDetailedItemWithResultAsync(
            null,
            body,
            QuickCaptureAppearancePreset.Default,
            pin: false,
            contentFormat: format);
        if (!writeResult.Saved || writeResult.Item is null)
        {
            return;
        }

        string createdItemId = writeResult.Item.Id;
        if (SettingsService.Settings.Search.SearchSaveHistory)
        {
            string noteTitle = body.Replace("\r\n", "\n", StringComparison.Ordinal)
                .Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .FirstOrDefault()?.Trim() ?? body.Trim();
            EnsureSearchHistoryService()?.RecordResult(new Models.SearchResultItem
            {
                Kind = Models.SearchResultKind.QuickCapture,
                Title = noteTitle,
                Subtitle = LocalizationService.T("Search.Tab.Note"),
                QuickCaptureItemId = createdItemId
            });
        }

        if (openAfterSave)
        {
            if (WidgetManager is not null)
            {
                var window = await WidgetManager.CreateOrShowQuickCaptureWidgetAsync();
                await window.RevealItemAsync(createdItemId);
            }
            return;
        }

        TryShowSearchQuickCreateHudForNote(body, createdItemId);
    }

    internal void TryShowSearchQuickCreateHudForTodo(
        string? rawText,
        string? widgetId,
        string? itemId)
    {
        if (!SettingsService.Settings.Search.SearchQuickCreateShowHud)
        {
            return;
        }

        string snippet = FormatHudSnippet(rawText);
        string message = string.IsNullOrWhiteSpace(snippet)
            ? LocalizationService.T("Search.Action.AttachedToTodo")
            : string.Format(LocalizationService.T("Search.QuickCreate.HudSavedTodoFormat"), snippet);
        string actionLabel = LocalizationService.T("Search.QuickCreate.HudViewTodo");
        Func<Task>? onAction = !string.IsNullOrWhiteSpace(widgetId)
            ? async () =>
            {
                if (WidgetManager is not null)
                {
                    await WidgetManager.ShowTodoReminderTargetAsync(
                        widgetId,
                        itemId,
                        preferTodayFilter: false);
                }
            }
            : null;

        DesktopToastHudService.Shared.TryShow(
            new DesktopToastRequest(
                HintId: string.Empty,
                Message: message,
                Severity: DesktopToastSeverity.Success,
                Priority: DesktopToastPriority.ContextualGuide,
                ActionButtonText: onAction is not null ? actionLabel : null,
                OnActionAsync: onAction,
                ShowDismissButton: true,
                DurationMs: 4200),
            SettingsService);
    }

    internal void TryShowSearchQuickCreateHudForNote(
        string? rawText,
        string? itemId)
    {
        if (!SettingsService.Settings.Search.SearchQuickCreateShowHud)
        {
            return;
        }

        string snippet = FormatHudSnippet(rawText);
        string message = string.IsNullOrWhiteSpace(snippet)
            ? LocalizationService.T("Search.Action.SavedToNote")
            : string.Format(LocalizationService.T("Search.QuickCreate.HudSavedNoteFormat"), snippet);
        string actionLabel = LocalizationService.T("Search.QuickCreate.HudViewNote");
        Func<Task>? onAction = !string.IsNullOrWhiteSpace(itemId)
            ? async () =>
            {
                if (WidgetManager is not null)
                {
                    var window = await WidgetManager.CreateOrShowQuickCaptureWidgetAsync();
                    await window.RevealItemAsync(itemId);
                }
            }
            : null;

        DesktopToastHudService.Shared.TryShow(
            new DesktopToastRequest(
                HintId: string.Empty,
                Message: message,
                Severity: DesktopToastSeverity.Success,
                Priority: DesktopToastPriority.ContextualGuide,
                ActionButtonText: onAction is not null ? actionLabel : null,
                OnActionAsync: onAction,
                ShowDismissButton: true,
                DurationMs: 4200),
            SettingsService);
    }

    internal static string FormatHudSnippet(string? rawText)
    {
        if (string.IsNullOrWhiteSpace(rawText))
        {
            return string.Empty;
        }

        string singleLine = rawText
            .Replace("\r\n", " ", StringComparison.Ordinal)
            .Replace('\r', ' ')
            .Replace('\n', ' ')
            .Replace('\u2028', ' ') // LINE SEPARATOR — also breaks TextBlock lines
            .Replace('\u2029', ' ') // PARAGRAPH SEPARATOR — also breaks TextBlock lines
            .Replace('\u0085', ' ') // NEL — also breaks TextBlock lines
            .Trim();
        if (singleLine.Length <= 28)
        {
            return singleLine;
        }

        int cut = 28;
        // Never split a surrogate pair: when position 28 lands on a high
        // surrogate (emoji, extended ideographs), back off one code unit so
        // the pair is excluded as a whole instead of rendering U+FFFD.
        if (char.IsHighSurrogate(singleLine[cut - 1]))
        {
            cut--;
        }

        return string.Concat(singleLine.AsSpan(0, cut), "…");
    }

    public async Task<bool> CreateTodoItemFromTextAsync(string todoText)
    {
        var result = await CreateTodoItemWithResultFromTextAsync(todoText);
        return result.Succeeded;
    }

    internal async Task<(bool Succeeded, string? WidgetId, string? ItemId, string NormalizedText)> CreateTodoItemWithResultFromTextAsync(string todoText, Helpers.TodoSchedule? schedule = null)
    {
        if (WidgetManager is null ||
            string.IsNullOrWhiteSpace(todoText) ||
            !FeatureWidgetSettings.IsEnabled(SettingsService.Settings, WidgetKind.Todo))
        {
            return (false, null, null, string.Empty);
        }

        string normalized = todoText
            .Replace("\r\n", " ", StringComparison.Ordinal)
            .Replace('\r', ' ')
            .Replace('\n', ' ')
            .Trim();
        if (normalized.Length == 0)
        {
            return (false, null, null, string.Empty);
        }

        if (normalized.Length > 240)
        {
            int cut = 240;
            if (char.IsHighSurrogate(normalized[cut - 1]))
            {
                cut--;
            }

            normalized = string.Concat(normalized.AsSpan(0, cut), "…");
        }

        WidgetConfig? todoConfig = SettingsService.Settings.WidgetLayout.Widgets
            .FirstOrDefault(w =>
                w.WidgetKind == WidgetKind.Todo &&
                !w.IsDisabled &&
                !SettingsService.Settings.WidgetLayout.DeletedWidgetIds.Contains(w.Id, StringComparer.Ordinal));
        if (todoConfig is null)
        {
            ContentWidgetWindow createdWindow = await WidgetManager.CreateTodoWidgetAsync();
            todoConfig = SettingsService.Settings.WidgetLayout.Widgets
                .FirstOrDefault(w => string.Equals(w.Id, createdWindow.Identity.WidgetId, StringComparison.Ordinal));
            if (todoConfig is null)
            {
                return (false, null, null, string.Empty);
            }
        }

        string newItemId = Guid.NewGuid().ToString("N");
        if (schedule is not null) schedule = schedule with { Title = normalized };
        bool? liveAdded = schedule is { Due: not null }
            ? await WidgetManager.TryAddScheduledTodoItemAsync(todoConfig.Id, schedule, newItemId)
            : await WidgetManager.TryAddExternalTodoItemAsync(
                todoConfig.Id, normalized, dueDate: null, DeskBox.ViewModels.TodoPriority.Normal, newItemId);
        if (liveAdded is not null)
        {
            return liveAdded.Value
                ? (true, todoConfig.Id, newItemId, normalized)
                : (false, null, null, string.Empty);
        }

        var store = new TodoWidgetStore(todoConfig.Id);
        TodoWidgetData data = await store.LoadAsync();
        bool addToBottom = SettingsService.NormalizeTodoNewTaskPosition(
                               SettingsService.Settings.Todo.TodoNewTaskPosition) ==
                           SettingsService.TodoNewTaskPositionBottom;
        int sortOrder = addToBottom
            ? (data.Items.Count == 0 ? 0 : data.Items.Max(i => i.SortOrder) + 1)
            : (data.Items.Count == 0 ? 0 : data.Items.Min(i => i.SortOrder) - 1);
        DateTimeOffset now = DateTimeOffset.UtcNow;
        var item = new TodoItem
        {
            Id = newItemId,
            Text = normalized,
            SortOrder = sortOrder,
            CreatedAt = now,
            UpdatedAt = now
        };
        schedule?.ApplyTo(item);
        if (addToBottom)
        {
            data.Items.Add(item);
        }
        else
        {
            data.Items.Insert(0, item);
        }

        await store.SaveAsync(data);
        await WidgetManager.RefreshTodoWidgetAsync(todoConfig.Id);
        return (true, todoConfig.Id, item.Id, normalized);
    }

    public async Task<bool> SaveClipboardHistoryItemToQuickCaptureAsync(ClipboardHistoryItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (QuickCaptureService is null ||
            !FeatureWidgetSettings.IsEnabled(SettingsService.Settings, WidgetKind.QuickCapture))
        {
            return false;
        }

        ClipboardHistoryService clipService = EnsureClipboardHistoryService();
        switch (item.Kind)
        {
            case ClipboardItemKind.Image:
            {
                string? imagePath = clipService.GetAbsolutePath(item.ImageRelativePath);
                if (!string.IsNullOrWhiteSpace(imagePath) && File.Exists(imagePath))
                {
                    return await QuickCaptureService.AddImageFileItemAsync(imagePath) is not null;
                }

                return false;
            }

            case ClipboardItemKind.Files:
            {
                string[] existingFiles = item.FilePaths.Where(File.Exists).ToArray();
                if (existingFiles.Length > 0)
                {
                    return await QuickCaptureService.AddItemWithAttachmentsAsync(
                        existingFiles,
                        copyToManagedStorage: false) is not null;
                }

                if (item.FilePaths.Count > 0)
                {
                    await QuickCaptureService.AddItemAsync(string.Join(Environment.NewLine, item.FilePaths));
                    return true;
                }

                return false;
            }

            default:
            {
                string text = await clipService.GetFullTextAsync(item);
                if (!string.IsNullOrWhiteSpace(text))
                {
                    await QuickCaptureService.AddItemAsync(text);
                    return true;
                }

                return false;
            }
        }
    }
}
