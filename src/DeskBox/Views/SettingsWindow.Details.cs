using CommunityToolkit.WinUI.Controls;
using DeskBox.Services;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Graphics;

namespace DeskBox.Views;

public sealed partial class SettingsWindow
{
    private readonly Dictionary<string, DetailIndex> _pageDetails = new(StringComparer.Ordinal);
    private bool _localDetails;

    // Index the logical tree once when a deferred page is created. Expander
    // items can be absent from the visual tree until the first expansion.
    private sealed class DetailIndex
    {
        private readonly List<FrameworkElement> _rows = [];
        private readonly HashSet<string> _searchTargets = new(StringComparer.Ordinal);
        public bool HasRows => _rows.Count > 0;
        public bool Contains(string header) => _searchTargets.Contains(header);

        public void Show(bool visible)
        {
            foreach (var row in _rows)
            {
                row.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
            }
        }

        public void Collect(DependencyObject? node, bool insideDetail = false)
        {
            if (node is null) return;
            if (node is FrameworkElement element && Localized.GetHeaderKey(element) is { Length: > 0 } key)
            {
                // Never replace a feature, licensing, or channel-specific visibility binding.
                if (!insideDetail && SettingsDetailPolicy.IsAdvanced(key) &&
                    element.ReadLocalValue(UIElement.VisibilityProperty) == DependencyProperty.UnsetValue)
                {
                    _rows.Add(element);
                    insideDetail = true;
                }
                if (insideDetail) _searchTargets.Add(key);
            }

            switch (node)
            {
                case SettingsExpander group:
                    foreach (var item in group.Items.OfType<DependencyObject>()) Collect(item, insideDetail);
                    break;
                case Panel panel:
                    foreach (var child in panel.Children) Collect(child, insideDetail);
                    break;
                case UserControl control:
                    Collect(control.Content, insideDetail);
                    break;
                case Border border:
                    Collect(border.Child, insideDetail);
                    break;
                case ContentControl { Content: DependencyObject child }:
                    Collect(child, insideDetail);
                    break;
            }
        }
    }

    private void RegisterSettingsDetails(string tag, FrameworkElement root)
    {
        var index = new DetailIndex();
        index.Collect(root);
        _pageDetails[tag] = index;
        index.Show(_preferences.Advanced);
    }

    private void UpdateSettingsDetails(string tag, bool resetLocal = false)
    {
        if (resetLocal) _localDetails = false;
        _pageDetails.TryGetValue(tag, out var page);
        page?.Show(_preferences.Advanced || _localDetails);
        PageDetailsButton.Visibility = !_preferences.Advanced && page?.HasRows == true
            ? Visibility.Visible : Visibility.Collapsed;
        PageDetailsButton.Content = _localizationService.T(_localDetails
            ? "Settings.Advanced.Less" : "Settings.Advanced.More");
    }

    private void PageDetailsButton_Click(object sender, RoutedEventArgs e)
    {
        _localDetails = !_localDetails;
        UpdateSettingsDetails(_currentSettingsSection);
    }

    private void RevealSettingsDetail(string section, string headerKey)
    {
        if (_preferences.Advanced || _localDetails ||
            !_pageDetails.TryGetValue(section, out var details) || !details.Contains(headerKey)) return;
        _localDetails = true;
        UpdateSettingsDetails(section);
    }

    private void AdvancedSettingsToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_preferences.Advanced == AdvancedSettingsToggle.IsOn) return;
        if (!SavePreferences(_preferences with { Advanced = AdvancedSettingsToggle.IsOn }))
        {
            AdvancedSettingsToggle.IsOn = _preferences.Advanced;
            return;
        }
        UpdateSettingsDetails(_currentSettingsSection, resetLocal: true);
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
