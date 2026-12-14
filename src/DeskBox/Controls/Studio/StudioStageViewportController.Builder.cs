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

    // Both the palette and tree use pointer capture so the drop can end over the scaled WinUI preview.
    private void BuildTreeRail(StackPanel rail,WidgetVisualEdit edit,string selected,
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
            if (Contains(rail,args))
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

        string Name(string type)=>type=="NumberBox"?BuilderLabel("Number"):
            CustomWidgetNativeRenderer.GetFriendlyNodeTypeLabel(type=="ProgressBar"?"Progress":type,_loc);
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
                    if(adding is not null) return edit.Add(parent,adding,index:at,text:Name(adding));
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
        void Heading(string key)=>rail.Children.Add(new TextBlock { Text=BuilderLabel(key),FontWeight=Microsoft.UI.Text.FontWeights.SemiBold,FontSize=13 });
        Heading("Components");
        var shelf=new Grid {ColumnSpacing=4,RowSpacing=4};
        shelf.ColumnDefinitions.Add(new ColumnDefinition());
        shelf.ColumnDefinitions.Add(new ColumnDefinition());
        int i=0;
        foreach (var type in WidgetVisualEdit.Palette)
        {
            if(i%2==0)shelf.RowDefinitions.Add(new RowDefinition {Height=GridLength.Auto});
            var label=Name(type);
            var item=new Border { CornerRadius=new CornerRadius(5),Padding=new Thickness(5,6,4,6),
                Background=hover, IsTabStop=true,
                Child=new TextBlock { Text="+ "+label,FontSize=12,TextTrimming=TextTrimming.CharacterEllipsis } };
            ToolTipService.SetToolTip(item,label+" · "+type);
            AutomationProperties.SetName(item,label);
            Grid.SetColumn(item,i%2);
            Grid.SetRow(item,i/2);
            shelf.Children.Add(item);
            Drag(item,null,type,true);
            i++;
        }
        rail.Children.Add(new ScrollViewer {Content=shelf,VerticalScrollBarVisibility=ScrollBarVisibility.Auto,MaxHeight=148});
        Heading("Tree");
        foreach(var item in layerList)
        {
            bool current=item.Id==selected;
            var text=Name(item.Type)+" · #"+item.Id;
            var row=new Border {Background=current?hover:clear,BorderBrush=current?accent:clear,BorderThickness=new Thickness(2,0,0,0),
                Padding=new Thickness(Math.Min(54,item.Depth*12)+4,7,3,7),IsTabStop=true,CornerRadius=new CornerRadius(4),
                Child=new TextBlock {Text=(item.CanMove?"≡  ":"•  ")+text,FontSize=12,TextTrimming=TextTrimming.CharacterEllipsis}};
            AutomationProperties.SetName(row,text);
            ToolTipService.SetToolTip(row,text);
            brushes[item.Id]=row;
            Drag(row,item.Id,null,item.CanMove);
            rows.Children.Add(row);
        }
        rail.Children.Add(new ScrollViewer {Content=rows,VerticalScrollBarVisibility=ScrollBarVisibility.Auto,
            Height=Math.Clamp(_shell.ShellRootGrid.ActualHeight-630,120,176)});
    }
}
