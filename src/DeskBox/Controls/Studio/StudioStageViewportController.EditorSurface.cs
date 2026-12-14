using DeskBox.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;

namespace DeskBox.Controls.Studio;

internal sealed partial class StudioStageViewportController
{
    private enum InspectorPage { Properties, Components, Layers }

    private sealed class EditorView
    {
        internal EditorSurface Surface { get; }
        internal Button Done { get; }
        internal Button Cancel { get; }
        internal ToggleButton Try { get; }
        internal Button Undo { get; }
        internal Button Redo { get; }
        internal Button MoveUp { get; }
        internal Button MoveDown { get; }
        internal Button Duplicate { get; }
        internal Button Delete { get; }
        internal TextBlock Selection { get; } = new()
        {
            Style = StudioUiPrimitives.TextStyle("SubtitleTextBlockStyle"),
            TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center
        };
        internal StackPanel Fields { get; } = new() { Spacing = 8 };
        internal TextBox Filter { get; }
        internal Grid Shelf { get; } = new() { ColumnSpacing = 8 };
        internal StackPanel Layers { get; } = new() { Spacing = 2 };
        internal TextBlock NoMatches { get; }
        internal InspectorPage Page { get; private set; }

        private readonly Dictionary<InspectorPage, (ToggleButton Tab, ScrollViewer Panel)> _pages = [];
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
            foreach (var (key, pair) in _pages)
            {
                pair.Tab.IsChecked = key == page;
                pair.Panel.Visibility = key == page ? Visibility.Visible : Visibility.Collapsed;
            }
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
            var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { Try, Cancel, Done } };
            Grid.SetColumn(actions, 1);
            header.Children.Add(actions);

            var body = new Grid { RowSpacing = 6 };
            body.RowDefinitions.Add(new RowDefinition());
            body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            Grid.SetRow(_status, 1);
            body.Children.Add(_status);
            var nav = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            var captions = new List<TextBlock>();
            void Add(InspectorPage kind, string label, string glyph, FrameworkElement panel)
            {
                var caption = new TextBlock
                {
                    Text = label, FontSize = 13, VerticalAlignment = VerticalAlignment.Center,
                    MaxWidth = 104, TextTrimming = TextTrimming.CharacterEllipsis
                };
                captions.Add(caption);
                var tab = new ToggleButton
                {
                    Height = 32, MinWidth = 36, Padding = new Thickness(10, 0, 10, 0),
                    Content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6,
                        Children = { new FontIcon { Glyph = glyph, FontSize = 14 }, caption } }
                };
                ToolTipService.SetToolTip(tab, label);
                AutomationProperties.SetName(tab, label);
                tab.Click += (_, _) => Show(kind);
                var scroller = new ScrollViewer
                {
                    Content = panel, Padding = new Thickness(0, 0, 12, 12),
                    HorizontalContentAlignment = HorizontalAlignment.Stretch,
                    HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                    VerticalScrollBarVisibility = ScrollBarVisibility.Auto
                };
                nav.Children.Add(tab);
                body.Children.Add(scroller);
                _pages.Add(kind, (tab, scroller));
            }

            MoveUp = Icon("\uE74A", "Widget.Stack.MoveUp");
            MoveDown = Icon("\uE74B", "Widget.Stack.MoveDown");
            Duplicate = Icon("\uE8C8", "CustomWidget.Workshop.UX.Duplicate");
            Delete = Icon("\uE74D", "Common.Delete");
            var target = new Grid { ColumnSpacing = 10 };
            target.ColumnDefinitions.Add(new ColumnDefinition());
            target.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            target.Children.Add(Selection);
            var operations = new StackPanel
            {
                Orientation = Orientation.Horizontal, Spacing = 4,
                Children = { MoveUp, MoveDown, Duplicate, Delete }
            };
            Grid.SetColumn(operations, 1);
            target.Children.Add(operations);
            var properties = new StackPanel { Spacing = 10, Children = { target, Fields } };
            Add(InspectorPage.Properties, T("Common.Properties"), "\uE70F", properties);

            Filter = new TextBox { PlaceholderText = T("CustomWidget.Workshop.UX.FindControl") };
            AutomationProperties.SetName(Filter, Filter.PlaceholderText);
            NoMatches = new TextBlock { Text = T("Search.NoResults.Title"), Margin = new Thickness(0, 12, 0, 0) };
            var components = new StackPanel { Spacing = 12, Children = { Filter, Shelf, NoMatches } };
            Add(InspectorPage.Components, Label("Components"), "\uE710", components);
            Add(InspectorPage.Layers, Label("Tree"), "\uE8FD", Layers);
            body.SizeChanged += (_, args) =>
            {
                double available = args.NewSize.Width - 100;
                foreach (var caption in captions)
                {
                    caption.MaxWidth = Math.Clamp(available / captions.Count - 50, 52, 152);
                    caption.Visibility = available < 310 ? Visibility.Collapsed : Visibility.Visible;
                }
            };
            Surface = new EditorSurface(header, nav, body);
            Show(blank ? InspectorPage.Components : InspectorPage.Properties);
        }
    }

    // The cells are created once per selection. A resize only changes their grid positions.
    private sealed class EditorFields
    {
        internal Grid Panel { get; } = new() { ColumnSpacing = 16 };
        private readonly List<(FrameworkElement Control, bool Wide)> _cells = [];

        internal EditorFields()
        {
            Panel.ColumnDefinitions.Add(new ColumnDefinition());
            Panel.ColumnDefinitions.Add(new ColumnDefinition());
            Panel.SizeChanged += (_, e) => Arrange(e.NewSize.Width);
        }

        internal void Add(string label, FrameworkElement control, bool wide = false)
        {
            AutomationProperties.SetName(control, label);
            control.HorizontalAlignment = HorizontalAlignment.Stretch;
            var cell = new StackPanel { Spacing = 4, Margin = new Thickness(0, 0, 0, 12) };
            cell.Children.Add(new TextBlock { Text = label, TextWrapping = TextWrapping.Wrap });
            cell.Children.Add(control);
            _cells.Add((cell, wide));
            Panel.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            Panel.Children.Add(cell);
            Grid.SetRow(cell, _cells.Count - 1);
            Grid.SetColumnSpan(cell, 2);
        }

        private void Arrange(double width)
        {
            int slot = 0;
            foreach (var (control, wide) in _cells)
            {
                int span = wide || width < 510 ? 2 : 1;
                if (span == 2 && slot % 2 != 0) slot++;
                Grid.SetRow(control, slot / 2);
                Grid.SetColumn(control, slot % 2);
                Grid.SetColumnSpan(control, span);
                slot += span;
            }
        }
    }
}
