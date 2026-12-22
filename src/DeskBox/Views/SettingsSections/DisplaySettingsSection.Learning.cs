using DeskBox.Contracts;
using DeskBox.Services;
using DeskBox.Services.Display;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Graphics;

namespace DeskBox.Views.SettingsSections;

public sealed partial class DisplaySettingsSection
{
    private async void LearningToggle_Toggled(object sender, RoutedEventArgs args)
    {
        if (_isRefreshing || _adaptiveBusy || !IsLoaded || _widgetActions is null) return;
        _adaptiveBusy = true;
        LearnCard.IsEnabled = SuggestCard.IsEnabled = AdaptiveTools.IsEnabled = AdaptiveToggle.IsEnabled = false;
        try
        {
            bool learn = ReferenceEquals(sender, LearnToggle);
            await SetLearningOptionAsync(learn, learn ? LearnToggle.IsOn : SuggestToggle.IsOn);
            if (learn) _ = await _widgetActions.RecalibrateDisplayLayoutAsync();
        }
        catch (Exception ex)
        {
            global::DeskBox.App.Log($"[Displays] Learning preference failed ({ex.GetType().Name})");
            ShowStatus(InfoBarSeverity.Warning, T("Settings.Displays.Adaptive.Stale"), string.Empty);
        }
        finally { _adaptiveBusy = false; Refresh(); }
    }

    private async Task SetLearningOptionAsync(bool learning, bool value)
    {
        await _widgetActions.ApplyLayoutPreferences(new LayoutPreferencesChange(
            LayoutLearningEnabled: learning ? value : null, LayoutReferenceSuggestions: learning ? null : value));
        if (learning) DisplaySettings.WidgetLayout.LayoutLearningEnabled = value;
        else DisplaySettings.WidgetLayout.LayoutReferenceSuggestions = value;
    }

    private object LayoutActionPreview(string action, WidgetScreenInfo screen, string hint)
    {
        if (action == "clear-learning") return hint;
        string title = ScreenTitle(screen) + " · " + screen.PhysicalSizeText;
        if (action is not ("remember" or "reference")) return title + "\n" + hint;
        var panel = new StackPanel { Spacing = 8 };
        panel.Children.Add(new TextBlock { Text = hint, TextWrapping = TextWrapping.Wrap });
        var area = screen.WorkArea;
        var items = new List<AdaptiveItem>();
        foreach (var row in _previewSurfaces)
        {
            if (row.IsBorrowedFallback || !OnScreen(row, screen) ||
                row.PreviewBounds is not { Width: > 0, Height: > 0 } r) continue;
            r.X -= area.X;
            r.Y -= area.Y;
            var src = new ElasticRect(r.X, r.Y, r.X + r.Width, r.Y + r.Height);
            items.Add(new(row.ApplyWidgetId, src, area.Width, area.Height, r,
                row.IsSizeLocked || row.IsCompact, false, false, false, null, 0,
                Math.Min(140, r.Width), Math.Min(96, r.Height), row.IsCompact));
        }
        if (items.Count == 0) return title + "\n" + hint;
        Draw(title, area.Width, area.Height, items.Select(i => i.Preferred).ToArray());
        int w = Math.Max(1, area.Width * 3 / 4), h = Math.Max(1, area.Height * 3 / 4);
        AdaptiveDisplayPlan.Compute(items.ToArray(), w, h, 1, null, false, out var small);
        Draw(T("Settings.Displays.Learn.Preview") + $" · {w} × {h}", w, h, small);
        return panel;

        void Draw(string label, int width, int height, RectInt32[] rects)
        {
            double scale = Math.Min(300d / width, 130d / height);
            var canvas = new Canvas
            {
                Width = width * scale,
                Height = height * scale,
                HorizontalAlignment = HorizontalAlignment.Left,
                Background = new SolidColorBrush(Colors.MidnightBlue)
            };
            panel.Children.Add(new TextBlock { Text = label, TextWrapping = TextWrapping.Wrap, FontSize = 12 });
            panel.Children.Add(canvas);
            for (int i = 0; i < rects.Length; i++)
            {
                var rect = rects[i];
                var tile = new Border
                {
                    Width = Math.Max(1, rect.Width * scale - 1),
                    Height = Math.Max(1, rect.Height * scale - 1),
                    Background = new SolidColorBrush(items[i].Capsule ? Colors.Orange :
                        items[i].Locked ? Colors.LightSteelBlue : Colors.MediumTurquoise)
                };
                Canvas.SetLeft(tile, Math.Max(0, rect.X * scale));
                Canvas.SetTop(tile, Math.Max(0, rect.Y * scale));
                canvas.Children.Add(tile);
            }
        }
    }
}
