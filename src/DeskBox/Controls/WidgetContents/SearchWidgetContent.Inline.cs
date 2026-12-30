using DeskBox.Helpers;
using DeskBox.Models;
using DeskBox.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace DeskBox.Controls.WidgetContents;

public sealed partial class SearchWidgetContent
{
    private bool _composing;
    private IReadOnlyList<SearchResultItem>? _renderedResults;
    private SearchResultMetrics _renderedMetrics;

    private void EndCompositionIfNeeded()
    {
        if (!_composing) return;
        _composing = false;
        UpdateTierVisuals();
    }

    private void RunSavedQuery(string query)
    {
        _viewModel.RunQuery(query);
        if (_viewModel.UsesInlineResults) FocusInputForTyping();
    }

    private void OnInlineResultsChanged()
    {
        if (!_disposed) UpdateTierVisuals();
    }

    private bool UpdateInlineSurface(double width, double height)
    {
        bool active = _viewModel.HasInlineQuery;
        InlineResultsHost.Visibility = active ? Visibility.Visible : Visibility.Collapsed;
        ConnectionStatus.Visibility = active ? Visibility.Collapsed : Visibility.Visible;
        InlineCount.Visibility = active ? Visibility.Visible : Visibility.Collapsed;
        bool masked = _viewModel.EffectivePrivacyMaskActive && SearchInputBox.FocusState == FocusState.Unfocused;
        var items = active && !masked ? _viewModel.InlineResults : null;
        if (!ReferenceEquals(items, _renderedResults) || _renderedMetrics != _viewModel.ResultMetrics)
        {
            InlineList.Items.Clear();
            _renderedResults = items;
            _renderedMetrics = _viewModel.ResultMetrics;
            if (items is not null)
            {
                foreach (var result in items) InlineList.Items.Add(CreateInlineResult(result));
            }
        }
        if (!active) return false;

        bool strip = _currentTier == SearchWidgetLayoutTier.WideStrip;
        ExpandedRootGrid.RowSpacing = strip ? 0 : 3;
        PillsAndStripRow.Visibility = Visibility.Collapsed;
        BodyGrid.Visibility = Visibility.Collapsed;
        FooterGrid.Visibility = height >= 150 ? Visibility.Visible : Visibility.Collapsed;
        ExpandPopupButton.Visibility = Visibility.Visible;
        bool large = _currentTier == SearchWidgetLayoutTier.LargeHub;
        PrivacyMaskButton.Visibility = large ? Visibility.Visible : Visibility.Collapsed;
        OpenSettingsButton.Visibility = large ? Visibility.Visible : Visibility.Collapsed;
        UpdateCalculatorAndIntentUI();
        UpdateCompactHoverQuickVisibility(width);

        int count = items?.Count ?? 0;
        InlineList.Visibility = count > 0 ? Visibility.Visible : Visibility.Collapsed;
        InlineStatus.Visibility = count > 0 ? Visibility.Collapsed : Visibility.Visible;
        InlineStatus.Text = count > 0 ? string.Empty : _localization.T(masked
            ? "Search.Widget.CompactPrivate"
            : _viewModel.QueryState switch
            {
                WidgetQueryState.Searching => "Search.Status.Searching",
                WidgetQueryState.Error => "Search.Status.Error",
                _ => "Search.NoResults.Title"
            });
        InlineCount.Text = count == 0 ? string.Empty :
            _localization.Format("Search.Widget.ResultCount", _viewModel.HasMoreInlineResults ? $"{count}+" : $"{count}");
        SyncInlineSelection();
        return true;
    }

    private void SyncInlineSelection()
    {
        int index = _viewModel.InlineSelectedIndex;
        if ((uint)index >= (uint)InlineList.Items.Count || InlineList.SelectedIndex == index) return;
        InlineList.SelectedIndex = index;
        InlineList.ScrollIntoView(InlineList.Items[index]);
    }

    private Grid CreateInlineResult(SearchResultItem item)
    {
        var row = new Grid { Tag = item, ColumnSpacing = 9, Height = _renderedMetrics.InlineHeight, Margin = new Thickness(0, 1, 0, 1) };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(_renderedMetrics.InlineIcon) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var icon = new ContentControl { Width = _renderedMetrics.InlineIcon, Height = _renderedMetrics.InlineIcon, IsTabStop = false, IsHitTestVisible = false };
        SetInlineIcon(icon, item);
        row.Children.Add(icon);
        string title = SearchResultRowControl.GetCleanDisplayTitle(item);
        var label = new TextBlock
        {
            Text = title,
            VerticalAlignment = VerticalAlignment.Center,
            FontSize = _renderedMetrics.Title,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        Grid.SetColumn(label, 1);
        row.Children.Add(label);
        string? subtitle = item.Subtitle;
        if (item.ActionId?.StartsWith("open-settings:", StringComparison.Ordinal) == true &&
            subtitle?.IndexOf(" · ", StringComparison.Ordinal) is int separator && separator >= 0)
        {
            subtitle = subtitle[(separator + 3)..];
        }
        if (!string.IsNullOrWhiteSpace(subtitle) && subtitle != title)
        {
            var detail = new TextBlock
            {
                Text = subtitle,
                MaxWidth = 110,
                FontSize = _renderedMetrics.Detail,
                Style = (Style)Resources["InlineResultDetailStyle"],
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            Grid.SetColumn(detail, 2);
            row.Children.Add(detail);
        }
        AutomationProperties.SetName(row, title);
        ToolTipService.SetToolTip(row, item.DetailPath ?? item.Subtitle ?? title);
        if (_viewModel.ResultPins is { } pins && Services.SearchResultPins.CanPin(item))
        {
            if (pins.IsPinned(item))
            {
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                var indicator = new FontIcon { Glyph = "\uE718", FontSize = 12, IsHitTestVisible = false };
                Grid.SetColumn(indicator, 3);
                row.Children.Add(indicator);
                AutomationProperties.SetName(row, title + " · " + _localization.T("Search.Result.Pinned"));
            }
            var flyout = new MenuFlyout();
            var pin = new MenuFlyoutItem();
            bool pinned = false;
            flyout.Opening += (_, _) =>
            {
                pinned = pins.IsPinned(item);
                pin.Text = _localization.T(pinned ? "Search.Result.Unpin" : "Search.Result.Pin");
                pin.Icon = new FontIcon { Glyph = pinned ? "\uE77A" : "\uE718" };
            };
            pin.Click += async (_, _) => await _viewModel.SetInlinePinAsync(item, !pinned);
            flyout.Items.Add(pin);
            row.ContextFlyout = flyout;
        }
        return row;
    }

    private void RefreshInlineIcons()
    {
        if (_disposed) return;
        foreach (var entry in InlineList.Items)
        {
            if (entry is Grid { Tag: SearchResultItem item } row && row.Children[0] is ContentControl icon)
                SetInlineIcon(icon, item);
        }
    }

    private void SetInlineIcon(ContentControl host, SearchResultItem item)
    {
        var source = SearchResultRowControl.ResolveDisplayIcon(item);
        if (source is not null)
        {
            if (host.Content is not Image image)
            {
                image = new Image { Width = host.Width, Height = host.Height, Stretch = Stretch.Uniform };
                image.ImageFailed += FileIconArtwork.OnImageFailed;
                host.Content = image;
            }
            if (!ReferenceEquals(image.Source, source)) image.Source = source;
        }
        else if (host.Content is not FontIcon)
        {
            host.Content = new FontIcon { Glyph = item.DisplayGlyph, FontFamily = ResolveSymbolFontFamily(), FontSize = host.Width - 5 };
        }
    }

    private void InlineList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        _viewModel.SelectInlineResult(InlineList.SelectedIndex);
    }

    private async void InlineList_ItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is not Grid { Tag: SearchResultItem item }) return;
        await _viewModel.ActivateInlineResultAsync(item);
    }
}
