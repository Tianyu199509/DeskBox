using CommunityToolkit.WinUI.Controls;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Graphics;

namespace DeskBox.Views;

public sealed partial class SettingsWindow
{
    private readonly Dictionary<SettingsExpander, long> _searchOpenedGroups = [];
    private int _settingsSearchGeneration;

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

    private void ClearSearchExpansion()
    {
        // Two consecutive results can be on the same page. Invalidate any
        // deferred work for the previous result even if navigation didn't change.
        ++_settingsSearchGeneration;
        ReleaseSearchGroups(collapse: true);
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
