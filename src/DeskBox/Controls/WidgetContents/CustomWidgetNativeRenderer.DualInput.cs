using DeskBox.Models;
using DeskBox.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.Foundation;
using Windows.System;

namespace DeskBox.Controls.WidgetContents;

public sealed partial class CustomWidgetNativeRenderer
{
    private FrameworkElement BuildDualInput(CustomWidgetNodeSpec spec, CustomWidgetEvaluationContext context)
    {
        if (!WidgetDualInput.Valid(spec)) return new Border();
        bool range = spec.Type == "RangeSlider";
        var value = WidgetDualInput.Read(spec,context);
        var accent = ResolveSemanticBrush("accent");
        var track = new Canvas { Background = SubtleHoverBrush };
        var control = new ContentControl
        {
            Content=track, IsTabStop=true, UseSystemFocusVisuals=true, MinWidth=0,
            HorizontalAlignment=HorizontalAlignment.Stretch, HorizontalContentAlignment=HorizontalAlignment.Stretch,
            VerticalContentAlignment=VerticalAlignment.Stretch, Height=spec.Height ?? (range?40:126),
            ManipulationMode=ManipulationModes.None
        };
        MarkInteractiveElement(control);
        var readout = new TextBlock { FontSize=CaptionFontSize, Foreground=ResolveForegroundBrush("default") };
        Border Part(double size, double opacity=1)
        {
            var part=new Border { Width=size, Height=size, CornerRadius=new CornerRadius(size/2),
                Background=accent, Opacity=opacity, IsHitTestVisible=false };
            track.Children.Add(part);
            return part;
        }
        var horizontal=Part(3,range?1:.4);
        var vertical=range ? null : Part(2,.4);
        var first=Part(16);
        var second=range ? Part(16) : null;
        track.Children.Add(readout);
        readout.IsHitTestVisible=false;

        const double inset=12;
        double Width()=>Math.Max(1,track.ActualWidth-2*inset);
        double Height()=>Math.Max(1,track.ActualHeight-2*inset);
        static void Move(FrameworkElement element,double x,double y)
        {
            Canvas.SetLeft(element,x);
            Canvas.SetTop(element,y);
        }
        bool upper=false;
        string label=CustomWidgetExpressionEvaluator.Interpolate(spec.Title ?? spec.Text,context);
        void Draw()
        {
            var norm=value.Position(spec);
            double x=inset+norm.X*Width(), y=range ? track.ActualHeight/2 : inset+norm.Y*Height();
            double end=inset+norm.Y*Width();
            horizontal.Width=range ? Math.Max(0,end-x) : Width();
            Move(horizontal,range?x:inset,y-1.5);
            if (vertical is not null)
            {
                vertical.Height=Height();
                Move(vertical,x-1,inset);
            }
            Move(first,x-8,y-8);
            if (second is not null)
            {
                Move(second,end-8,y-8);
                first.Opacity=upper ? .7 : 1;
                second.Opacity=upper?1:.7;
            }
            string numbers=range?$"{value.X:G6} – {value.Y:G6}":$"{value.X:G6}, {value.Y:G6}";
            AutomationProperties.SetName(control,$"{label} {numbers}");
            ToolTipService.SetToolTip(control,numbers);
            if (!range)
            {
                readout.Text=numbers;
                readout.MaxWidth=Math.Max(1,Width());
                Move(readout,inset,norm.Y>.5?5:Math.Max(0,track.ActualHeight-23));
            }
        }
        uint? pointer=null;
        void Adjust(Point point,bool start)
        {
            double u=Math.Clamp((point.X-inset)/Width(),0,1);
            double v=Math.Clamp((point.Y-inset)/Height(),0,1);
            var pos=value.Position(spec);
            if (range)
            {
                if (start) upper=Math.Abs(pos.Y-u)<Math.Abs(pos.X-u) || pos.X==pos.Y && u>=pos.X;
                if (upper) { v=Math.Max(u,pos.X); u=pos.X; }
                else { u=Math.Min(u,pos.Y); v=pos.Y; }
            }
            value=WidgetDualInput.FromPosition(spec,u,v);
            Draw();
        }
        void Cancel()
        {
            if (pointer is null) return;
            pointer=null;
            EndInteractiveSession(control);
            value=WidgetDualInput.Read(spec,_viewModel.CreateEvaluationContext());
            Draw();
        }
        track.SizeChanged+=(_,_)=>Draw();
        control.PointerPressed+=(_,e)=>
        {
            if (_isNodeSelectionEnabled || pointer is not null || !control.CapturePointer(e.Pointer)) return;
            pointer=e.Pointer.PointerId;
            control.Focus(FocusState.Pointer);
            BeginInteractiveSession(control);
            Adjust(e.GetCurrentPoint(track).Position,true);
            e.Handled=true;
        };
        control.PointerMoved+=(_,e)=>
        {
            if (pointer!=e.Pointer.PointerId) return;
            Adjust(e.GetCurrentPoint(track).Position,false);
            e.Handled=true;
        };
        control.PointerReleased+=(_,e)=>
        {
            if (pointer!=e.Pointer.PointerId) return;
            Adjust(e.GetCurrentPoint(track).Position,false);
            pointer=null;
            control.ReleasePointerCapture(e.Pointer);
            EndInteractiveSession(control);
            e.Handled=true;
            var final=value;
            FireAndForgetSafeUi(()=>WidgetDualInput.CommitAsync(_viewModel,spec,final));
        };
        control.PointerCanceled+=(_,_)=>Cancel();
        control.PointerCaptureLost+=(_,_)=>Cancel();
        control.Unloaded+=(_,_)=>Cancel();
        control.KeyDown+=(_,e)=>
        {
            if (_isNodeSelectionEnabled || pointer is not null) return;
            if (range && e.Key == VirtualKey.Space) { upper=!upper; Draw(); e.Handled=true; return; }
            if (e.Key is not (VirtualKey.Left or VirtualKey.Right or VirtualKey.Up or VirtualKey.Down)) return;
            bool other=range?upper:e.Key is VirtualKey.Up or VirtualKey.Down;
            double delta=(e.Key is VirtualKey.Right or VirtualKey.Down ? 1 : -1)*spec.Step;
            double x=value.X+(other?0:delta),y=value.Y+(other?delta:0);
            if (range && x>y) return;
            value=WidgetDualInput.Snap(spec,x,y);
            e.Handled=true;
            Draw();
            var final=value;
            FireAndForgetSafeUi(()=>WidgetDualInput.CommitAsync(_viewModel,spec,final));
        };
        RegisterRetainedPatcher(live=>
        {
            if (pointer is not null) return;
            var next=WidgetDualInput.Read(spec,live);
            string title=CustomWidgetExpressionEvaluator.Interpolate(spec.Title ?? spec.Text,live);
            if (next==value && title==label) return;
            value=next;
            label=title;
            Draw();
        });
        Draw();
        return WrapOptionalInputHeader(control,spec,context);
    }
}
