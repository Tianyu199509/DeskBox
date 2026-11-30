using DeskBox.Controls.WidgetContents;
using DeskBox.Models;
using DeskBox.Platform;
using DeskBox.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace DeskBox.Views;

public sealed partial class ContentWidgetWindow
{
    private bool CanAcceptNativeTextDropAtPoint(int screenX, int screenY, bool isUrl)
    {
        if (IsClosing || !DispatcherQueue.HasThreadAccess || _isXamlRoutedDragActive)
        {
            return false;
        }

        if (TryGetRootPointFromScreen(screenX, screenY, out Windows.Foundation.Point rootPoint) &&
            WidgetShellControl.IsPointOverGroupTitleBar(RootGrid, rootPoint))
        {
            string? titleMemberId = WidgetShellControl.HitTestGroupTitleDropTargetMemberId(
                RootGrid,
                rootPoint);
            return !string.IsNullOrWhiteSpace(titleMemberId) &&
                   DoesGroupMemberAcceptNativeTextDrop(titleMemberId, isUrl);
        }

        if (!IsCompactBoundsStateActive &&
            FindEditableTextBoxAtScreenPoint(screenX, screenY) is not null)
        {
            if (CurrentContent is FileWidgetContentAdapter)
            {
                return _nativeFileDropTargets.Values.All(static target => !target.HasFileData);
            }

            return true;
        }

        return CurrentContentAcceptsNativeTextDrop(isUrl, screenX, screenY);
    }

    internal bool CurrentContentAcceptsNativeTextDrop(
        bool isUrl,
        int? screenX = null,
        int? screenY = null) =>
        CurrentContent switch
        {
            TodoWidgetContentAdapter => true,
            QuickCaptureWidgetContentAdapter => true,
            ClipboardWidgetContentAdapter => true,
            CustomWidgetContentAdapter custom => custom.CanAcceptNativeDroppedText(isUrl, screenX, screenY, HWnd),
            _ => false,
        };

    private bool DoesGroupMemberAcceptNativeTextDrop(string memberWidgetId, bool isUrl)
    {
        if (CurrentContent is CustomWidgetContentAdapter activeCustom &&
            string.Equals(activeCustom.WidgetId, memberWidgetId, StringComparison.Ordinal))
        {
            return activeCustom.CanAcceptNativeDroppedText(isUrl, screenX: null, screenY: null, HWnd);
        }

        if (_cachedGroupContents.TryGetValue(memberWidgetId, out Contracts.IWidgetContent? cached) &&
            cached is CustomWidgetContentAdapter cachedCustom)
        {
            return cachedCustom.CanAcceptNativeDroppedText(isUrl, screenX: null, screenY: null, HWnd);
        }

        WidgetConfig? memberConfig = SettingsService.Settings.WidgetLayout.Widgets
            .FirstOrDefault(w => string.Equals(w.Id, memberWidgetId, StringComparison.Ordinal));
        if (memberConfig is null)
        {
            return false;
        }

        return memberConfig.WidgetKind switch
        {
            WidgetKind.Todo or WidgetKind.QuickCapture or WidgetKind.Clipboard => true,
            WidgetKind.Custom => DoesUnloadedCustomMemberAcceptTextOrUrl(memberWidgetId),
            _ => false,
        };
    }

    private bool DoesUnloadedCustomMemberAcceptTextOrUrl(string memberWidgetId)
    {
        if (!TryGetCachedCustomGroupMemberManifest(memberWidgetId, out CustomWidgetManifest? manifest))
        {
            return false;
        }

        foreach ((string? accept, _, _) in CustomWidgetDropZoneCoordinator.EnumerateManifestDropTargets(manifest))
        {
            if (CustomWidgetDropAcceptHelper.AllowsText(accept))
            {
                return true;
            }
        }

        return false;
    }

    private void NativeFileDropTarget_TextDropEvent(
        string text,
        bool isUrl,
        int screenX,
        int screenY)
    {
        System.Threading.Interlocked.Increment(ref _nativeFileDropPointerGeneration);
        long xamlEpochAtDrop = _inboundGestureEpoch;
        IDisposable compactLease = AcquireCompactInteraction("native-text-drop");
        if (!DispatcherQueue.TryEnqueue(async () =>
        {
            try
            {
                if (IsClosing ||
                    string.IsNullOrWhiteSpace(text) ||
                    _lastXamlClaimedGestureEpoch == xamlEpochAtDrop)
                {
                    return;
                }

                WidgetShellControl.CancelGroupTabDragHover();
                WidgetShellControl.SetGroupTabFileDragActive(false);

                if (!await TryEnsureGroupTabDropTargetAsync(
                        screenX,
                        screenY,
                        forTextDrop: true,
                        isUrl: isUrl))
                {
                    if (IsCompactBoundsStateActive ||
                        FindEditableTextBoxAtScreenPoint(screenX, screenY) is null)
                    {
                        return;
                    }
                }

                if (!IsCompactBoundsStateActive &&
                    FindEditableTextBoxAtScreenPoint(screenX, screenY) is { } targetTextBox)
                {
                    int insertPos = Math.Clamp(targetTextBox.SelectionStart, 0, (targetTextBox.Text ?? string.Empty).Length);
                    targetTextBox.Select(insertPos, Math.Max(0, targetTextBox.SelectionLength));
                    targetTextBox.SelectedText = text;
                    targetTextBox.Select(insertPos + text.Length, 0);
                    ActivateForKeyboardInput("external-native-textbox-drop", expectTextInput: true);
                    _ = targetTextBox.Focus(FocusState.Programmatic);
                    NotifyCompactDropCompletedFromHost();
                    return;
                }

                bool accepted = CurrentContent switch
                {
                    TodoWidgetContentAdapter todo => await todo.ImportNativeDroppedTextAsync(text),
                    QuickCaptureWidgetContentAdapter qc => await qc.ImportNativeDroppedTextAsync(text),
                    ClipboardWidgetContentAdapter clip => await clip.ImportNativeDroppedTextAsync(text),
                    CustomWidgetContentAdapter custom => await custom.ImportNativeDroppedTextAsync(
                        text,
                        isUrl,
                        screenX,
                        screenY,
                        HWnd),
                    _ => false,
                };

                NotifyCompactDropCompletedFromHost();
                if (accepted && !IsClosing && Visible && !IsCompactBoundsStateActive)
                {
                    ActivateForKeyboardInput("external-native-text-drop", expectTextInput: false);
                }
            }
            finally
            {
                compactLease.Dispose();
            }
        }))
        {
            compactLease.Dispose();
        }
    }

    private bool TryGetRootPointFromScreen(
        int screenX,
        int screenY,
        out Windows.Foundation.Point rootPoint)
    {
        rootPoint = default;
        if (RootGrid.XamlRoot is null)
        {
            return false;
        }

        var clientPoint = new Win32Helper.POINT { X = screenX, Y = screenY };
        if (!Win32Helper.ScreenToClient(HWnd, ref clientPoint))
        {
            return false;
        }

        double scale = RootGrid.XamlRoot.RasterizationScale;
        if (scale <= 0)
        {
            scale = 1;
        }

        rootPoint = new Windows.Foundation.Point(clientPoint.X / scale, clientPoint.Y / scale);
        return true;
    }

    private TextBox? FindEditableTextBoxAtScreenPoint(int screenX, int screenY)
    {
        if (!TryGetRootPointFromScreen(screenX, screenY, out Windows.Foundation.Point rootPoint))
        {
            return null;
        }

        try
        {
            IEnumerable<UIElement> hits = VisualTreeHelper.FindElementsInHostCoordinates(rootPoint, RootGrid);
            foreach (UIElement element in hits)
            {
                for (DependencyObject? cur = element; cur is not null; cur = VisualTreeHelper.GetParent(cur))
                {
                    if (cur is TextBox tb &&
                        !tb.IsReadOnly &&
                        tb.IsEnabled &&
                        tb.Visibility == Visibility.Visible)
                    {
                        return tb;
                    }

                    if (ReferenceEquals(cur, RootGrid))
                    {
                        break;
                    }
                }
            }
        }
        catch
        {
        }

        return null;
    }
}
