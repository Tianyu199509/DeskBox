using System.Globalization;
using DeskBox.Models;
using DeskBox.ViewModels;

namespace DeskBox.Services;

/// <summary>Common value and event contract for paired native inputs and detached trials.</summary>
internal readonly record struct WidgetDualInput(double X, double Y)
{
    private static bool Local(string? key) => key is not null && key.StartsWith("state.",StringComparison.Ordinal) &&
        WidgetComposition.Identifier(key[6..]) && !key[6..].Contains('.');

    internal static bool Valid(CustomWidgetNodeSpec node) =>
        node.Type is "RangeSlider" or "XYPad" && Local(node.Bind) && Local(node.BindEnd) &&
        !string.Equals(node.Bind,node.BindEnd,StringComparison.OrdinalIgnoreCase) &&
        double.IsFinite(node.Max-node.Min) && node.Max>node.Min && double.IsFinite(node.Step) && node.Step>0;

    internal static WidgetDualInput Read(CustomWidgetNodeSpec node, CustomWidgetEvaluationContext context)
    {
        double Value(string? key, double fallback) =>
            double.TryParse(CustomWidgetExpressionEvaluator.EvaluateExpression(key!,context), NumberStyles.Float,
                CultureInfo.InvariantCulture,out var value) && double.IsFinite(value) ? value : fallback;
        return Snap(node, Value(node.Bind,node.Min), Value(node.BindEnd,node.Max));
    }

    internal static WidgetDualInput Snap(CustomWidgetNodeSpec node, double x, double y)
    {
        double Quantize(double value)
        {
            if (!double.IsFinite(value) || value <= node.Min) return node.Min;
            if (value >= node.Max) return node.Max;
            double steps=(value-node.Min)/node.Step;
            return Math.Clamp(node.Min + Math.Round(steps,MidpointRounding.AwayFromZero)*node.Step,node.Min,node.Max);
        }
        x=Quantize(x);
        y=Quantize(y);
        return node.Type=="RangeSlider" && x>y ? new(y,x) : new(x,y);
    }

    internal static WidgetDualInput FromPosition(CustomWidgetNodeSpec node, double u, double v) =>
        Snap(node,node.Min+u*(node.Max-node.Min),node.Min+v*(node.Max-node.Min));

    internal WidgetDualInput Position(CustomWidgetNodeSpec node) =>
        new((X-node.Min)/(node.Max-node.Min),(Y-node.Min)/(node.Max-node.Min));

    internal static async Task CommitAsync(CustomWidgetViewModel vm, CustomWidgetNodeSpec node, WidgetDualInput pair)
    {
        if (!Valid(node)) return;
        string x=pair.X.ToString("G14",CultureInfo.InvariantCulture);
        string y=pair.Y.ToString("G14",CultureInfo.InvariantCulture);
        bool changedX=vm.State.GetValueOrDefault(node.Bind![6..])!=x;
        bool changedY=vm.State.GetValueOrDefault(node.BindEnd![6..])!=y;
        if (!changedX && !changedY) return;
        // Run script lifecycle only after both fields have their final values.
        if (changedX) vm.SetStateValueWithoutRebuild(node.Bind,x,notifyLiveBindings:!changedY);
        if (changedY) vm.SetStateValueWithoutRebuild(node.BindEnd,y,notifyLiveBindings:true);
        if (node.OnChange.Count==0) return;
        var norm=pair.Position(node);
        var context=vm.CreateEvaluationContext().WithPointerEvent(node.Id,pair.X,pair.Y,norm.X,norm.Y,false)
            .WithControlValue("Slider",x);
        await vm.ExecuteActionsAsync(node.OnChange,context);
    }
}
