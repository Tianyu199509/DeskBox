using System.Globalization;
using System.Text.Json.Nodes;
using DeskBox.Controls.Studio;
using DeskBox.Models;
using DeskBox.Controls.WidgetContents;
using DeskBox.ViewModels;

namespace DeskBox.Services;

/// <summary>Host-owned, disposable probes for flows without a known expected value.
/// A round trip proves only that a separate rendered output responds reproducibly.
/// Neither a model prediction nor an echo of the input establishes correctness.</summary>
internal sealed class WidgetResponseProbe
{
    private readonly List<Dictionary<string, (string Text, int? Paint)>> _frames = [];
    private readonly HashSet<string> _inputs = new(StringComparer.Ordinal);
    private readonly List<string> _sentinels = [];
    private readonly List<PreviewStep> _steps = [];
    private string? _saved;
    private bool _invalid;
    private string? _binding;
    internal IReadOnlyList<PreviewStep> Steps => _steps;
    internal string? Output { get; private set; }
    internal string Kind => _sentinels.Count>0 ? "record_round_trip" : "render_round_trip";

    internal static WidgetResponseProbe? Create(CustomWidgetManifest manifest,
        IReadOnlyDictionary<string,string> state, Func<string,bool> usable, Func<string,bool> empty, CustomWidgetEvaluationContext? context=null)
    {
        var targets=manifest.View.EnumerateAllNodes().Where(n=>n.Id is {Length:>0} id && usable(id)).ToList();
        static bool Local(IReadOnlyList<CustomWidgetActionSpec> actions) => actions.All(a=>
            a.Type is "script.run" or "state.set" or "state.increment" or "state.toggle" or "collection.append" or "collection.prepend"
            && (a.Then is not {Count:>0} || Local(a.Then)));
        var controls=targets.Where(n=>n.Bind?.StartsWith("state.",StringComparison.Ordinal)==true &&
            Local(n.OnChange)).DistinctBy(n=>n.Bind).ToList();
        var buttons=targets.Where(n=>n.Type is "Button" or "IconButton" && n.OnClick.Count>0 &&
            Local(n.OnClick) && string.IsNullOrWhiteSpace(n.Popover)).ToList();
        var probe=new WidgetResponseProbe();
        void Step(string op, string? id, string? value=null)
        {
            var args=new JsonObject { ["op"]=op };
            if (id is not null) args["id"]=id;
            if (value is not null) args["value"]=value;
            probe._steps.Add(WidgetPreviewAcceptance.ToStep(args));
        }
        var text=controls.Where(n=>n.Type is "Input" or "TextArea").ToList();
        var primary=buttons.Where(n=>n.Variant=="accent").ToList();
        var submit=buttons.Count==1 ? buttons[0] : primary.Count==1 ? primary[0] : null;
        // Prefer the fields grouped with the submit action. A separate search or
        // filter box elsewhere on the page is not part of that local form.
        if (submit is not null && text.Count>1)
        {
            var parent=manifest.View.EnumerateAllNodes().SelectMany(n=>n.Children.Select(child=>(child,n)))
                .Where(item=>item.child.Id is not null).GroupBy(item=>item.child.Id!,StringComparer.Ordinal)
                .ToDictionary(g=>g.Key,g=>g.First().n,StringComparer.Ordinal);
            string? current=submit.Id;
            for (int depth=0; depth<12 && current is not null && parent.TryGetValue(current,out var group); depth++)
            {
                var ids=group.EnumerateAllNodes().Select(n=>n.Id).ToHashSet(StringComparer.Ordinal);
                // Enter and the button can dispatch the same submit action across
                // separate layout rows. Keep those inputs together even if the
                // nearest visual container happens to contain only the last one.
                var fields=text.Where(n=>ids.Contains(n.Id) ||
                    n.OnSubmit.Count>0 && n.OnSubmit.SequenceEqual(submit.OnClick)).ToList();
                if (fields.Any(field=>ids.Contains(field.Id))) { text=fields; break; }
                current=group.Id;
            }
        }
        var direct=text.Where(n=>n.OnSubmit.Count>0 && Local(n.OnSubmit)).ToList();
        if (text.Count is >0 and <=4 && (submit is not null || direct.Count==1) && manifest.Collections.Count>0 &&
            manifest.Collections.Keys.All(empty))
        {
            foreach (var field in text)
            {
                string mark=double.TryParse(field.Placeholder,NumberStyles.Float,CultureInfo.InvariantCulture,out _)
                    ? (13+probe._sentinels.Count*3).ToString(CultureInfo.InvariantCulture)
                    : "Q"+Guid.NewGuid().ToString("N")[..7];
                probe._sentinels.Add(mark);
                Step("input",field.Id,mark);
            }
            if (direct.Count==1) Step("submit",direct[0].Id);
            else Step("click",submit!.Id);
            Step("reload",null);
            return probe;
        }
        foreach (var field in controls.OrderByDescending(n=>n.Type is "Slider" or "NumberBox"))
        {
            string key=CustomWidgetViewModel.NormalizeStateKey(field.Bind!);
            if (!state.TryGetValue(key,out var start)) continue;
            string? first=null, second=null;
            string op="input";
            if (field.Type is "NumberBox" or "Slider" or "Input" &&
                double.TryParse(start,NumberStyles.Float,CultureInfo.InvariantCulture,out var value) && double.IsFinite(value))
            {
                double unit=field.Type=="Input" || field.Step<=0 ? 1 : field.Step;
                double low=field.Type=="Input" ? 0 : field.Min;
                double high=field.Type=="Input" || field.Max<=low ? low+100 : field.Max;
                double range=Math.Min(100,(high-low)/unit);
                if (!double.IsFinite(range) || range<2) continue;
                first=(low+Math.Floor(range*.29)*unit).ToString("0.##",CultureInfo.InvariantCulture);
                second=(low+Math.Ceiling(range*.73)*unit).ToString("0.##",CultureInfo.InvariantCulture);
            }
            else if (field.Type is "Toggle" or "CheckBox" && Local(field.OnClick))
            {
                op="toggle"; first="true"; second="false";
            }
            else if (field.Type is "Select" or "Segmented" or "RadioGroup" or "SelectorBar" && field.Options.Count>1)
            {
                op="select"; first=field.Options[0].Value; second=field.Options[1].Value;
            }
            if (string.IsNullOrEmpty(first) || string.IsNullOrEmpty(second) || first==second) continue;
            probe._binding=key;
            probe._inputs.Add(first);
            probe._inputs.Add(second);
            foreach (string sample in new[]{first,second,second,first}) Step(op,field.Id,sample);
            return probe;
        }
        if (context is not null)
        {
            var scene=targets.FirstOrDefault(n=>n.Type=="Canvas" && n.OnItemClick.Count>0 && Local(n.OnItemClick));
            if (scene is not null)
            {
                var ids=CustomWidgetNativeRenderer.ResolveCanvasElements(scene,context)
                    .Where(shape=>shape.Opacity>0 && !string.IsNullOrWhiteSpace(shape.Id))
                    .Select(shape=>CustomWidgetExpressionEvaluator.Interpolate(shape.Id,context))
                    .Where(id=>id.Length is >0 and <=128).GroupBy(id=>id).Where(g=>g.Count()==1).Select(g=>g.Key).ToList();
                if (ids.Count>0)
                {
                    var item=WidgetPreviewAcceptance.ToStep(new JsonObject { ["op"]="canvas",["id"]=scene.Id,
                        ["event"]="item",["shapeId"]=ids[ids.Count/2] });
                    for (int i=0;i<4;i++) probe._steps.Add(item);
                    return probe;
                }
            }
        }
        var surface=targets.FirstOrDefault(n=>n.Type=="Canvas" &&
            (n.OnClick.Count>0 && Local(n.OnClick) || n.OnPointerDown.Count>0 && Local(n.OnPointerDown)));
        if (surface is not null)
        {
            bool click=surface.OnClick.Count>0 && Local(surface.OnClick);
            if (!click && (surface.OnPointerMove.Count!=0 || !Local(surface.OnPointerUp))) return null;
            for (int i=0;i<4;i++)
            {
                void At(string gesture)=>probe._steps.Add(WidgetPreviewAcceptance.ToStep(new JsonObject
                    { ["op"]="canvas", ["id"]=surface.Id, ["event"]=gesture, ["x"]=.37, ["y"]=.53 }));
                At(click ? "click" : "down");
                if (!click && surface.OnPointerUp.Count>0) At("up");
            }
            return probe;
        }
        var button=submit ?? buttons.FirstOrDefault();
        if (button is null) return null;
        for (int i=0;i<4;i++) Step("click",button.Id);
        return probe;
    }

    internal void Observe(PreviewStep step, WidgetPreviewInspection view, CustomWidgetViewModel vm)
    {
        if (_invalid || _frames.Count>=4) return;
        if (_sentinels.Count>0)
        {
            if (step.Op is not ("click" or "submit" or "reload")) return;
            var matches=vm.Collections.SelectMany(pair=>pair.Value.Where(row=>!row.IsDeleted &&
                _sentinels.All(s=>row.Fields.Values.Contains(s))).Select(row=>pair.Key+"/"+row.Id)).Take(2).ToArray();
            if (matches.Length!=1) { _invalid=true; return; }
            if (step.Op is "click" or "submit") _saved=matches[0];
            else if (_saved==matches[0]) Output="record";
            return;
        }
        if (_binding is not null && (!vm.State.TryGetValue(_binding,out var actual) ||
            !WidgetPreviewRuntime.SameValue(actual,step.Value,step.Op=="input")))
        {
            _invalid=true;
            return;
        }
        if (step.Op=="canvas" && step.Args.GetProperty("event").GetString()=="down" &&
            _steps.Any(s=>s.Args.GetProperty("event").GetString()=="up")) return;
        var frame=new Dictionary<string,(string,int?)>(StringComparer.Ordinal);
        foreach (var node in view.Nodes.Values)
        {
            if ((node.Id==step.Id && step.Op!="canvas") || !node.Visible || node.Clipped || node.Trimmed || node.CoveredBy is not null ||
                node.Type is not ("Text" or "Badge" or "StatCard" or "Canvas" or "RichText" or "KeyValueRow")) continue;
            string label=node.Text.Trim();
            if (node.Drawing is null && (label.Length==0 || _inputs.Contains(label) ||
                _inputs.Any(input=>decimal.TryParse(input,NumberStyles.Float,CultureInfo.InvariantCulture,out var n) &&
                    WidgetPreviewTrial.SingleNumber(label,n)))) continue;
            frame[node.Id]=(label,node.Drawing);
        }
        _frames.Add(frame);
        if (_frames.Count!=4) return;
        Output=_frames[0].Keys.FirstOrDefault(id=>_frames.All(f=>f.ContainsKey(id)) &&
                (_binding is null
                    ? Alternates(_frames[0][id],_frames[1][id],_frames[2][id],_frames[3][id])
                    : Alternates(_frames[0][id],_frames[1][id],_frames[3][id],_frames[2][id])));
        // A different screen may remove the old element from the visual tree.
        // Require both sides to alternate, including identical content on return.
        if (Output is null && _binding is null)
        {
            string? Appears(int a,int b,int c,int d) => _frames[a].Keys.FirstOrDefault(id=>
                !_frames[b].ContainsKey(id) && !_frames[d].ContainsKey(id) &&
                _frames[c].TryGetValue(id,out var value) && value==_frames[a][id]);
            if (Appears(0,1,2,3) is { } first && Appears(1,0,3,2) is not null) Output=first;
        }
    }

    internal static bool Alternates<T>(T a,T b,T c,T d) =>
        !EqualityComparer<T>.Default.Equals(a,b) && EqualityComparer<T>.Default.Equals(a,c) &&
        EqualityComparer<T>.Default.Equals(b,d);
}
