using DeskBox.Helpers;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.System;
using Windows.UI.Core;

namespace DeskBox.Controls.WidgetContents;

public sealed partial class FileSurfaceContent
{
    private ContentControl? FocusedPathControl()
    {
        if (_leafControl is null || XamlRoot is not { } root ||
            FocusManager.GetFocusedElement(root) is not ContentControl focused)
        {
            return null;
        }
        return _folderTargets.ContainsKey(focused) || ReferenceEquals(focused, _pathMenuButton) ? focused : null;
    }

    private bool IsPathInput(object source) =>
        _leafControl is not null && source is DependencyObject origin &&
        TransientInputFocusGuard.IsVisualDescendantOf(origin, _folderStrip);

    private void RestorePathFocus(ContentControl target)
    {
        int revision = _focusRevision;
        // The dispatcher can run before the next layout. Let Loaded tell us
        // when the replacement is actually focusable in its new host.
        if (target.IsLoaded)
        {
            ApplyFocus();
        }
        else
        {
            target.Loaded += OnLoadedInHost;
        }

        void OnLoadedInHost(object sender, RoutedEventArgs args)
        {
            target.Loaded -= OnLoadedInHost;
            ApplyFocus();
        }

        void ApplyFocus()
        {
            if (_isDisposed || revision != _focusRevision || !target.IsLoaded ||
                HasBlockingInlineEditorOpen() || FocusedPathControl() is not null)
            {
                return;
            }
            target.Focus(FocusState.Keyboard);
        }
    }

    private bool TryHandlePathKey(KeyRoutedEventArgs e)
    {
        if (!IsPathInput(e.OriginalSource) || FocusedPathControl() is not { } current)
        {
            return false;
        }
        static bool Down(VirtualKey key) =>
            InputKeyboardSource.GetKeyStateForCurrentThread(key).HasFlag(CoreVirtualKeyStates.Down);

        if (e.Key == VirtualKey.Application || (e.Key == VirtualKey.F10 && Down(VirtualKey.Shift)))
        {
            e.Handled = true;
            if (current.ContextFlyout is { } context)
            {
                context.ShowAt(current);
            }
            else if (ReferenceEquals(current, _pathMenuButton))
            {
                ShowAncestorMenu();
            }
            return true;
        }

        if (Down(VirtualKey.Menu))
        {
            if (e.Key != VirtualKey.Down || _pathMenuButton is null)
            {
                return false;
            }
            e.Handled = true;
            ShowAncestorMenu();
            return true;
        }
        if (Down(VirtualKey.Control) || Down(VirtualKey.Shift) ||
            e.Key is not (VirtualKey.Left or VirtualKey.Right or VirtualKey.Home or VirtualKey.End))
        {
            return false;
        }

        var nodes = _folderStrip.Children.OfType<ContentControl>().ToArray();
        int index = Array.IndexOf(nodes, current);
        if (index < 0)
        {
            return false;
        }
        int step = FlowDirection == FlowDirection.RightToLeft ? -1 : 1;
        int next = e.Key switch
        {
            VirtualKey.Home => 0,
            VirtualKey.End => nodes.Length - 1,
            VirtualKey.Left => index - step,
            _ => index + step
        };
        e.Handled = true;
        nodes[Math.Clamp(next, 0, nodes.Length - 1)].Focus(FocusState.Keyboard);
        return true;
    }
}
