using DeskBox.Models;
using DeskBox.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace DeskBox.Views;

public sealed partial class SettingsWindow
{
    private const double CompactUpdateWidth = 480;
    private CancellationTokenSource? _updateNotesLoad;
    private (string Version, string Locale)? _expandedNotes;

    // Use the measured content width, accounting for the navigation pane and
    // monitor scale. Both rows always have finite star-sized columns.
    private void UpdateRow_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (sender is not Grid { Children.Count: 2 } row ||
            row.Children[0] is not FrameworkElement label || row.Children[1] is not FrameworkElement value)
        {
            return;
        }

        bool compact = e.NewSize.Width < CompactUpdateWidth;
        Grid.SetColumnSpan(label, compact ? 2 : 1);
        Grid.SetRow(value, compact ? 1 : 0);
        Grid.SetColumn(value, compact ? 0 : 1);
        Grid.SetColumnSpan(value, compact ? 2 : 1);
        value.HorizontalAlignment = compact ? HorizontalAlignment.Stretch : HorizontalAlignment.Right;
        row.RowSpacing = compact ? 6 : 0;
    }

    private void UpdateNotesBody_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (sender is not StackPanel body || !TryFindAncestor<ScrollViewer>(body, out var scroller) ||
            !ReferenceEquals(scroller.Content, body))
        {
            return;
        }

        // Prefer complete entries on first expansion. A fixed viewport can
        // leave half of the next heading showing at fractional DPI. Keep the
        // full allowance when a single long paragraph dominates the view.
        double limit = e.NewSize.Width < CompactUpdateWidth ? 200 : 240;
        double height = limit;
        if (e.NewSize.Height > limit)
        {
            foreach (FrameworkElement entry in body.Children)
            {
                double bottom = entry.ActualOffset.Y + entry.ActualHeight;
                if (bottom > limit)
                {
                    break;
                }
                if (bottom >= limit * 2 / 3)
                {
                    height = Math.Ceiling(bottom);
                }
            }
        }
        scroller.MaxHeight = height;
    }

    private void ResetStaleUpdateNotes()
    {
        if (_expandedNotes is { } expanded &&
            (expanded.Version != ViewModel.UpdateNotesManifest?.Version ||
             expanded.Locale != _localizationService.CurrentCultureName))
        {
            SetUpdateNotesExpanded(false);
        }
    }

    private void SetUpdateNotesExpanded(bool expanded)
    {
        _updateNotesLoad?.Cancel();
        _updateNotesLoad = null;
        _expandedNotes = expanded && ViewModel.UpdateNotesManifest is { } manifest
            ? (manifest.Version, _localizationService.CurrentCultureName) : null;
        if (FindCreatedSectionElement("About", "UpdateNotesScroller") is not ScrollViewer scroller)
        {
            return;
        }

        scroller.Visibility = expanded ? Visibility.Visible : Visibility.Collapsed;
        if (FindCreatedSectionElement("About", "UpdateNotesSummary") is TextBlock summary)
        {
            summary.Visibility = expanded ? Visibility.Collapsed : Visibility.Visible;
        }
        if (FindCreatedSectionElement("About", "UpdateNotesToggleText") is TextBlock label)
        {
            Localized.SetKey(label, expanded ? "Settings.Update.Collapse" : "Settings.Update.ShowAll");
        }
        if (FindCreatedSectionElement("About", "UpdateNotesChevron") is FontIcon chevron)
        {
            chevron.Glyph = expanded ? "\uE70E" : "\uE70D";
        }
        if (!expanded && scroller.Content is Panel body)
        {
            body.Children.Clear();
        }
    }

    private async void ToggleUpdateNotes_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel.UpdateNotesManifest is not { } manifest ||
            FindCreatedSectionElement("About", "UpdateNotesScroller") is not ScrollViewer { Content: Panel body } scroller)
        {
            return;
        }
        if (_expandedNotes.HasValue)
        {
            SetUpdateNotesExpanded(false);
            return;
        }

        SetUpdateNotesExpanded(true);
        string locale = _localizationService.CurrentCultureName;
        using var request = new CancellationTokenSource();
        _updateNotesLoad = request;
        try
        {
            string markdown = manifest.GetReleaseNotesForLocale(locale);
            if (string.IsNullOrWhiteSpace(markdown) && AppUpdateManifest.IsSafeReleaseNotesUrl(manifest.ReleaseNotesUrl))
            {
                ShowNotesMessage(body, "Settings.ReleaseNotes.Loading");
                var result = await new ReleaseNotesService().LoadAsync(manifest, locale, request.Token);
                if (request.IsCancellationRequested || _isClosed)
                {
                    return;
                }
                markdown = result.Content;
            }
            if (string.IsNullOrWhiteSpace(markdown))
            {
                markdown = manifest.GetLocalizedReleaseNotes(locale);
            }
            if (string.IsNullOrWhiteSpace(markdown))
            {
                markdown = manifest.GetLocalizedSummary(locale);
            }
            new ReleaseNotesRenderer(body, _themeService, compact: true).Render(markdown);
            if (body.Children.Count == 0)
            {
                ShowNotesMessage(body, "Settings.ReleaseNotes.Empty");
            }
            scroller.ChangeView(null, 0, null, disableAnimation: true);
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception ex)
        {
            App.LogVerbose($"[SettingsWindow] Could not load update notes: {ex.Message}");
            if (!request.IsCancellationRequested && !_isClosed)
            {
                ShowNotesMessage(body, "Settings.ReleaseNotes.Empty");
            }
        }
        finally
        {
            if (ReferenceEquals(_updateNotesLoad, request))
            {
                _updateNotesLoad = null;
            }
        }
    }

    private void ShowNotesMessage(Panel body, string key)
    {
        body.Children.Clear();
        body.Children.Add(new TextBlock { Text = _localizationService.T(key), TextWrapping = TextWrapping.Wrap });
    }
}
