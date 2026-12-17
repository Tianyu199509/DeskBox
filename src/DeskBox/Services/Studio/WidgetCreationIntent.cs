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
    internal bool CapsuleOnly { get; init; }
    internal bool RequiresCapsuleControl { get; init; }
    internal string? AppearanceTargetId { get; init; }
    internal bool PreserveInteractions { get; init; }
    internal WidgetNativeAuthoring Native { get; init; } = new();

    private static bool Has(string text,params string[] words) =>
        words.Any(s=>text.Contains(s,StringComparison.OrdinalIgnoreCase));

    internal static bool NeedsDecision(string request,bool editing)
    {
        var value=request.Trim();
        if (WidgetNativeAuthoring.ExplicitQuestion(value)) return true;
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

    [GeneratedRegex(@"(?<![\d.])(?<size>[1-9]\d{0,4})\s*(?:毫升|ml|毫升水|千米|公里|克|kg|千克|米)(?![a-z])",RegexOptions.IgnoreCase|RegexOptions.CultureInvariant)]
    private static partial Regex MeasuredPortion();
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
        // A single stated capacity may be the unit of one activation. Do not convert a count of
        // containers, a target, or an ambiguous range into a measured quantity.
        if (!amount.HasValue && Has(q,"一杯","杯子","每份","每袋","每包","每趟","per serving","per cup") &&
            Has(q,"点一下","按一下","每次","每回","每按","each tap") &&
            !Has(q,"几杯","杯数","几份","多少份","目标","每天要","-","~","～","至","how many cups") &&
            MeasuredPortion().Matches(q) is {Count:1} portions)
            amount=int.Parse(portions[0].Groups["size"].Value,CultureInfo.InvariantCulture);
        bool visualOnly=WidgetAppearanceEdit.Requested(q);
        var native=WidgetNativeAuthoring.From(q);
        return new(amount,
            Has(q,"清零","归零","reset to zero","reset button","clear the count") && !Has(q,"不要清零","不用清零","自动清零","每天清零"),
            native.Switch || native.Checklist || Has(q,"暂停和继续"),
            native.SaveHistory || native.Sheet || !native.Checklist && !native.Entry && Has(q,"记录每","记账","每笔","每一笔","支出","历史记录","记一笔","账单","log my","expense"),
            Has(q,"合计","总计","总额","汇总","总共","总支出","total","sum up"),
            Has(q,"保留","不要动","不要改","不丢","不变","原来","keep","preserve","without losing"),
            visualOnly || CustomWidgetDesign.IsDesignRequest(q) || Has(q,"丑","好看","漂亮","清爽","更简洁","更高级","换个风格","beautif","prettier","cleaner"),
            Has(q,"计时","番茄钟","timer","pomodoro","countdown")) { AppearanceOnly=visualOnly, Native=native,
            RequiresCapsuleControl = Has(q,"胶囊","膠囊","capsule") &&
                Has(q,"一键","一鍵","快捷操作","快捷动作","直接点","直接操作","不展开","不用展开","无需展开","主操作",
                    "quick action","primary action","without expanding","one click","one tap") &&
                !Has(q,"不要按钮","不需要操作","去掉按钮","移除按钮","去掉快捷","取消快捷","只显示","仅显示","no button","remove the action","display only"),
                PreserveInteractions=WidgetBehaviorContinuity.ShouldPreserve(q,visualOnly) };
    }

    // Limit examples, never the user's actual task or explicit capability pins.
    internal bool UseLocalCreation(string text, string? manifest, string? logic, bool hasImages,
        string? brief, bool hasHistory, bool hasPins) =>
        string.IsNullOrWhiteSpace(manifest) && string.IsNullOrWhiteSpace(logic) &&
        !hasImages && string.IsNullOrWhiteSpace(brief) && !hasHistory && !hasPins &&
        (PreferLocalPrimitives(text) || SuggestByShape(text));

    // Separate the permissions and authoring contract from optional control hints. In particular,
    // a query matching a catalog example does not decide that the user needs a particular layout.
    internal StudioToolScope ToolScope(string text, string? manifest, string? logic, bool readOnly,
        bool hasOverride, bool hasImages, bool hasPins, bool capsule)
    {
        if (readOnly || hasOverride || hasImages || hasPins || capsule || WidgetDesignOptions.Requested(text))
            return StudioToolScope.Full;
        if (AppearanceOnly && !string.IsNullOrWhiteSpace(manifest)) return StudioToolScope.Appearance;
        return CanUseLocalTools(text, manifest, logic) ? StudioToolScope.LocalAuthoring : StudioToolScope.Full;
    }

    private static bool RequestsExternalCapability(string text) =>
        Has(text, "://", "网络", "接口", "联网", "网页", "链接", "文件", "路径", "账户", "同步", "导入", "系统", "设备",
            "天气", "数据源", "订阅", "新闻", "行情", "命令", "通知", "提醒", "待办", "音乐", "剪贴板", "直播",
            "http", "fetch", "url", "api", "rss", "sync", "web", "file", "folder", "account", "feed", "online",
            "weather", "notify", "device", "system", "command", "clipboard", "music", "process", "network", "stock");

    internal static bool CanUseLocalTools(string text, string? manifest, string? logic) =>
        !NeedsDecision(text, !string.IsNullOrWhiteSpace(manifest)) &&
        !StudioContextCompactor.IsSyntheticRepairOrSystemPrompt(text) && !RequestsExternalCapability(text) &&
        !CustomWidgetCapabilityRegistry.RequiresFullDiscovery(text) &&
        (string.IsNullOrWhiteSpace(manifest) || !Has(manifest, "\"sources\"", "\"permissions\"", "\"secret\"", "https://", "http://")) &&
        (string.IsNullOrWhiteSpace(logic) || !Has(logic, "http", "ctx.env.sys", "ctx.env.device", "ctx.secrets", "ctx.files"));

    internal bool PreferLocalPrimitives(string text) =>
        (Native.HasPattern || Delta.HasValue || Toggle || Records && Total) && CanSuggestLocal(text);

    internal bool SuggestByShape(string text) =>
        !string.IsNullOrWhiteSpace(text) && !Native.HasPattern && !Native.Keypad && !Delta.HasValue && !AppearanceOnly &&
        !WidgetCompositionGuide.Relevant(text) && !WidgetDesignOptions.Requested(text) &&
        !CustomWidgetDesign.IsDesignRequest(text) && !StudioContextCompactor.IsSyntheticRepairOrSystemPrompt(text) &&
        !Has(text,"打卡","系统","时间","日期","文件","网站","api","source","http","time") &&
        WidgetAuthoringRecipes.Intent(text) is null &&
        !text.Contains('#') && CanSuggestLocal(text);

    private bool CanSuggestLocal(string text) =>
        !Timer && !Native.NewDay && CanUseLocalTools(text, null, null) && !Has(text,
            "读取","时钟","导出","附件","脚本","表单","联动","动画","趋势图","历史","日历","热力图","实时","倒计时",
            "自动清零","每日重置","每天重置","自动重置","script","export","import","alarm","history","clock");

    internal string PrimitiveHint() => Native.Describe(this);

    internal string Guidance(bool editing)
    {
        var lines=new List<string> {
            editing ? "Edit the existing draft in place. Preserve unrelated IDs, data, bindings, actions and design choices. Keep working code. Check the added behavior together with one previous interaction." :
                "Build the complete core with reversible defaults. Only expose recurring preferences that matter. Bind behavior and display to the same value."
        };
        if (editing && AppearanceOnly)
        {
            lines.Add("Appearance-only. Reuse exact root and element IDs, same types and tree. Change scalar visual fields only. Preserve all labels, state defaults, collections, bindings, actions, logic, locales and dimensions. Do not replace a working node with an example.");
            if (AppearanceTargetId is { } id)
                lines.Add($"Only style element #{id}. Set its own visual attributes. Leave global design, siblings and children untouched.");
            else
                lines.Add(WidgetVisualPlanner.SurfaceHint+Native.DesignInstruction);
            return string.Join(" ",lines);
        }
        if (Delta is int delta) lines.Add($"A single activation must add exactly {delta} to the displayed value. Use a Button with onClick {{\"type\":\"state.increment\",\"key\":\"n\",\"value\":{delta}}} and a Text bound via ${{state.n}} (adapt key to match declared numeric state). Check the visible result.");
        if (Reset) lines.Add("Use state.set with the same key and value 0 on a visible reset button. Check after an increment that the same value returns to zero.");
        if (Native.Accent is not null) lines.Add(Native.DesignInstruction);
        if (Toggle && !Native.Checklist) lines.Add("For a binary switch, prefer a native Toggle with title and bind=state.flag referencing a declared boolean. Show both states clearly and check the round trip.");
        if (Native.SaveHistory && editing) lines.Add(WidgetNativeAuthoring.RecordGuide);
        if (Records && !Native.Sheet) lines.Add("For local records use a persisted collection with a usable entry path, empty state and a way to correct an item. No invented records.");
        if (Total) lines.Add("Derive totals from real records or state. For a Table, set aggregate=sum directly on the numeric column. Do not use JavaScript in computed.");
        if (Native.Timetable && !editing) lines.Add("Allocate enough width for weekdays. Start at 560 DIP for six columns unless requested otherwise. Use an editable native Table. Give the actual period labels when specified, not invented class names. Omit unrelated search and sorting.");
        if (Native.NonNegative) lines.Add("A decrement at zero must leave state at zero. Check the lower bound and the visible result at the goal.");
        if (Native.NewDay) lines.Add(WidgetNativeAuthoring.DayRule);
        if (Native.NumberedRows > 0) lines.Add($"Provide {Native.NumberedRows} blank numbered rows in the collection seedItems. Label only column one. Leave all other cells empty.");
        if (Timer) lines.Add("Use real elapsed time and make progress visible. Offer controls appropriate to this use.");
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
        Func<string,bool> usable,Func<string,bool> empty,Func<string,string?>? lookupText=null)
    {
        var steps=new List<PreviewStep>();
        var planned=new List<string>();
        var unknown=new List<string>();
        var nodes=manifest.EnumerateAllNodes().Where(n=>n.Id is {Length:>0} id && usable(id)).ToArray();
        // A readout can be blank before the first input. Only actions require a hit-testable target.
        var interactionNodes=manifest.EnumerateAllNodes().Where(n=>n.Id is {Length:>0} id &&
            (n.Type=="Text" || usable(id))).ToArray();
        if(WidgetScriptAcceptance.Infer(interactionNodes,this,lookupText) is {} interaction)return interaction;
        if(Native.Keypad)unknown.Add("arithmetic");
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
                if (Native.NonNegative && start == 0 && !Reset)
                {
                    var subtract = actions.Where(a => a.OnClick is [{ Type: "state.increment", Key: not null } change] &&
                        CustomWidgetViewModel.NormalizeStateKey(change.Key) == key &&
                        change.Value == (-delta).ToString(CultureInfo.InvariantCulture)).ToArray();
                    if (subtract.Length == 1)
                    {
                        Click(subtract[0].Id!);
                        State(key, "0");
                        Click(subtract[0].Id!);
                        State(key, "0");
                        planned.Add("non_negative");
                    }
                    else unknown.Add("non_negative");
                }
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
        if (Records || actions.Any(WidgetRecordAcceptance.IsSave))
        {
            var tables=nodes.Where(n=>n.Type=="Table" && n.TableAllowAdd &&
                CustomWidgetTableValidation.CanWrite(manifest,CustomWidgetTableValidation.CollectionName(n)) &&
                empty(CustomWidgetTableValidation.CollectionName(n))).ToArray();
            var commits = actions.Where(WidgetRecordAcceptance.IsSave).ToArray();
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
            else if (commits.Length == 1)
            {
                var replay = WidgetRecordAcceptance.Plan(manifest, nodes, empty);
                if (steps.Count + replay.Steps.Count <= WidgetPreviewPlan.StepLimit)
                {
                    steps.AddRange(replay.Steps);
                    planned.AddRange(replay.Planned);
                    unknown.AddRange(replay.Unverified);
                }
                else unknown.Add("record_entry");
            }
            else unknown.Add("record_entry");
        }
        if (Total && !planned.Contains("computed_total")) unknown.Add("total");
        if (Native.NewDay) unknown.Add("day_rollover");
        if (Timer) unknown.Add("real_elapsed_time");
        if (KeepData) unknown.Add("existing_user_data");
        return new(steps,planned,unknown);
    }

    internal JsonObject Describe(bool editing) => new()
    {
        ["createDirectly"]=!editing,["increment"]=Delta,["reset"]=Reset,["toggle"]=Toggle,["records"]=Records,
        ["total"]=Total,["preserveExisting"]=editing||KeepData,["appearance"]=Styling,["preserveInteractions"]=editing && PreserveInteractions,["appearanceOnly"]=editing && AppearanceOnly,["timer"]=Timer,
        ["guidance"]=Guidance(editing)
    };
}
