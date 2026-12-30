using DeskBox.Helpers;
using DeskBox.Models;
using DeskBox.Platform;
using DeskBox.Services;
using DeskBox.ViewModels;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.ApplicationModel.DataTransfer;
using Windows.System;

namespace DeskBox.Controls.WidgetContents;

public sealed partial class QuickCaptureSurfaceContent
{
    private Func<bool> CaptureInlineAttachmentTarget()
    {
        var editor = InlineComposerTextBox;
        var model = ViewModel;
        long session = _inlinePasteSession;
        return () => !_isDisposed && IsLoaded && model == ViewModel && session == _inlinePasteSession &&
            _isInlineComposerOpen && !IsInlineSubmissionActive && !_inlineCreation.HasReceipt && editor == InlineComposerTextBox;
    }

    private Func<bool> CaptureDetailAttachmentTarget()
    {
        var editor = DetailMarkdownEditor;
        long? session = editor?.PasteSession;
        var model = ViewModel;
        var id = _detailItem?.Id;
        bool editing = _isDetailEditing, draft = _isCreatingDetail;
        return () => !_isDisposed && IsLoaded && model == ViewModel && editor == DetailMarkdownEditor &&
            editor?.PasteSession == session && _isDetailEditing == editing && _isCreatingDetail == draft &&
            _detailItem?.Id == id && !(draft && (_isSavingDetail || _detailCreation.HasClaim));
    }

    private void WireDetailEditorOptimizationEvents(MarkdownSourceEditor editor)
    {
        editor.CancelRequested += DetailMarkdownEditor_CancelRequested;
        editor.RichPasteRequested += DetailMarkdownEditor_RichPasteRequested;
    }

    private void UnwireDetailEditorOptimizationEvents(MarkdownSourceEditor editor)
    {
        editor.CancelRequested -= DetailMarkdownEditor_CancelRequested;
        editor.RichPasteRequested -= DetailMarkdownEditor_RichPasteRequested;
    }

    private async void DetailMarkdownEditor_CancelRequested(object? sender, EventArgs e)
    {
        if (_isDisposed || !_isDetailEditing)
        {
            return;
        }

        if (_isCreatingDetail)
        {
            await NavigateBackFromDetailAsync();
            return;
        }

        await SaveDetailAsync(completeEditing: true);
    }

    private async void DetailMarkdownEditor_RichPasteRequested(
        object? sender, MarkdownClipboardPasteEventArgs e)
    {
        if (_isDisposed || !_isDetailEditing || sender is not MarkdownSourceEditor editor) return;
        var target = _detailItem;
        bool draft = _isCreatingDetail;
        if (!draft && target is null) return;
        var Current = CaptureDetailAttachmentTarget();
        if (editor != DetailMarkdownEditor || !Current()) return;

        var deferral = e.GetDeferral();
        try
        {
            using var paste = await QuickCapturePaste.ReadAttachmentsAsync(e.DataView);
            if (!Current() || paste.IsEmpty) return;
            if (draft)
            {
                if (await paste.AppendToDraftAsync(_pendingDetailAttachments, Current))
                {
                    MarkDetailDirty();
                    RefreshDetailAttachments();
                    e.Handled = true;
                }
                return;
            }

            var updated = paste.Image is { } png
                ? await ViewModel.AddClipboardImageBytesAttachmentAsync(target!, png)
                : await ViewModel.AddAttachmentsAsync(target!, paste.Files);
            if (!Current() || updated is null || updated.Id != target!.Id) return;
            _detailItem = updated;
            RefreshDetailAttachments();
            if (paste.Image is not null)
                RaiseFeedback(T("QuickCapture.PastedScreenshot"), WidgetFeedbackSeverity.Success, "quick-paste-screenshot");
            e.Handled = true;
        }
        catch (Exception ex)
        {
            App.Log($"[QuickCaptureSurface] Rich paste failed hr=0x{ex.HResult:X8}");
            if (Current()) RaiseFeedback(T("Common.OperationFailedRetry"), WidgetFeedbackSeverity.Error, "quick-paste-error");
        }
        finally { deferral.Complete(); }
    }

    private async Task<bool> TryPasteIntoListAsync()
    {
        var dataView = ClipboardAccess.TryGetContent();
        if (dataView is null) return false;
        var model = ViewModel;
        var view = model.SelectedView;
        bool Current() => !_isDisposed && IsLoaded && model == ViewModel && model.SelectedView == view &&
            ListPage.Visibility == Visibility.Visible;
        try
        {
            if (QuickCapturePaste.PreferText(dataView))
            {
                var text = (await ClipboardAccess.ReadTextAsync(dataView))?.Trim();
                if (!Current() || string.IsNullOrEmpty(text)) return false;
                var result = await model.AddDetailedItemWithResultAsync(null, text,
                    QuickCaptureAppearancePreset.Default, model.EditorContentFormat);
                if (Current())
                {
                    ReportBodyTruncation(result);
                    if (result.Saved) RaiseFeedback(T("QuickCapture.Saved"), WidgetFeedbackSeverity.Success, "quick-paste-text");
                }
                return result.Saved;
            }

            // Ctrl+V on the list always creates a list entry. The active
            // editor may change during clipboard access, so do not reroute
            // through drag/drop hit testing on completion.
            using var paste = await QuickCapturePaste.ReadAttachmentsAsync(dataView);
            if (!Current() || paste.IsEmpty) return false;
            var created = paste.Image is { } png
                ? await model.AddClipboardImageBytesAsync(png)
                : await model.AddItemWithAttachmentsAsync(paste.Files);
            if (Current() && created is not null)
                RaiseFeedback(T(paste.Image is null ? "QuickCapture.Saved" : "QuickCapture.PastedScreenshot"),
                    WidgetFeedbackSeverity.Success, "quick-list-paste");
            return created is not null;
        }
        catch (Exception ex)
        {
            App.Log($"[QuickCaptureSurface] List paste failed hr=0x{ex.HResult:X8}");
            if (Current()) RaiseFeedback(T("Common.OperationFailedRetry"), WidgetFeedbackSeverity.Error, "quick-list-paste-error");
            return false;
        }
    }

    private void ResponsiveContentGrid_PointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        if (_isDisposed || !Win32Helper.IsKeyPressed(VirtualKey.Control))
        {
            return;
        }

        int delta = e.GetCurrentPoint(ResponsiveContentGrid).Properties.MouseWheelDelta;
        if (delta == 0)
        {
            return;
        }

        double step = delta > 0 ? 1.0 : -1.0;
        var qcSlice = _settingsService.Settings.QuickCapture;
        double baseSize = _settingsService.Settings.WidgetShell.TextSize;
        bool overDetail = IsElementInsideAncestor(e.OriginalSource as DependencyObject, DetailPage);

        if (overDetail)
        {
            double current = SettingsService.NormalizeTextSize(
                qcSlice.QuickCaptureContentTextSize > 0 ? qcSlice.QuickCaptureContentTextSize : baseSize);
            double next = SettingsService.NormalizeTextSize(current + step);
            if (Math.Abs(next - current) > 0.01)
            {
                qcSlice.QuickCaptureContentTextSize = next;
                _settingsService.SaveDebounced();
            }
        }
        else
        {
            double current = SettingsService.NormalizeTextSize(
                qcSlice.QuickCaptureListTextSize > 0 ? qcSlice.QuickCaptureListTextSize : baseSize);
            double next = SettingsService.NormalizeTextSize(current + step);
            if (Math.Abs(next - current) > 0.01)
            {
                qcSlice.QuickCaptureListTextSize = next;
                _settingsService.SaveDebounced();
            }
        }

        e.Handled = true;
    }

    private static bool IsElementInsideAncestor(DependencyObject? element, DependencyObject? ancestor)
    {
        if (element is null || ancestor is null)
        {
            return false;
        }

        DependencyObject? current = element;
        while (current is not null)
        {
            if (ReferenceEquals(current, ancestor))
            {
                return true;
            }

            current = VisualTreeHelper.GetParent(current);
        }

        return false;
    }

    private async void Surface_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (_isDisposed || ImeCompositionGuard.IsImeCompositionKeyEvent(e))
        {
            return;
        }

        bool ctrl = Win32Helper.IsKeyPressed(VirtualKey.Control);
        bool alt = Win32Helper.IsKeyPressed(VirtualKey.Menu);
        bool shift = Win32Helper.IsKeyPressed(VirtualKey.Shift);
        object? focused = XamlRoot is null ? null : FocusManager.GetFocusedElement(XamlRoot);
        bool isTextInputFocused = focused is TextBox or RichEditBox;

        if (alt && !ctrl && !shift && e.Key == VirtualKey.Left)
        {
            if (!_isDualPane && _showDetailInSinglePane)
            {
                e.Handled = true;
                await NavigateBackFromDetailAsync();
            }
            return;
        }

        if (ctrl && !alt && !shift && e.Key == VirtualKey.Z)
        {
            if (!isTextInputFocused && _lastUndoAction is { } undoAction)
            {
                e.Handled = true;
                await undoAction();
            }
            return;
        }

        if (ctrl && !alt && !shift && e.Key == VirtualKey.F)
        {
            e.Handled = true;
            if (!_isDualPane && _showDetailInSinglePane)
            {
                await NavigateBackFromDetailAsync();
                if (_showDetailInSinglePane)
                {
                    return;
                }
            }

            ExpandAndFocusSearch();
            return;
        }

        if (ctrl && !alt && !shift && e.Key == VirtualKey.N)
        {
            e.Handled = true;
            if (ListPage.Visibility == Visibility.Visible &&
                ViewModel.InputAreaVisibility == Visibility.Visible)
            {
                OpenInlineComposer();
            }
            else
            {
                await AddFromTitleButtonAsync();
            }
            return;
        }

        if (!ctrl && !alt && !shift &&
            !isTextInputFocused &&
            e.Key == VirtualKey.Escape &&
            !_isDualPane &&
            _showDetailInSinglePane &&
            !_isDetailEditing)
        {
            e.Handled = true;
            await NavigateBackFromDetailAsync();
        }
    }

    private async void Surface_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (_isDisposed)
        {
            return;
        }

        PointerPointProperties props = e.GetCurrentPoint(ResponsiveContentGrid).Properties;
        if (props.PointerUpdateKind == PointerUpdateKind.XButton1Pressed &&
            !_isDualPane &&
            _showDetailInSinglePane)
        {
            e.Handled = true;
            await NavigateBackFromDetailAsync();
        }
    }

    private bool HasOwnerKeyboardFocus() =>
        _isWindowActivated &&
        DeskBox.Views.WidgetWindowBase.IsOwnerWindowKeyboardFocused(this);

    private void UpdateOwnerFocusSelectionVisuals()
    {
        if (_isDisposed || ItemsList is null)
        {
            return;
        }

        if (ItemsList.ItemsPanelRoot is not Panel panel) return;
        bool hasKeyboardFocus = HasOwnerKeyboardFocus();
        foreach (UIElement child in panel.Children)
        {
            if (child is ListViewItem container)
            {
                if (FindQuickCaptureVisualChild<FrameworkElement>(container, "SelectionIndicator") is { } indicator)
                {
                    indicator.Opacity = hasKeyboardFocus ? 1.0 : 0.32;
                }

                if (container.ContentTemplateRoot is Border border)
                {
                    ApplyItemSelectionFocusVisual(border, hasKeyboardFocus);
                }
            }
        }
    }

    private static void ApplyItemSelectionFocusVisual(Border border, bool hasKeyboardFocus)
    {
        if (FindQuickCaptureVisualChild<Border>(border, "QuickCaptureItemSelectionWash") is { } wash)
        {
            wash.Opacity = hasKeyboardFocus ? 0.10 : 0.03;
        }

        if (FindQuickCaptureVisualChild<Border>(border, "QuickCaptureItemSelectionAccentBar") is { } accentBar)
        {
            accentBar.Opacity = hasKeyboardFocus ? 1.0 : 0.32;
        }
    }

    private void PlaySinglePaneNavigationTransition(bool enteringDetail)
    {
        if (_isDisposed || _isDualPane || !IsLoaded || _isCompactCollapsed ||
            _isResponsiveLayoutTransitionActive || _isInteractiveResizeActive) return;

        WidgetEditorMotion.Reset(enteringDetail ? ListPage : DetailPage);
        WidgetEditorMotion.Navigate(enteringDetail ? DetailPage : ListPage, enteringDetail);
    }

    private static T? FindFirstDescendantOfType<T>(DependencyObject root)
        where T : DependencyObject
    {
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int index = 0; index < count; index++)
        {
            DependencyObject child = VisualTreeHelper.GetChild(root, index);
            if (child is T match)
            {
                return match;
            }

            if (FindFirstDescendantOfType<T>(child) is { } nested)
            {
                return nested;
            }
        }

        return null;
    }
}
