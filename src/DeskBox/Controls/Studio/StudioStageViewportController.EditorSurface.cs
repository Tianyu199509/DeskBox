using DeskBox.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;

namespace DeskBox.Controls.Studio;

internal sealed partial class StudioStageViewportController
{
    private enum InspectorPage { Layers, Properties, Components, Appearance, Test }

    private sealed class EditorView
    {
        internal EditorSurface Surface { get; }
        internal Button Done { get; }
        internal Button Cancel { get; }
        internal ToggleButton Try { get; }
        internal Button Undo { get; }
        internal Button Redo { get; }
        internal MenuFlyoutItem MoveUp { get; }
        internal MenuFlyoutItem MoveDown { get; }
        internal MenuFlyoutItem Duplicate { get; }
        internal MenuFlyoutItem Delete { get; }
        internal Button More { get; }
        internal Button Ask { get; }
        internal Button ContinueEditing { get; }
        internal ToggleButton ShowStructure { get; }
        internal ToggleButton AllComponents { get; }
        internal StackPanel Appearance { get; } = new() { Spacing = 8 };
        internal TextBlock Destination { get; } = new() { TextTrimming = TextTrimming.CharacterEllipsis };
        internal TextBlock Selection { get; } = new()
        {
            Style = StudioUiPrimitives.TextStyle("BodyStrongTextBlockStyle"),
            TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center
        };
        internal StackPanel Fields { get; } = new() { Spacing = 8 };
        internal TextBox Filter { get; }
        internal Grid Shelf { get; } = new() { ColumnSpacing = 8 };
        internal StackPanel Layers { get; } = new() { Spacing = 2 };
        internal TextBlock NoMatches { get; }
        internal InspectorPage Page { get; private set; }
        internal Action? RefreshContents { get; set; }

        private readonly Dictionary<InspectorPage, (ToggleButton? Tab, ScrollViewer Panel)> _pages = [];
        private InspectorPage _beforeTest;
        private readonly TextBlock _status = new()
        {
            TextWrapping = TextWrapping.Wrap, MaxLines = 3, FontSize = 12, Visibility = Visibility.Collapsed
        };

        internal void Notice(string message)
        {
            _status.Text = message;
            _status.Visibility = message.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        }

        internal void Show(InspectorPage page)
        {
            Page = page;
            if (page == InspectorPage.Layers) RefreshContents?.Invoke();
            foreach (var (key, pair) in _pages)
            {
                if (pair.Tab is { } tab)
                {
                    tab.IsChecked = key == page || (page == InspectorPage.Properties && key == InspectorPage.Layers);
                    tab.IsEnabled = page != InspectorPage.Test;
                }
                pair.Panel.Visibility = key == page ? Visibility.Visible : Visibility.Collapsed;
            }
        }

        internal void SetTesting(bool enabled)
        {
            if (enabled && Page != InspectorPage.Test)
            {
                _beforeTest = Page;
                Show(InspectorPage.Test);
            }
            else if (!enabled && Page == InspectorPage.Test) Show(_beforeTest);
        }

        internal void ShowProperties()
        {
            Show(InspectorPage.Properties);
            _pages[InspectorPage.Properties].Panel.ChangeView(null, 0, null, true);
        }

        internal EditorView(Func<string, string> translate, string title, bool blank)
        {
            string T(string key) => translate(key);
            string Label(string key) => translate("CustomWidget.Workshop.Builder." + key);
            Button Icon(string glyph, string key)
            {
                var button = StudioUiPrimitives.CreateIconButton(glyph, T(key));
                button.Width = button.Height = 32;
                return button;
            }

            var header = new Grid { ColumnSpacing = 12 };
            header.ColumnDefinitions.Add(new ColumnDefinition());
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var heading = new Grid { ColumnSpacing = 10, HorizontalAlignment = HorizontalAlignment.Left };
            heading.ColumnDefinitions.Add(new ColumnDefinition());
            heading.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            heading.Children.Add(new TextBlock
            {
                Text = $"{T("CustomWidget.Workshop.UX.Edit")}  ·  {title}", VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis, Style = StudioUiPrimitives.TextStyle("BodyStrongTextBlockStyle")
            });
            Undo = Icon("\uE7A7", "Common.Undo");
            Redo = Icon("\uE7A6", "CustomWidget.Workshop.UX.Redo");
            var history = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, Children = { Undo, Redo } };
            Grid.SetColumn(history, 1);
            heading.Children.Add(history);
            header.Children.Add(heading);
            Try = new ToggleButton { Content = StudioUiPrimitives.CreateSmallIconLabel("\uE768", Label("Try")), Height = 32 };
            ToolTipService.SetToolTip(Try, Label("Testing"));
            Cancel = new Button { Content = T("Common.Cancel"), MinWidth = 76, Height = 32 };
            Done = new Button { Content = T("Common.Done"), MinWidth = 76, Height = 32, Style = StudioUiPrimitives.AccentButtonStyle() };
            var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { Try, Done, Cancel } };
            Grid.SetColumn(actions, 1);
            header.Children.Add(actions);

            var body = new Grid { RowSpacing = 6 };
            body.RowDefinitions.Add(new RowDefinition());
            body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            Grid.SetRow(_status, 1);
            body.Children.Add(_status);
            var nav = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            var captions = new List<(FontIcon Icon, TextBlock Text)>();
            void Add(InspectorPage kind, string label, string glyph, FrameworkElement panel, bool showTab = true)
            {
                ToggleButton? tab = null;
                if (showTab)
                {
                    var caption = new TextBlock
                    {
                        Text = label, FontSize = 13, VerticalAlignment = VerticalAlignment.Center,
                        MaxWidth = 132, TextTrimming = TextTrimming.CharacterEllipsis
                    };
                    var image = new FontIcon { Glyph = glyph, FontSize = 14 };
                    captions.Add((image, caption));
                    tab = new ToggleButton
                    {
                        Height = 32, MinWidth = 36, Padding = new Thickness(10, 0, 10, 0),
                        Content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6,
                            Children = { image, caption } }
                    };
                    ToolTipService.SetToolTip(tab, label);
                    AutomationProperties.SetName(tab, label);
                    tab.Click += (_, _) => Show(kind);
                    nav.Children.Add(tab);
                }
                var scroller = new ScrollViewer
                {
                    Content = panel, Padding = new Thickness(0, 0, 12, 12),
                    HorizontalContentAlignment = HorizontalAlignment.Stretch,
                    HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                    VerticalScrollBarVisibility = ScrollBarVisibility.Auto
                };
                body.Children.Add(scroller);
                _pages.Add(kind, (tab, scroller));
            }

            string UX(string name) => T("CustomWidget.Workshop.UX." + name);
            MenuFlyoutItem Item(string key, string glyph) => new()
            {
                Text = T(key), Icon = new FontIcon { Glyph = glyph }
            };
            var back = Icon("\uE72B", "DesktopOrganization.Common.Back");
            back.Click += (_, _) => Show(InspectorPage.Layers);
            MoveUp = Item("Widget.Stack.MoveUp", "\uE74A");
            MoveDown = Item("Widget.Stack.MoveDown", "\uE74B");
            Duplicate = Item("CustomWidget.Workshop.UX.Duplicate", "\uE8C8");
            Delete = Item("Common.Delete", "\uE74D");
            var menu = new MenuFlyout { Items = { MoveUp, MoveDown, Duplicate, Delete } };
            More = Icon("\uE712", "Common.More");
            More.Flyout = menu;

            Ask = new Button { Content = StudioUiPrimitives.CreateSmallIconLabel("\uE8BD", UX("Ask")), Height = 32 };
            ToolTipService.SetToolTip(Ask, UX("AskTip"));
            AutomationProperties.SetName(Ask, UX("Ask"));
            var target = new Grid { ColumnSpacing = 8 };
            target.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            target.ColumnDefinitions.Add(new ColumnDefinition());
            target.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            target.Children.Add(back);
            Grid.SetColumn(Selection, 1);
            target.Children.Add(Selection);
            Selection.ContextFlyout = menu;
            var operations = new StackPanel
            {
                Orientation = Orientation.Horizontal, Spacing = 6,
                Children = { Ask, More }
            };
            Grid.SetColumn(operations, 2);
            target.Children.Add(operations);
            var properties = new StackPanel { Spacing = 14, Children = { target, Fields } };

            var contentHeading = new Grid { ColumnSpacing = 8 };
            contentHeading.ColumnDefinitions.Add(new ColumnDefinition());
            contentHeading.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            contentHeading.Children.Add(new TextBlock
            {
                Text = UX("Pick"), TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center,
                Style = StudioUiPrimitives.TextStyle("CaptionTextBlockStyle")
            });
            ShowStructure = new ToggleButton { Content = Label("Tree"), Height = 32 };
            Grid.SetColumn(ShowStructure, 1);
            contentHeading.Children.Add(ShowStructure);
            var contents = new StackPanel { Spacing = 10, Children = { contentHeading, Layers } };
            Add(InspectorPage.Layers, UX("Content"), "\uE8FD", contents);

            Filter = new TextBox { PlaceholderText = UX("FindControl") };
            AutomationProperties.SetName(Filter, Filter.PlaceholderText);
            NoMatches = new TextBlock { Text = T("Search.NoResults.Title"), Margin = new Thickness(0, 12, 0, 0) };
            AllComponents = new ToggleButton { Content = UX("MoreComponents"), HorizontalAlignment = HorizontalAlignment.Left };
            var components = new StackPanel { Spacing = 10, Children = { Destination, Filter, Shelf, NoMatches, AllComponents } };
            Add(InspectorPage.Components, Label("Components"), "\uE710", components);
            Add(InspectorPage.Appearance, T("Settings.Nav.Appearance"), "\uE790", Appearance);
            Add(InspectorPage.Properties, T("Common.Properties"), "\uE70F", properties, showTab: false);

            ContinueEditing = new Button { Content = UX("ResumeEdit") };
            var testing = new StackPanel { Spacing = 12, Children =
            {
                new TextBlock { Text = Label("Testing"), TextWrapping = TextWrapping.Wrap },
                ContinueEditing
            }};
            Add(InspectorPage.Test, Label("Try"), "\uE768", testing, showTab: false);
            body.SizeChanged += (_, args) =>
            {
                double available = args.NewSize.Width - 100;
                bool compact = available < 320;
                foreach (var (image, caption) in captions)
                {
                    image.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
                    caption.MaxWidth = Math.Clamp(available / captions.Count - (compact ? 26 : 46), 34, 152);
                }
            };
            Surface = new EditorSurface(header, nav, body);
            Show(blank ? InspectorPage.Components : InspectorPage.Layers);
        }
    }

    // The cells are created once per selection. A resize only changes their grid positions.
    private sealed class EditorFields
    {
        internal Grid Panel { get; } = new() { ColumnSpacing = 16 };
        private readonly List<(FrameworkElement Control, bool Wide)> _cells = [];

        // Six tracks allow equal halves or thirds without reparenting focused inputs.
        internal EditorFields()
        {
            for (int i = 0; i < 6; i++) Panel.ColumnDefinitions.Add(new ColumnDefinition());
            Panel.SizeChanged += (_, e) => Arrange(e.NewSize.Width);
        }

        internal void Add(string label, FrameworkElement control, bool wide = false)
        {
            AutomationProperties.SetName(control, label);
            control.HorizontalAlignment = HorizontalAlignment.Stretch;
            control.MinWidth = 0;
            var cell = new StackPanel { Spacing = 4, Margin = new Thickness(0, 0, 0, 10), VerticalAlignment = VerticalAlignment.Bottom };
            cell.Children.Add(new TextBlock { Text = label, TextWrapping = TextWrapping.Wrap });
            cell.Children.Add(control);
            _cells.Add((cell, wide));
            Panel.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            Panel.Children.Add(cell);
            Arrange(Panel.ActualWidth);
        }

        internal void Keep(int count)
        {
            while (_cells.Count > count)
            {
                int tail = _cells.Count - 1;
                Panel.Children.RemoveAt(tail);
                Panel.RowDefinitions.RemoveAt(tail);
                _cells.RemoveAt(tail);
            }
            Arrange(Panel.ActualWidth);
        }

        private void Arrange(double width)
        {
            int max = StudioWorkspaceLayout.InspectorColumns(width);
            int row = 0;
            for (int i = 0; i < _cells.Count; row++)
            {
                int count = 1;
                if (!_cells[i].Wide)
                    while (count < max && i + count < _cells.Count && !_cells[i + count].Wide) count++;
                int span = 6 / count;
                for (int col = 0; col < count; col++)
                {
                    var control = _cells[i++].Control;
                    Grid.SetRow(control, row);
                    Grid.SetColumn(control, col * span);
                    Grid.SetColumnSpan(control, span);
                }
            }
        }
    }
}
