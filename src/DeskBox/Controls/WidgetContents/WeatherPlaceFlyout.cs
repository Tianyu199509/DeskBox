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
    private readonly StackPanel _body = new() { Width = 244, Spacing = 5 };
    private readonly Flyout _popup = new() { Placement = FlyoutPlacementMode.BottomEdgeAlignedLeft };
    private readonly List<Button> _choices = [];
    private CancellationTokenSource? _pending;
    private CitySearchService? _search;
    private bool _closed;
    private bool _managing = widget is null;
    private string Language => strings.CurrentCultureName;
    private string Label(string key) => strings.T("Weather.Places." + key);

    internal static void Show(FrameworkElement anchor, WeatherPlaceBook places, LocalizationService localization,
        WeatherWidgetViewModel? widget = null) => new WeatherPlaceFlyout(places, localization, widget).Open(anchor);

    private void Open(FrameworkElement anchor)
    {
        _popup.Content = _body;
        _popup.ShouldConstrainToRootBounds = false;
        _popup.Closed += (_, _) =>
        {
            _closed = true;
            _pending?.Cancel();
            _search?.Dispose();
            _search = null;
        };
        _body.KeyDown += Navigate;
        ListPlaces();
        _popup.ShowAt(anchor);
    }

    private void Navigate(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key is not (VirtualKey.Down or VirtualKey.Up) || _choices.Count == 0 ||
            ImeCompositionGuard.IsComposingOrWithinGrace()) return;
        var current = FocusManager.GetFocusedElement(_body.XamlRoot) as Button;
        int index = current is null ? -1 : _choices.IndexOf(current);
        int next = index < 0 ? (e.Key == VirtualKey.Down ? 0 : _choices.Count - 1) :
            Math.Clamp(index + (e.Key == VirtualKey.Down ? 1 : -1), 0, _choices.Count - 1);
        e.Handled = _choices[next].Focus(FocusState.Keyboard);
        _choices[next].StartBringIntoView();
    }

    private static Button Command(object content, Action invoke)
    {
        var button = new Button
        {
            Content = content, Padding = new Thickness(8, 5, 8, 5),
            HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Left
        };
        button.Click += (_, _) => invoke();
        return button;
    }

    private static TextBlock Line(string text, bool secondary = false) => new()
    {
        Text = text, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center,
        FontSize = secondary ? 11 : 14, Opacity = secondary ? 0.72 : 1
    };

    private void Reset()
    {
        _pending?.Cancel();
        _choices.Clear();
        _body.Children.Clear();
    }

    private StackPanel ScrollList()
    {
        var panel = new StackPanel { Spacing = 3 };
        _body.Children.Add(new ScrollViewer
        {
            Content = panel, MaxHeight = 230, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollMode = ScrollMode.Disabled, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
        });
        return panel;
    }

    private Button Row(string title, string description, bool active, Action invoke, TextBlock? extra = null)
    {
        var grid = new Grid { ColumnSpacing = 6 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(16) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        if (active) grid.Children.Add(new FontIcon { Glyph = "\uE73E", FontSize = 13 });
        var labels = new StackPanel();
        labels.Children.Add(Line(title));
        if (description.Length > 0) labels.Children.Add(Line(description, true));
        Grid.SetColumn(labels, 1);
        grid.Children.Add(labels);
        if (extra is not null)
        {
            Grid.SetColumn(extra, 2);
            grid.Children.Add(extra);
        }
        var button = Command(grid, invoke);
        button.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        string text = string.Join(" · ", new[] { title, description }.Where(x => x.Length > 0));
        AutomationProperties.SetName(button, text);
        if (title.Length > 12 || description.Length > 16) ToolTipService.SetToolTip(button, text);
        _choices.Add(button);
        return button;
    }

    private string Detail(WeatherPlace p) => string.Join(" · ", new[]
    {
        p.Alias.Length > 0 ? WeatherPlaceBook.Name(p, Language, false) : "", p.Region, p.Country
    }.Where(s => !string.IsNullOrWhiteSpace(s)).Distinct());

    private void ListPlaces()
    {
        Reset();
        string selected = _managing ? book.DefaultId : widget!.SelectedPlaceId;
        _body.Children.Add(Line(_managing ? Label("Manage") : Label("Switch")));
        if (!_managing && widget!.FollowsDefault) _body.Children.Add(Line(Label("Follow"), true));
        var list = ScrollList();
        var cache = _managing ? null : WeatherCacheStore.Current.LoadAsync();
        void AddRow(WeatherPlace? place)
        {
            string id = place?.Id ?? WeatherPlaceBook.Automatic;
            string title = place is null ? Label("Current") : WeatherPlaceBook.Name(place, Language);
            string detail = place is null ? "" : Detail(place);
            var extra = Line(_managing ? id == book.DefaultId ? Label("Default") : "⋯" : "—", true);
            list.Children.Add(Row(title, detail, selected == id, () =>
            {
                if (!_managing) { widget!.SelectPlace(id); _popup.Hide(); }
                else if (place is null) { book.SetDefault(id); ListPlaces(); }
                else Edit(place);
            }, extra));
            if (cache is not null) _ = PreviewAsync(cache, place, extra);
        }
        AddRow(null);
        foreach (var p in book.Items) AddRow(p);
        if (!_managing && !widget!.FollowsDefault)
        {
            list.Children.Add(Row(Label("Follow"), "", false,
                () => { widget.SelectPlace(""); _popup.Hide(); }));
        }
        _body.Children.Add(Command("＋  " + Label("Add"), Search));
        if (!_managing)
            _body.Children.Add(Command(Label("Manage"), () => { _managing = true; ListPlaces(); }));
        else if (widget is not null)
            _body.Children.Add(Command(Label("Switch"), () => { _managing = false; ListPlaces(); }));
    }

    private async Task PreviewAsync(Task<WeatherCacheState> cache, WeatherPlace? p, TextBlock label)
    {
        try
        {
            var state = await cache;
            if (_closed || widget is null) return;
            var fix = state.LastLocation;
            if (p is null && (fix is not { IsValid: true } || fix.Source == "IP" && !widget.AllowIpLocation)) return;
            var entry = state.Find(widget.Source, p?.Latitude ?? fix!.Latitude, p?.Longitude ?? fix!.Longitude);
            var now = DateTimeOffset.Now;
            var parts = new List<string>();
            if (p is null) parts.Add(fix!.Name);
            string? zone = entry?.Data?.Timezone;
            if (string.IsNullOrEmpty(zone)) zone = p?.Timezone;
            if (!string.IsNullOrEmpty(zone) && TimeZoneInfo.TryFindSystemTimeZoneById(zone, out var tz))
            {
                var there = TimeZoneInfo.ConvertTime(now, tz);
                if (there.Offset != now.Offset)
                    parts.Add(there.ToString(there.Date == now.Date ? "HH:mm" : "MM/dd HH:mm"));
            }
            if (entry?.Data?.Current is { } data)
            {
                parts.Add(widget.FormatTemperature(data.Temperature, true));
                if (entry.NeedsRefresh(now, widget.GetConfiguredRefreshInterval()))
                    parts.Add("↻ " + entry.FetchedAtUtc.ToLocalTime().ToString("MM/dd HH:mm"));
            }
            else parts.Add("—");
            label.MaxWidth = 100;
            label.TextAlignment = TextAlignment.Right;
            label.Text = string.Join("\n", parts);
        }
        catch (Exception ex) { App.Log($"[WeatherPlaces] Preview unavailable: {ex.GetType().Name}"); }
    }

    private void Edit(WeatherPlace p)
    {
        Reset();
        _body.Children.Add(Line(WeatherPlaceBook.Name(p, Language, false)));
        var alias = new TextBox { Text = p.Alias, MaxLength = 24, PlaceholderText = Label("Alias") };
        AutomationProperties.SetName(alias, Label("Alias"));
        _body.Children.Add(alias);
        _body.Children.Add(Command(strings.T("Common.Save"), () => { book.Rename(p.Id, alias.Text); ListPlaces(); }));
        if (p.Id != book.DefaultId)
            _body.Children.Add(Command(Label("SetDefault"), () => { book.SetDefault(p.Id); ListPlaces(); }));
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
        foreach (int delta in new[] { -1, 1 })
        {
            var move = Command(delta < 0 ? "↑" : "↓", () => { book.Move(p.Id, delta); ListPlaces(); });
            string name = strings.T(delta < 0 ? "QuickCapture.MoveUp" : "QuickCapture.MoveDown");
            AutomationProperties.SetName(move, name);
            ToolTipService.SetToolTip(move, name);
            move.IsEnabled = (delta < 0 ? book.Items.FirstOrDefault() : book.Items.LastOrDefault())?.Id != p.Id;
            actions.Children.Add(move);
        }
        actions.Children.Add(Command(strings.T("Common.Delete"), () =>
        {
            Reset();
            _body.Children.Add(Line(WeatherPlaceBook.Name(p, Language)));
            _body.Children.Add(Command(Label("Confirm"), () => { book.Remove(p.Id); ListPlaces(); }));
            Cancel();
        }));
        _body.Children.Add(actions);
        Cancel();
    }

    private void Cancel() => _body.Children.Add(Command(strings.T("Common.Cancel"), ListPlaces));

    private void Search()
    {
        Reset();
        var box = new TextBox { PlaceholderText = strings.T("Weather.CitySearch.Placeholder"), MaxLength = 150 };
        AutomationProperties.SetName(box, box.PlaceholderText);
        _body.Children.Add(box);
        var status = Line("", true);
        status.Visibility = Visibility.Collapsed;
        status.TextWrapping = TextWrapping.Wrap;
        _body.Children.Add(status);
        var results = ScrollList();
        Cancel();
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
            results.Children.Clear();
            foreach (var item in items)
                results.Children.Add(Row(item.Name, item.RegionDisplay, book.Items.Any(p => WeatherPlaceBook.Same(p, item)),
                    () => Pick(item)));
        }
        box.KeyDown += (_, e) =>
        {
            if (e.Key == VirtualKey.Enter && exact is not null) Pick(exact);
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
                if (FocusManager.GetFocusedElement(_body.XamlRoot) is Button button && _choices.Contains(button)) return;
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
