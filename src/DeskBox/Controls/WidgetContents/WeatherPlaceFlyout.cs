using DeskBox.Helpers;
using DeskBox.Models;
using DeskBox.Services;
using DeskBox.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Windows.System;

namespace DeskBox.Controls.WidgetContents;

/// <summary>Short-lived picker shared by the widget and the weather settings host.</summary>
internal sealed class WeatherPlaceFlyout(
    WeatherPlaceBook book, LocalizationService strings, WeatherWidgetViewModel? widget)
{
    private readonly StackPanel _body = new() { Width = 256 };
    private readonly Flyout _popup = new() { Placement = FlyoutPlacementMode.BottomEdgeAlignedLeft };
    private readonly Dictionary<Grid, Action> _choices = [];
    private CancellationTokenSource? _pending;
    private CitySearchService? _search;
    private bool _closed;
    private bool _managing = widget is null;
    private string Language => strings.CurrentCultureName;
    private string Label(string key) => strings.T("Weather.Places." + key);
    private static ResourceDictionary Resources => Application.Current.Resources;
    private static double MenuFontSize => (double)Resources["DeskBoxMenuItemFontSize"];

    internal static void Show(FrameworkElement anchor, WeatherPlaceBook places, LocalizationService localization,
        WeatherWidgetViewModel? widget = null) => new WeatherPlaceFlyout(places, localization, widget).Open(anchor);

    private void Open(FrameworkElement anchor)
    {
        var theme = NeutralInteractionBrush.ResolveEffectiveElementTheme(anchor);
        var presenter = new Style(typeof(FlyoutPresenter))
        {
            BasedOn = (Style)Resources[typeof(FlyoutPresenter)],
            Setters =
            {
                new Setter(Control.PaddingProperty, Resources["DeskBoxMenuPresenterPadding"]),
                new Setter(Control.FontFamilyProperty, Resources["DeskBoxMenuFontFamily"]),
                new Setter(FrameworkElement.RequestedThemeProperty, theme)
            }
        };
        _popup.FlyoutPresenterStyle = presenter;
        _popup.SystemBackdrop = new ThemedMenuAcrylicBackdrop();
        _body.RequestedTheme = theme;
        _body.FlowDirection = anchor.FlowDirection;
        _popup.Content = _body;
        _popup.ShouldConstrainToRootBounds = false;
        _popup.Closed += (_, _) =>
        {
            _closed = true;
            _pending?.Cancel();
            _search?.Dispose();
            _search = null;
        };
        ListPlaces();
        _popup.ShowAt(anchor);
    }

    private static TextBlock Line(string text, bool secondary = false) => new()
    {
        Text = text, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center,
        FontSize = secondary ? 12 : MenuFontSize, Opacity = secondary ? 0.72 : 1
    };

    private static Grid IconRow(string glyph)
    {
        var grid = new Grid { ColumnSpacing = 10 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(18) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.Children.Add(new FontIcon { Glyph = glyph, FontSize = 16 });
        return grid;
    }

    private static Button Command(string label, string glyph, Action invoke, string? hint = null)
    {
        var grid = IconRow(glyph);
        var text = Line(label);
        Grid.SetColumn(text, 1);
        grid.Children.Add(text);
        if (!string.IsNullOrWhiteSpace(hint))
        {
            var trailing = Line(hint, true);
            trailing.MaxWidth = 98;
            Grid.SetColumn(trailing, 2);
            grid.Children.Add(trailing);
        }
        var button = new Button
        {
            Style = (Style)Resources["SubtleButtonStyle"],
            Content = grid, MinHeight = (double)Resources["DeskBoxMenuItemMinHeight"],
            Margin = new Thickness(4, 0, 4, 0), Padding = new Thickness(9, 4, 9, 4),
            HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch
        };
        AutomationProperties.SetName(button, label);
        button.Click += (_, _) => invoke();
        return button;
    }

    private void Divide() => _body.Children.Add(new Border
    {
        Height = 1, Margin = new Thickness(0, 4, 0, 4),
        Background = NeutralInteractionBrush.ResolveThemedResource("DividerStrokeColorDefaultBrush", _body)
            ?? NeutralInteractionBrush.ResolveThemedResource(NeutralInteractionBrush.LineKey, _body)
    });

    private void Reset()
    {
        _pending?.Cancel();
        _choices.Clear();
        _body.Children.Clear();
    }

    // Only ItemClick commits a place. Moving focus or restoring the current selection
    // must not trigger a weather refresh or overwrite the user's choice.
    private ListView PlaceList(string name, bool selectable)
    {
        var list = new ListView
        {
            MaxHeight = 250, IsItemClickEnabled = true, SingleSelectionFollowsFocus = false,
            SelectionMode = selectable ? ListViewSelectionMode.Single : ListViewSelectionMode.None
        };
        AutomationProperties.SetName(list, name);
        list.ItemClick += (_, args) =>
        {
            // WinUI reports the content of an explicitly supplied ListViewItem.
            var content = args.ClickedItem is ListViewItem container ? container.Content : args.ClickedItem;
            if (content is Grid row && _choices.TryGetValue(row, out var select)) select();
        };
        _body.Children.Add(list);
        return list;
    }

    private static ListViewItem Row(string title, TextBlock description, string glyph, FrameworkElement? extra)
    {
        var grid = IconRow(glyph);
        var labels = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        labels.Children.Add(Line(title));
        description.Visibility = description.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        labels.Children.Add(description);
        Grid.SetColumn(labels, 1);
        grid.Children.Add(labels);
        if (extra is not null)
        {
            Grid.SetColumn(extra, 2);
            grid.Children.Add(extra);
        }
        var item = new ListViewItem
        {
            Content = grid, HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Padding = new Thickness(14, 6, 14, 6), MinHeight = 46
        };
        string text = description.Text.Length == 0 ? title : $"{title} · {description.Text}";
        AutomationProperties.SetName(item, text);
        if (title.Length > 12 || description.Text.Length > 16) ToolTipService.SetToolTip(item, text);
        return item;
    }

    private void AddChoice(ListView list, ListViewItem item, Action invoke)
    {
        _choices[(Grid)item.Content] = invoke;
        list.Items.Add(item);
    }

    private string Detail(WeatherPlace p) => string.Join(" · ", new[]
    {
        p.Alias.Length > 0 ? WeatherPlaceBook.Name(p, Language, false) : "", p.Region, p.Country
    }.Where(s => !string.IsNullOrWhiteSpace(s)).Distinct());

    private void ListPlaces()
    {
        Reset();
        string selected = _managing ? book.DefaultId : widget!.SelectedPlaceId;
        if (_managing)
        {
            var heading = Line(Label("Manage"));
            heading.Margin = new Thickness(16, 8, 16, 8);
            _body.Children.Add(heading);
        }
        var list = PlaceList(_managing ? Label("Manage") : Label("Switch"), !_managing);
        var cache = _managing ? null : WeatherCacheStore.Current.LoadAsync();
        void AddRow(WeatherPlace? place)
        {
            string id = place?.Id ?? WeatherPlaceBook.Automatic;
            string title = place is null ? Label("Current") : WeatherPlaceBook.Name(place, Language);
            var detail = Line(place is null ? "" : Detail(place), true);
            var extra = new StackPanel { VerticalAlignment = VerticalAlignment.Center, MaxWidth = 98 };
            if (_managing)
            {
                extra.Orientation = Orientation.Horizontal;
                extra.Spacing = 8;
                if (selected == id) extra.Children.Add(Line(Label("Default"), true));
                if (place is not null) extra.Children.Add(new FontIcon { Glyph = "\uE76C", FontSize = 11, Opacity = 0.7 });
            }
            else
            {
                var temperature = Line("—");
                temperature.HorizontalAlignment = HorizontalAlignment.Right;
                var note = Line(selected == id && widget!.FollowsDefault ? Label("Follow") : "", true);
                note.HorizontalAlignment = HorizontalAlignment.Right;
                note.Visibility = note.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
                extra.Children.Add(temperature);
                extra.Children.Add(note);
                _ = PreviewAsync(cache!, place, detail, temperature, note);
            }
            var row = Row(title, detail, place is null ? "\uE81D" : "\uE707", extra);
            AddChoice(list, row, () =>
            {
                if (!_managing) { widget!.SelectPlace(id); _popup.Hide(); }
                else if (place is null) { book.SetDefault(id); ListPlaces(); }
                else Edit(place);
            });
            if (!_managing && selected == id) list.SelectedItem = row;
        }
        AddRow(null);
        foreach (var p in book.Items) AddRow(p);
        if (list.SelectedItem is { } active) list.Loaded += (_, _) => list.ScrollIntoView(active);
        Divide();
        if (!_managing && !widget!.FollowsDefault)
        {
            var target = book.Find(book.DefaultId);
            _body.Children.Add(Command(Label("Follow"), "\uE895", () => { widget.SelectPlace(""); _popup.Hide(); },
                target is null ? Label("Current") : WeatherPlaceBook.Name(target, Language)));
        }
        _body.Children.Add(Command(Label("Add"), "\uE710", Search));
        if (!_managing)
            _body.Children.Add(Command(Label("Manage"), "\uE713", () => { _managing = true; ListPlaces(); }));
        else if (widget is not null)
            _body.Children.Add(Command(Label("Switch"), "\uE72B", () => { _managing = false; ListPlaces(); }));
    }

    private async Task PreviewAsync(Task<WeatherCacheState> cache, WeatherPlace? p, TextBlock detail,
        TextBlock temperature, TextBlock note)
    {
        try
        {
            var state = await cache;
            if (_closed || widget is null) return;
            var fix = state.LastLocation;
            if (p is null && (fix is not { IsValid: true } || fix.Source == "IP" && !widget.AllowIpLocation)) return;
            if (p is null)
            {
                detail.Text = fix!.Name;
                detail.Visibility = detail.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            }
            var entry = state.Find(widget.Source, p?.Latitude ?? fix!.Latitude, p?.Longitude ?? fix!.Longitude);
            var now = DateTimeOffset.Now;
            string? zone = entry?.Data?.Timezone;
            if (string.IsNullOrEmpty(zone)) zone = p?.Timezone;
            if (!string.IsNullOrEmpty(zone) && TimeZoneInfo.TryFindSystemTimeZoneById(zone, out var tz))
            {
                var there = TimeZoneInfo.ConvertTime(now, tz);
                if (there.Offset != now.Offset)
                    note.Text = there.ToString(there.Date == now.Date ? "HH:mm" : "MM/dd HH:mm");
            }
            if (entry?.Data?.Current is { } data)
            {
                temperature.Text = widget.FormatTemperature(data.Temperature, true);
                if (entry.NeedsRefresh(now, widget.GetConfiguredRefreshInterval()))
                {
                    var updated = entry.FetchedAtUtc.ToLocalTime().ToString("MM/dd HH:mm");
                    note.Text = "↻ " + updated;
                    ToolTipService.SetToolTip(note, $"{strings.T("Weather.Updated")} {updated}");
                }
            }
            note.Visibility = note.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        }
        catch (Exception ex) { App.Log($"[WeatherPlaces] Preview unavailable: {ex.GetType().Name}"); }
    }

    private void Edit(WeatherPlace p)
    {
        Reset();
        var heading = Line(WeatherPlaceBook.Name(p, Language, false));
        heading.Margin = new Thickness(16, 8, 16, 8);
        _body.Children.Add(heading);
        var alias = new TextBox
        {
            Text = p.Alias, MaxLength = 24, PlaceholderText = Label("Alias"),
            Margin = new Thickness(12, 0, 12, 6)
        };
        AutomationProperties.SetName(alias, Label("Alias"));
        _body.Children.Add(alias);
        void Save() { book.Rename(p.Id, alias.Text); ListPlaces(); }
        alias.KeyDown += (_, e) =>
        {
            if (e.Key != VirtualKey.Enter || ImeCompositionGuard.IsComposingOrWithinGrace()) return;
            e.Handled = true;
            Save();
        };
        if (p.Id != book.DefaultId)
            _body.Children.Add(Command(Label("SetDefault"), "\uE734", () => { book.SetDefault(p.Id); ListPlaces(); }));
        foreach (int delta in new[] { -1, 1 })
        {
            var name = strings.T(delta < 0 ? "QuickCapture.MoveUp" : "QuickCapture.MoveDown");
            var move = Command(name, delta < 0 ? "\uE74A" : "\uE74B", () => { book.Move(p.Id, delta); ListPlaces(); });
            move.IsEnabled = (delta < 0 ? book.Items.FirstOrDefault() : book.Items.LastOrDefault())?.Id != p.Id;
            _body.Children.Add(move);
        }
        _body.Children.Add(Command(strings.T("Common.Delete"), "\uE74D", () =>
        {
            Reset();
            var title = Line(WeatherPlaceBook.Name(p, Language));
            title.Margin = new Thickness(16, 8, 16, 8);
            _body.Children.Add(title);
            _body.Children.Add(Command(Label("Confirm"), "\uE74D", () => { book.Remove(p.Id); ListPlaces(); }));
            _body.Children.Add(Command(strings.T("Common.Cancel"), "\uE72B", ListPlaces));
        }));
        Divide();
        var footer = new Grid { ColumnSpacing = 8, Margin = new Thickness(12, 6, 12, 8) };
        footer.ColumnDefinitions.Add(new ColumnDefinition());
        footer.ColumnDefinitions.Add(new ColumnDefinition());
        var save = new Button
        {
            Content = strings.T("Common.Save"), Style = (Style)Resources["AccentButtonStyle"],
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        save.Click += (_, _) => Save();
        var cancel = new Button { Content = strings.T("Common.Cancel"), HorizontalAlignment = HorizontalAlignment.Stretch };
        cancel.Click += (_, _) => ListPlaces();
        Grid.SetColumn(cancel, 1);
        footer.Children.Add(save);
        footer.Children.Add(cancel);
        _body.Children.Add(footer);
    }

    private void Search()
    {
        Reset();
        var box = new TextBox { PlaceholderText = strings.T("Weather.CitySearch.Placeholder"), MaxLength = 150 };
        box.Margin = new Thickness(10, 6, 10, 6);
        AutomationProperties.SetName(box, box.PlaceholderText);
        _body.Children.Add(box);
        var status = Line("", true);
        status.Visibility = Visibility.Collapsed;
        status.TextWrapping = TextWrapping.Wrap;
        _body.Children.Add(status);
        status.Margin = new Thickness(14, 2, 14, 6);
        var results = PlaceList(box.PlaceholderText, false);
        Divide();
        _body.Children.Add(Command(strings.T("Common.Cancel"), "\uE72B", ListPlaces));
        WeatherCitySearchResult? exact = null;
        void Pick(WeatherCitySearchResult item)
        {
            if (_closed || ImeCompositionGuard.IsComposingOrWithinGrace()) return;
            _pending?.Cancel();
            var saved = book.Save(item);
            if (saved is null)
            {
                status.Text = Label("Limit");
                status.Visibility = Visibility.Visible;
                return;
            }
            if (widget is null || _managing) ListPlaces();
            else { widget.SelectPlace(saved.Id); _popup.Hide(); }
        }
        void Render(List<WeatherCitySearchResult> items)
        {
            _choices.Clear();
            results.Items.Clear();
            foreach (var item in items)
            {
                bool saved = book.Items.Any(p => WeatherPlaceBook.Same(p, item));
                AddChoice(results, Row(item.Name, Line(item.RegionDisplay, true), saved ? "\uE73E" : "\uE707", null),
                    () => Pick(item));
            }
        }
        box.KeyDown += (_, e) =>
        {
            if (ImeCompositionGuard.IsComposingOrWithinGrace()) return;
            if (e.Key == VirtualKey.Enter && exact is not null) Pick(exact);
            if (e.Key == VirtualKey.Down && results.Items.Count > 0 && results.Items[0] is ListViewItem first)
                e.Handled = first.Focus(FocusState.Keyboard);
        };
        box.TextChanged += async (_, _) =>
        {
            _pending?.Cancel();
            exact = null;
            Render([]);
            status.Visibility = Visibility.Collapsed;
            string query = box.Text.Trim();
            if (_closed || query.Length == 0) return;
            using var request = new CancellationTokenSource();
            _pending = request;
            try
            {
                _search ??= new CitySearchService();
                var found = await _search.SuggestAsync(query, Language, book, Render, request.Token);
                if (request.IsCancellationRequested || _closed) return;
                if (FocusManager.GetFocusedElement(_body.XamlRoot) is ListViewItem { Content: Grid row } &&
                    _choices.ContainsKey(row)) return;
                Render(found.Items);
                exact = CitySearchService.UniqueExact(found.Items);
                status.Text = found.Offline ? Label("Offline") : found.Items.Count == 0 && CitySearchService.CanSearch(query)
                    ? strings.T("Weather.CitySearch.NoResults") : "";
                status.Visibility = status.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            }
            catch (OperationCanceledException) when (request.IsCancellationRequested) { }
            catch (Exception ex)
            {
                App.Log($"[WeatherPlaces] Search failed: {ex.GetType().Name}");
                if (!request.IsCancellationRequested)
                {
                    status.Text = Label("Offline");
                    status.Visibility = Visibility.Visible;
                }
            }
            finally { if (ReferenceEquals(request, _pending)) _pending = null; }
        };
        box.Loaded += (_, _) => box.Focus(FocusState.Programmatic);
    }
}
