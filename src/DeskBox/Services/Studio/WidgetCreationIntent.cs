using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using DeskBox.Models;
using DeskBox.ViewModels;

namespace DeskBox.Services;

/// <summary>Resolve user-facing decisions separately from implementation details. Never infer a grant of access.</summary>
internal sealed partial record WidgetCreationIntent(int? Delta, bool Reset, bool Toggle, bool Records,
    bool Total, bool KeepData, bool Styling, bool Timer)
{
    internal bool AppearanceOnly { get; init; }

    private static bool Has(string text,params string[] words) =>
        words.Any(s=>text.Contains(s,StringComparison.OrdinalIgnoreCase));

    internal static bool NeedsDecision(string request,bool editing)
    {
        var value=request.Trim();
        if (Has(value,"清空已有","清空所有记录","删除所有","删除原来","覆盖原","丢弃数据","抹掉数据","删掉所有","清空历史",
            "erase all","delete all","overwrite my","wipe all","discard existing","remove all records")) return true;
        if (Has(value,"读取我的文件","读取本地文件","访问我的","读取我的邮件","登录我的","连接我的账户","同步现有","同步已有",
            "sync existing","sync my","read my files","connect my account","access my","import my","sign in to")) return true;
        if (Has(value,"https://","http://")) return false;
        if (editing && !Has(value,"接入","同步","接口","数据源","获取","读取","引入","连接","connect","sync","integrate","canlı veri kaynağı","live api")) return false;
        if (Has(value,"接入实时","对接接口","连接数据库","同步到云端","新数据源","行情","股票","基金净值","资讯","头条","热榜",
            "热搜","热点","新闻","实时比分","证券","stock price","stock quote","breaking news","news feed","live score","live api","canlı veri kaynağı","接入接口","接入即時","資料源")) return true;
        if (!editing && (value.Length<2 || value.ToLowerInvariant() is "做个格子" or "做一个格子" or "随便做一个"
            or "帮我做个东西" or "做个小工具" or "make a widget" or "build a widget" or "something")) return true;
        return false;
    }

    [GeneratedRegex(@"(?:每次|每点一次|每按一次|每点击一次|按一下|点一下|点击一次|再读|加上|增加|加|\+|add\s+|increment\s+by\s+)(?:就|再|都|记|加|增加|读|喝|记录|\s){0,6}(?<n>\d{1,5}|一|两|二|三|四|五|六|七|八|九|十)(?![\d.一二三四五六七八九十百千万个行列项条组张])",RegexOptions.IgnoreCase|RegexOptions.CultureInvariant)]
    private static partial Regex DeltaPattern();
    internal static WidgetCreationIntent Read(string? request)
    {
        string q=request??"";
        int? amount=null;
        if (Has(q,"每次","每点","点击","点一下","按一下","再读","increment","each click","per click","each tap","加一","加1","+1"))
        {
            string s=DeltaPattern().Match(q).Groups["n"].Value;
            int n=s=="两" ? 2 : s.Length==1 && "一二三四五六七八九十".Contains(s,StringComparison.Ordinal)
                ? "一二三四五六七八九十".IndexOf(s,StringComparison.Ordinal)+1 :
                int.TryParse(s,NumberStyles.None,CultureInfo.InvariantCulture,out var parsed)?parsed:0;
            if (n>0 && !Has(q,"每次不同","每次输入","不要加","不要增加","增加一个按钮","增加一个","add a button")) amount=n;
        }
        bool visualOnly=WidgetAppearanceEdit.Requested(q);
        return new(amount,
            Has(q,"清零","归零","reset to zero","reset button","clear the count") && !Has(q,"不要清零","不用清零","自动清零","每天清零"),
            Has(q,"切换","开关","toggle","switch between","暂停和继续"),
            Has(q,"记录每","记账","记下","每笔","每一笔","支出","历史记录","记一笔","账单","清单","log my","expense","track my"),
            Has(q,"合计","总计","总额","汇总","总共","总支出","total","sum up"),
            Has(q,"保留","不要动","不要改","不丢","不变","原来","keep","preserve","without losing"),
            visualOnly || CustomWidgetDesign.IsDesignRequest(q) || Has(q,"丑","好看","漂亮","清爽","更简洁","更高级","换个风格","beautif","prettier","cleaner"),
            Has(q,"计时","番茄钟","timer","pomodoro","countdown")) { AppearanceOnly=visualOnly };
    }

    // Limit examples, never the user's actual task or explicit capability pins.
    internal bool PreferLocalPrimitives(string text) =>
        !Timer && (Delta.HasValue || Toggle || (Records && Total && WidgetAuthoringRecipes.Choose(text) is not null)) &&
        !NeedsDecision(text,false) && !Has(text,
            "://","接口","网络","读取","提醒","通知","时钟","同步","导出","附件","脚本","表单","联动","公式","动画",
            "折线","图表","趋势","历史","每周","每天","每日","今天","自动","统计","日期","日历","多页","热力图",
            "script","formula","chart","sync","export","import","alarm","daily","history","file","http","clock","notify");

    internal string PrimitiveHint()
    {
        var hint=new List<string>
        {
            "Start with the smallest local native interaction requested. Do not invent features. Unless asked, omit sources, timers, script, computed formulas, imports, extra settings and statistics."
        };
        if (Delta.HasValue) hint.Add("Declare numeric state with initial value 0 unless specified. One hero readout with units. Use the exact requested step. Use a full-width accent Button and a separate standard reset only when requested. Avoid duplicate readouts or unrequested charts.");
        if (Toggle) hint.Add("""A binary mode is one boolean. Declare "state":{"flag":false}. Use a Text {"type":"Text","style":"hero","text":"${state.flag ? 'Active' : 'Idle'}"} and one {"type":"Toggle","title":"Active","bind":"state.flag"}. Adapt both labels. The native control writes the value. No handlers, second switch, time source, pomodoro or onLabel/offLabel.""");
        if (Records && Total) hint.Add("""Use Table with allowAdd, a text column and a numeric column, both editable. Put "aggregate":"sum" on the numeric column. The native footer recomputes after edits. No duplicate total, sample rows or JavaScript expressions.""");
        if (Records && Total) hint.Add("""Declare "collections":{"rows":{"maxItems":500}} and bind a single node {"type":"Table","collection":"rows","allowAdd":true,"columns":[{"key":"label","header":"Item","type":"text","editable":true,"width":"*"},{"key":"amount","header":"Value","type":"number","editable":true,"width":"*","aggregate":"sum"}]}. Adapt labels, fields and units. No separate computed expression. Omit import unless explicitly requested.""");
        hint.Add("""Use the user's language throughout, including name, button text and reset. Use "text" and "horizontalAlignment":"stretch" for stacked actions. Never use a tool name as a widget ID.""");
        return string.Join(" ",hint);
    }

    internal string Guidance(bool editing)
    {
        var lines=new List<string> {
            editing ? "Make the smallest requested edit. Keep the rest, including bindings, stored values, action behavior and user styling." :
                "Build one native preview. Choose controls and reversible defaults."
        };
        if (editing && AppearanceOnly)
        {
            lines.Add("Appearance-only. Reuse exact root and element IDs, same types and tree. Change scalar visual fields only. Preserve all labels, state defaults, collections, bindings, actions, logic, locales and dimensions. Do not replace a working node with an example.");
            lines.Add(WidgetVisualPlanner.SurfaceHint);
            return string.Join(" ",lines);
        }
        if (Delta is int delta) lines.Add($"A single activation must add exactly {delta} to the displayed value. Use a Button with onClick {{\"type\":\"state.increment\",\"key\":\"n\",\"value\":{delta}}} and a Text bound via ${{state.n}} (adapt key to match declared numeric state). Check the visible result.");
        if (Reset) lines.Add("Use state.set with the same key and value 0 on a visible reset button. Check after an increment that the same value returns to zero.");
        if (Toggle) lines.Add("For a binary switch, prefer a native Toggle with title and bind=state.flag referencing a declared boolean. Show both states clearly and check the round trip.");
        if (Records) lines.Add("For local records use a persisted collection with a usable entry path, empty state and a way to correct an item. No invented records.");
        if (Total) lines.Add("Derive totals from real records or state. For a Table, set aggregate=sum directly on the numeric column. Do not use JavaScript in computed.");
        if (Timer) lines.Add("For timed behavior use elapsed time, include start, pause and restart. Verify progress, do not fake a static clock.");
        if (Styling) lines.Add("Design for the use case. Keep important content legible at compact widths. Compare layouts privately, present one result unless asked.");
        if (Styling || !editing && (Delta.HasValue || Toggle || Records)) lines.Add(WidgetVisualPlanner.SurfaceHint);
        lines.Add("Verify the user's promised outcome. Do not ask for IDs, component types, design tokens or a plan. Reply briefly in their language with what to try and any unverified dependency.");
        return string.Join(" ",lines);
    }

    internal sealed record Checks(List<PreviewStep> Steps, List<string> Planned, List<string> Unverified)
    {
        internal JsonObject Evidence(bool passed)
        {
            static JsonArray ListOf(IEnumerable<string> values)
            {
                var list=new JsonArray();
                foreach (var key in values) list.Add((JsonNode?)key);
                return list;
            }
            return new JsonObject
            {
                ["checked"]=ListOf(passed?Planned:[]),["unverified"]=ListOf(Unverified),
                ["attempted"]=ListOf(Planned),["outcome"]=Steps.Count==0?"unverified":
                    !passed?"failed":Unverified.Count>0?"partial":"passed"
            };
        }
    }

    // Use the requested effect as the oracle. Discover control and state IDs only from the
    // candidate, and refuse to guess when there are multiple plausible actions.
    internal Checks Infer(CustomWidgetManifest manifest,IReadOnlyDictionary<string,string> state,
        Func<string,bool> usable,Func<string,bool> empty)
    {
        var steps=new List<PreviewStep>();
        var planned=new List<string>();
        var unknown=new List<string>();
        var nodes=manifest.EnumerateAllNodes().Where(n=>n.Id is {Length:>0} id && usable(id)).ToArray();
        var actions=nodes.Where(n=>n.Type is "Button" or "IconButton" && n.OnClick.Count>0).ToArray();
        void Step(JsonObject obj)=>steps.Add(WidgetPreviewAcceptance.ToStep(obj));
        void Click(string id)=>Step(new JsonObject {["op"]="click",["id"]=id});
        void State(string key,string expected)=>Step(new JsonObject {["op"]="assert",["state"]=key,["value"]=expected});
        string? key=null;
        if (Delta is int delta)
        {
            var matches=actions.Where(n=>n.OnClick[0] is { Type:"state.increment",Key:not null,Guard:null } a &&
                !a.Key.Contains('$') && !(a.Value??"1").StartsWith('-')).ToArray();
            if (matches.Length==1 && state.TryGetValue(CustomWidgetViewModel.NormalizeStateKey(matches[0].OnClick[0].Key!),out string? raw) &&
                int.TryParse(raw,NumberStyles.Integer,CultureInfo.InvariantCulture,out int start))
            {
                key=CustomWidgetViewModel.NormalizeStateKey(matches[0].OnClick[0].Key!);
                var expected=((long)start+delta).ToString(CultureInfo.InvariantCulture);
                Click(matches[0].Id!);
                State(key,expected);
                planned.Add("increment_by_"+delta);
                var label=nodes.FirstOrDefault(n=>n.Type=="Text" && n.Text is string text &&
                    (text.Contains("${state."+key+"}",StringComparison.Ordinal)||text.Contains("${$state."+key+"}",StringComparison.Ordinal)));
                if (label?.Text is { } template)
                {
                    string rendered=template.Replace("${state."+key+"}",expected,StringComparison.Ordinal)
                        .Replace("${$state."+key+"}",expected,StringComparison.Ordinal);
                    if (!rendered.Contains("${",StringComparison.Ordinal))
                    {
                        Step(new JsonObject {["op"]="assert",["id"]=label.Id,["text"]=rendered});
                        planned.Add("visible_value");
                    }
                }
                if (!planned.Contains("visible_value")) unknown.Add("visible_value");
                Step(new JsonObject {["op"]="reload"});
                State(key,expected);
                planned.Add("reload");
            }
            else unknown.Add("increment");
        }
        if (Reset)
        {
            var candidates=actions.Where(n=>n.OnClick[0] is { Type:"state.set",Key:not null,Guard:null } a &&
                (key is null || CustomWidgetViewModel.NormalizeStateKey(a.Key)==key) &&
                (a.Value=="0" || Has(n.Text??"","归零","重置","清零","reset"))).ToArray();
            if (candidates.Length==1 && (key is not null || state.GetValueOrDefault(
                CustomWidgetViewModel.NormalizeStateKey(candidates[0].OnClick[0].Key!)) is not (null or "" or "0")))
            {
                Click(candidates[0].Id!);
                State(CustomWidgetViewModel.NormalizeStateKey(candidates[0].OnClick[0].Key!),"0");
                planned.Add("reset_to_zero");
            }
            else unknown.Add("reset_to_zero");
        }
        if (Toggle)
        {
            var toggles=nodes.Where(n=>n.Type is "Toggle" or "CheckBox" && n.Bind?.StartsWith("state.",StringComparison.Ordinal)==true ||
                n.Type=="Button" && n.OnClick is [{Type:"state.toggle",Guard:null,Key:not null}]).ToArray();
            if (toggles.Length==1)
            {
                var t=toggles[0];
                string binding=CustomWidgetViewModel.NormalizeStateKey(t.Type=="Button"?t.OnClick[0].Key!:t.Bind!);
                if (state.TryGetValue(binding,out var initial) && bool.TryParse(initial,out var value))
                {
                    foreach(bool expected in new[]{!value,value})
                    {
                        Step(new JsonObject {["op"]=t.Type=="Button"?"click":"toggle",["id"]=t.Id});
                        State(binding,expected?"true":"false");
                    }
                    planned.Add("toggle_roundtrip");
                }
                else unknown.Add("toggle_roundtrip");
            }
            else unknown.Add("toggle_roundtrip");
        }
        if (Records)
        {
            var tables=nodes.Where(n=>n.Type=="Table" && n.TableAllowAdd &&
                CustomWidgetTableValidation.CanWrite(manifest,CustomWidgetTableValidation.CollectionName(n)) &&
                empty(CustomWidgetTableValidation.CollectionName(n))).ToArray();
            var commits=actions.Where(n=>n.OnClick[0].Type is "collection.append" or "collection.prepend").ToArray();
            if(tables.Length==1 && tables[0].TableColumns.FirstOrDefault(c=>c.Editable && c.CellType=="text") is {} column)
            {
                var table=tables[0];
                string collection=CustomWidgetTableValidation.CollectionName(table);
                Step(new JsonObject {["op"]="table_add",["id"]=table.Id,["field"]=column.Field,["value"]="Trial"});
                Step(new JsonObject {["op"]="assert",["collection"]=collection,["count"]=1});
                Step(new JsonObject {["op"]="table_edit",["id"]=table.Id,["field"]=column.Field,["value"]="Updated",["index"]=0});
                Step(new JsonObject {["op"]="assert",["collection"]=collection,["index"]=0,["field"]=column.Field,["value"]="Updated"});
                planned.Add("record_add_edit");
                if (Total && table.TableColumns.FirstOrDefault(c=>c.Editable && c.Numeric) is { } money && steps.Count<=20)
                {
                    Step(new JsonObject {["op"]="table_edit",["id"]=table.Id,["field"]=money.Field,["value"]="17",["index"]=0});
                    Step(new JsonObject {["op"]="assert",["collection"]=collection,["index"]=0,["field"]=money.Field,["value"]="17"});
                    planned.Add("numeric_entry");
                    if (money.Aggregate=="sum")
                    {
                        Step(new JsonObject {["op"]="table_add",["id"]=table.Id,["field"]=money.Field,["value"]="6"});
                        Step(new JsonObject {["op"]="assert",["collection"]=collection,["count"]=2});
                        Step(new JsonObject {["op"]="assert",["id"]=table.Id,["field"]=money.Field,["tableTotal"]=23});
                        planned.Add("computed_total");
                    }
                }
            }
            else if (commits.Length==1 && commits[0].OnClick[0].Collection is {} name &&
                     CustomWidgetTableValidation.CanWrite(manifest,name) && empty(name) &&
                     nodes.Where(n=>n.Type is "Input" or "NumberBox" or "TextArea" && n.Bind?.StartsWith("state.",StringComparison.Ordinal)==true)
                         .Take(4).ToList() is {Count:>0 and <=3} inputs)
            {
                foreach (var input in inputs) Step(new JsonObject {["op"]="input",["id"]=input.Id,["value"]="17"});
                Click(commits[0].Id!);
                Step(new JsonObject {["op"]="assert",["collection"]=name,["count"]=1});
                planned.Add("record_add");
            }
            else unknown.Add("record_entry");
        }
        if (Total && !planned.Contains("computed_total")) unknown.Add("total");
        if (Timer) unknown.Add("real_elapsed_time");
        if (KeepData) unknown.Add("existing_user_data");
        return new(steps,planned,unknown);
    }

    internal JsonObject Describe(bool editing) => new()
    {
        ["createDirectly"]=!editing,["increment"]=Delta,["reset"]=Reset,["toggle"]=Toggle,["records"]=Records,
        ["total"]=Total,["preserveExisting"]=editing||KeepData,["appearance"]=Styling,["appearanceOnly"]=editing && AppearanceOnly,["timer"]=Timer,
        ["guidance"]=Guidance(editing)
    };
}
