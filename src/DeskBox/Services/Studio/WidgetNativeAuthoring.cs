using System.Text;

namespace DeskBox.Services;

/// <summary>Choose native interaction primitives by the user's intended effect. These are composable
/// instructions, never a replacement widget. The agent still owns the manifest and layout.</summary>
internal sealed partial record WidgetNativeAuthoring
{
    internal bool Counter, Switch, Checklist, Entry, Sheet, Formula, Chart, Pages, Cycle, Progress;
    internal string? Accent;
    internal bool Timetable, Keypad, SaveHistory;
    internal bool HasPattern => Counter || Switch || Checklist || Entry || Sheet || Formula || Chart || Pages || Cycle;

    [System.Text.RegularExpressions.GeneratedRegex(@"(?<![\d.])(?<w>[1-9]\d{2,3})\s*[×xX]\s*(?<h>[1-9]\d{1,3})(?![\d.])")]
    private static partial System.Text.RegularExpressions.Regex RequestedDimensions();

    internal (int Width, int Height) InitialSize(string request, int hostWidth, int hostHeight)
    {
        var match = RequestedDimensions().Match(request);
        if (!Keypad && !Formula && match.Success && int.TryParse(match.Groups["w"].Value, out int width) &&
            int.TryParse(match.Groups["h"].Value, out int height) && width is >= 180 and <= 1200 && height is >= 80 and <= 1200)
            return (width, height);
        if (StudioSizeIntentGuard.RequestsSizeChange(request) || StudioSizeIntentGuard.HasSizeLockConstraint(request))
            return (hostWidth, hostHeight);
        int required = Timetable ? 560 : Sheet ? 420 : SaveHistory ? 340 : 0;
        return (Math.Max(hostWidth, required), hostHeight);
    }

    internal static WidgetNativeAuthoring From(string text)
    {
        bool Has(params string[] tokens)=>tokens.Any(t=>text.Contains(t,StringComparison.OrdinalIgnoreCase));
        var intent=new WidgetNativeAuthoring();
        intent.Accent=Has("紫色","紫罗兰","violet","purple")?"violet":
            Has("琥珀","amber")?"amber":Has("青绿","蓝绿","teal")?"teal":
            Has("绿色","翠绿","green","emerald")?"emerald":Has("靛蓝","indigo")?"indigo":
            Has("珊瑚","coral")?"coral":Has("玫红","rose")?"rose":Has("青色","cyan")?"cyan":null;
        if(Has("不要","不喜欢","去掉","避免","不用","别用","not ","avoid ","instead of","except "))
            intent.Accent=null;
        intent.Keypad=Has("按键计算器","标准计算器","计算器","calculator","数字键盘","按键面板") &&
            !Has("单价","数量","贷款","汇率","输入框","利率","面积","房贷","身高","体重","折扣","两个数","convert","mortgage","percentage","bmi");
        intent.Chart=Has("柱状图","折线图","bar chart","line chart");
        intent.Pages=Has("标签页","选项卡","分页切换","分两个页面","two tabs","tabbed");
        intent.Cycle=Has("下一张","上一个","轮换","翻卡","循环显示","flashcard","cycle through");
        intent.Progress=Has("进度条","完成比例","progress bar");
        intent.Sheet=Has("表格","列表里改","项目表","排班表","课表","周一到周五","横向是","排班","每笔","每一笔","流水","记账","账本","盘点","搜索框",
            "关键词搜索","搜用途","一列","列出","能新增","能搜索","借给谁","按列排序","经手人","班费","spreadsheet","editable table","ledger","expenses","inventory") &&
            !Has("不要表格","不用表格","without a table");
        intent.Timetable=intent.Sheet && Has("周一","工作日","课表","课名","排班","星期","weekday","timetable","schedule");
        intent.Checklist=!intent.Sheet && Has("勾一下","勾选","打勾","勾掉","就勾","勾上","分开勾","独立勾","复选框","checkbox","checklist","tick off");
        intent.Switch=!intent.Pages && !intent.Checklist && Has("开关","切换","切回","状态牌","两种状态","toggle","switch between");
        intent.Formula=!intent.Keypad && !intent.Sheet && Has("单价","总价","总费用","人均","算一下","计算器","自动显示","加法","乘法","除法","减法","相减","相加",
            "第一个数","前一个减","两个数","还能花","自动算","算进","算出","转换成","换算","product of","calculator","calculate","divide","multiply");
        intent.Entry=!intent.Sheet && Has("便签","笔记","随手写","写字","直接写","写上去","写下","留几行","输入框","签名栏","输入备注",
            "文本框","随手记下","随记","留言","多行输入","记事","多行文字","记个事","note","text box","type in");
        intent.SaveHistory = !intent.Sheet &&
            (Has("保存按钮", "保存到历史", "保存记录", "历史便签", "保留历史", "历史记录", "历史列表", "之前的记录", "save button", "save to history", "saved notes", "entry history") ||
             intent.Entry && Has("保存多条", "每次保存", "查看历史", "多条记录", "save each", "previous entries")) &&
            !Has("不需要历史", "不用保存按钮", "不要保存按钮", "不要历史", "no history", "without history");
        intent.Counter=!intent.Sheet && !intent.Cycle && Has("点一下","按一下","点击一次","每按","每点","每记","每组","每包","每次点","每次加","每次存","存一次","加一次","每存","存一笔","点一次","点错","一分","积分",
            "计数","次数","几回","几次","几个","走动了","一组","做完","赚","退一","减去","减一次","记一次","一记","清零","归零",
            "counter","per click","each tap","increment","decrement");
        intent.ReadConstraints(text);
        return intent;
    }

    internal static bool ExplicitQuestion(string text) =>
        new[]{"先问我","先问清楚","先问一下","先确认一下","先和我确认","先跟我确认","先不要做","ask me first","ask before"}
            .Any(w=>text.Contains(w,StringComparison.OrdinalIgnoreCase)) &&
        !text.Contains("不用先问",StringComparison.Ordinal) && !text.Contains("不要先问",StringComparison.Ordinal);

    internal string DesignInstruction => Accent is null ? "" :
        " Set the top-level design.accent token to \""+Accent+"\". Keep all other design keys. Do not use a hardcoded color on each control.";

    // For unfamiliar wording leave the classification to the model. Describe composable data
    // shapes instead of retrieving a large list of unrelated API modules.
    internal const string ByShape = """
        Select the native data shape by meaning, even if the user never names a control. These are alternatives, not extra features.
        One number: state {"n":0}, a Text "${state.n}" and Button onClick {"type":"state.increment","key":"n","value":1}. Use the requested unit, not a batch count. Undo with a negative step. Attach every requested control to the root.
        Two modes: boolean state and Toggle bind "state.flag". Render both labels in Text.text "${state.flag ? 'Active' : 'Idle'}". Adapt the words. Fixed checkable items: one CheckBox per item with title and a distinct boolean bind. These controls write directly without handlers.
        A free note is TextArea bind "state.note". For arbitrary records with fields use an empty top-level collection {"rows":{"maxItems":500}} and Table {"type":"Table","collection":"rows","allowAdd":true,"columns":[{"key":"name","header":"Name","editable":true,"type":"text","width":"*"}]}. Make all user fields editable, adapt columns and labels, use searchable:true on Table for search and aggregate:"sum" on a numeric column for totals.
        Avoid a form, scripted handlers or demo rows for these local interactions. If additional needs go beyond these shapes, use the corresponding capability.
        """;

    internal const string RecordGuide = """Separate the editable draft from saved records. Bind each input to its own state key. Save with {"type":"collection.prepend","collection":"records","item":{"text":"${state.draft}"}} and display {"type":"List","items":"records","itemTemplate":"row"}. Use the same field names in the row, e.g. ${$item.text}. Use item, never value, for the record. Keep existing collection and field names when editing. Leave room for the first saved row. Test with distinct inputs and verify both stored values and the visible row, not only its count.""";

    internal string Describe(WidgetCreationIntent goal)
    {
        var b=new StringBuilder();
        b.AppendLine("""Start with the smallest local native interaction requested. The task is actionable. Use sensible defaults, not a question. Unless the user requests otherwise, use only schemaVersion 1, string root, flat elements, scalar state, local collections and computed properties. Omit logic.js, scripts, sources, permissions, analytics, popovers, settings and extras. Persisted state is a flat map of primitive defaults, e.g. "state":{"n":0,"flag":false,"note":""}. Never put schema descriptors, arrays or nested objects in state.""");

        if(!HasPattern && !goal.Delta.HasValue) b.AppendLine(ByShape);
        if (NonNegative) b.AppendLine("Guard every decrement against going below zero. Never clamp the displayed label alone.");
        if (NewDay) b.AppendLine(DayRule);
        if(Counter || goal.Delta.HasValue)
            b.AppendLine("""Use one numeric state key per independent quantity. Start at 0 unless told otherwise. Use a Text with "text":"${state.n}" and a unit, and a Button with "onClick":{"type":"state.increment","key":"n","value":1}. Adapt the numeric step to the amount per activation in the requested unit. For undo or spending use a negative increment. When one activation represents a batch, increment and display the requested quantity by the batch size, unless the user asks to count batches. Never substitute a count of batches for the accumulated measurement. For reset use state.set to numeric 0. Do not add unrequested actions. Keep all independent counters and their readouts separate. Show goals as a separate caption. For conversions keep a primary count plus a second Text bound to computed values.""");
        if(Progress)
            b.AppendLine("""ProgressBar accepts "progress":"${state.n}" and "max":100. Adapt max to the actual goal.""");
        if(Checklist)
            b.AppendLine("""Avoid redundant change handlers and derived status summaries. For a changing check mark, never add onChange, onClick or custom save. Each checkable task is its own {"type":"CheckBox","title":"Task","bind":"state.done"} with a different boolean state key initialized to false. The binding is already persistent. No extra action or list is needed for fixed tasks.""");
        if(Switch)
            b.AppendLine("""Use one native Toggle {"type":"Toggle","title":"Active","bind":"state.flag"} and a visible {"type":"Text","style":"hero","text":"${state.flag ? 'Active' : 'Idle'}"}. Adapt both labels to the user's words directly in Text.text even when editing an existing widget. Do not invent onLabel/offLabel properties. No timer or redundant event handler.""");
        if (SaveHistory)
            b.AppendLine(RecordGuide);
        else if(Entry || Pages)
            b.AppendLine("""Editable free text uses {"type":"TextArea","bind":"state.note","placeholder":"…"} for multiple lines or Input for one line. Each field has a distinct top-level state key initialized to "". It writes directly. No save button, collection or script is necessary.""");
        if(Formula)
            b.AppendLine("""Inputs already recompute. Omit extra actions and buttons. For live calculations declare "state":{"a":0,"b":0} and "computed":{"result":"state.a + state.b"}. Use two NumberBox controls with "bind":"state.a" and "bind":"state.b" in user order. Render {"type":"Text","style":"hero","text":"${computed.result}"}. Replace + with the requested operator. For division use "state.b == 0 ? 0 : state.a / state.b". Formulas are strings, not objects or JS handlers. Never use a value property in place of a writable bind.""");
        if(Sheet)
        {
            b.AppendLine("""Use a native Table bound to an empty writable local collection. Declare "collections":{"rows":{"maxItems":500}}. Example node {"type":"Table","collection":"rows","allowAdd":true,"columns":[{"key":"item","header":"Name","type":"text","editable":true,"width":"*"},{"key":"value","header":"Value","type":"number","editable":true,"width":"*"}]}. Adapt the columns to the user's fields. Make each requested column editable. To let users add rows, set allowAdd:true and editable:true on text columns. Do not create a separate Add button or input handler. For search, set only searchable:true directly on Table. Do not add a second Input or filter. A filter must be a boolean expression that passes every row for an empty query. For sorting use sortable:true. Column widths accept numbers, "*" or "2*", never spacing tokens. Use type checkbox for boolean columns. Give wide tables adaptive priorities. No fake rows. Do not replace native tools with handmade controls.""");
            if (Timetable)b.AppendLine("""For a weekly timetable the user will type directly. Unless an explicit width was requested, use 480-600 DIP for six or more columns, with short localized headers, useful initial row labels and blank editable course cells. No invented courses. Avoid unrelated toolbars. No data source or course list is needed. Model the requested weekdays as separate editable text columns with short localized headers. Keep the first column for the row label and hide lower-priority columns responsively. No scripted cell editor or dialog.""");
            if(goal.Total)b.AppendLine("""Set "aggregate":"sum" on the editable number/currency column. The native footer recalculates on add and edit. No duplicate total or extra formula.""");
        }
        if(Pages)
            b.AppendLine("""Use one Tabs with "bind":"state.page" and children referencing the page Stack IDs. Use each page ID as both the child value and tab key. Set the initial page to the first child ID. Use the requested page titles. Keep each page's input bound to a distinct persistent key.""");
        if(Cycle)
            b.AppendLine("""For two cards, bind a Text to "${state.flag ? 'Second' : 'First'}" and a Button to "onClick":{"type":"state.toggle","key":"flag"}. Substitute the user's own values. No arrays in state.""");
        if(Chart)
            b.AppendLine("""For explicit user-provided values put seedItems in the top-level collection declaration, never on a Chart node. Example: "collections":{"points":{"seedItems":[{"label":"A","value":3}]}}. Use one object per user-supplied point. Use Chart with chartKind bar or line, collection, xField and series:[{"field":"value","label":"…"}]. Use the same numeric value field in every seed item. No invented values.""");

        b.Append(""" Layout lengths use only numbers in DIP or none/xs/sm/md/lg/xl. All action objects require a canonical type. Never put a setState map inside an event. """);
        b.Append("Use the user's language for name and controls. Buttons use text. IDs are unique. Keep prior working fields and actions when editing.").Append(DesignInstruction);
        return b.ToString();
    }
}
