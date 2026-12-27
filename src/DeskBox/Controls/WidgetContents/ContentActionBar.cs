using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace DeskBox.Controls.WidgetContents;

// A content action is deliberately separate from the shell "+" (new widget).
// The icon buttons keep their targets, only the text tabs yield space.
internal sealed class ContentActionBar
{
    private readonly Grid _root = new() { ColumnSpacing = 2 };
    private readonly Button[] _tabs = new Button[3];
    private readonly TextBlock[] _labels = new TextBlock[3];
    private readonly Border[] _underlines = new Border[3];
    private int _selected;
    public readonly Button Search, More, Add;
    internal ContentActionBar(Panel owner, Action<int> select, Action search, Action<Button> menu, Action add)
    {
        for (int index = 0; index < 3; index++)
        {
            int position = index;
            var label = _labels[index] = new TextBlock
            {
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis, MaxLines = 1
            };
            var underline = _underlines[index] = new Border
            {
                Height = 3, Width = 19, VerticalAlignment = VerticalAlignment.Bottom,
                HorizontalAlignment = HorizontalAlignment.Center, CornerRadius = new CornerRadius(1)
            };
            var contents = new Grid { Height = 29 };
            contents.Children.Add(label);
            contents.Children.Add(underline);
            var tab = _tabs[index] = MakeButton(contents, new GridLength(1, GridUnitType.Star));
            tab.HorizontalContentAlignment = HorizontalAlignment.Stretch;
            label.TextAlignment = TextAlignment.Center;
            tab.Click += (_, _) => select(position);
            tab.ActualThemeChanged += (_, _) => underline.Background = tab.Foreground;
            underline.Background = tab.Foreground;
        }
        Search = MakeButton(new FontIcon { Glyph = "\uE721", FontSize = 13 }, GridLength.Auto);
        Search.Click += (_, _) => search();
        More = MakeButton(new FontIcon { Glyph = "\uE712", FontSize = 14 }, GridLength.Auto);
        More.Click += (_, _) => menu(More);
        Add = MakeButton(new FontIcon { Glyph = "\uE710", FontSize = 16 }, GridLength.Auto);
        Add.Click += (_, _) => add();
        _root.SizeChanged += (_, _) => Adapt();
        owner.Children.Add(_root);
    }

    internal Button Tab(int index) => _tabs[index];

    private Button MakeButton(object content, GridLength width)
    {
        var button = new Button
        {
            Style = (Style)Application.Current.Resources["SubtleButtonStyle"],
            MinHeight = 30, MinWidth = 0, Padding = new Thickness(2, 0, 2, 0),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Content = content, CornerRadius = new CornerRadius(5)
        };
        if (width.IsAuto) button.Width = 29;
        Grid.SetColumn(button, _root.ColumnDefinitions.Count);
        _root.ColumnDefinitions.Add(new ColumnDefinition { Width = width });
        _root.Children.Add(button);
        return button;
    }

    internal static void Name(FrameworkElement element, string text)
    {
        if (AutomationProperties.GetName(element) != text)
            AutomationProperties.SetName(element, text);
        if (ToolTipService.GetToolTip(element) is not string previous || previous != text)
            ToolTipService.SetToolTip(element, text);
    }

    internal void SetTabs(string first, string second, string third, int selected, double size,
        string search, string more, string add, bool hasDraft)
    {
        _selected = selected;
        for (int index = 0; index < 3; index++)
        {
            string text = index == 0 ? first : index == 1 ? second : third;
            _labels[index].Text = text;
            _labels[index].FontSize = Math.Clamp(size, 11, 18);
            _labels[index].FontWeight = selected == index ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal;
            _underlines[index].Visibility = selected == index ? Visibility.Visible : Visibility.Collapsed;
            Name(_tabs[index], text);
        }
        Name(Search, search);
        Name(More, more);
        Name(Add, add);
        ((FontIcon)Add.Content).Glyph = hasDraft ? "\uE70F" : "\uE710";
        Adapt();
    }

    private void Adapt()
    {
        double width = _root.ActualWidth;
        if (width <= 0) return;
        double min = Math.Max(43, _labels[0].FontSize * 3 + 9);
        bool narrow = width < min * 3 + 93;
        Search.Visibility = width < 152 ? Visibility.Collapsed : Visibility.Visible;
        for (int i = 0; i < 3; i++)
        {
            bool shown = i == _selected || !narrow || (width >= 2 * min + 93 && i == (_selected == 0 ? 1 : 0));
            _tabs[i].Visibility = shown ? Visibility.Visible : Visibility.Collapsed;
            var column = _root.ColumnDefinitions[i];
            if (column.Width.IsStar != shown)
                column.Width = shown ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
        }
    }

    internal static void Example(FrameworkElement anchor, string title, string body, string actionText, Action start)
    {
        var contents = new StackPanel { Width = 228, Spacing = 8 };
        var pop = new Flyout { Content = contents };
        contents.Children.Add(new TextBlock { Text = title, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap });
        contents.Children.Add(new ScrollViewer { MaxHeight = 154, Content = new TextBlock
        {
            Text = body, TextWrapping = TextWrapping.Wrap, FontSize = 13
        }});
        var begin = new Button { Content = actionText, HorizontalAlignment = HorizontalAlignment.Stretch };
        begin.Click += (_,_) => { pop.Hide(); start(); };
        contents.Children.Add(begin);
        pop.ShowAt(anchor);
    }

    internal static void Command(MenuFlyout flyout, string label, Action action, bool selected = false)
    {
        var item = new MenuFlyoutItem { Text = label };
        if (selected) item.Icon = new FontIcon { Glyph = "\uE73E", FontSize = 13 };
        item.Click += (_, _) => action();
        flyout.Items.Add(item);
    }
}

internal sealed class ContentReceipt
{
    private readonly Grid _root;
    private Grid _slot;
    private readonly TextBlock _message;
    private readonly Button _action;
    private readonly Button _undo;
    private Action? _execute;
    private Action? _revert;

    internal ContentReceipt(Grid slot, string close)
    {
        _slot = slot;
        _root = new Grid();
        slot.Children.Add(_root);
        var root = _root;
        root.ColumnSpacing = 4;
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _message = new TextBlock
        {
            FontSize = 12, VerticalAlignment = VerticalAlignment.Center, MaxLines = 3,
            TextWrapping = TextWrapping.Wrap, TextTrimming = TextTrimming.CharacterEllipsis
        };
        AutomationProperties.SetLiveSetting(_message, Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Polite);
        root.Children.Add(_message);
        _action = AddButton(1);
        _action.Click += (_, _) => { var action = _execute; Hide(); action?.Invoke(); };
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _undo = AddButton(2);
        _undo.Click += (_, _) => { var undo = _revert; Hide(); undo?.Invoke(); };
        var dismiss = AddButton(3);
        dismiss.Content = new FontIcon { Glyph = "\uE711", FontSize = 11 };
        ContentActionBar.Name(dismiss, close);
        dismiss.Click += (_, _) => Hide();
    }

    private Button AddButton(int column)
    {
        var b = new Button
        {
            Style = (Style)Application.Current.Resources["SubtleButtonStyle"],
            MinWidth = 24, MinHeight = 26, MaxWidth = 112, Padding = new Thickness(4, 1, 4, 1), FontSize = 12
        };
        Grid.SetColumn(b, column);
        _root.Children.Add(b);
        return b;
    }

    internal void Show(string text, string? label = null, Action? run = null, string? undoLabel = null, Action? undo = null)
    {
        _revert = undo;
        _undo.Visibility = undo is null ? Visibility.Collapsed : Visibility.Visible;
        _undo.Content = undoLabel;
        _message.Text = text;
        ToolTipService.SetToolTip(_message, text);
        _action.Visibility = run is null ? Visibility.Collapsed : Visibility.Visible;
        _action.Content = label;
        _execute = run;
        _slot.Visibility = Visibility.Visible;
    }

    // The list is hidden in the narrow detail view. Move the same actions
    // between panes so a layout change never duplicates or loses an undo.
    internal void PlaceIn(Grid slot)
    {
        if (_slot == slot) return;
        var visibility = _slot.Visibility;
        _slot.Visibility = Visibility.Collapsed;
        _slot.Children.Remove(_root);
        _slot = slot;
        _slot.Children.Add(_root);
        _slot.Visibility = visibility;
    }

    internal void Hide()
    {
        _slot.Visibility = Visibility.Collapsed;
        _execute = null;
        _revert = null;
    }
}
