using DeskBox.Controls.WidgetContents;
using DeskBox.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Input;

namespace DeskBox.Controls.Studio;

internal sealed partial class StudioStageViewportController
{
    private string BuilderLabel(string name)=>_loc.T("CustomWidget.Workshop.Builder."+name);

    private string ComponentLabel(string type) => type=="NumberBox" ? BuilderLabel("Number") :
        CustomWidgetNativeRenderer.GetFriendlyNodeTypeLabel(type=="ProgressBar"?"Progress":type,_loc);

    private string DescribeElement(WidgetVisualEdit edit,string id)
    {
        var node=edit.Node(id);
        string type=node?["type"]?.ToString()??"";
        string name=ComponentLabel(type);
        string? caption=(node?["text"]??node?["title"]??node?["label"])?.ToString().Trim();
        if (!string.IsNullOrEmpty(caption) && caption!=name && !caption.Contains('{') && !caption.StartsWith('$'))
            return name+" · "+(caption.Length<=30?caption:caption[..30]+"…");
        int index=edit.Elements.TakeWhile(pair=>pair.Key!=id).Count(pair=>pair.Value?["type"]?.ToString()==type);
        return index==0?name:name+" "+(index+1);
    }

    // Both the palette and tree use pointer capture so the drop can end over the scaled WinUI preview.
    private Action BindEditorLibrary(EditorView view, WidgetVisualEdit edit, Func<string> selection,
        Func<CustomWidgetContent?> active, Action<string> select, Action<Func<string>> change)
    {
        var layerList = edit.Layers().ToList();
        var brushes = new Dictionary<string, Border>();
        var hover = StudioUiPrimitives.ThemeBrush(_shell, "SubtleFillColorSecondaryBrush");
        var clear = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        var accent = StudioUiPrimitives.ThemeBrush(_shell, "AccentFillColorDefaultBrush");
        var filter = view.Filter;
        var shelf = view.Shelf;
        var rows = view.Layers;

        view.MoveUp.Click += (_, _) => change(() => edit.MoveSibling(selection(), -1));
        view.MoveDown.Click += (_, _) => change(() => edit.MoveSibling(selection(), 1));
        view.Duplicate.Click += (_, _) => change(() => edit.Duplicate(selection()));
        view.Delete.Click += (_, _) => change(() => edit.Remove(selection()));

        static bool Contains(FrameworkElement element,PointerRoutedEventArgs args)
        {
            if(!element.IsLoaded || element.Visibility!=Visibility.Visible) return false;
            var point=args.GetCurrentPoint(element).Position;
            return point.X>=0 && point.X<element.ActualWidth && point.Y>=0 && point.Y<element.ActualHeight;
        }
        string? Target(PointerRoutedEventArgs args)
        {
            if (view.Page == InspectorPage.Layers && Contains(rows,args))
            {
                foreach(var (id,item) in brushes) if(Contains(item,args)) return id;
            }
            if (active() is {} content && Contains(content,args))
            {
                foreach(var item in layerList.OrderByDescending(x=>x.Depth))
                    if(content.Renderer.TryResolveElementById(item.Id) is {} element && Contains(element,args))return item.Id;
                return edit.Root;
            }
            return null;
        }

        void Drag(Border handle,string? moving,string? adding,bool movable)
        {
            double x=0,y=0;
            bool down=false,dragged=false;
            string? marked=null;
            void Highlight(string? id)
            {
                if (marked==id) return;
                if(marked is not null && brushes.TryGetValue(marked,out var prior)) prior.BorderBrush=marked==selection()?accent:clear;
                marked=id;
                if (id is not null && brushes.TryGetValue(id,out var next)) next.BorderBrush=accent;
                if (active() is { } preview)
                {
                    string focus = id ?? selection();
                    preview.SelectedNodePath = focus == edit.Root && id is null ? null : "#" + focus;
                }
            }
            void Drop(string? target)
            {
                if(target==moving && moving is not null) return;
                if (target is null && dragged) return;
                if (moving is not null && !dragged) { select(moving);return; }
                change(()=>
                {
                    string destination=target??selection();
                    string parent=edit.ContainerFor(destination);
                    int? at=null;
                    if(target is not null && target!=parent)
                    {
                        int index=Array.IndexOf(edit.Children(parent),target);
                        if(index>=0)
                        {
                            if (moving is not null && Array.IndexOf(edit.Children(parent),moving) is int from && from>=0 && from<index)
                                index--;
                            at=index;
                        }
                    }
                    if(adding is not null) return edit.Add(parent,adding,index:at,text:ComponentLabel(adding));
                    edit.Move(moving!,parent,at);
                    return moving!;
                });
            }
            handle.ManipulationMode=ManipulationModes.None;
            handle.PointerPressed+=(_,args)=>
            {
                var point=args.GetCurrentPoint(handle);
                if(!point.Properties.IsLeftButtonPressed || !handle.CapturePointer(args.Pointer))return;
                down=true;dragged=false;x=point.Position.X;y=point.Position.Y;
                args.Handled=true;
            };
            handle.PointerMoved+=(_,args)=>
            {
                if(!down || !movable)return;
                var p=args.GetCurrentPoint(handle).Position;
                if (!dragged && Math.Abs(p.X-x)+Math.Abs(p.Y-y)<7) return;
                dragged=true;
                handle.Opacity=0.68;
                string? target=Target(args);
                Highlight(target);
                view.Notice(target is null ? "" : BuilderLabel("Destination") + " · " + DescribeElement(edit, target));
                args.Handled=true;
            };
            handle.PointerReleased+=(_,args)=>
            {
                if(!down)return;
                var p=args.GetCurrentPoint(handle).Position;
                dragged|=movable && Math.Abs(p.X-x)+Math.Abs(p.Y-y)>=7;
                var target=dragged?Target(args):null;
                down=false;
                handle.ReleasePointerCapture(args.Pointer);
                handle.Opacity=1;
                Highlight(null);
                view.Notice("");
                args.Handled=true;
                Drop(target);
            };
            handle.PointerCaptureLost+=(_,_)=>{down=false;handle.Opacity=1;Highlight(null);};
            handle.KeyDown+=(_,args)=>
            {
                if(args.Key is not (Windows.System.VirtualKey.Space or Windows.System.VirtualKey.Enter))return;
                args.Handled=true;dragged=false;Drop(null);
            };
        }
        // Keep the search box and the tile collection mounted across selections and resizes.
        var tiles = new List<(string Search, Border Tile)>();
        for (int i = 0; i < 4; i++) shelf.ColumnDefinitions.Add(new ColumnDefinition());
        foreach (var type in WidgetVisualEdit.Palette)
        {
            string glyph = type switch
            {
                "Stack" => "\uE8FD", "Grid" => "\uE80A", "Card" => "\uE8A1", "Text" => "\uE8D2",
                "Input" => "\uE70F", "NumberBox" => "\uE1D0", "Toggle" => "\uF19E", "List" => "\uE8FD",
                "Slider" => "\uE9E9", "ProgressBar" => "\uE9D5", "Table" => "\uE80A",
                "Button" => "\uE8A7", "Badge" => "\uE8EC", "Divider" => "\uE738", _ => "\uE710"
            };
            string label = ComponentLabel(type);
            var tile = new Border
            {
                CornerRadius = new CornerRadius(5), Padding = new Thickness(12, 0, 8, 0), MinHeight = 44, Margin = new Thickness(0, 0, 0, 8),
                Background = hover, IsTabStop = true, HorizontalAlignment = HorizontalAlignment.Stretch,
                Child = StudioUiPrimitives.CreateSmallIconLabel(glyph, label)
            };
            ToolTipService.SetToolTip(tile, label + "\n" + BuilderLabel("Drag"));
            AutomationProperties.SetName(tile, label);
            Drag(tile, null, type, true);
            shelf.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            shelf.Children.Add(tile);
            tiles.Add((label + " " + type, tile));
        }

        void ArrangeTiles()
        {
            int columns = StudioWorkspaceLayout.PaletteColumns(shelf.ActualWidth);
            int index = 0;
            foreach (var (text, tile) in tiles)
            {
                bool matches = text.Contains(filter.Text.Trim(), StringComparison.CurrentCultureIgnoreCase);
                tile.Visibility = matches ? Visibility.Visible : Visibility.Collapsed;
                if (!matches) continue;
                Grid.SetColumnSpan(tile, 4 / columns);
                Grid.SetColumn(tile, index % columns * (4 / columns));
                Grid.SetRow(tile, index / columns);
                index++;
            }
            view.NoMatches.Visibility = index == 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        filter.TextChanged += (_, _) => ArrangeTiles();
        shelf.SizeChanged += (_, _) => ArrangeTiles();
        ArrangeTiles();

        return () =>
        {
            string id = selection();
            layerList = edit.Layers().ToList();
            bool movable = layerList.Any(item => item.Id == id && item.CanMove);
            var (_, at, count) = edit.SiblingPosition(id);
            view.MoveUp.IsEnabled = at > 0;
            view.MoveDown.IsEnabled = at >= 0 && at + 1 < count;
            view.Duplicate.Visibility = view.Delete.Visibility = movable ? Visibility.Visible : Visibility.Collapsed;
            view.MoveUp.Visibility = view.MoveDown.Visibility = count > 1 ? Visibility.Visible : Visibility.Collapsed;
            rows.Children.Clear();
            brushes.Clear();
            foreach (var item in layerList)
            {
                bool current = item.Id == id;
                string text = DescribeElement(edit, item.Id);
                var line = new Grid { ColumnSpacing = 10 };
                line.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(16) });
                line.ColumnDefinitions.Add(new ColumnDefinition());
                line.Children.Add(new FontIcon { Glyph = item.CanMove ? "\uE700" : "\uE8A9", FontSize = 12 });
                var caption = new TextBlock { Text = text, TextTrimming = TextTrimming.CharacterEllipsis };
                Grid.SetColumn(caption, 1);
                line.Children.Add(caption);
                var row = new Border
                {
                    Background = current ? hover : clear, BorderBrush = current ? accent : clear,
                    BorderThickness = new Thickness(3, 0, 0, 0), CornerRadius = new CornerRadius(4),
                    Padding = new Thickness(Math.Min(96, item.Depth * 18) + 10, 9, 8, 9),
                    IsTabStop = true, Child = line
                };
                AutomationProperties.SetName(row, text);
                ToolTipService.SetToolTip(row, text + " · #" + item.Id);
                brushes[item.Id] = row;
                Drag(row, item.Id, null, item.CanMove);
                rows.Children.Add(row);
            }
        };
    }
}
