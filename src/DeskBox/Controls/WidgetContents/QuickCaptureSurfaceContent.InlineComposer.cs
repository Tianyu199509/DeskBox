using DeskBox.Contracts;
using DeskBox.Helpers;
using DeskBox.Models;
using DeskBox.Platform;
using DeskBox.Services;
using DeskBox.ViewModels;
using Microsoft.UI;
using Microsoft.UI.Dispatching;
using DispatcherQueue = Microsoft.UI.Dispatching.DispatcherQueue;
using DispatcherQueueTimer = Microsoft.UI.Dispatching.DispatcherQueueTimer;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.Windows.Storage.Pickers;
using Windows.ApplicationModel.DataTransfer;
using Windows.System;
using Windows.UI;

namespace DeskBox.Controls.WidgetContents;

public sealed partial class QuickCaptureSurfaceContent
{
    private readonly List<DroppedFilePath> _pendingInlineAttachments = [];
    private readonly QuickCaptureMaterialBrushCache _materialBrushCache = new();
    private DispatcherQueueTimer? _relativeTimestampTimer;
    private bool _isInlineComposerOpen;
    private bool _isCommittingInlineComposer;
    private WidgetFeedbackRequestedEventArgs? _inlineSaveError;
    private long _inlineRevision;
    private long _inlinePasteSession;
    private readonly EditorCompositionSession _inlineComposition = new();
    private QuickCaptureDraftCommit _inlineCreation = new();
    private bool IsInlineSubmissionActive => _isCommittingInlineComposer || _inlineCreation.IsWriting;
    private string? _lastRenderedFilterChipSignature;
    private int _lastMaterialRefreshedTransitionToken = -1;
    private ElementTheme _lastMaterialRefreshedTheme = ElementTheme.Default;
    private int _lastMaterialRefreshedPreviewLines = -1;

    private void InitializeOptimizationHooks(DispatcherQueue dispatcherQueue)
    {
        _relativeTimestampTimer = dispatcherQueue.CreateTimer();
        _relativeTimestampTimer.Interval = TimeSpan.FromMinutes(1);
        _relativeTimestampTimer.IsRepeating = true;
        _relativeTimestampTimer.Tick += RelativeTimestampTimer_Tick;
        ViewModel.Items.CollectionChanged += OnQuickCaptureItemsCollectionChanged;
        _localizationService.LanguageChanged += OnOptimizationLanguageChanged;

        UpdateOptimizationLocalizedChrome();
        ApplyMaterialPaletteSwatches();
    }

    private void OnQuickCaptureItemsCollectionChanged(
        object? sender,
        System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
    {
        UpdateRelativeTimestampTimerState();
    }

    private bool ShouldRunRelativeTimestampTimer() =>
        !_isDisposed &&
        IsLoaded &&
        _isWindowVisible &&
        !_isCompactCollapsed &&
        ViewModel.Items.Count > 0;

    private void StartRelativeTimestampTimer()
    {
        if (ShouldRunRelativeTimestampTimer())
        {
            _relativeTimestampTimer?.Start();
        }
        else
        {
            _relativeTimestampTimer?.Stop();
        }
    }

    private void StopRelativeTimestampTimer()
    {
        _relativeTimestampTimer?.Stop();
    }

    internal void UpdateRelativeTimestampTimerState(bool refreshNowIfActive = false)
    {
        if (ShouldRunRelativeTimestampTimer())
        {
            if (_relativeTimestampTimer is { IsRunning: false })
            {
                _relativeTimestampTimer.Start();
            }

            if (refreshNowIfActive)
            {
                RefreshRealizedTimestamps();
            }
        }
        else
        {
            _relativeTimestampTimer?.Stop();
        }
    }

    private void DisposeOptimizationResources()
    {
        _inlineComposition.Detach();
        ViewModel.Items.CollectionChanged -= OnQuickCaptureItemsCollectionChanged;
        _localizationService.LanguageChanged -= OnOptimizationLanguageChanged;
        if (_relativeTimestampTimer is not null)
        {
            _relativeTimestampTimer.Stop();
            _relativeTimestampTimer.Tick -= RelativeTimestampTimer_Tick;
            _relativeTimestampTimer = null;
        }

        _pendingInlineAttachments.Clear();
        _materialBrushCache.Clear();
        InlineComposerAttachmentStrip?.ReleaseVisualHandlers();
    }

    private void OnOptimizationLanguageChanged()
    {
        if (_isDisposed)
        {
            return;
        }

        if (DispatcherQueue.HasThreadAccess)
        {
            UpdateOptimizationLocalizedChrome();
            RebuildFilterChipBar();
        }
        else
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                if (!_isDisposed)
                {
                    UpdateOptimizationLocalizedChrome();
                    RebuildFilterChipBar();
                }
            });
        }
    }

    private void RefreshRealizedTimestamps()
    {
        if (ItemsList?.ItemsPanelRoot is not Panel panel) return;
        foreach (UIElement child in panel.Children)
            if (child is ListViewItem { Content: QuickCaptureItemViewModel note })
                note.RefreshRelativeTimestamps();
    }

    private void RelativeTimestampTimer_Tick(DispatcherQueueTimer sender, object args)
    {
        if (_isDisposed || !IsLoaded || !_isWindowVisible)
        {
            return;
        }

        RefreshRealizedTimestamps();
    }

    private void UpdateOptimizationLocalizedChrome()
    {
        if (InlineComposerTextBox is not null)
        {
            InlineComposerTextBox.PlaceholderText = T("QuickCapture.InputPlaceholder");
            InlineComposerTextBox.FontSize = ViewModel.ContentTextSize;
        }

        if (InlineComposerAttachmentStrip is not null)
        {
            InlineComposerAttachmentStrip.RemoveAutomationName = T("QuickCapture.Detail.RemoveAttachment");
        }

        SetElementToolTipAndName(InlineComposerAttachButton, T("QuickCapture.AddFile"));
        SetElementToolTipAndName(InlineComposerExpandButton, T("QuickCapture.ExpandInput"));
        SetElementToolTipAndName(InlineComposerCancelButton, T("Common.Cancel"));
        RefreshAddNoteLabel();
        if (InlineComposerSaveButton is not null)
        {
            AutomationProperties.SetName(InlineComposerSaveButton, T("Common.Save"));
            ToolTipService.SetToolTip(InlineComposerSaveButton, T(
                ViewModel.EditorEnterBehavior == SettingsService.EditorEnterBehaviorEnterSaves
                    ? "Settings.ContentEditor.EnterBehavior.EnterSaves"
                    : "Settings.ContentEditor.EnterBehavior.CtrlEnterSaves"));
        }

        SetElementToolTipAndName(DetailPopoutButton, T("QuickCapture.Popout"));
        SetElementToolTipAndName(DetailMoreButton, T("Common.More"));
    }

    private static void SetElementToolTipAndName(UIElement? element, string text)
    {
        if (element is null)
        {
            return;
        }

        AutomationProperties.SetName(element, text);
        ToolTipService.SetToolTip(element, text);
    }

    private void ApplyMaterialPaletteSwatches()
    {
        bool isDark = ActualTheme == ElementTheme.Dark;
        if (PaperMaterialSwatch is not null)
        {
            PaperMaterialSwatch.Background = _materialBrushCache.GetSwatchBrush(
                QuickCaptureAppearancePreset.Paper,
                isDark);
        }

        if (YellowMaterialSwatch is not null)
        {
            YellowMaterialSwatch.Background = _materialBrushCache.GetSwatchBrush(
                QuickCaptureAppearancePreset.StickyYellow,
                isDark);
        }

        if (RoseMaterialSwatch is not null)
        {
            RoseMaterialSwatch.Background = _materialBrushCache.GetSwatchBrush(
                QuickCaptureAppearancePreset.Rose,
                isDark);
        }

        if (MintMaterialSwatch is not null)
        {
            MintMaterialSwatch.Background = _materialBrushCache.GetSwatchBrush(
                QuickCaptureAppearancePreset.Mint,
                isDark);
        }

        if (BlueMaterialSwatch is not null)
        {
            BlueMaterialSwatch.Background = _materialBrushCache.GetSwatchBrush(
                QuickCaptureAppearancePreset.MistBlue,
                isDark);
        }
    }

    private void EnsureInlineComposerRealized()
    {
        if (InlineComposerCard is null)
        {
            _ = FindName(nameof(InlineComposerCard));
            UpdateOptimizationLocalizedChrome();
        }
        if (InlineComposerTextBox is not null) _inlineComposition.Attach(InlineComposerTextBox);
    }

    private void OpenInlineComposer()
    {
        if (AddNoteButtonHost is null)
        {
            return;
        }

        EnsureInlineComposerRealized();
        if (InlineComposerCard is null || InlineComposerTextBox is null)
        {
            return;
        }

        bool wasOpen = _isInlineComposerOpen && InlineComposerCard.Visibility == Visibility.Visible;
        _isInlineComposerOpen = true;
        UpdateInlineComposerPresentation();
        if (!wasOpen && InlineComposerCard.Visibility == Visibility.Visible)
        {
            WidgetEditorMotion.Reveal(InlineComposerCard);
        }

        InteractionBreadcrumbRecorder.Record("qc-inline-open", $"dual={_isDualPane}");
        DeskBox.Views.WidgetWindowBase.TryActivateOwnerForKeyboardInput(
            this,
            "quick-capture-inline-composer",
            expectTextInput: true);
        DeskBox.Helpers.ImeCompositionGuard.AttachAncestors(InlineComposerTextBox);
        if (DispatcherQueue is { } dq)
        {
            DeskBox.Helpers.InlineEditorFocus.FocusWhenLoaded(
                InlineComposerTextBox,
                static tb => tb.SelectionStart = tb.Text.Length,
                dq,
                "QuickCaptureInlineComposer",
                canContinue: () => !_isDisposed && _isInlineComposerOpen);
        }
    }

    internal static bool ShouldApplyPendingFocusOnActivation(
        string? pendingFocusTarget,
        bool isInlineComposerOpen,
        bool isDetailEditing,
        bool isSearchExpanded)
    {
        if (string.IsNullOrEmpty(pendingFocusTarget))
        {
            return false;
        }

        if (isInlineComposerOpen || isDetailEditing || isSearchExpanded)
        {
            return pendingFocusTarget is "InlineComposer" or "DetailEditor" or "Search";
        }

        return true;
    }

    internal static string ResolveFocusTargetName(
        bool isInsideInlineComposer,
        bool isInsideDetailEditor,
        bool isInsideSearchBox,
        bool isItemsList)
    {
        if (isInsideInlineComposer)
        {
            return "InlineComposer";
        }

        if (isInsideDetailEditor)
        {
            return "DetailEditor";
        }

        if (isInsideSearchBox)
        {
            return "Search";
        }

        if (isItemsList)
        {
            return "Items";
        }

        return "Root";
    }

    private static bool IsVisualDescendantOrSelf(DependencyObject? candidate, DependencyObject? ancestor)
    {
        for (DependencyObject? current = candidate;
             current is not null && ancestor is not null;
             current = VisualTreeHelper.GetParent(current))
        {
            if (ReferenceEquals(current, ancestor))
            {
                return true;
            }
        }

        return false;
    }

    private bool IsTextInputSessionActiveOrFocused()
    {
        if (_isInlineComposerOpen || _isDetailEditing || ViewModel.IsSearchExpanded)
        {
            return true;
        }

        return XamlRoot is not null &&
               FocusManager.GetFocusedElement(XamlRoot) is DependencyObject focused &&
               TransientInputFocusGuard.IsInsideTextInputControl(focused);
    }

    private void RestoreInlineComposerTransientState(
        bool isOpen,
        string? draftText,
        DroppedFilePath[]? pendingAttachments,
        QuickCaptureDraftCommit? owner)
    {
        bool hasDraft = !string.IsNullOrWhiteSpace(draftText) ||
                        (pendingAttachments is { Length: > 0 });
        _inlinePasteSession++;
        _inlineCreation = owner ?? new();
        _inlineComposition.Reset();
        _isInlineComposerOpen = isOpen || hasDraft;
        if (_isInlineComposerOpen)
        {
            EnsureInlineComposerRealized();
        }
        if (InlineComposerTextBox is not null)
        {
            InlineComposerTextBox.Text = draftText ?? string.Empty;
        }

        _pendingInlineAttachments.Clear();
        if (pendingAttachments is { Length: > 0 })
        {
            _pendingInlineAttachments.AddRange(pendingAttachments);
        }

        RefreshInlineComposerAttachments();
        UpdateInlineComposerPresentation();
    }

    private void DismissInlineSaveError()
    {
        if (_inlineSaveError is not { } error) return;
        _inlineSaveError = null;
        FeedbackRequested?.Invoke(this, error.Dismiss());
    }

    private void CloseInlineComposer(bool clearDraft)
    {
        _inlinePasteSession++;
        _inlineComposition.Reset();
        DismissInlineSaveError();
        WidgetEditorMotion.Reset(InlineComposerCard);
        _isInlineComposerOpen = false;
        if (clearDraft)
        {
            _inlineCreation = new();
            if (InlineComposerTextBox is not null)
            {
                InlineComposerTextBox.Text = string.Empty;
            }

            _pendingInlineAttachments.Clear();
            RefreshInlineComposerAttachments();
        }

        UpdateInlineComposerPresentation();
    }

    private void RefreshAddNoteLabel()
    {
        if (AddNoteCardButton is null || AddNoteLabel is null) return;

        // Esc keeps the in-memory draft. Signal that it can be resumed
        // without putting the unsaved text on the desktop.
        bool resume = !_isInlineComposerOpen &&
            (!string.IsNullOrWhiteSpace(InlineComposerTextBox?.Text) || _pendingInlineAttachments.Count > 0);
        string label = resume ? T("Search.Resume.Note") : ViewModel.AddNoteText;
        AddNoteLabel.Text = label;
        AddNoteIcon.Glyph = resume ? "\uE70F" : "\uE710";
        AutomationProperties.SetName(AddNoteCardButton, label);

        // A folded draft replaces the Add action. Do not point to a missing
        // button, but retain empty search feedback when the input is hidden.
        EmptyNoteHintHost.Visibility = ViewModel.InputAreaVisibility == Visibility.Visible &&
            (_isInlineComposerOpen || resume) ? Visibility.Collapsed : Visibility.Visible;
    }

    private void UpdateInlineComposerPresentation()
    {
        if (AddNoteButtonHost is null)
        {
            return;
        }

        RefreshAddNoteLabel();
        bool inputAllowed = ViewModel.InputAreaVisibility == Visibility.Visible;
        bool showInline = _isInlineComposerOpen && inputAllowed;
        if (showInline)
        {
            EnsureInlineComposerRealized();
        }
        AddNoteButtonHost.Visibility = showInline ? Visibility.Collapsed : Visibility.Visible;
        if (InlineComposerCard is not null)
        {
            InlineComposerCard.Visibility = showInline ? Visibility.Visible : Visibility.Collapsed;
        }
        if (InlineComposerTextBox is not null)
        {
            InlineComposerTextBox.FontSize = ViewModel.ContentTextSize;
        }

        UpdateInlineComposerSaveButtonState();
    }

    private void UpdateInlineComposerSaveButtonState()
    {
        if (InlineComposerSaveButton is null)
        {
            return;
        }

        bool canSave = !IsInlineSubmissionActive && (!string.IsNullOrWhiteSpace(InlineComposerTextBox?.Text) ||
                       _pendingInlineAttachments.Count > 0);
        InlineComposerSaveButton.IsEnabled = canSave;
    }

    private void InlineComposerTextBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        _inlineRevision++;
        if (!_isInlineComposerOpen) RefreshAddNoteLabel();
        UpdateInlineComposerSaveButtonState();
    }

    private void RefreshInlineComposerAttachments()
    {
        if (InlineComposerAttachmentStrip is null)
        {
            return;
        }

        TodoAttachmentViewModel[] attachments = _pendingInlineAttachments
            .Select(file => new TodoAttachmentViewModel(new TodoAttachment
            {
                FilePath = file.Path,
                DisplayName = file.DisplayName,
                Type = AttachmentStorageService.GetAttachmentType(file.Path)
            }))
            .ToArray();
        InlineComposerAttachmentStrip.ItemsSource = attachments.Cast<object>().ToArray();
        InlineComposerAttachmentStrip.CanRemove = !IsInlineSubmissionActive;
        InlineComposerAttachmentStrip.Visibility = attachments.Length > 0
            ? Visibility.Visible
            : Visibility.Collapsed;
        UpdateInlineComposerSaveButtonState();
    }

    internal void ReconcileHibernatedInline(QuickCaptureDraftCommit owner)
    {
        if (_isDisposed || _inlineCreation != owner || owner.IsWriting) return;
        if (owner.HasReceipt)
        {
            _inlinePasteSession++;
            _pendingInlineAttachments.Clear();
            bool saved = owner.Acknowledges(EditorLineBreaks.Restore(InlineComposerTextBox?.Text ?? string.Empty));
            if (saved) CloseInlineComposer(clearDraft: true);
            else if (!owner.LastWriteFailed) _inlineCreation = new();
        }
        RefreshInlineComposerAttachments();
        UpdateInlineComposerSaveButtonState();
    }

    private async Task CommitInlineComposerAsync(bool closeAfterSave = false)
    {
        if (IsInlineSubmissionActive || InlineComposerTextBox is null)
        {
            return;
        }

        string body = InlineComposerTextBox.Text ?? string.Empty;
        if (string.IsNullOrWhiteSpace(body) && _pendingInlineAttachments.Count == 0)
        {
            return;
        }

        if (body.Length > QuickCaptureService.MaxItemBodyCharacters)
        {
            ShowLongNoteWarning(body);
            return;
        }
        if (_inlineComposition.Active) return;
        _inlinePasteSession++;
        long revision = _inlineRevision;
        var request = _inlineCreation.Capture();
        _isCommittingInlineComposer = true;
        bool persisted = false;
        UpdateInlineComposerSaveButtonState();
        try
        {
            DroppedFilePath[] attachments = _pendingInlineAttachments.ToArray();
            var result = await ViewModel.SaveDraftAsync(request, EditorLineBreaks.Restore(body), attachments,
                QuickCaptureAppearancePreset.Default, ViewModel.EditorContentFormat);
            if (!result.Saved || result.Item is null) throw new IOException("Quick Capture write failed.");
            persisted = true;
            if (_isDisposed || _inlineCreation != request.Owner || !request.IsCurrent) return;
            _inlineCreation = new();
            DismissInlineSaveError();
            ReportBodyTruncation(result);
            bool unchanged = revision == _inlineRevision && !result.WasTruncated && InlineComposerTextBox.Text == body;
            if (unchanged)
            {
                InlineComposerTextBox.Text = string.Empty;
            }
            foreach (var saved in attachments) _pendingInlineAttachments.Remove(saved);
            var savedRow = ViewModel.Items.FirstOrDefault(i => i.Id == result.Item.Id);
            if (savedRow is not null)
            {
                ItemsList.ScrollIntoView(savedRow);
            }
            RefreshInlineComposerAttachments();
            if (closeAfterSave && unchanged && _pendingInlineAttachments.Count == 0)
            {
                CloseInlineComposer(clearDraft: false);
            }

            if (savedRow is null)
            {
                if (!result.WasTruncated)
                    RaiseFeedback(T("QuickCapture.Saved"), WidgetFeedbackSeverity.Success, "quick-inline-saved");
            }
            else if (WindowsCompatibilityService.ShouldAnimate)
            {
                DispatcherQueue.TryEnqueue(() =>
                {
                    if (!_isDisposed && IsLoaded && !_isResponsiveLayoutTransitionActive &&
                        ItemsList.ContainerFromItem(savedRow) is ListViewItem { ContentTemplateRoot: Border card } &&
                        ReferenceEquals(card.DataContext, savedRow))
                    {
                        WidgetEditorMotion.Added(card);
                    }
                });
            }
            DispatcherQueue.TryEnqueue(() =>
            {
                if (!_isDisposed && _isInlineComposerOpen)
                {
                    InlineComposerTextBox.Focus(FocusState.Programmatic);
                }
            });
        }
        catch (Exception ex)
        {
            App.Log($"[QuickCaptureSurface] Inline composer persisted={persisted}: {ex.Message}");
            if (_isDisposed || persisted || _inlineCreation != request.Owner || !request.IsCurrent) return;
            _inlineSaveError = new(new WidgetFeedbackRequest(
                T("Common.OperationFailedRetry"), WidgetFeedbackSeverity.Error, "quick-inline-save-error"));
            FeedbackRequested?.Invoke(this, _inlineSaveError);
        }
        finally
        {
            _isCommittingInlineComposer = false;
            if (!_isDisposed) UpdateInlineComposerSaveButtonState();
        }
    }

    private async Task PromoteInlineComposerToDetailAsync()
    {
        if (IsInlineSubmissionActive) return;
        var owner = _inlineCreation;
        string draftBody = InlineComposerTextBox?.Text ?? string.Empty;
        DroppedFilePath[] draftAttachments = _pendingInlineAttachments.ToArray();
        long revision = _inlineRevision;
        await OpenNewDetailAsync();
        if (!_isCreatingDetail || _isDisposed || _detailHasUnsavedChanges) return;
        if (owner == _inlineCreation && !IsInlineSubmissionActive &&
            revision == _inlineRevision && _pendingInlineAttachments.SequenceEqual(draftAttachments))
            CloseInlineComposer(clearDraft: true);
        else
        {
            // Input changed while a different note was being flushed. The
            // current draft owns the attachments, never promote a stale copy.
            ClearDetailForViewChange();
            RefreshDetailPresentation();
            OpenInlineComposer();
            return;
        }

        if (!string.IsNullOrEmpty(draftBody))
        {
            SetDetailEditorText(draftBody);
            MarkDetailDirty();
        }

        if (draftAttachments.Length > 0)
        {
            _pendingDetailAttachments.AddRange(draftAttachments);
            MarkDetailDirty();
            RefreshDetailAttachments();
        }

        DispatcherQueue.TryEnqueue(() =>
        {
            if (!_isDisposed && _isDetailEditing)
            {
                EnsureDetailMarkdownEditorRealized().FocusEditor(moveCaretToEnd: true);
            }
        });
    }

    private async void InlineComposerTextBox_PreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (_inlineComposition.Ignores(e))
        {
            return;
        }

        if (e.Key == VirtualKey.Enter)
        {
            bool ctrl = Win32Helper.IsKeyPressed(VirtualKey.Control);
            bool shift = Win32Helper.IsKeyPressed(VirtualKey.Shift);
            string enterBehavior = SettingsService.NormalizeEditorEnterBehavior(ViewModel.EditorEnterBehavior);
            bool continueMarkdownList = ViewModel.EditorContentFormat == TextContentFormat.Markdown;

            if (!shift && SettingsService.ShouldSubmitEditorOnEnter(enterBehavior, ctrl))
            {
                e.Handled = true;
                if (!e.KeyStatus.WasKeyDown) await CommitInlineComposerAsync();
                return;
            }

            if (enterBehavior == SettingsService.EditorEnterBehaviorEnterSaves && (ctrl || shift))
            {
                e.Handled = true;
                InsertInlineComposerNewLineAtSelection();
                return;
            }

            if (!ctrl && !shift && continueMarkdownList &&
                MarkdownListContinuationHelper.TryContinueListOnEnter(InlineComposerTextBox))
            {
                e.Handled = true;
                return;
            }

            return;
        }

        if (e.Key == VirtualKey.Escape)
        {
            e.Handled = true;
            bool isEmpty = string.IsNullOrWhiteSpace(InlineComposerTextBox.Text) &&
                           _pendingInlineAttachments.Count == 0;
            CloseInlineComposer(clearDraft: isEmpty);
        }
    }

    private void InsertInlineComposerNewLineAtSelection()
    {
        if (InlineComposerTextBox is null)
        {
            return;
        }

        bool continueMarkdownList = ViewModel.EditorContentFormat == TextContentFormat.Markdown;
        MarkdownListContinuationHelper.InsertNewlinePreservingUndo(
            InlineComposerTextBox,
            continueMarkdownList);
    }

    private async void InlineComposerTextBox_Paste(object sender, TextControlPasteEventArgs e)
    {
        try
        {
            await PasteInlineComposerAsync(e);
        }
        catch (Exception ex)
        {
            App.Log($"[QuickCaptureSurface] Inline paste failed hr=0x{ex.HResult:X8}");
        }
    }

    private async Task PasteInlineComposerAsync(TextControlPasteEventArgs e)
    {
        var view = ClipboardAccess.TryGetContent();
        if (view is null || _isDisposed || !_isInlineComposerOpen || IsInlineSubmissionActive)
        {
            e.Handled = true;
            return;
        }

        var input = InlineComposerTextBox;
        long session = _inlinePasteSession;
        var Current = CaptureInlineAttachmentTarget();

        if (QuickCapturePaste.PreferText(view))
        {
            if (ViewModel.EditorContentFormat != TextContentFormat.Markdown || input.SelectionLength == 0)
                return; // Normal paste belongs to the native undo stack.
            var selection = EditorPasteSelection.Capture(input, session, _inlineRevision);
            // Suppress native insertion before awaiting the delayed provider.
            e.Handled = true;
            string text = await ClipboardAccess.ReadTextAsync(view);
            if (string.IsNullOrEmpty(text) || !Current() ||
                !selection.Matches(input, _inlinePasteSession, _inlineRevision)) return;
            string insert = MarkdownSourceEditor.TryFormatSmartUrlPaste(selection.SelectedText, text, out string link)
                ? link : text;
            input.SelectedText = insert;
            input.Select(Math.Min(selection.Start + insert.Length, input.Text.Length), 0);
            return;
        }

        e.Handled = true;
        using var paste = await QuickCapturePaste.ReadAttachmentsAsync(view);
        if (!paste.IsEmpty && await paste.AppendToDraftAsync(_pendingInlineAttachments, Current))
            RefreshInlineComposerAttachments();
    }

    private async void InlineComposerAttachButton_Click(object sender, RoutedEventArgs e)
    {
        var current = CaptureInlineAttachmentTarget();
        if (!current()) return;
        try
        {
            IntPtr owner = ResolveHostOwnerWindowHandle();
            IReadOnlyList<string> files = await FileOpenPickerService.PickMultipleFilesAsync(
                owner,
                [],
                PickerLocationId.Desktop);
            if (!current()) return;
            foreach (string path in files.Where(p => !string.IsNullOrWhiteSpace(p) && File.Exists(p)))
            {
                if (!_pendingInlineAttachments.Any(existing =>
                        string.Equals(existing.Path, path, StringComparison.OrdinalIgnoreCase)))
                {
                    _pendingInlineAttachments.Add(new DroppedFilePath(
                        path,
                        Path.GetFileName(path),
                        ForceManagedCopy: false));
                }
            }

            RefreshInlineComposerAttachments();
        }
        catch (Exception ex)
        {
            App.Log($"[QuickCaptureSurface] Inline attach failed: {ex.Message}");
        }
    }

    private async void InlineComposerExpandButton_Click(object sender, RoutedEventArgs e)
    {
        await PromoteInlineComposerToDetailAsync();
    }

    private void InlineComposerCancelButton_Click(object sender, RoutedEventArgs e)
    {
        if (IsInlineSubmissionActive) return;
        QuickCapturePaste.Release(_pendingInlineAttachments);
        CloseInlineComposer(clearDraft: true);
    }

    private async void InlineComposerSaveButton_Click(object sender, RoutedEventArgs e)
    {
        await CommitInlineComposerAsync(closeAfterSave: true);
    }

    private void InlineComposerAttachmentStrip_RemoveRequested(
        object? sender,
        AttachmentTileEventArgs e)
    {
        if (IsInlineSubmissionActive) return;
        QuickCapturePaste.Remove(_pendingInlineAttachments, e.Attachment.FilePath);
        RefreshInlineComposerAttachments();
    }

    private void RebuildFilterChipBarIfNeeded()
    {
        if (FilterChipScrollViewer is null || FilterChipPanel is null)
        {
            return;
        }

        string signature = BuildFilterChipBarSignature(ViewModel.FilterChips);
        if (string.Equals(_lastRenderedFilterChipSignature, signature, StringComparison.Ordinal))
        {
            return;
        }

        RebuildFilterChipBar();
    }

    private string BuildFilterChipBarSignature(IReadOnlyList<QuickCaptureFilterChipDescriptor> chips)
    {
        if (chips.Count == 0)
        {
            return $"{(int)ActualTheme}:empty";
        }

        var sb = new System.Text.StringBuilder((chips.Count * 24) + 16);
        sb.Append((int)ActualTheme)
          .Append(':')
          .Append(Math.Round(ViewModel.SecondaryTextSize, 2))
          .Append(':');
        for (int i = 0; i < chips.Count; i++)
        {
            QuickCaptureFilterChipDescriptor chip = chips[i];
            sb.Append(chip.Key)
              .Append('|')
              .Append(chip.Label)
              .Append('|')
              .Append(chip.Count)
              .Append('|')
              .Append(chip.IsSelected ? '1' : '0')
              .Append(';');
        }

        return sb.ToString();
    }

    private void RefreshItemMaterialSurfacesIfNeeded()
    {
        if (!_detailHasUnsavedChanges &&
            _lastMaterialRefreshedTransitionToken == ViewModel.ItemsViewTransitionToken &&
            _lastMaterialRefreshedTheme == ActualTheme &&
            _lastMaterialRefreshedPreviewLines == ViewModel.ItemPreviewLineCount)
        {
            return;
        }

        RefreshItemMaterialSurfaces();
    }

    private void MarkItemMaterialSurfacesRefreshed()
    {
        _lastMaterialRefreshedTransitionToken = ViewModel.ItemsViewTransitionToken;
        _lastMaterialRefreshedTheme = ActualTheme;
        _lastMaterialRefreshedPreviewLines = ViewModel.ItemPreviewLineCount;
    }

    private void InvalidateFilterAndMaterialSurfaceCaches()
    {
        _lastRenderedFilterChipSignature = null;
        _lastMaterialRefreshedTransitionToken = -1;
    }

    private const double CompactChipWidth = 310;

    private void FilterChipScrollViewer_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if ((e.PreviousSize.Width < CompactChipWidth) != (e.NewSize.Width < CompactChipWidth))
        {
            RebuildFilterChipBar();
        }
    }

    private void RebuildFilterChipBar()
    {
        if (FilterChipScrollViewer is null || FilterChipPanel is null)
        {
            return;
        }

        IReadOnlyList<QuickCaptureFilterChipDescriptor> chips = ViewModel.FilterChips;
        _lastRenderedFilterChipSignature = BuildFilterChipBarSignature(chips);
        FilterChipPanel.Children.Clear();
        if (chips.Count == 0)
        {
            FilterChipScrollViewer.Visibility = Visibility.Collapsed;
            return;
        }

        Color lineColor = NeutralInteractionBrush.Line(this);
        Color fillColor = NeutralInteractionBrush.Fill(this);
        Brush defaultCardBrush = ResolveBrush(
            "CardBackgroundFillColorDefaultBrush",
            Color.FromArgb(0x18, 0xFF, 0xFF, 0xFF));
        Brush primaryText = ResolveBrush("TextFillColorPrimaryBrush", Colors.White);
        Brush secondaryText = ResolveBrush("TextFillColorSecondaryBrush", Colors.Gray);
        double chipFontSize = Math.Max(11, ViewModel.SecondaryTextSize);

        bool compact = FilterChipScrollViewer.ActualWidth < CompactChipWidth;
        foreach (QuickCaptureFilterChipDescriptor chip in chips)
        {
            string caption = $"{chip.Label} {chip.Count}";
            var button = new Button
            {
                MinHeight = 24,
                MinWidth = 0,
                Height = 24,
                Padding = compact ? new Thickness(5, 1, 5, 1) : new Thickness(7, 1, 7, 1),
                CornerRadius = new CornerRadius(6),
                Background = chip.IsSelected ? new SolidColorBrush(fillColor) : defaultCardBrush,
                BorderBrush = chip.IsSelected
                    ? new SolidColorBrush(lineColor)
                    : new SolidColorBrush(Colors.Transparent),
                BorderThickness = new Thickness(1),
                Content = new TextBlock
                {
                    Text = compact ? chip.Label : caption,
                    FontSize = chipFontSize,
                    FontWeight = chip.IsSelected ? FontWeights.SemiBold : FontWeights.Normal,
                    Foreground = chip.IsSelected ? primaryText : secondaryText,
                    VerticalAlignment = VerticalAlignment.Center
                }
            };

            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(button, caption);
            if (compact)
            {
                ToolTipService.SetToolTip(button, caption);
            }

            QuickCaptureFilterChipDescriptor captured = chip;
            button.Click += (_, _) =>
            {
                if (captured.IsArchiveChip)
                {
                    ViewModel.ToggleShowArchived();
                }
                else
                {
                    ViewModel.ToggleTagFilter(captured.Key);
                }
            };

            FilterChipPanel.Children.Add(button);
        }

        FilterChipScrollViewer.Visibility = Visibility.Visible;
    }

    private void ApplyQuickCaptureItemCardPresentation(
        Border border,
        QuickCaptureItemViewModel? item)
    {
        TextBlock? titleBlock = FindQuickCaptureVisualChild<TextBlock>(border, "ItemTitleTextBlock");
        TextBlock? summaryBlock = FindQuickCaptureVisualChild<TextBlock>(border, "ItemSummaryTextBlock");
        FontIcon? pinBadge = FindQuickCaptureVisualChild<FontIcon>(border, "ItemPinnedBadgeIcon");
        TextBlock? timestampBlock = FindQuickCaptureVisualChild<TextBlock>(border, "ItemTimestampTextBlock");
        TextBlock? checklistBlock = FindQuickCaptureVisualChild<TextBlock>(border, "ItemChecklistBadgeTextBlock");
        TextBlock? attachmentBlock = FindQuickCaptureVisualChild<TextBlock>(border, "ItemAttachmentBadgeTextBlock");
        TextBlock? tagsBlock = FindQuickCaptureVisualChild<TextBlock>(border, "ItemTagsTextBlock");

        if (item is null)
        {
            if (summaryBlock is not null)
            {
                summaryBlock.Visibility = Visibility.Collapsed;
                summaryBlock.TextHighlighters.Clear();
            }

            titleBlock?.TextHighlighters.Clear();
            if (pinBadge is not null)
            {
                pinBadge.Visibility = Visibility.Collapsed;
            }

            if (checklistBlock is not null)
            {
                checklistBlock.Visibility = Visibility.Collapsed;
            }

            if (attachmentBlock is not null)
            {
                attachmentBlock.Visibility = Visibility.Collapsed;
            }

            if (tagsBlock is not null)
            {
                tagsBlock.Visibility = Visibility.Collapsed;
            }

            return;
        }

        int previewLines = Math.Max(1, ViewModel.ItemPreviewLineCount);
        bool searchingBody = !string.IsNullOrWhiteSpace(item.SearchKeyword) &&
            !item.DisplayTitleLine.Contains(item.SearchKeyword, StringComparison.OrdinalIgnoreCase) &&
            item.Body.Contains(item.SearchKeyword, StringComparison.OrdinalIgnoreCase);
        bool showTwoTier = item.HasDisplaySummary && previewLines > 1;
        string? matchingLine = searchingBody ? item.PreviewSnippet() : null;
        if (titleBlock is not null)
        {
            titleBlock.Text = showTwoTier ? item.DisplayTitleLine : matchingLine ?? item.DisplayText;
            titleBlock.MaxLines = showTwoTier ? 1 : previewLines;
            titleBlock.FontWeight = (showTwoTier || previewLines == 1 || !string.IsNullOrWhiteSpace(item.Title))
                ? FontWeights.SemiBold
                : FontWeights.Normal;
            ApplySearchTextHighlight(border, titleBlock, item.SearchKeyword);
        }

        if (summaryBlock is not null)
        {
            if (showTwoTier)
            {
                summaryBlock.Text = (matchingLine ?? item.DisplaySummaryText).Replace("☑", "✓", StringComparison.Ordinal);
                summaryBlock.FontSize = Math.Max(11, item.TextSize - 1);
                summaryBlock.MaxLines = Math.Max(1, previewLines - 1);
                summaryBlock.Visibility = Visibility.Visible;
                ApplySearchTextHighlight(border, summaryBlock, item.SearchKeyword);
            }
            else
            {
                summaryBlock.Text = string.Empty;
                summaryBlock.Visibility = Visibility.Collapsed;
                summaryBlock.TextHighlighters.Clear();
            }
        }

        if (pinBadge is not null)
        {
            pinBadge.Visibility = item.PinnedBadgeVisibility;
        }

        if (timestampBlock is not null)
        {
            ToolTipService.SetToolTip(timestampBlock, item.TimestampTooltipText);
        }

        double metaSize = item.SecondaryTextSize;
        if (checklistBlock is not null)
        {
            if (item.HasChecklist)
            {
                checklistBlock.Text = item.ChecklistBadgeText;
                checklistBlock.FontSize = metaSize;
                checklistBlock.Visibility = Visibility.Visible;
            }
            else
            {
                checklistBlock.Visibility = Visibility.Collapsed;
            }
        }

        if (attachmentBlock is not null)
        {
            if (item.Attachments.Count > 0)
            {
                attachmentBlock.Text = item.AttachmentSummaryText;
                attachmentBlock.FontSize = metaSize;
                attachmentBlock.Visibility = Visibility.Visible;
            }
            else
            {
                attachmentBlock.Visibility = Visibility.Collapsed;
            }
        }

        if (tagsBlock is not null)
        {
            if (item.HasTags)
            {
                tagsBlock.Text = item.TagsSummaryText;
                ToolTipService.SetToolTip(tagsBlock, tagsBlock.Text);
                tagsBlock.FontSize = metaSize;
                tagsBlock.Visibility = Visibility.Visible;
            }
            else
            {
                tagsBlock.Visibility = Visibility.Collapsed;
            }
        }
    }

    private void ApplySearchTextHighlight(
        FrameworkElement scope,
        TextBlock textBlock,
        string? rawKeyword)
    {
        textBlock.TextHighlighters.Clear();
        if (string.IsNullOrWhiteSpace(rawKeyword) || string.IsNullOrEmpty(textBlock.Text))
        {
            return;
        }

        string keyword = rawKeyword.Trim();
        if (keyword.StartsWith('#') && keyword.Length > 1)
        {
            keyword = keyword[1..];
        }

        if (keyword.Length == 0)
        {
            return;
        }

        string text = textBlock.Text;
        int searchFrom = 0;
        TextHighlighter? highlighter = null;
        while (searchFrom < text.Length)
        {
            int matchIndex = text.IndexOf(keyword, searchFrom, StringComparison.CurrentCultureIgnoreCase);
            if (matchIndex < 0)
            {
                break;
            }

            highlighter ??= new TextHighlighter
            {
                Background = new SolidColorBrush(NeutralInteractionBrush.Fill(scope)),
                Foreground = ResolveBrush("TextFillColorPrimaryBrush", Colors.White)
            };
            highlighter.Ranges.Add(new TextRange
            {
                StartIndex = matchIndex,
                Length = keyword.Length
            });
            searchFrom = matchIndex + keyword.Length;
        }

        if (highlighter is not null)
        {
            textBlock.TextHighlighters.Add(highlighter);
        }
    }
}
