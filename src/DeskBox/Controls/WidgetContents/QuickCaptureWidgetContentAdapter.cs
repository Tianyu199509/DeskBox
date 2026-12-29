using DeskBox.Contracts;
using DeskBox.Helpers;
using DeskBox.Models;
using DeskBox.Services;
using DeskBox.ViewModels;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Windows.ApplicationModel.DataTransfer;

namespace DeskBox.Controls.WidgetContents;

/// <summary>
/// Residency adapter for Quick Capture. The adapter owns the view model and
/// the lazy view, so a cached group member keeps its data projection while the
/// leaf control stays a disposable view (roadmap P1-c).
/// </summary>
public sealed class QuickCaptureWidgetContentAdapter :
    WidgetContentAdapterBase,
    IWidgetFeedbackSource,
    IWidgetTransientStateContent,
    IWidgetResponsiveLayoutContent,
    IWidgetHostViewportContent,
    IWidgetInteractiveResizeContent,
    IWidgetAddActionContent,
    IWidgetGroupContentCacheable,
    IWidgetPerformanceAwareContent
{
    private readonly SettingsService _settingsService;
    private readonly LocalizationService _localizationService;
    private bool _isWindowVisible = true;
    private bool _isCompactCollapsed;

    public QuickCaptureWidgetContentAdapter(
        WidgetConfig config,
        QuickCaptureService quickCaptureService,
        SettingsService settingsService,
        LocalizationService localizationService,
        DispatcherQueue dispatcherQueue,
        Func<QuickCaptureWidgetViewModel, FrameworkElement>? viewFactory = null)
        : this(
            config,
            new QuickCaptureWidgetViewModel(
                config,
                quickCaptureService,
                settingsService,
                localizationService,
                dispatcherQueue),
            settingsService,
            localizationService,
            dispatcherQueue,
            viewFactory)
    {
    }

    private QuickCaptureWidgetContentAdapter(
        WidgetConfig config,
        QuickCaptureWidgetViewModel viewModel,
        SettingsService settingsService,
        LocalizationService localizationService,
        DispatcherQueue dispatcherQueue,
        Func<QuickCaptureWidgetViewModel, FrameworkElement>? viewFactory)
        : base(
            config,
            () => (viewFactory ?? (vm => new QuickCaptureSurfaceContent(
                vm,
                settingsService,
                localizationService,
                dispatcherQueue)))(viewModel))
    {
        ArgumentNullException.ThrowIfNull(viewModel);

        _settingsService = settingsService;
        _localizationService = localizationService;
        ViewModel = viewModel;
    }

    private bool ShouldKeepCollapsedViewWarm =>
        PerformanceSettingsPolicy.ResolveEffectiveKeepCapsuleContentWarm(_settingsService.Settings);

    public QuickCaptureWidgetViewModel ViewModel { get; }

    internal bool HasActiveReorderDrag =>
        MaterializedView is QuickCaptureSurfaceContent { HasActiveReorderDrag: true };

    internal bool HasActiveInlineOverlay =>
        MaterializedView is QuickCaptureSurfaceContent { HasActiveInlineOverlay: true };

    public bool HasActiveOutboundDrag =>
        !IsDisposed &&
        MaterializedView is QuickCaptureSurfaceContent { HasActiveOutboundDrag: true };

    public event EventHandler? OutboundDragCompleted;

    public bool IsReadyForReuse =>
        !IsDisposed &&
        (MaterializedView is QuickCaptureSurfaceContent content
            ? content.IsReadyForReuse
            : ViewModel.IsInitialized);

    public event EventHandler<WidgetFeedbackRequestedEventArgs>? FeedbackRequested;

    protected override void OnViewMaterialized(FrameworkElement view)
    {
        if (view is QuickCaptureSurfaceContent content)
        {
            content.FeedbackRequested += Content_FeedbackRequested;
            content.OutboundDragCompleted += Content_OutboundDragCompleted;
            content.OnCompactStateChanged(_isCompactCollapsed);
            content.OnWindowVisibilityChanged(_isWindowVisible);
            content.SyncFromResidentViewModel();
        }
    }

    protected override void OnHibernatingView(FrameworkElement view)
    {
        QuickCaptureSurfaceContent.QuickCaptureHibernatingWork? pendingWork = null;
        if (view is QuickCaptureSurfaceContent content)
        {
            pendingWork = content.ExtractAndReleasePendingWorkBeforeTeardown();
            content.FeedbackRequested -= Content_FeedbackRequested;
            content.OutboundDragCompleted -= Content_OutboundDragCompleted;
            content.DisposeLeafOnly();
        }

        if (pendingWork is not null)
        {
            _ = PersistHibernatingWorkAsync(pendingWork);
        }

        ViewModel.ReleaseAttachmentThumbnails();
        IconHelper.ClearCacheScope(TodoAttachmentViewModel.QuickCapturePreviewCacheScope);
    }

    private async Task PersistInlineAsync(QuickCaptureSurfaceContent.QuickCaptureHibernatingWork work)
    {
        if (work.InlineCreation is not { } request) return;
        try
        {
            var result = await ViewModel.SaveDraftAsync(request,
                EditorLineBreaks.Restore(work.InlineComposerDraft ?? string.Empty),
                work.PendingInlineAttachments ?? [], QuickCaptureAppearancePreset.Default,
                ViewModel.EditorContentFormat, keepView: true);
            if (!result.Saved) throw new IOException("note.unsaved_inline_draft");
        }
        catch (Exception ex)
        {
            App.Log($"[WidgetSurface] Quick Capture inline hibernate save failed hr=0x{ex.HResult:X8}");
        }

        if (IsDisposed || !request.IsCurrent) return;
        if (MaterializedView is QuickCaptureSurfaceContent live) live.ReconcileHibernatedInline(request.Owner);
        else if (HibernatedTransientState is QuickCaptureSurfaceContent.QuickCaptureSurfaceSwitchState state &&
                 state.InlineCreation == request.Owner)
            SaveHibernatedTransientState(state.ReconcileInline());
    }

    private async Task PersistHibernatingWorkAsync(
        QuickCaptureSurfaceContent.QuickCaptureHibernatingWork work)
    {
        try
        {
            // FlushPendingEditsForShutdown only supplies ExistingItem for a
            // dirty editor. Register it before awaiting a concurrent inline
            // save. An open reader or unchanged editor creates no write.
            QuickCaptureEndSessionDraft? existingEdit = null;
            if (work.ExistingItem is { } original &&
                HibernatedTransientState is QuickCaptureSurfaceContent.QuickCaptureSurfaceSwitchState captured &&
                captured.ExtendedState.BaseState.SelectedDetailItemId == original.Id)
            {
                existingEdit = new(work.Body, work.Appearance, work.ContentFormat, [],
                    ItemId: original.Id, Title: original.Title, ExpectedBody: work.ExpectedBody, RecoveryOnly: true);
                SaveHibernatedTransientState(captured with { PendingExistingEdit = existingEdit });
            }
            await PersistInlineAsync(work);
            if (work.IsCreatingDetail && work.Creation is { } creation)
            {
                var result = await ViewModel.SaveDraftAsync(creation, work.Body, work.PendingAttachments,
                    work.Appearance, work.ContentFormat, keepView: true);
                if (!result.Saved || result.Item is not { } created || string.IsNullOrWhiteSpace(created.Id))
                    throw new IOException("note.unsaved_detail_draft");

                if (!IsDisposed && creation.IsCurrent)
                {
                    await ViewModel.RefreshItemsAsync();
                    if (IsDisposed || !creation.IsCurrent) return;
                    if (MaterializedView is QuickCaptureSurfaceContent liveContent)
                    {
                        liveContent.PromoteHibernatedDraftToPersistedItem(created, creation.Owner);
                    }
                    else if (HasHibernatedTransientState)
                    {
                        if (HibernatedTransientState is QuickCaptureSurfaceContent.QuickCaptureSurfaceSwitchState switchState &&
                            switchState.ExtendedState.IsCreatingDetail &&
                            switchState.ExtendedState.Creation == creation.Owner)
                        {
                            SaveHibernatedTransientState(switchState with
                            {
                                ExtendedState = switchState.ExtendedState with
                                {
                                    BaseState = switchState.ExtendedState.BaseState with
                                    {
                                        SelectedDetailItemId = created.Id,
                                        IsDetailEditing = true,
                                        DetailDraft = null
                                    },
                                    IsCreatingDetail = false,
                                    Creation = null,
                                    HasAppearanceOverride = false,
                                    PendingDetailAttachments = null
                                }
                            });
                        }
                        else if (HibernatedTransientState is QuickCaptureExtendedTransientState savedState &&
                                 savedState.IsCreatingDetail && savedState.Creation == creation.Owner)
                        {
                            SaveHibernatedTransientState(savedState with
                            {
                                BaseState = savedState.BaseState with
                                {
                                    SelectedDetailItemId = created.Id,
                                    IsDetailEditing = true,
                                    DetailDraft = null
                                },
                                IsCreatingDetail = false,
                                Creation = null,
                                HasAppearanceOverride = false,
                                PendingDetailAttachments = null
                            });
                        }
                    }
                }

                return;
            }

            if (work.ExistingItem is { } existingItem && !string.IsNullOrWhiteSpace(work.Body))
            {
                var updated = await ViewModel.EditItemDetailsWithResultAsync(
                    existingItem, existingItem.Title, work.Body, work.Appearance, work.ContentFormat,
                    work.ExpectedBody);
                bool confirmed = updated.Saved;
                if (!updated.Saved && updated.Conflict && work.Body.Length <= QuickCaptureService.MaxItemBodyCharacters)
                {
                    var copy = await ViewModel.AddDetailedItemWithResultAsync(
                        existingItem.Title, work.Body, work.Appearance, work.ContentFormat);
                    confirmed = copy.Saved;
                    if (copy.Saved && !IsDisposed)
                        RaiseHibernatedFeedback(_localizationService.T("Content.ConflictCopy"),
                            WidgetFeedbackSeverity.Warning, "note-conflict-copy");
                }
                if (confirmed && existingEdit is not null &&
                    HibernatedTransientState is QuickCaptureSurfaceContent.QuickCaptureSurfaceSwitchState current)
                    SaveHibernatedTransientState(current.AcknowledgeExisting(existingEdit));
            }
        }
        catch (Exception ex)
        {
            App.Log($"[WidgetSurface] Quick Capture hibernate save failed hr=0x{ex.HResult:X8}");
        }
    }

    private void Content_FeedbackRequested(
        object? sender,
        WidgetFeedbackRequestedEventArgs e)
    {
        FeedbackRequested?.Invoke(this, e);
    }

    private void Content_OutboundDragCompleted(object? sender, EventArgs e)
    {
        OutboundDragCompleted?.Invoke(this, e);
    }

    public override Task InitializeAsync()
    {
        return MaterializedView is QuickCaptureSurfaceContent content
            ? content.InitializeContentAsync()
            : ViewModel.InitializeAsync();
    }

    public override Task RefreshAsync()
    {
        return ViewModel.RefreshItemsAsync();
    }

    public Task AddFromTitleButtonAsync()
    {
        return AsContent(View).AddFromTitleButtonAsync();
    }

    public override void ApplyAppearance()
    {
        if (MaterializedView is QuickCaptureSurfaceContent content)
        {
            content.ApplyAppearance();
        }
        else
        {
            ViewModel.ApplyAppearancePreview();
        }
    }

    public override void OnActivated()
    {
        if (MaterializedView is QuickCaptureSurfaceContent content)
        {
            content.OnActivated();
        }
    }

    public override void OnDeactivated()
    {
        if (MaterializedView is QuickCaptureSurfaceContent content)
        {
            content.OnDeactivated();
        }
    }

    public override void OnCompactStateChanged(bool collapsed)
    {
        _isCompactCollapsed = collapsed;
        if (MaterializedView is QuickCaptureSurfaceContent content)
        {
            content.OnCompactStateChanged(collapsed);
        }

        if (collapsed && !ShouldKeepCollapsedViewWarm)
        {
            ViewModel.ReleaseAttachmentThumbnails();
            IconHelper.ClearCacheScope(TodoAttachmentViewModel.QuickCapturePreviewCacheScope);
        }
    }

    public override void OnWindowVisibilityChanged(bool visible)
    {
        _isWindowVisible = visible;
        if (MaterializedView is QuickCaptureSurfaceContent content)
        {
            content.OnWindowVisibilityChanged(visible);
        }
        else if (!visible)
        {
            ViewModel.SuspendWindowRefresh();
        }
    }

    public override void OnWindowLongHidden()
    {
        // Keep any expanded live view intact; collapsed leaf hibernation is owned
        // exclusively by WidgetShell.HibernateHostedContentView().
        EffectivePerformanceSettings performance =
            PerformanceSettingsPolicy.Resolve(_settingsService.Settings);
        if (MaterializedView is null ||
            (!_isWindowVisible &&
             string.Equals(
                 performance.HiddenCacheCleanupScope,
                 PerformanceSettingsPolicy.HiddenCacheCleanupScopeAllRecreatable,
                 StringComparison.Ordinal)))
        {
            ViewModel.ReleaseAttachmentThumbnails();
            IconHelper.ClearCacheScope(TodoAttachmentViewModel.QuickCapturePreviewCacheScope);
        }
    }

    public void ApplyPerformanceSettings()
    {
        if (IsDisposed)
        {
            return;
        }

        if (_isCompactCollapsed && !ShouldKeepCollapsedViewWarm)
        {
            ViewModel.ReleaseAttachmentThumbnails();
            IconHelper.ClearCacheScope(TodoAttachmentViewModel.QuickCapturePreviewCacheScope);
        }
    }

    public override void OnWindowRevealCompleted()
    {
        if (MaterializedView is QuickCaptureSurfaceContent content)
        {
            content.OnWindowRevealCompleted();
        }
    }

    public void OnHostViewportSizeChanged(double width, double height)
    {
        if (MaterializedView is QuickCaptureSurfaceContent content)
        {
            content.OnHostViewportSizeChanged(width, height);
        }
    }

    public void BeginInteractiveResize(double contentWidth, double contentHeight)
    {
        if (MaterializedView is QuickCaptureSurfaceContent content)
        {
            content.BeginInteractiveResize(contentWidth, contentHeight);
        }
    }

    public void CompleteInteractiveResize(double contentWidth, double contentHeight)
    {
        if (MaterializedView is QuickCaptureSurfaceContent content)
        {
            content.CompleteInteractiveResize(contentWidth, contentHeight);
        }
    }

    public void BeginResponsiveLayoutTransition(
        double targetContentWidth,
        double targetContentHeight,
        bool isCollapsing)
    {
        if (MaterializedView is QuickCaptureSurfaceContent content)
        {
            content.BeginResponsiveLayoutTransition(
                targetContentWidth,
                targetContentHeight,
                isCollapsing);
        }
    }

    public void CompleteResponsiveLayoutTransition(
        double finalContentWidth,
        double finalContentHeight)
    {
        if (MaterializedView is QuickCaptureSurfaceContent content)
        {
            content.CompleteResponsiveLayoutTransition(
                finalContentWidth,
                finalContentHeight);
        }
    }

    public void CancelResponsiveLayoutTransition()
    {
        if (MaterializedView is QuickCaptureSurfaceContent content)
        {
            content.CancelResponsiveLayoutTransition();
        }
    }

    object? IWidgetTransientStateContent.CaptureTransientState()
    {
        if (MaterializedView is QuickCaptureSurfaceContent content)
        {
            return content.CaptureSwitchTransientState();
        }

        return HasHibernatedTransientState ? HibernatedTransientState : null;
    }

    void IWidgetTransientStateContent.RestoreTransientState(object? state)
    {
        if (MaterializedView is QuickCaptureSurfaceContent content)
        {
            content.RestoreSwitchTransientState(state);
            return;
        }

        SaveHibernatedTransientState(state);
    }

    internal Task RevealItemAsync(string? itemId)
    {
        return View is QuickCaptureSurfaceContent content
            ? content.RevealItemAsync(itemId)
            : Task.CompletedTask;
    }

    internal Task FlushForEndSession(QuickCaptureService store)
    {
        if (IsDisposed) return Task.CompletedTask;
        bool copy = SettingsService.NormalizeAttachmentStorageMode(
            _settingsService.Settings.QuickCapture.AttachmentStorageMode) == SettingsService.AttachmentStorageModeCopy;
        if (MaterializedView is not QuickCaptureSurfaceContent content)
        {
            return HibernatedTransientState is QuickCaptureSurfaceContent.QuickCaptureSurfaceSwitchState state
                ? Task.WhenAll(HibernatedDrafts(state, ViewModel.EditorContentFormat, ViewModel.IsPinnedView, copy)
                    .Select(draft => draft.PersistAsync(store)))
                : Task.CompletedTask;
        }
        if (content.FlushPendingEditsForShutdown() is not { } work) return Task.CompletedTask;
        var writes = new List<Task>();
        string body = EditorLineBreaks.Restore(work.InlineComposerDraft ?? string.Empty);
        if (!string.IsNullOrWhiteSpace(body) || work.PendingInlineAttachments is { Length: > 0 })
            writes.Add(new QuickCaptureEndSessionDraft(body, QuickCaptureAppearancePreset.Default,
                ViewModel.EditorContentFormat, work.PendingInlineAttachments ?? [], ViewModel.IsPinnedView, copy,
                Creation: work.InlineCreation).PersistAsync(store));
        if (work.IsCreatingDetail || work.ExistingItem is not null)
            writes.Add(new QuickCaptureEndSessionDraft(work.Body, work.Appearance, work.ContentFormat,
                work.PendingAttachments, ViewModel.IsPinnedView, copy, work.ExistingItem?.Id, work.ExistingItem?.Title,
                work.ExpectedBody, work.Creation).PersistAsync(store));
        return Task.WhenAll(writes);
    }

    internal static IEnumerable<QuickCaptureEndSessionDraft> HibernatedDrafts(
        QuickCaptureSurfaceContent.QuickCaptureSurfaceSwitchState state, TextContentFormat inlineFormat,
        bool pin, bool copy)
    {
        state = state.ReconcileInline();
        string inline = EditorLineBreaks.Restore(state.InlineComposerDraft ?? string.Empty);
        if (!string.IsNullOrWhiteSpace(inline) || state.PendingInlineAttachments is { Length: > 0 })
            yield return new(inline, QuickCaptureAppearancePreset.Default, inlineFormat,
                state.PendingInlineAttachments ?? [], pin, copy, Creation: state.InlineCreation?.Capture());

        var detail = state.ExtendedState;
        string body = EditorLineBreaks.Restore(detail.BaseState.DetailDraft ?? string.Empty);
        if (detail.IsCreatingDetail && detail.Creation?.Acknowledges(body) != true &&
            (!string.IsNullOrWhiteSpace(body) || detail.PendingDetailAttachments is { Length: > 0 }))
            yield return new(body, detail.DetailAppearance, detail.DetailContentFormat,
                detail.PendingDetailAttachments ?? [], pin, copy, Creation: detail.Creation?.Capture());
        else if (state.PendingExistingEdit is { } existing) yield return existing;
    }

    internal bool CanImportExternalDrop(DataPackageView? dataView)
    {
        return !IsDisposed && QuickCaptureSurfaceContent.CanImportExternalDrop(dataView);
    }

    internal async Task<bool> ImportExternalDropAsync(DataPackageView? dataView)
    {
        if (IsDisposed || dataView is null)
        {
            return false;
        }

        if (MaterializedView is QuickCaptureSurfaceContent content)
        {
            return await content.ImportExternalDropAsync(dataView);
        }

        try
        {
            if (DeskBoxDragData.TryGetTodoDragItems(dataView) is { Count: > 0 } todoItems)
            {
                int importedCount = await ViewModel.ImportTodoItemsAsync(todoItems);
                if (importedCount <= 0)
                {
                    return false;
                }

                RaiseHibernatedFeedback(
                    _localizationService.T("QuickCapture.Dropped"),
                    WidgetFeedbackSeverity.Success,
                    "quick-todo-drop");
                return true;
            }

            if (DeskBoxDragData.HasDroppedFiles(dataView))
            {
                using DroppedFileBatch batch =
                    await DeskBoxDragData.TryGetDroppedFilesAsync(dataView);
                return await ImportHibernatedNativeDroppedFilesAsync(
                    batch.Files,
                    targetItem: null);
            }

            string? text = await DeskBoxDragData.TryGetTextAsync(dataView);
            if (!string.IsNullOrWhiteSpace(text))
            {
                QuickCaptureWriteResult writeResult = await ViewModel.AddTextAsync(text);
                if (writeResult.Saved)
                {
                    RaiseHibernatedFeedback(
                        _localizationService.T("QuickCapture.Dropped"),
                        WidgetFeedbackSeverity.Success,
                        "quick-text-drop");
                    return true;
                }
            }

            return false;
        }
        catch (Exception ex)
        {
            App.Log(
                $"[WidgetSurface] Quick Capture external drop failed " +
                $"id={WidgetId}: {ex}");
            RaiseHibernatedFeedback(
                _localizationService.T("Common.OperationFailedRetry"),
                WidgetFeedbackSeverity.Error,
                "quick-external-drop-error");
            return false;
        }
    }

    internal Task<bool> ImportNativeDroppedFilesAsync(
        IReadOnlyList<DroppedFilePath> files,
        QuickCaptureItemViewModel? targetItem,
        int? screenX = null,
        int? screenY = null,
        IntPtr hostHwnd = default)
    {
        return MaterializedView is QuickCaptureSurfaceContent content
            ? content.ImportNativeDroppedFilesAsync(files, targetItem, screenX, screenY, hostHwnd)
            : ImportHibernatedNativeDroppedFilesAsync(files, targetItem);
    }

    internal async Task<bool> ImportNativeDroppedTextAsync(string text)
    {
        if (IsDisposed || string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        if (MaterializedView is QuickCaptureSurfaceContent content)
        {
            return await content.ImportNativeDroppedTextAsync(text);
        }

        QuickCaptureWriteResult writeResult = await ViewModel.AddTextAsync(text);
        if (writeResult.Saved)
        {
            RaiseHibernatedFeedback(
                _localizationService.T("QuickCapture.Dropped"),
                WidgetFeedbackSeverity.Success,
                "quick-text-drop");
            return true;
        }

        return false;
    }

    private async Task<bool> ImportHibernatedNativeDroppedFilesAsync(
        IReadOnlyList<DroppedFilePath> files,
        QuickCaptureItemViewModel? targetItem)
    {
        if (files.Count == 0 || IsDisposed)
        {
            return false;
        }

        try
        {
            QuickCaptureItemViewModel? imported = targetItem is null
                ? await ViewModel.AddItemWithAttachmentsAsync(files)
                : await ViewModel.AddAttachmentsAsync(targetItem, files);
            if (imported is null)
            {
                return false;
            }

            RaiseHibernatedFeedback(
                _localizationService.T("QuickCapture.Dropped"),
                WidgetFeedbackSeverity.Success,
                targetItem is null ? "quick-native-drop" : "quick-native-attach");
            return true;
        }
        catch (Exception ex)
        {
            App.Log(
                $"[WidgetSurface] Quick Capture native file drop failed " +
                $"id={WidgetId}: {ex}");
            RaiseHibernatedFeedback(
                _localizationService.T("Common.OperationFailedRetry"),
                WidgetFeedbackSeverity.Error,
                "quick-native-drop-error");
            return false;
        }
    }

    private void RaiseHibernatedFeedback(
        string message,
        WidgetFeedbackSeverity severity,
        string? deduplicationKey)
    {
        FeedbackRequested?.Invoke(
            this,
            new WidgetFeedbackRequestedEventArgs(
                new WidgetFeedbackRequest(
                    message,
                    severity,
                    deduplicationKey)));
    }

    private QuickCaptureSurfaceContent AsContent(FrameworkElement view)
    {
        return view as QuickCaptureSurfaceContent ??
            throw new InvalidOperationException(
                "Quick Capture content requires the surface leaf view.");
    }

    protected override void Dispose(bool disposing)
    {
        if (MaterializedView is QuickCaptureSurfaceContent content)
        {
            QuickCaptureSurfaceContent.QuickCaptureHibernatingWork? pendingWork =
                content.ExtractAndReleasePendingWorkBeforeTeardown();
            if (pendingWork is not null)
            {
                _ = PersistHibernatingWorkAsync(pendingWork);
            }

            // The leaf's dispose chain releases view subscriptions and
            // disposes the view model, matching the pre-adapter ownership.
            content.FeedbackRequested -= Content_FeedbackRequested;
            content.OutboundDragCompleted -= Content_OutboundDragCompleted;
            content.Dispose();
        }
        else
        {
            ViewModel.Dispose();
        }

        IconHelper.ClearCacheScope(TodoAttachmentViewModel.QuickCapturePreviewCacheScope);
    }
}
