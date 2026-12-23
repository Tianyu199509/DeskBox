using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.Foundation;

namespace DeskBox.Controls;

/// <summary>One light-dismiss surface. All rows read their actual value after a change.</summary>
internal sealed class WidgetQuickSettings
{
    private const double ContentWidth = 312;
    private const double FieldWidth = 186;
    private readonly StackPanel _root = new() { Width = ContentWidth, Spacing = 10 };
    private readonly ScrollViewer _viewport = new()
    {
        Tag = nameof(WidgetQuickSettings),
        MaxHeight = 500,
        HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto
    };
    private readonly List<Action> _updates = [];
    private readonly string _title;
    private readonly string _backLabel;
    private readonly Func<bool>? _isCurrent;
    private Control? _origin;
    private bool _updating;
    private bool _saving;

    internal Flyout Flyout { get; }
    private bool _closing;
    internal bool IsActive => !_closing && Flyout.IsOpen && (_isCurrent?.Invoke() ?? true);

    internal static bool IsPanel(Flyout flyout) =>
        flyout.Content is ScrollViewer { Tag: nameof(WidgetQuickSettings) };

    private bool CanEditRoot => IsActive && ReferenceEquals(_viewport.Content, _root);

    internal WidgetQuickSettings(string title, string backLabel, Func<bool>? isCurrent = null)
    {
        _title = title;
        _backLabel = backLabel;
        _isCurrent = isCurrent;
        _root.Children.Add(new TextBlock
        {
            Text = title, FontSize = 16, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 3)
        });
        AutomationProperties.SetName(_root, title);
        _viewport.Content = _root;
        Flyout = new Flyout { ShouldConstrainToRootBounds = false, Content = _viewport };
        Flyout.Opening += (_, _) =>
        {
            _closing = false;
            Refresh();
        };
        Flyout.Closing += (_, _) => _closing = true;
    }

    internal void Refresh()
    {
        _updating = true;
        try { foreach (var update in _updates) update(); }
        finally { _updating = false; }
    }

    internal ComboBox AddChoice<T>(string label, (T Value, string Text)[] options,
        Func<T> current, Func<T, Task> apply, Func<bool>? enabled = null, Func<bool>? visible = null)
    {
        var choice = new WidgetQuickChoice<T>(options, current, apply);
        var field = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch, MinWidth = 0 };
        AutomationProperties.SetName(field, label);
        foreach (var option in options) field.Items.Add(option.Text);

        // Keep the same two columns in compact locales. Move the caption above
        // the field when a long translation or larger text would crowd either column.
        var measure = new TextBlock();
        double WidthOf(string text)
        {
            measure.Text = text;
            measure.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            return measure.DesiredSize.Width;
        }
        bool stack = WidthOf(label) > ContentWidth - FieldWidth - 12 ||
            options.Any(item => WidthOf(item.Text) > FieldWidth - 42);
        var row = new Grid { ColumnSpacing = 12, RowSpacing = 4 };
        var caption = new TextBlock
        {
            Text = label, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center
        };
        if (stack)
        {
            row.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            row.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            Grid.SetRow(field, 1);
        }
        else
        {
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(FieldWidth) });
            Grid.SetColumn(field, 1);
        }
        row.Children.Add(caption);
        row.Children.Add(field);
        _root.Children.Add(row);
        void Sync()
        {
            int index = choice.SelectedIndex;
            row.Visibility = visible?.Invoke() == false ? Visibility.Collapsed : Visibility.Visible;
            if (field.SelectedIndex != index) field.SelectedIndex = index;
            field.IsEnabled = enabled?.Invoke() ?? true;
            ToolTipService.SetToolTip(field, index >= 0 ? options[index].Text : null);
        }
        Sync();
        _updates.Add(Sync);
        field.SelectionChanged += async (_, _) =>
        {
            if (_updating || !CanEditRoot || !field.IsLoaded) return;
            if (_saving || !field.IsEnabled) { Refresh(); return; }
            bool restoreFocus = field.FocusState == FocusState.Keyboard;
            _saving = true;
            try
            {
                var operation = choice.SelectAsync(field.SelectedIndex);
                if (!operation.IsCompleted) _viewport.IsEnabled = false;
                await operation;
            }
            catch (Exception ex)
            {
                App.Log($"[WidgetQuickSettings] Could not apply '{label}': {ex}");
            }
            finally
            {
                bool disabled = !_viewport.IsEnabled;
                if (disabled) _viewport.IsEnabled = true;
                _saving = false;
                if (IsActive) Refresh();
                if (disabled && restoreFocus && field.IsLoaded && Flyout.IsOpen)
                    field.Focus(FocusState.Keyboard);
            }
        };
        return field;
    }

    internal void AddSwitch(string label, Func<bool> read, Action<bool> write)
    {
        var row = new Grid { ColumnSpacing = 12 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.Children.Add(new TextBlock
        {
            Text = label, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center
        });
        var toggle = new ToggleSwitch { OnContent = "", OffContent = "", MinWidth = 0, IsOn = read() };
        AutomationProperties.SetName(toggle, label);
        Grid.SetColumn(toggle, 1);
        row.Children.Add(toggle);
        _root.Children.Add(row);
        _updates.Add(() => toggle.IsOn = read());
        toggle.Toggled += (_, _) =>
        {
            if (_updating || !CanEditRoot || !toggle.IsLoaded || toggle.IsOn == read()) return;
            try { write(toggle.IsOn); }
            catch (Exception ex) { App.Log($"[WidgetQuickSettings] Could not apply '{label}': {ex}"); }
            finally { Refresh(); }
        };
    }

    internal void AddSeparator()
    {
        var separator = new Border { Height = 1, Margin = new Thickness(0, 3, 0, 3) };
        if (Application.Current.Resources.TryGetValue("DividerStrokeColorDefaultBrush", out var brush))
            separator.Background = brush as Microsoft.UI.Xaml.Media.Brush;
        _root.Children.Add(separator);
    }

    internal void Add(FrameworkElement element, Func<bool>? visible = null)
    {
        _root.Children.Add(element);
        if (visible is null) return;
        void Sync() => element.Visibility = visible() ? Visibility.Visible : Visibility.Collapsed;
        Sync();
        _updates.Add(Sync);
    }

    internal Button AddLink(string label, string glyph, Action open, bool drillIn = true,
        Func<bool>? visible = null)
    {
        var button = RowButton(label, glyph, drillIn);
        button.Click += (_, _) => { if (CanEditRoot) open(); };
        Add(button, visible);
        return button;
    }

    internal Button AddPage(string label, string glyph, Func<FrameworkElement> content, Func<bool>? visible = null)
    {
        var origin = RowButton(label, glyph, true);
        origin.Click += (_, _) => { if (CanEditRoot) ShowDetail(origin, content()); };
        Add(origin, visible);
        return origin;
    }

    private static Button RowButton(string label, string glyph, bool drillIn)
    {
        var grid = new Grid { ColumnSpacing = 12 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.Children.Add(new FontIcon { Glyph = glyph, FontSize = 16 });
        var caption = new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap };
        Grid.SetColumn(caption, 1);
        grid.Children.Add(caption);
        if (drillIn)
        {
            var arrow = new FontIcon { Glyph = "\uE76C", FontSize = 12 };
            Grid.SetColumn(arrow, 2);
            grid.Children.Add(arrow);
        }
        var button = new Button
        {
            Content = grid, HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch, MinHeight = 38,
            Margin = new Thickness(-5, -3, -5, -3), Padding = new Thickness(7, 5, 8, 5),
            Style = (Style)Application.Current.Resources["SubtleButtonStyle"]
        };
        AutomationProperties.SetName(button, label);
        return button;
    }

    internal void ShowDetail(Control origin, FrameworkElement content)
    {
        _origin = origin;
        var back = RowButton(_title, "\uE72B", false);
        AutomationProperties.SetName(back, $"{_backLabel} · {_title}");
        ToolTipService.SetToolTip(back, _backLabel);
        back.Click += (_, _) => GoBack();
        var detail = new StackPanel { Spacing = 10, MinWidth = ContentWidth, Children = { back, content } };
        detail.KeyDown += DetailKeyDown;
        Display(detail, back);
    }

    private void DetailKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (!e.Handled && e.Key == Windows.System.VirtualKey.Escape && _origin is not null)
        {
            e.Handled = true;
            GoBack();
        }
    }

    internal void GoBack()
    {
        if (!IsActive || _origin is null) return;
        var origin = _origin;
        _origin = null;
        Refresh();
        Display(_root, origin);
    }

    private void Display(StackPanel page, Control? target)
    {
        // A queued callback can run before layout reattaches the page. A
        // one-shot Loaded handler can safely restore the original control.
        if (target is { Visibility: Visibility.Visible })
            target.Loaded += RestoreFocus;
        _viewport.Content = page;
        _viewport.ChangeView(null, 0, null, true);

        void RestoreFocus(object sender, RoutedEventArgs args)
        {
            var control = (Control)sender;
            control.Loaded -= RestoreFocus;
            if (ReferenceEquals(_viewport.Content, page) && control.IsEnabled)
                control.Focus(FocusState.Programmatic);
        }
    }
}
