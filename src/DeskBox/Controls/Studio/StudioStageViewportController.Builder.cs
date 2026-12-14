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
    private void BuildTreeRail(StackPanel rail,Expander components,Expander layers,TextBox filter,WidgetVisualEdit edit,string selected,
        Func<CustomWidgetContent?> active,Action<string> select,Action<Func<string>> change,
        Action undo,Action redo,bool canUndo,bool canRedo,TextBlock message)
    {
        rail.Children.Clear();
        var toolRow=new StackPanel {Orientation=Orientation.Horizontal,Spacing=6};
        var layerList=edit.Layers().ToList();
        var layer=layerList.FirstOrDefault(x=>x.Id==selected);
        var brushes=new Dictionary<string,Border>();
        var rows=new StackPanel { Spacing=2 };
        var hover=StudioUiPrimitives.ThemeBrush(_shell,"SubtleFillColorSecondaryBrush");
        var clear=new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        var accent=StudioUiPrimitives.ThemeBrush(_shell,"AccentFillColorDefaultBrush");
        void Tool(string glyph,string label,bool enabled,Action operation)
        {
            var control=StudioUiPrimitives.CreateIconButton(glyph,_loc.T(label));
            control.IsEnabled=enabled;
            control.Width=control.Height=32;
            control.Click+=(_,_)=>operation();
            toolRow.Children.Add(control);
        }
        Tool("\uE7A7","CustomWidget.Workshop.Preview.Undo",canUndo,undo);
        Tool("\uE7A6","CustomWidget.Workshop.Preview.Redo",canRedo,redo);
        Tool("\uE8C8","Common.Copy",layer?.CanMove==true,()=>change(()=>edit.Duplicate(selected)));
        Tool("\uE74D","Common.Delete",layer?.CanMove==true,()=>change(()=>edit.Remove(selected)));
        rail.Children.Add(toolRow);

        static bool Contains(FrameworkElement element,PointerRoutedEventArgs args)
        {
            if(!element.IsLoaded || element.Visibility!=Visibility.Visible) return false;
            var point=args.GetCurrentPoint(element).Position;
            return point.X>=0 && point.X<element.ActualWidth && point.Y>=0 && point.Y<element.ActualHeight;
        }
        string? Target(PointerRoutedEventArgs args)
        {
            if (layers.IsExpanded && Contains(layers,args))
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
                if(marked is not null && brushes.TryGetValue(marked,out var prior)) prior.BorderBrush=marked==selected?accent:clear;
                marked=id;
                if (id is not null && brushes.TryGetValue(id,out var next)) next.BorderBrush=accent;
                if(active() is {} view) view.SelectedNodePath="#"+(id??selected);
            }
            void Drop(string? target)
            {
                if(target==moving && moving is not null) return;
                if (target is null && dragged) return;
                if (moving is not null && !dragged) { select(moving);return; }
                change(()=>
                {
                    string destination=target??selected;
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
                var point=args.GetCurrentPoint(rail);
                if(!point.Properties.IsLeftButtonPressed || !handle.CapturePointer(args.Pointer))return;
                down=true;dragged=false;x=point.Position.X;y=point.Position.Y;
                args.Handled=true;
            };
            handle.PointerMoved+=(_,args)=>
            {
                if(!down || !movable)return;
                var p=args.GetCurrentPoint(rail).Position;
                if (!dragged && Math.Abs(p.X-x)+Math.Abs(p.Y-y)<7) return;
                dragged=true;
                handle.Opacity=0.68;
                string? target=Target(args);
                Highlight(target);
                message.Text=target is null?BuilderLabel("Drag"):BuilderLabel("Destination")+"  #"+target;
                args.Handled=true;
            };
            handle.PointerReleased+=(_,args)=>
            {
                if(!down)return;
                var p=args.GetCurrentPoint(rail).Position;
                dragged|=movable && Math.Abs(p.X-x)+Math.Abs(p.Y-y)>=7;
                var target=dragged?Target(args):null;
                down=false;
                handle.ReleasePointerCapture(args.Pointer);
                handle.Opacity=1;
                Highlight(null);
                message.Text=BuilderLabel("Drag");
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
        if (components.Content is StackPanel existing) existing.Children.Clear();
        {
            var shelf=new Grid {ColumnSpacing=6,RowSpacing=6};
            for(int c=0;c<3;c++) shelf.ColumnDefinitions.Add(new ColumnDefinition());
            var tiles=new List<(string Search, Border Tile)>();
            foreach (var type in WidgetVisualEdit.Palette)
            {
                string glyph=type switch
                {
                    "Stack"=>"\uE8FD","Grid" or "Table"=>"\uE80A","Card"=>"\uE8A1","Text"=>"\uE8D2",
                    "Input" or "NumberBox"=>"\uE70F","Toggle"=>"\uF19E","List"=>"\uE8FD",
                    "Slider" or "ProgressBar"=>"\uE9E9", _=>"\uE710"
                };
                string label=ComponentLabel(type);
                var tile=new Border {CornerRadius=new CornerRadius(4),Padding=new Thickness(8,9,4,9),
                    Background=hover, IsTabStop=true,Child=StudioUiPrimitives.CreateSmallIconLabel(glyph,label)};
                ToolTipService.SetToolTip(tile,label+" · "+type);
                AutomationProperties.SetName(tile,label);
                Drag(tile,null,type,true);
                tiles.Add((label+" "+type,tile));
            }
            void Populate()
            {
                shelf.Children.Clear();
                shelf.RowDefinitions.Clear();
                int i=0;
                foreach(var (text,tile) in tiles)
                {
                    if(!text.Contains(filter.Text.Trim(),StringComparison.CurrentCultureIgnoreCase)) continue;
                    if(i%3==0)shelf.RowDefinitions.Add(new RowDefinition {Height=GridLength.Auto});
                    Grid.SetColumn(tile,i%3);
                    Grid.SetRow(tile,i/3);
                    shelf.Children.Add(tile);
                    i++;
                }
            }
            filter.Tag=(Action)Populate;
            Populate();
            components.Content=new StackPanel { Spacing=8, Children={filter,shelf} };
        }
        foreach(var item in layerList)
        {
            bool current=item.Id==selected;
            var text=DescribeElement(edit,item.Id);
            var row=new Border {Background=current?hover:clear,BorderBrush=current?accent:clear,BorderThickness=new Thickness(2,0,0,0),
                Padding=new Thickness(Math.Min(54,item.Depth*12)+4,7,3,7),IsTabStop=true,CornerRadius=new CornerRadius(4),
                Child=new TextBlock {Text=(item.CanMove?"≡  ":"•  ")+text,FontSize=12,TextTrimming=TextTrimming.CharacterEllipsis}};
            AutomationProperties.SetName(row,text);
            ToolTipService.SetToolTip(row,text+" · #"+item.Id);
            brushes[item.Id]=row;
            Drag(row,item.Id,null,item.CanMove);
            rows.Children.Add(row);
        }
        layers.Content=rows;
    }
}
