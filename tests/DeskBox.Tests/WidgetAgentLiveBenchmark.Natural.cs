using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using DeskBox.Models;
using DeskBox.Services;
using DeskBox.Services.Studio;

namespace DeskBox.Tests;

public sealed partial class WidgetAgentLiveBenchmark
{
    // Only the user's words and the same public context a real author receives go to the model.
    // Expectations and the baseline interaction script stay in the evaluator.
    private sealed record Scenario(string Name, string Prompt, string[] Required, Case? Baseline = null);
    private static Scenario[] Everyday =>
    [
        new("reading","做个读书打卡格子，点一下就加 5 页，能看到读了多少页，也能清零。",
            ["increment_by_5","visible_value","reload","reset_to_zero"]),
        new("focus","我想要一个开关，能在专注和休息两种状态间来回切换。",["toggle_roundtrip"]),
        new("expenses","想记下每笔支出，输错了能改，还能看到合计金额。",["record_add_edit","numeric_entry","computed_total"]),
        new("counter","做个计数器，按一下加一，还能清零。",["increment_by_1","visible_value","reload","reset_to_zero"]),
        new("revise","太挤了，整理得清爽一点，原来的分数和按钮功能别动。",[],DesignCases.Single(c=>c.Id=="edit"))
    ];

    private static async Task NaturalAsync(string root,string provider,int limit,Guard guard,DeskBoxAiService ai,
        CustomWidgetAiGeneratorService generator,string? single)
    {
        var expected=Path.GetFullPath(Path.Combine(root,"data-root","data","custom-widgets"));
        var host=await Rpc("deskbox_list_widgets",new {});
        if (!string.Equals(host["widgetsRoot"]?.ToString(),expected,StringComparison.OrdinalIgnoreCase) ||
            host["widgets"] is not JsonArray {Count:0})
            throw new InvalidOperationException("Expected a fresh isolated preview host.");

        var resolved=ai.ResolveEffectiveSettings(provider,thinkingOverride:AiThinkingMode.Disabled);
        var results=new JsonArray();
        var summary=new JsonObject { ["model"]=resolved.Model,["limit"]=limit,["turns"]=results };
        var tasks=Everyday;
        foreach(var scenario in tasks)
        foreach(string route in new[]{"studio","mcp"})
        {
            if (!string.IsNullOrEmpty(single) && single!=scenario.Name+"-"+route) continue;
            string request=scenario.Prompt;
            var previous=scenario.Baseline?.Previous;
            string key=route+"-"+scenario.Name;
            var row=new JsonObject { ["route"]=route,["step"]=scenario.Name,["prompt"]=request,["passed"]=false };
            results.Add((JsonNode)row);
            int start=guard.Sends;
            int remaining=string.IsNullOrEmpty(single)?tasks.Length*2-results.Count:0;
            int budget=Math.Clamp(limit-start-remaining,1,2);
            guard.MaxForCase=start+budget;
            var timer=Stopwatch.StartNew();
            ai.ResetTelemetry();
            try
            {
                if (start>=limit) {row["failure"]="budget";row["skipped"]=true;continue;}
                using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(110));
                WidgetPreviewBundle bundle;
                if (route=="studio")
                {
                    var intent=StudioProcessTracePlanner.ResolveTurnIntent(request,previous is not null);
                    var turn=await generator.RunStudioTurnAsync(provider,request,currentManifestJson:previous,
                        uiLanguage:"zh-CN",turnIntent:intent,thinkingOverride:AiThinkingMode.Disabled,
                        requestBudget:new StudioRequestBudget(budget),cancellationToken:timeout.Token);
                    row["kind"]=turn.Kind;
                    row["asked"]=turn.Kind is "propose" or "clarify" or "confirm";
                    row["questions"]=turn.ClarifyQuestions?.Count??0;
                    row["suggestions"]=turn.Suggestions.Count;
                    row["repaired"]=turn.WasAutoRepaired;
                    if(!turn.Success || turn.Kind!="edit" || !string.IsNullOrWhiteSpace(turn.LogicJs))
                    {
                        row["failure"]=!turn.Success ? "generation_failed" : turn.Kind!="edit" ? "no_edit" : "script_outside_fixture";
                        continue;
                    }
                    bundle=new(turn.ManifestJson,null,turn.Locales);
                }
                else
                {
                    string guide=await ReadTool("deskbox_get_widget_spec","{}");
                    int pos=guide.IndexOf("Use schemaVersion",StringComparison.Ordinal);
                    if(pos<0) throw new InvalidDataException("missing_contract");
                    string plan=await ReadTool("deskbox_get_widget_spec",JsonSerializer.Serialize(new{detail="plan",request,editing=previous is not null}));
                    string cap=await ReadTool("deskbox_get_capability_spec",JsonSerializer.Serialize(new{query=request}));
                    string instructions="Return one complete DeskBox JSON manifest with schemaVersion 1, id, name, defaultSize, string root ID and flat elements. Only local native declarations. No Markdown.\n"+
                        guide[pos..]+"\n"+plan+"\n"+cap;
                    var reply=await AiChatTransportClient.SendSingleNonStreamingCompletionAsync(ai,resolved,
                        instructions+(previous is null?"":"\nCurrent manifest: "+previous),request,true,false,timeout.Token,timeout.Token,2400);
                    if(!reply.Success){row["failure"]="provider";continue;}
                    string json=reply.Content.Trim();
                    if(json.StartsWith("```") && json.EndsWith("```") && json.Length>=6)json=json[(json.IndexOf('\n')+1)..^3].Trim();
                    bundle=new(json,null,null);
                }
                row["generationMs"]=timer.ElapsedMilliseconds;
                await File.WriteAllTextAsync(Path.Combine(root,key+"-candidate.json"),bundle.Manifest);
                var compiled=CustomWidgetCompilerPipeline.Compile(bundle.Manifest,null,bundle.Locales,runOnInitDryRun:false);
                row["compiled"]=!compiled.HasHardErrors;
                if(compiled.HasHardErrors || compiled.Manifest is not {Script:null,Sources.Count:0} manifest ||
                    manifest.EnumerateAllNodes().Any(n=>n.Type is "MediaPlayer" or "Image" or "RecycleBin") ||
                    !WidgetRemix.CanEmbed(bundle))
                { row["failure"]=compiled.HasHardErrors?"compile":"outside_fixture";continue; }
                var args=new JsonObject { ["manifestJson"]=bundle.Manifest };
                if(bundle.Locales is { HasAnyLocale:true } locales)
                    args["locales"]=JsonNode.Parse(locales.SerializeToCanonicalJson());
                var staged=await Rpc("deskbox_upsert_widget",args);
                if(staged["committed"]?.GetValue<bool>()!=false || staged["stageId"] is null)
                    throw new InvalidOperationException("Expected a pending preview.");
                var views=new JsonArray();
                row["views"]=views;
                bool valid=true, clean=true, covered=true;
                if (previous is not null)
                {
                    var original=JsonNode.Parse(previous)!;
                    var current=JsonNode.Parse(bundle.Manifest)!;
                    covered=JsonNode.DeepEquals(original["state"],current["state"]) &&
                        (!JsonNode.DeepEquals(original["elements"],current["elements"]) ||
                         !JsonNode.DeepEquals(original["design"],current["design"]));
                }
                foreach(int width in new[]{280,480})
                foreach(string theme in new[]{"light","dark"})
                {
                    var check=new JsonObject { ["stageId"]=staged["stageId"]!.ToString(),
                        ["width"]=width,["height"]=320,["theme"]=theme,["request"]=request };
                    if (scenario.Baseline is { } baseline) check["steps"]=JsonNode.Parse(baseline.Actions);
                    var report=await Rpc("deskbox_test_widget",check);
                    await File.WriteAllTextAsync(Path.Combine(root,$"{key}-{width}-{theme}.json"),report.ToJsonString());
                    valid &= report["complete"]?.GetValue<bool>()==true && report["measured"]?.GetValue<bool>()==true &&
                        report["failure"] is null && report["issues"] is JsonArray issues &&
                        !issues.Any(i=>i?["blocking"]?.GetValue<bool>()==true);
                    clean &= report["visualReview"]?["issueCount"]?.GetValue<int>()==0;
                    covered &= scenario.Required.All(goal=>report["goalReview"]?["checked"]?.AsArray().Any(v=>v?.ToString()==goal)==true);
                    views.Add((JsonNode)new JsonObject{["width"]=width,["theme"]=theme,
                        ["failure"]=report["failure"]?.DeepClone(),["goal"]=report["goalReview"]?.DeepClone(),
                        ["visual"]=report["visualReview"]?["issueCount"]?.DeepClone()});
                }
                row["visualClean"]=clean;
                row["passed"]=valid && covered;
                if(!valid || !covered)row["failure"]=!valid?"native_check":"missing_evidence";
            }
            catch(Exception ex)
            {
                row["failure"]=ex is InvalidDataException ? ex.Message : ex.GetType().Name;
            }
            finally
            {
                row["requests"]=guard.Sends-start;
                row["elapsedMs"]=timer.ElapsedMilliseconds;
                row["inputTokens"]=ai.GetTelemetrySnapshot().TotalPromptTokens;
                row["outputTokens"]=guard.Sends==start?0:Math.Max(guard.CompletionTokens,ai.GetTelemetrySnapshot().TotalCompletionTokens);
                summary["requests"]=guard.Sends;
                await File.WriteAllTextAsync(Path.Combine(root,"natural.json"),summary.ToJsonString(new JsonSerializerOptions {WriteIndented=true}));
            }
        }
    }
}
