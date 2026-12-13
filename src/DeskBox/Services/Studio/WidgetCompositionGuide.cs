using System.Text.Json.Nodes;
using DeskBox.Models;

namespace DeskBox.Services;

internal static class WidgetCompositionGuide
{
    internal const string Intro = "Reuse: root components + Component instances, computed formulas and events with event.emit. Query composition.";
    internal const string Guide = """
        Use components for repeated structure. Each definition has root and elements with local IDs, optional params and state.
        Instantiate as {"type":"Component","component":"metric","props":{"label":"Pages"}}. Params are scalars.
        A null default requires an argument. Use ${$props.label} literally; a whole-value placeholder preserves number/boolean types.
        Local state: ${$local.n}, key "$local.n". The instance ID is the rendered root. Child IDs and local state become instance__name.
        Never edit expanded IDs directly. Patch the definition or instance props in the original graph.
        Declare named action arrays in root events. {"type":"event.emit","name":"record"} runs them in order with the originating row and $value.
        Declare scalar formulas under computed; read with ${computed.total} or ${$computed.total}. No logic.js needed.
        Expressions use state.key, settings, collections and computed.*. Functions: count(rows), sum(rows,'amount'), avg, min, max,
        countIf(rows,'done'), countIf(rows,'status','ok'), round(value,2). Reference a declared collection name, not an array literal.
        Avoid cycles and guard zero denominators. Keep QuickJS computed keys distinct. State is persisted; formulas are recalculated.
        """;
    internal const string Example = """
        {"schemaVersion":1,"id":"custom.sessions","name":"Sessions","defaultSize":{"width":420,"height":320},
         "state":{"total":0},"computed":{"percent":"round(state.total * 100 / 10, 1)"},
         "events":{"record":[{"type":"state.increment","key":"total","value":1}]},
         "components":{"counter":{"params":{"label":null},"state":{"n":0},"root":"card","elements":{
           "card":{"type":"Card","children":["label","value","plus"]},
           "label":{"type":"Text","text":"${$props.label}"},
           "value":{"type":"Text","text":"${$local.n}","style":"metric"},
           "plus":{"type":"Button","text":"+1","onClick":[{"type":"state.increment","key":"$local.n","value":1},{"type":"event.emit","name":"record"}]}}}},
         "root":"body","elements":{
           "body":{"type":"Stack","children":["total","cards"]},
           "total":{"type":"Text","style":"title","text":"${state.total} / 10 · ${computed.percent}%"},
           "cards":{"type":"Grid","columns":"*,*","collapseBelow":320,"children":["read","study"]},
           "read":{"type":"Component","component":"counter","props":{"label":"Reading"}},
           "study":{"type":"Component","component":"counter","props":{"label":"Practice"}}}}
        """;

    internal static bool Relevant(string? request) => !string.IsNullOrWhiteSpace(request) &&
        new[] { "组件复用","复用组件","参数化","自定义组件","重复卡片","多个相同","一组相同","共享事件","事件联动","计算属性","联动","求和","自动统计",
                "复用模板","自定义模板","computed", "aggregate", "reusable", "event.emit", "parameterized", "parameterised", "shared event" }
            .Any(word => request.Contains(word,StringComparison.OrdinalIgnoreCase));

    internal static string? Lookup(string? query)
    {
        string? key = query?.Trim().ToLowerInvariant();
        if (key is "component" or "components" or "events" or "composition" or "reactivity" or "复用" or "事件" or "响应式计算" || Relevant(query))
            return Guide + "\n```json\n" + Example + "\n```";
        return null;
    }

    internal static string PlanPrompt(string request, int width, int height, bool editing)
    {
        var plan = WidgetVisualPlanner.Brief(request,width,height,editing);
        return "Visual plan (honor explicit user choices): " + plan["focus"] + "; " + plan["flow"] + "; " + plan["action"] +
            ". Test with refine=true. Inspect refinement.edit, keep only verified improvements.";
    }
}
