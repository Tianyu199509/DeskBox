using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using DeskBox.Models;
using DeskBox.Services;
using DeskBox.ViewModels;

namespace DeskBox.Tests;

// The corpus supplies effects, never control IDs. Derive targets from the candidate, not expected
// values from its actions. Unknown behavior is counted as missing evidence.
internal sealed class WidgetFieldChecks
{
    internal readonly JsonArray Steps=new();
    internal bool Aggregate;
    private readonly List<string> _missing=new();
    private readonly List<string> _visible=new();

    internal static bool IsLocal(CustomWidgetManifest spec,string raw)
    {
        if(spec.Script is not null || spec.Sources.Count!=0 || spec.Capabilities.Count!=0 ||
           spec.EnumerateAllNodes().Any(n=>n.Type is "MediaPlayer" or "Image" or "RecycleBin" or "DropZone" or "ControlTile"))
            return false;
        static bool Safe(JsonNode? node)
        {
            if(node is JsonArray a)return a.All(Safe);
            if(node is not JsonObject obj)return true;
            if(obj["type"]?.ToString() is {} t && t.Contains('.') && t is not
                ("state.toggle" or "state.increment" or "state.set" or "collection.append" or "collection.prepend"
                 or "collection.update" or "collection.remove" or "collection.clear" or "collection.reorder" or "event.emit"))return false;
            return obj.All(p=>Safe(p.Value));
        }
        return Safe(JsonNode.Parse(raw));
    }

    internal void Evaluate(JsonObject row,JsonObject report)
    {
        var views=new[]{report}.Concat(report["visualMatrix"]?.AsArray().OfType<JsonObject>()??[]).ToArray();
        row["views"]=views.Length;
        row["visualIssues"]=views.Sum(v=>v["visualReview"]?["issueCount"]?.GetValue<int>()??0);
        row["assertions"]=report["assertions"]?.DeepClone();
        row["nativeFailure"]=report["failure"]?.DeepClone();
        if(Aggregate && report["goalReview"]?["checked"]?.AsArray().Any(n=>n?.ToString()=="computed_total")!=true)
            _missing.Add("total_unverified");
        var rendered=report["nodes"]?.AsArray().OfType<JsonObject>().Where(n=>n["visible"]?.GetValue<bool>()==true)
            .Select(n=>n["id"]?.ToString()).ToHashSet();
        if(_visible.Any(id=>rendered?.Contains(id)!=true))_missing.Add("not_visible");
        bool layout=views.Length==5 && views.All(v=>v["complete"]?.GetValue<bool>()==true &&
            v["measured"]?.GetValue<bool>()==true && v["failure"] is null &&
            v["issues"] is JsonArray issues && issues.All(i=>i?["blocking"]?.GetValue<bool>()!=true));
        row["missing"]=JsonSerializer.SerializeToNode(_missing.Distinct());
        row["layout"]=layout;
        row["passed"]=layout && _missing.Count==0;
        if(!layout || _missing.Count>0)row["failure"]=report["failure"] is not null?"interaction":
            _missing.Count>0?"requirements":"layout";
    }

    internal static WidgetFieldChecks Build(CustomWidgetManifest m,string raw,string[] checks,string? previous,string? normalized=null)
    {
        var test=new WidgetFieldChecks();
        var nodes=m.EnumerateAllNodes().Where(n=>!string.IsNullOrWhiteSpace(n.Id)).DistinctBy(n=>n.Id).ToList();
        var buttons=nodes.Where(n=>n.Type is "Button" or "IconButton" && n.OnClick.Count>0).ToList();
        var labels=nodes.Where(n=>n.Type=="Text" && n.Text is not null).ToList();
        var inputs=nodes.Where(n=>n.Type is "Input" or "TextArea" or "NumberBox" && n.Bind?.Contains("state.")==true).ToList();
        var toggles=nodes.Where(n=>n.Type is "Toggle" or "CheckBox" && n.Bind?.Contains("state.")==true ||
            n.Type=="Button" && n.OnClick.FirstOrDefault()?.Type=="state.toggle").ToList();
        var table=nodes.FirstOrDefault(n=>n.Type=="Table");
        var data=JsonNode.Parse(raw)!.AsObject();
        string Key(string? k)=>CustomWidgetViewModel.NormalizeStateKey(k??"");
        string? Prop(string tag)=>checks.FirstOrDefault(t=>t.StartsWith(tag+":",StringComparison.Ordinal))?[(tag.Length+1)..];
        bool Has(string tag)=>checks.Contains(tag)||Prop(tag)!=null;
        string Copy(CustomWidgetNodeSpec n)=>string.Join(" ",n.Title,n.Text);
        void Require(bool good,string what){if(!good)test._missing.Add(what);}
        void See(CustomWidgetNodeSpec? n,string problem)
        {
            if(n?.Id is null)test._missing.Add(problem);
            else test._visible.Add(n.Id);
        }
        void Step(object operation)=>test.Steps.Add(JsonSerializer.SerializeToNode(operation));
        void Click(CustomWidgetNodeSpec n)=>Step(new{op="click",id=n.Id});
        void State(string state,object value)=>Step(new{op="assert",state,value});
        void Number(CustomWidgetNodeSpec n,int visibleNumber)=>Step(new{op="assert",id=n.Id,visibleNumber});
        void Readout(CustomWidgetNodeSpec n,string key,int expected)
        {
            // In a label like "5 / 100 pages", assert the entire rendered label with only the bound
            // count substituted. Do not treat an unrelated static number as the expected result.
            string value=expected.ToString(CultureInfo.InvariantCulture);
            string rendered=(n.Text??"").Replace("${state."+key+"}",value,StringComparison.Ordinal)
                .Replace("${$state."+key+"}",value,StringComparison.Ordinal);
            if(rendered!=n.Text && !rendered.Contains("${",StringComparison.Ordinal))
                Step(new{op="assert",id=n.Id,text=rendered});
            else Number(n,expected);
        }
        void Text(CustomWidgetNodeSpec n,string containsText)=>Step(new{op="assert",id=n.Id,containsText});
        void Reload()=>Step(new{op="reload"});
        if(previous is not null)
        {
            var original=JsonNode.Parse(previous)!;
            Require(!JsonNode.DeepEquals(original["elements"],data["elements"]) ||
                    !JsonNode.DeepEquals(original["design"],data["design"]),"no_edit");
            foreach(string field in new[]{"state","collections"})
                if(original[field] is JsonObject map)foreach(var k in map)
                    Require(data[field] is JsonObject current && current.ContainsKey(k.Key),"prior_key_lost");
        }
        if(Prop("labels") is {} expected)
            foreach(var word in expected.Split('/'))See(nodes.FirstOrDefault(n=>Copy(n).Contains(word)),"label");
        if(Prop("button") is {} caption)See(buttons.FirstOrDefault(n=>Copy(n).Contains(caption)),"button_copy");
        if(Prop("bold") is {} title)See(labels.FirstOrDefault(n=>Copy(n).Contains(title) &&
            (n.FontWeight?.ToLowerInvariant() is "bold" or "semibold" or "700" or "600" || n.Style is "bodyStrong" or "title")),"bold");
        var accent=data["design"]?["accent"]?.ToString();
        if(Prop("accent") is {} color)Require(accent==color,"accent");
        if(Has("green"))Require(accent is "emerald" or "green","accent");
        if(Has("teal"))Require(accent is "teal" or "cyan" or "emerald","accent");

        if(Prop("inc") is {} step)
        {
            int delta=int.Parse(step);
            var plus=buttons.FirstOrDefault(n=>n.OnClick[0].Type=="state.increment" &&
                !(n.OnClick[0].Value??"1").StartsWith('-')) ??
                buttons.FirstOrDefault(n=>n.OnClick[0] is { Type:"state.set",Key:not null,Value:not null } action &&
                    action.Value.Contains('+') && action.Value.Contains("state."+Key(action.Key),StringComparison.Ordinal));
            if(plus is null)test._missing.Add("increment");
            else
            {
                string state=Key(plus.OnClick[0].Key);
                var value=labels.FirstOrDefault(n=>n.Text!.Contains("state."+state+"}"));
                Require(value!=null,"counter_readout");
                State(state,0);
                Click(plus); State(state,delta);
                if(value!=null)Readout(value,state,delta);
                Reload();State(state,delta);
                if(Prop("scale") is {} by)
                {
                    var derived=labels.FirstOrDefault(n=>n.Id!=value?.Id && n.Text!.Contains("${"));
                    if(derived==null)test._missing.Add("derived_value");
                    else {Number(derived,delta*int.Parse(by));Click(plus);Number(derived,2*delta*int.Parse(by));}
                }
                if(Prop("progress") is {} goal)
                {
                    var gauge=nodes.FirstOrDefault(n=>n.Type is "ProgressBar" or "ProgressRing" or "ProgressRow" &&
                        ((n.Progress??n.Value)?.Contains("${")==true));
                    See(gauge,"progress");
                    Require(raw.Contains(goal),"target");
                }
                if(Has("minus")||Has("spend"))
                {
                    int less=int.Parse((Prop("minus")??Prop("spend"))!);
                    var minus=buttons.FirstOrDefault(n=>n!=plus && n.OnClick.Any(a=>Key(a.Key)==state &&
                        (a.Type=="state.increment" || a.Type=="state.set" && a.Value?.Contains('-')==true)));
                    if(minus is null)test._missing.Add("decrement");
                    else {Click(plus);Click(minus);State(state,2*delta-less);if(value!=null)Readout(value,state,2*delta-less);}
                }
                if(Has("reset"))
                {
                    var reset=buttons.FirstOrDefault(n=>n.OnClick.Any(a=>a.Type=="state.set" && Key(a.Key)==state && a.Value=="0"));
                    if(reset is null)test._missing.Add("reset");
                    else {Click(plus);Click(reset);State(state,0);if(value!=null)Readout(value,state,0);}
                }
            }
        }
        if(Has("pair"))
        {
            var pair=buttons.Where(n=>n.OnClick[0].Type=="state.increment" && !((n.OnClick[0].Value??"1").StartsWith('-')))
                .DistinctBy(n=>Key(n.OnClick[0].Key)).Take(2).ToArray();
            if(pair.Length!=2)test._missing.Add("two_counters");
            else
            {
                string a=Key(pair[0].OnClick[0].Key),b=Key(pair[1].OnClick[0].Key);
                Click(pair[0]);State(a,1);State(b,0);Click(pair[1]);State(a,1);State(b,1);
                foreach(string key in new[]{a,b})See(labels.FirstOrDefault(n=>n.Text!.Contains("state."+key+"}")),"pair_readout");
            }
        }
        if(Prop("switch") is {} count)
        {
            int needed=int.Parse(count);
            var items=toggles.Take(needed).Select(n=>(Node:n,State:Key(n.Type=="Button"?n.OnClick[0].Key:n.Bind))).ToArray();
            Require(items.Select(i=>i.State).Distinct().Count()==needed,"independent_switches");
            foreach(var (node,state) in items)
            {
                bool initial=string.Equals(m.State.GetValueOrDefault(state),"true",StringComparison.OrdinalIgnoreCase);
                void Flip(){if(node.Type=="Button")Click(node);else Step(new{op="toggle",id=node.Id});}
                var words=Prop("words")?.Split('/');
                var text=words==null?null:labels.FirstOrDefault(n=>n.Text!.Contains("${") && words.All(x=>n.Text.Contains(x)));
                if(words is not null && text is null)test._missing.Add("state_labels");
                string? start=null;
                if(text is not null && words!=null)
                {
                    var sorted=words.OrderBy(w=>text.Text!.IndexOf(w,StringComparison.Ordinal)).ToArray();
                    start=sorted[initial?0:1];
                    Text(text,start);
                }
                Flip();State(state,!initial);
                if(text!=null && words!=null)Text(text,words.Single(w=>w!=start));
                Reload();State(state,!initial);
                Flip();State(state,initial);
                if(text!=null && start!=null)Text(text,start);
            }
        }
        if(Has("note"))
        {
            int needed=int.Parse(Prop("note")??"1");
            var fields=inputs.Where(n=>n.Type!="NumberBox").OrderByDescending(n=>n.Type=="TextArea").Take(needed).ToList();
            Require(fields.Select(n=>Key(n.Bind)).Distinct().Count()==needed,"note_input");
            for(int i=0;i<fields.Count;i++)Step(new{op="input",id=fields[i].Id,value="Note"+i});
            Reload();
            for(int i=0;i<fields.Count;i++)State(Key(fields[i].Bind),"Note"+i);
        }
        if(Prop("table") is {} width)
        {
            See(table,"table");
            if(table!=null)
            {
                var cols=table.TableColumns;
                Require(cols.Count>=int.Parse(width),"columns");
                if(Has("search"))Require(table.TableSearchable,"search");
                if(Has("sort"))Require(table.Sortable,"sort");
                if(Has("checkcol"))Require(cols.Any(c=>c.CellType=="checkbox"&&c.Editable),"check_column");
                if(Has("weekdays"))foreach(char day in "一二三四五")
                    Require(cols.Any(c=>c.Header.Contains(day) && c.Editable),"weekday");
                if(Prop("col") is {} names)foreach(string word in names.Split('/'))
                    Require(cols.Any(c=>c.Header.Contains(word)&&c.Editable),"named_column");
                string collection=CustomWidgetTableValidation.CollectionName(table);
                var field=cols.FirstOrDefault(c=>c.Editable && c.CellType=="text")?.Field;
                if(!table.TableAllowAdd || field is null || string.IsNullOrEmpty(collection))test._missing.Add("write_row");
                else
                {
                    Step(new{op="table_add",id=table.Id,field,value="Trial"});
                    Step(new{op="assert",collection,count=1});
                    Step(new{op="table_edit",id=table.Id,field,value="Updated",index=0});
                    Reload();
                    Step(new{op="assert",collection,index=0,field,value="Updated"});
                }
                if(Has("sum"))test.Aggregate=true;
            }
        }
        if(Prop("calc") is {} task)
        {
            var fields=inputs.OrderByDescending(n=>n.Type=="NumberBox").Take(2).ToArray();
            var output=labels.FirstOrDefault(n=>n.Text!.Contains("${")&&!n.Text.Contains("$i18n.") &&
                !fields.Any(i=>n.Text.Contains("state."+Key(i.Bind)+"}")));
            if(fields.Length!=2 || output is null)test._missing.Add("formula_controls");
            else
            {
                foreach(var pair in new[]{(24,4),(21,3)})
                {
                    Step(new{op="input",id=fields[0].Id,value=pair.Item1.ToString()});
                    Step(new{op="input",id=fields[1].Id,value=pair.Item2.ToString()});
                    Number(output,task switch{"plus"=>pair.Item1+pair.Item2,"minus"=>pair.Item1-pair.Item2,
                        "times"=>pair.Item1*pair.Item2,"divide"=>pair.Item1/pair.Item2,_=>throw new InvalidDataException()});
                }
            }
        }
        if(Prop("cycle") is {} cardWords)
        {
            var text=labels.FirstOrDefault(n=>n.Text!.Contains("${"));
            var button=buttons.FirstOrDefault(n=>Copy(n).Contains("下"))??buttons.FirstOrDefault();
            if(text==null||button==null)test._missing.Add("cycle_controls");
            else
            {
                string[] words=cardWords.Split('/');
                Text(text,words[0]);Click(button);Text(text,words[1]);Click(button);Text(text,words[0]);
            }
        }
        if(Prop("pages") is {} pages)
        {
            var selector=nodes.FirstOrDefault(n=>n.Type is "Tabs" or "Segmented" or "SelectorBar" && n.Bind!=null);
            Require(pages.Split('/').All(p=>raw.Contains(p)),"page_labels");
            var options=selector?.Options.Select(o=>o.Value).ToArray();
            if(selector?.Type=="Tabs")options=Enumerable.Range(0,selector.Children.Count).Select(i=>WidgetTabKeys.Key(selector,i)).ToArray();
            else if(selector!=null && options?.Length==0)options=selector.Children.Select(n=>n.Value??"").ToArray();
            if(selector==null || inputs.Count<2 || options is not {Length:>=2})test._missing.Add("two_pages");
            else
            {
                for(int i=0;i<2;i++)
                {
                    Step(new{op="select",id=selector.Id,value=options[i]});
                    Step(new{op="input",id=inputs[i].Id,value="Tab"+i});
                }
                Step(new{op="select",id=selector.Id,value=options[0]});
                State(Key(inputs[0].Bind),"Tab0");State(Key(inputs[1].Bind),"Tab1");
            }
        }
        if(Prop("chart") is {} points)
        {
            var chart=nodes.FirstOrDefault(n=>n.Type=="Chart"&&n.ChartKind=="bar");
            See(chart,"bar_chart");
            if(chart!=null)
            {
                var series=chart.Series.FirstOrDefault();
                string[] values=series?.Values?.Select(v=>v.ToString(CultureInfo.InvariantCulture)).ToArray()??[];
                if(values.Length==0 && chart.Collection is {} key && series!=null &&
                    (normalized==null ? data : JsonNode.Parse(normalized))?["collections"]?[key]?["seedItems"] is JsonArray initial)
                    values=initial.Select(item=>item?[series.ValueField]?.ToString()??"").ToArray();
                Require(values.SequenceEqual(points.Split('/')),"chart_values");
            }
        }
        if(test.Steps.Count>24)throw new InvalidDataException("Too many checks");
        return test;
    }
}
