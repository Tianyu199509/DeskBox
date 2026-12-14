using System.Text.Json.Nodes;
using DeskBox.Controls.Studio;
using DeskBox.Models;

namespace DeskBox.Services;

/// <summary>Inspect dense action grids using rendered bounds, including those inside a ScrollViewer.</summary>
internal static class WidgetKeypadLayout
{
    internal const string Guide = """
        For a numeric input surface, use a prominent dynamic readout and a Grid with equal star columns and short gaps. Stretch each key horizontally. Keep all rows visible, including the last row, within the actual content area after the window header. Reserve a distinct primary action. Use normal button surfaces, not detached floating labels.
        For stateful input, declare every initial value in manifest.state, including a display of "0". Use a top-level script object with entry logic.js. Keep the JavaScript source in logic.js. Use one exported handler with distinct action args and ctx.state. Every key uses "onClick":{"type":"script.run","fn":"press","arg":"7"} with an appropriate arg. Use columnSpan to fill extra tracks instead of duplicating a key. The engine can reload the module on each click. Never store the accumulator, operator, or input flags in module variables. Each button needs an explicit zero-based row and column. Use columns "*,*,*,*" and matching Auto rows, rowSpacing and columnSpacing in DIP. Keep display bindings and computed writes in the same namespace. Inspect the draft, exercise real inputs and assert the visible result after each step. For arithmetic verify a digit, an operation, a second digit, equals and clear. Do not report completion from a static render.
        """;

    internal static string GuideFor(WidgetCreationIntent goal,string? raw) =>
        goal.Native.Keypad || raw is not null && raw.Contains("\"Grid\"",StringComparison.Ordinal) &&
            raw.Split("script.run",12,StringSplitOptions.None).Length>=10
        ? Guide : "Test a safe local interaction with an assertion on its output. Report any effect you could not verify.";

    internal sealed record Matrix(CustomWidgetNodeSpec Grid,CustomWidgetNodeSpec[] Keys,bool Narrow,bool Cut,bool Short,double Available,int Rows);

    internal static IEnumerable<Matrix> Inspect(CustomWidgetManifest manifest,WidgetPreviewInspection view)
    {
        foreach(var grid in manifest.EnumerateAllNodes())
        {
            if(grid.Type!="Grid" || grid.Id is not {Length:>0} id || !view.Nodes.TryGetValue(id,out var root) ||
               !root.Visible || root.Bounds.Width<=0 || grid.Children.Count is <6 or >64 ||
               grid.Children.Any(c=>c.Type is not ("Button" or "IconButton") || c.Id is null))continue;
            var keys=grid.Children.ToArray();
            int columns=keys.Max(n=>n.Column+n.ColumnSpan), rows=keys.Max(n=>n.Row+n.RowSpan);
            var cells=keys.Select(n=>view.Nodes.GetValueOrDefault(n.Id!)).OfType<PreviewNode>().ToList();
            if(cells.Count!=keys.Length)continue;
            if(columns==1 && rows==1)
            {
                // The renderer can distribute children by order when placement was implicit.
                rows=cells.Select(c=>Math.Round(c.Bounds.Y)).Distinct().Count();
                columns=cells.GroupBy(c=>Math.Round(c.Bounds.Y)).Max(g=>g.Count());
            }
            if(columns<2 || rows<2 || columns>12 || rows>16 ||
               keys.Any(n=>n.ColumnSpan is <1 or >2 || n.RowSpan!=1) || keys.Length<columns*rows*0.75)continue;
            double cellWidth=(root.Bounds.Width-(grid.ColumnSpacing??0)*(columns-1))/columns;
            bool narrow=cellWidth>32 && cells.Count(n=>n.Bounds.Width<cellWidth*0.74)>cells.Count/2;
            bool cut=cells.Any(n=>n.Bounds.Height>=24 && n.Clipped && n.VisibleBounds.Height+2<n.Bounds.Height);
            bool trailing=manifest.View.Type=="Stack" && manifest.View.Children.LastOrDefault()?.Id==id;
            bool shortKeys=trailing && view.Height-root.Bounds.Bottom>=60 &&
                cells.All(c=>c.Bounds.Height<36) && keys.All(k=>k.Height is null && k.MinHeight is null);
            if(narrow||cut||shortKeys)yield return new(grid,keys,narrow,cut,shortKeys,
                shortKeys ? view.Height-root.Bounds.Y : root.VisibleBounds.Height,rows);
        }
    }

    internal static void Measure(CustomWidgetManifest manifest,WidgetPreviewInspection view)
    {
        foreach(var matrix in Inspect(manifest,view))
        {
            string id=matrix.Grid.Id!;
            if(matrix.Narrow)view.Visual.Findings.Add(new("grid_key_width",id,
                "Stretch the buttons to their equal-width tracks. Keep all original actions.",
                "Most buttons fill less than 74% of the track width.",true));
            if(matrix.Short)view.Visual.Findings.Add(new("grid_key_height",id,
                "Use available room for taller keys rather than empty space below the grid.","Short controls and more than 60 DIP free below.",true));
            if(matrix.Cut)view.Visual.Findings.Add(new("grid_key_clipped",id,
                "Make the entire action grid visible without scrolling. Reduce row gaps and fit the keys to the viewport.",
                FormattableString.Invariant($"Visible grid height {matrix.Available:0.#} DIP.")));
        }
    }

    internal static WidgetVisualPlanner.Proposal? Propose(WidgetPreviewBundle bundle,CustomWidgetManifest manifest,
        WidgetPreviewInspection view,string? focus,WidgetReferenceProfile? reference=null,int frameHeight=0)
    {
        var matrix=Inspect(manifest,view).FirstOrDefault(a=>focus is null || a.Grid.Id==focus);
        if(matrix is null || JsonNode.Parse(bundle.Manifest) is not JsonObject draft ||
           draft["elements"] is not JsonObject nodes || nodes[matrix.Grid.Id!] is not JsonObject grid ||
           grid["type"]?.ToString()!="Grid")return null;
        var changes=new JsonObject();
        double gap=Math.Min(4,matrix.Grid.RowSpacing??0);
        int fit=(int)Math.Floor((matrix.Available-12-gap*(matrix.Rows-1))/matrix.Rows);
        // A wide final band is a useful spatial constraint for a trailing button panel.
        // Project it into content coordinates, excluding the host header. Keep this a competing
        // proposal: the native replay must confirm a closer match and preserve the controls.
        if(reference is not null && focus is null && matrix.Cut && frameHeight>0 &&
            reference.Bands.LastOrDefault() is { } band && band.Bottom>=WidgetReferenceProfile.Side-2 &&
            band.Bottom-band.Top>=WidgetReferenceProfile.Side/3 && band.Right-band.Left>=WidgetReferenceProfile.Side*0.8 &&
            manifest.View is {Type:"Stack",Id:not null} stack && stack.Children.LastOrDefault()?.Id==matrix.Grid.Id &&
            nodes[stack.Id] is JsonObject root && root["padding"]?.ToString().Contains('$')!=true &&
            matrix.Grid.ColumnSpacing is >=2 && matrix.Grid.RowSpacing is >=2 &&
            view.Nodes.TryGetValue(matrix.Grid.Id!,out var panel))
        {
            double target=band.Top*frameHeight/(double)WidgetReferenceProfile.Side-(frameHeight-view.Height);
            double shift=target-panel.Bounds.Top;
            var parts=stack.Padding?.Split(',')??[];
            double top=0;
            if(parts.Length>0)double.TryParse(parts[parts.Length>=2?1:0],System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture,out top);
            if(Math.Abs(shift)>24 || target<=0 || target>=view.Height)return null;
            int inset=Math.Clamp((int)Math.Round(view.Width*band.Left/WidgetReferenceProfile.Side/2)*2,4,16);
            int adjusted=Math.Clamp((int)Math.Round((top+shift)/2)*2,0,32);
            gap=Math.Clamp(inset/2,2,4);
            fit=(int)Math.Round((view.Height-target-inset/2d-gap*(matrix.Rows-1))/matrix.Rows);
            if(fit is <30 or >100)return null;
            root["padding"]=$"{inset},{adjusted},{inset},{inset}";
            grid["columnSpacing"]=gap;
            grid["rowSpacing"]=gap;
            changes[stack.Id]=root.DeepClone();
            changes[matrix.Grid.Id!]=grid.DeepClone();
        }
        else if(reference is not null)return null;
        if(matrix.Cut && fit>=30 && matrix.Grid.RowSpacing>gap && grid["rowSpacing"] is JsonValue value &&
            value.TryGetValue<double>(out _))
        {
            grid["rowSpacing"]=gap;
            changes[matrix.Grid.Id!]=grid.DeepClone();
        }
        foreach(var key in matrix.Keys)
        {
            if(nodes[key.Id!] is not JsonObject button || button["type"]?.ToString()!="Button")continue;
            bool modified=false;
            if(matrix.Narrow && button["width"] is null && button["horizontalAlignment"] is null)
            {
                button["horizontalAlignment"]="stretch";
                if(button["variant"]?.ToString()=="subtle")button["variant"]="standard";
                modified=true;
            }
            if(matrix.Short && fit>=32 && button["height"] is null && button["minHeight"] is null)
            {
                button["minHeight"]=Math.Min(46,fit);
                modified=true;
            }
            if(matrix.Cut && fit>=30 && button["height"] is null && button["minHeight"] is JsonValue min &&
                min.TryGetValue<double>(out double height) && height>fit)
            {
                button["minHeight"]=fit;
                modified=true;
            }
            if(modified)changes[key.Id!]=button.DeepClone();
        }
        return changes.Count==0?null:new("action_grid",draft.ToJsonString(),changes);
    }
}
