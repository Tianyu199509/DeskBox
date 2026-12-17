using DeskBox.Helpers;
using DeskBox.Models;
using DeskBox.Services;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.System;
using Windows.UI.Core;

namespace DeskBox.Controls.WidgetContents;

public sealed partial class FileSurfaceContent
{
    // Only one strip exists. Moving it between hosts keeps XAML, OLE and elevated
    // pointer hit testing on the same set of physical targets.
    private readonly StackPanel _folderStrip = new()
    {
        Orientation = Orientation.Horizontal,
        VerticalAlignment = VerticalAlignment.Center,
        HorizontalAlignment = HorizontalAlignment.Left
    };
    private readonly Dictionary<ContentControl, FolderLocation> _folderTargets = [];
    private WidgetShell? _folderShell;
    private TextBlock? _folderLabel;
    private bool _pathUpdateQueued;
    private ContentControl? _focusBeforeTitleHide;
    private bool _inlinePath;
    private string? _presentedFolder;
    private MenuFlyout? _pathFlyout;

    private void AttachFolderPath()
    {
        for (DependencyObject? parent = this; parent is not null; parent = VisualTreeHelper.GetParent(parent))
        {
            if (parent is WidgetShell shell)
            {
                if (!ReferenceEquals(_folderShell, shell))
                {
                    DetachFolderPath();
                    _folderShell = shell;
                    shell.NavigationSpaceChanged += RequestFolderPath;
                    shell.NavigationHost.SizeChanged += FolderPathSpaceChanged;
                }
                break;
            }
        }
        _touchTargets = HasTouchScreen();
        _presentedFolder = ViewModel.CurrentFolderPath;
        RefreshFolderPath();
        QueueFolderViewportRestore();
    }

    private void DetachFolderPath()
    {
        if (_folderShell is { } shell)
        {
            shell.NavigationSpaceChanged -= RequestFolderPath;
            shell.NavigationHost.SizeChanged -= FolderPathSpaceChanged;
            shell.SetTitleNavigation(_folderStrip, false);
            _folderShell = null;
        }
        FolderNavigationBar.Child = null;
        FolderNavigationBar.Visibility = Visibility.Collapsed;
        ClearFolderPath();
    }

    private void FolderPathSpaceChanged(object sender, SizeChangedEventArgs e)
    {
        if (e.PreviousSize.Width != e.NewSize.Width || ReferenceEquals(sender, _folderShell?.NavigationHost))
        {
            RequestFolderPath();
        }
    }

    private void RequestFolderPath()
    {
        // Collapsing the title immediately moves keyboard focus to the host.
        // Remember the focused node while the title is still attached.
        if (_inlinePath && _folderShell is { AllowsTitleNavigation: false, TitleEditorContent: null })
        {
            _focusBeforeTitleHide ??= FocusedPathControl();
        }
        if (_pathUpdateQueued || _isDisposed || !IsLoaded)
        {
            return;
        }

        _pathUpdateQueued = DispatcherQueue.TryEnqueue(() =>
        {
            _pathUpdateQueued = false;
            if (!_isDisposed && IsLoaded)
            {
                RefreshFolderPath();
            }
        });
    }

    private Button? _pathMenuButton;
    private IReadOnlyList<FolderLocation> _visibleTrail = [];
    private FolderPathLayout _layout;
    private double _pathHeight;
    private double _pathFont;
    private bool _retryRoot;
    private bool _touchTargets;
    private string? _pathLanguage;
    private int _focusRevision;

    private static bool HasTouchScreen()
    {
        try
        {
            return new Windows.Devices.Input.TouchCapabilities().TouchPresent != 0;
        }
        catch (Exception ex)
        {
            App.LogVerbose($"[FolderNavigation] Touch detection unavailable: {ex.Message}");
            return false;
        }
    }

    private void ClearFolderPath()
    {
        _focusBeforeTitleHide = null;
        _focusRevision++;
        _pathFlyout?.Hide();
        _pathFlyout = null;
        CancelFolderNavigationSpringBack();
        foreach (var button in _folderTargets.Keys)
        {
            button.ContextFlyout?.Hide();
        }
        _folderTargets.Clear();
        _folderStrip.Children.Clear();
        _folderLabel = null;
        _leafControl = null;
        _pathMenuButton = null;
        _visibleTrail = [];
    }

    private void RefreshFolderPath()
    {
        var focused = FocusedPathControl() ?? _focusBeforeTitleHide;
        _focusBeforeTitleHide = null;
        var trail = ViewModel.FolderTrail;
        int last = trail.Count - 1;
        var shell = _folderShell;
        if (last < 1)
        {
            ClearFolderPath();
            shell?.SetTitleNavigation(_folderStrip, false);
            FolderNavigationBar.Child = null;
            FolderNavigationBar.Visibility = Visibility.Collapsed;
            _inlinePath = false;
            if (focused is not null && !HasBlockingInlineEditorOpen())
            {
                Root.Focus(FocusState.Programmatic);
            }
            return;
        }

        bool retry = ViewModel.IsFolderReturnPending;
        double font = ViewModel.ListLabelFontSize;
        double action = _touchTargets ? FolderPathLayout.TouchTarget : FolderPathLayout.PointerTarget;
        double titleWidth = shell is { AllowsTitleNavigation: true } &&
            shell.NavigationHost.ActualHeight >= action ? shell.NavigationHost.ActualWidth : 0;
        double iconWidth = shell?.TitleIconElement.Visibility == Visibility.Visible
            ? shell.TitleIconElement.IconSize : 0;
        // Recover the unused inner gutter before sacrificing the current location.
        double inset = Root.ActualWidth < 160 ? Math.Min(4, Root.ActualWidth / 16) : 0;
        var margin = Root.ActualWidth < 160
            ? new Thickness(inset - Root.Padding.Left, 0, inset - Root.Padding.Right, 0)
            : new Thickness(4, 0, 4, 0);
        FolderNavigationBar.Margin = margin;
        double rowWidth = Math.Max(0, Root.ActualWidth - Root.Padding.Left - Root.Padding.Right
            - margin.Left - margin.Right);
        var probe = new TextBlock { FontSize = font, TextWrapping = TextWrapping.NoWrap };
        var widths = new double[trail.Count];
        for (int i = 0; i < trail.Count; i++)
        {
            probe.Text = trail[i].Name;
            probe.Measure(new Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity));
            widths[i] = Math.Max(action, Math.Ceiling(probe.DesiredSize.Width) + (i == last ? 4 : 8));
        }
        double height = Math.Max(action, Math.Ceiling(probe.DesiredSize.Height) + 8);
        if (shell is not null && height > shell.NavigationHost.ActualHeight)
        {
            titleWidth = 0;
        }
        var layout = FolderPathLayout.Calculate(widths, titleWidth, iconWidth, rowWidth, _touchTargets, retry);
        _folderStrip.Margin = new Thickness(layout.Inline && iconWidth > 0 ? iconWidth + 4 : 0, 0, 0, 0);
        string language = _localizationService.CurrentCultureName;
        if (_folderLabel is not null && _visibleTrail.SequenceEqual(trail) &&
            _layout.Form == layout.Form && _layout.ActionWidth == action && _retryRoot == retry &&
            _pathFont == font && _pathHeight == height && _pathLanguage == language &&
            _measuredPathWidths.SequenceEqual(widths))
        {
            // Resizing within a layout must not replace controls or dismiss open menus.
            SizeLeaf(layout);
            return;
        }

        bool menuFocused = focused is not null && ReferenceEquals(focused, _pathMenuButton);
        string? focusPath = focused is null ? null : _folderTargets.GetValueOrDefault(focused)?.Path;
        ClearFolderPath();
        _visibleTrail = trail;
        _measuredPathWidths = widths;
        _pathFont = font;
        _pathHeight = height;
        _pathLanguage = language;
        _retryRoot = retry;
        _inlinePath = layout.Inline;
        if (layout.Inline)
        {
            FolderNavigationBar.Child = null;
            FolderNavigationBar.Visibility = Visibility.Collapsed;
            shell!.SetTitleNavigation(_folderStrip, true);
        }
        else
        {
            shell?.SetTitleNavigation(_folderStrip, false);
            if (!ReferenceEquals(FolderNavigationBar.Child, _folderStrip))
            {
                FolderNavigationBar.Child = _folderStrip;
            }
            FolderNavigationBar.Visibility = Visibility.Visible;
        }

        if (layout.Form == FolderPathForm.Short)
        {
            int index = retry ? 0 : last - 1;
            string label = retry ? T("Widget.FolderNavigation.RetryRoot") :
                $"{T("Widget.FolderNavigation.Up")} · {trail[index].Name} (Alt+↑)";
            AddNode(index, action, retry ? "\uE72C" : "\uE74A", label);
        }
        else if (layout.Form is FolderPathForm.Title or FolderPathForm.Trail)
        {
            if (layout.Inline)
            {
                AddNode(0, widths[0]);
            }
            else
            {
                AddNode(0, action, "\uE80F", $"{T("Widget.FolderNavigation.ReturnToRoot")} · {trail[0].Name}");
            }
            for (int i = 1; i <= last; i++)
            {
                var divider = Glyph(FlowDirection == FlowDirection.RightToLeft ? "\uE76B" : "\uE76C", 9);
                divider.Width = FolderPathLayout.Chevron;
                divider.Opacity = 0.65;
                divider.VerticalAlignment = VerticalAlignment.Center;
                divider.IsHitTestVisible = false;
                _folderStrip.Children.Add(divider);
                if (i < last)
                {
                    AddNode(i, widths[i]);
                }
            }
        }

        AddNode(last, layout.LeafWidth);
        if (layout.ShowMenu)
        {
            _pathMenuButton ??= MakeButton(action, T("Widget.FolderNavigation.Ancestors"), Glyph("\uE70D", 12));
            _pathMenuButton.Click += OpenAncestorMenu;
            AutomationProperties.SetHelpText(_pathMenuButton, ViewModel.CurrentFolderRelativePath);
        }
        SizeLeaf(layout);
        if (focused is not null && !HasBlockingInlineEditorOpen())
        {
            var replacement = menuFocused ? _pathMenuButton : _folderTargets.FirstOrDefault(pair =>
                FolderNavigationPathPolicy.ArePathsEqual(pair.Value.Path, focusPath)).Key;
            RestorePathFocus(replacement ?? _pathMenuButton ?? _leafControl!);
        }

        Button MakeButton(double width, string label, UIElement content)
        {
            var button = new Button
            {
                Style = (Style)Resources["FolderPathButtonStyle"],
                Width = width, Height = height, MinWidth = 0, MinHeight = 0,
                HorizontalContentAlignment = HorizontalAlignment.Center,
                VerticalContentAlignment = VerticalAlignment.Center,
                Content = content
            };
            AutomationProperties.SetName(button, label);
            ToolTipService.SetToolTip(button, label);
            _folderStrip.Children.Add(button);
            return button;
        }

        void AddNode(int index, double width, string? glyph = null, string? label = null)
        {
            var node = trail[index];
            ContentControl button;
            if (index == last)
            {
                string path = ViewModel.CurrentFolderRelativePath;
                _folderLabel = new TextBlock
                {
                    Text = node.Name, FontSize = font, MaxLines = 1,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    VerticalAlignment = VerticalAlignment.Center
                };
                if (layout.Form == FolderPathForm.Combined)
                {
                    var panel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
                    panel.Children.Add(_folderLabel);
                    panel.Children.Add(Glyph("\uE70D", 12));
                    _pathMenuButton = MakeButton(width, $"{T("Widget.FolderNavigation.Ancestors")} · {path}", panel);
                    button = _pathMenuButton;
                }
                else
                {
                    button = new ContentControl
                    {
                        Content = _folderLabel, Width = width, Height = height, IsTabStop = true,
                        HorizontalContentAlignment = HorizontalAlignment.Center,
                        VerticalContentAlignment = VerticalAlignment.Center
                    };
                    if (_inlinePath)
                    {
                        button.PointerPressed += (_, e) => _folderShell?.PressFolderCaption(e);
                    }
                    AutomationProperties.SetName(button, path);
                    ToolTipService.SetToolTip(button, path);
                    _folderStrip.Children.Add(button);
                }
                _leafControl = button;
            }
            else
            {
                UIElement content = glyph is not null ? Glyph(glyph, 14) :
                    new TextBlock { Text = node.Name, FontSize = font, Opacity = 0.82, MaxLines = 1 };
                var link = MakeButton(width, label ?? node.Name, content);
                link.Click += FolderPath_Click;
                button = link;
            }
            _folderTargets.Add(button, node);
            button.AllowDrop = true;
            button.DragOver += FolderPath_DragOver;
            button.DragLeave += FolderNavigationTarget_DragLeave;
            button.Drop += FolderPath_Drop;
            button.ContextFlyout = CreatePathMenu(node);
        }
    }

    private ContentControl? _leafControl;
    private double[] _measuredPathWidths = [];

    private static FontIcon Glyph(string code, double size) => new() { Glyph = code, FontSize = size };

    private void SizeLeaf(FolderPathLayout layout)
    {
        _layout = layout;
        bool combined = layout.Form == FolderPathForm.Combined;
        _leafControl!.Width = layout.LeafWidth;
        _folderLabel!.MaxWidth = Math.Max(0, layout.LeafWidth - (combined ? 24 : 4));
        _folderLabel.Visibility = combined && layout.LeafWidth < _pathFont + 24
            ? Visibility.Collapsed : Visibility.Visible;
    }

    private async void FolderPath_Click(object sender, RoutedEventArgs e)
    {
        if (_folderTargets.TryGetValue((Button)sender, out var node))
        {
            await NavigatePathAsync(node.Path);
        }
    }

    private void OpenAncestorMenu(object sender, RoutedEventArgs e) => ShowAncestorMenu();

    private void ShowAncestorMenu()
    {
        if (_pathMenuButton is null || _isFolderNavigationOperationActive)
        {
            return;
        }
        _pathFlyout?.Hide();
        var menu = new MenuFlyout();
        for (int i = _visibleTrail.Count - 2; i >= 0; --i)
        {
            var location = _visibleTrail[i];
            var entry = new MenuFlyoutItem
            {
                Text = i == 0 && _retryRoot ? T("Widget.FolderNavigation.RetryRoot") : location.Name,
                Icon = Glyph(i == 0 ? "\uE80F" : "\uE8B7", 14)
            };
            entry.Click += async (_, _) => await NavigatePathAsync(location.Path);
            menu.Items.Add(entry);
        }
        _pathFlyout = menu;
        menu.ShowAt(_pathMenuButton);
    }

    private MenuFlyout CreatePathMenu(FolderLocation location)
    {
        var menu = new MenuFlyout();
        if (_retryRoot)
        {
            var retry = CreateMenuItem("Widget.FolderNavigation.RetryRoot", "\uE72C");
            retry.Click += async (_, _) => await ApplyFolderOpenBehaviorChangeAsync();
            menu.Items.Add(retry);
        }
        var open = CreateMenuItem("Settings.ManagedStorage.OpenTooltip", "\uE8A7");
        open.Click += (_, _) => ShellLaunchService.FireAndForgetOpenPath(location.Path, _hostWindowHandle);
        menu.Items.Add(open);
        var copy = CreateMenuItem("Widget.FolderNavigation.CopyPath", "\uE8C8");
        copy.Click += (_, _) => _ = RunAsync(() => CopyPathsToClipboardAsync(
            [new WidgetItem { Name = location.Name, Path = location.Path, IsFolder = true }]));
        menu.Items.Add(copy);
        return menu;
    }

    private bool CanUseFolderKeys => !_isDisposed &&
        (ViewModel.IsEmbeddedFolderNavigationEnabled || ViewModel.IsFolderReturnPending) &&
        !_isFolderNavigationOperationActive && !HasBlockingInlineEditorOpen() &&
        !IsStackPopoverBlockingSurfaceOpen && !_isBoxSelecting && !HasActiveOutboundDrag;

    private async void FolderHistoryPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        var kind = e.GetCurrentPoint(null).Properties.PointerUpdateKind;
        if (kind is not (PointerUpdateKind.XButton1Pressed or PointerUpdateKind.XButton2Pressed) ||
            !CanUseFolderKeys)
        {
            return;
        }
        bool forward = kind == PointerUpdateKind.XButton2Pressed;
        if (!ViewModel.IsFolderReturnPending && ViewModel.FolderSession.Peek(forward) is not null)
        {
            e.Handled = true;
            await NavigateHistoryFromSurfaceAsync(forward);
        }
    }

    private async void FolderNavigationKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Handled || TryHandlePathKey(e) ||
            e.Key is not (VirtualKey.Left or VirtualKey.Right or VirtualKey.Up or
            VirtualKey.Back or VirtualKey.GoBack or VirtualKey.GoForward) ||
            !CanUseFolderKeys || IsDown(VirtualKey.Control) || IsDown(VirtualKey.Shift) ||
            e.OriginalSource is DependencyObject source && TransientInputFocusGuard.IsInsideTextInputControl(source))
        {
            return;
        }

        bool alt = IsDown(VirtualKey.Menu);
        if (alt && e.Key == VirtualKey.Up && ViewModel.CanNavigateUp)
        {
            e.Handled = true;
            await NavigateUpFromSurfaceAsync();
            return;
        }

        bool? forward = (alt, e.Key) switch
        {
            (true, VirtualKey.Left) or (false, VirtualKey.Back or VirtualKey.GoBack) => false,
            (true, VirtualKey.Right) or (false, VirtualKey.GoForward) => true,
            _ => null
        };
        if (!ViewModel.IsFolderReturnPending && forward.HasValue && ViewModel.FolderSession.Peek(forward.Value) is not null)
        {
            e.Handled = true;
            await NavigateHistoryFromSurfaceAsync(forward.Value);
        }

        static bool IsDown(VirtualKey key) =>
            InputKeyboardSource.GetKeyStateForCurrentThread(key).HasFlag(CoreVirtualKeyStates.Down);
    }
}
