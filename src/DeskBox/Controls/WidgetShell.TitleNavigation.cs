using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;

namespace DeskBox.Controls;

public sealed partial class WidgetShell
{
    internal Grid NavigationHost => TitleNavigationHost;
    internal bool AllowsTitleNavigation => _groupPresentation is null && !IsOverlayChromeMode &&
        TitleEditorContent is null && TitleBarContent is null;
    internal event Action? NavigationSpaceChanged;

    private void UpdateTitleBarContentVisibility()
    {
        bool hasGroupNavigation = _groupPresentation is not null;
        bool isEditingTitle = TitleEditorContent is not null;
        bool hasCustomTitleBar = TitleBarContent is not null && !hasGroupNavigation;
        NavigationSpaceChanged?.Invoke();
        CustomTitleBarContentPresenter.Visibility = hasCustomTitleBar ? Visibility.Visible : Visibility.Collapsed;
        DefaultTitleBarContentHost.Visibility = hasCustomTitleBar ? Visibility.Collapsed : Visibility.Visible;
        TitleIdentityHost.Visibility = hasGroupNavigation && !isEditingTitle
            ? Visibility.Collapsed
            : Visibility.Visible;
        if (hasGroupNavigation)
        {
            EnsureGroupTitleSwitcher();
        }

        if (GroupTitleSwitcher is not null)
        {
            GroupTitleSwitcher.Visibility = hasGroupNavigation && !isEditingTitle
                ? Visibility.Visible
                : Visibility.Collapsed;
        }
    }

    private void TitleText_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        if (e.OriginalSource is DependencyObject source && IsWithin(source, TitleIdentityHost))
        {
            TitleDoubleTapped?.Invoke(this, e);
        }
    }

    private void TitleBarGrid_RightTapped(object sender, RightTappedRoutedEventArgs e)
    {
        if (e.OriginalSource is DependencyObject source && IsWithin(source, TitleNavigationHost))
        {
            return;
        }
        TitleRightTapped?.Invoke(this, e);
    }

    internal void PressFolderCaption(PointerRoutedEventArgs e)
    {
        if (!AllowsTitleNavigation || !e.GetCurrentPoint(TitleBarGrid).Properties.IsLeftButtonPressed)
        {
            return;
        }
        // The current folder remains draggable like a title. Do not arm the
        // optional single-click collapse gesture while interacting with a path.
        e.Handled = true;
        StopTitleBarClickCollapse();
        _isTitleBarPressTrackingClick = false;
        TitlePointerPressed?.Invoke(this, e);
    }

    internal void SetTitleNavigation(UIElement strip, bool visible)
    {
        if (visible && AllowsTitleNavigation)
        {
            if (!TitleNavigationHost.Children.Contains(strip))
            {
                TitleNavigationHost.Children.Clear();
                TitleNavigationHost.Children.Add(strip);
            }
            TitleText.Visibility = Visibility.Collapsed;
            ArrangeTitleIdentity();
        }
        else if (TitleNavigationHost.Children.Contains(strip))
        {
            TitleNavigationHost.Children.Remove(strip);
            TitleText.Visibility = TitleEditorContent is null ? Visibility.Visible : Visibility.Collapsed;
            ArrangeTitleIdentity();
        }
    }
}
