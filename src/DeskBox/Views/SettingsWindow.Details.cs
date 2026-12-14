using CommunityToolkit.WinUI.Controls;
using DeskBox.Controls;
using DeskBox.Services;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Graphics;

namespace DeskBox.Views;

public sealed partial class SettingsWindow
{
    // A search result can be a child of an advanced expander. Reveal only
    // its owning branch, even before the expander has realized its children.
    private readonly Dictionary<FrameworkElement, FrameworkElement> _detailOwners = [];
    private readonly Dictionary<SettingsExpander, long> _searchOpenedGroups = [];
    private FrameworkElement? _temporaryDetail;
    private int _settingsSearchGeneration;

    private void RegisterSettingsDetails(DependencyObject? node, FrameworkElement? owner = null)
    {
        if (node is null) return;
        if (node is FrameworkElement element && Localized.GetHeaderKey(element) is { Length: > 0 } key)
        {
            // Leave feature/channel-specific Visibility bindings in control.
            if (owner is null && SettingsDetailPolicy.IsAdvanced(key) &&
                element.ReadLocalValue(UIElement.VisibilityProperty) == DependencyProperty.UnsetValue)
            {
                owner = element;
                SettingsDetailVisibility.SetIncluded(owner, _preferences.Advanced);
            }
            if (owner is not null) _detailOwners[element] = owner;
        }

        switch (node)
        {
            case SettingsExpander group:
                foreach (var item in group.Items.OfType<DependencyObject>()) RegisterSettingsDetails(item, owner);
                break;
            case Panel panel:
                foreach (var child in panel.Children) RegisterSettingsDetails(child, owner);
                break;
            case UserControl control:
                RegisterSettingsDetails(control.Content, owner);
                break;
            case Border border:
                RegisterSettingsDetails(border.Child, owner);
                break;
            case ContentControl { Content: DependencyObject child }:
                RegisterSettingsDetails(child, owner);
                break;
        }
    }

    private void RevealSettingsDetail(FrameworkElement target)
    {
        if (_preferences.Advanced || !_detailOwners.TryGetValue(target, out var owner)) return;
        _temporaryDetail = owner;
        SettingsDetailVisibility.SetIncluded(owner, true);
    }

    private void ExpandForSettingsSearch(SettingsExpander expander)
    {
        if (expander.IsExpanded) return;
        expander.IsExpanded = true;
        if (!expander.IsExpanded || _searchOpenedGroups.ContainsKey(expander)) return;
        // If the user collapses and reopens a group, it belongs to them again.
        _searchOpenedGroups[expander] = expander.RegisterPropertyChangedCallback(
            SettingsExpander.IsExpandedProperty, (sender, _) =>
            {
                if (sender is SettingsExpander { IsExpanded: false } group &&
                    _searchOpenedGroups.Remove(group, out long token))
                    group.UnregisterPropertyChangedCallback(SettingsExpander.IsExpandedProperty, token);
            });
    }

    private void ReleaseSearchGroups(bool collapse)
    {
        foreach (var (group, token) in _searchOpenedGroups)
        {
            group.UnregisterPropertyChangedCallback(SettingsExpander.IsExpandedProperty, token);
            if (collapse) group.IsExpanded = false;
        }
        _searchOpenedGroups.Clear();
    }

    private void ClearTemporaryDetail()
    {
        // Two consecutive results can be on the same page. Invalidate any
        // deferred work for the previous result even if navigation didn't change.
        ++_settingsSearchGeneration;
        ReleaseSearchGroups(collapse: true);
        if (_temporaryDetail is not { } row) return;
        _temporaryDetail = null;
        SettingsDetailVisibility.SetIncluded(row, _preferences.Advanced);
    }

    private void AdvancedSettingsToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_preferences.Advanced == AdvancedSettingsToggle.IsOn) return;
        if (!SavePreferences(_preferences with { Advanced = AdvancedSettingsToggle.IsOn }))
        {
            AdvancedSettingsToggle.IsOn = _preferences.Advanced;
            return;
        }

        ClearTemporaryDetail();
        foreach (var row in _detailOwners.Values.Distinct())
        {
            SettingsDetailVisibility.SetIncluded(row, _preferences.Advanced);
        }
    }

    private void SettingsSearchBox_SizeChanged(object sender, SizeChangedEventArgs e) =>
        ScheduleSearchHitTestUpdate();

    private bool _searchHitTestPending;

    private void ScheduleSearchHitTestUpdate()
    {
        if (_isClosed || _searchHitTestPending || !SettingsSearchBox.IsLoaded) return;
        _searchHitTestPending = DispatcherQueue.TryEnqueue(() =>
        {
            _searchHitTestPending = false;
            if (_isClosed || SettingsSearchBox.XamlRoot is not { } root) return;
            double scale = root.RasterizationScale;
            var origin = SettingsSearchBox.TransformToVisual(SettingsRoot).TransformPoint(default);
            try
            {
                var input = InputNonClientPointerSource.GetForWindowId(_appWindow.Id);
                input.SetRegionRects(NonClientRegionKind.Passthrough, [new RectInt32(
                    (int)Math.Floor(origin.X * scale), (int)Math.Floor(origin.Y * scale),
                    (int)Math.Ceiling(SettingsSearchBox.ActualWidth * scale),
                    (int)Math.Ceiling(SettingsSearchBox.ActualHeight * scale))]);
            }
            catch (System.Runtime.InteropServices.COMException ex)
            {
                // Keep search interactive even if the windowing host has no non-client input support.
                App.LogVerbose($"[Settings] Title-bar input regions unavailable: {ex.Message}");
                SetTitleBar(TitleTextHost);
            }
        });
    }
}
