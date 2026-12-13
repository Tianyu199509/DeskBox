using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using DeskBox.Models;
using DeskBox.Services;
using DeskBox.Platform;
using Xunit;

namespace DeskBox.Tests;

public sealed partial class WidgetAgentLiveBenchmark
{
    private const string CreateCounter="直接创建宽360高320的每日阅读格子。根节点必须是竖向 Stack，ID 为 body，状态 pages 初始数字0。用 Text 元素 ID 为 total 显示已读页数，按钮 ID 为 add 的 onClick 用 state.increment 为 pages 加1。";
    private const string ExtendCounter="保留人工加入的 manualNote 的位置、文字、样式和整体配色。在 body 的原有内容后追加 Text 元素 ID 为 doubled，用顶层 computed.twice 公式 state.pages * 2 显示双倍数值，并追加按钮 ID 为 reset，点击时把 pages 设为数字0。保留所有原有功能。";
    private const string RepairCounter="原生回放发现 add 点击一次后 pages 没有从 0 变到 1。只修复 add.onClick，让它用 state.increment 为 pages 加 1。保留 reset、doubled、公式、manualNote 和全部样式。";
    private const string Checks="""
        [{"op":"click","id":"add"},{"op":"assert","state":"pages","value":1},
         {"op":"reload"},{"op":"assert","state":"pages","value":1}]
        """;
    private const string ExtendedChecks="""
        [{"op":"assert","id":"manualNote","text":"每周目标 100 页"},
         {"op":"click","id":"add"},{"op":"assert","state":"pages","value":1},
         {"op":"assert","computed":"twice","value":2},{"op":"assert","id":"doubled","visible":true},
         {"op":"click","id":"reset"},{"op":"assert","state":"pages","value":0},
         {"op":"reload"},{"op":"assert","computed":"twice","value":0}]
        """;

    private static async Task<JsonObject> Rpc(string name,object args)
    {
        string rpc=JsonSerializer.Serialize(new {jsonrpc="2.0",id=1,method="tools/call",@params=new {name,arguments=args}});
        using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(45));
        string? raw=await DeskBoxAgentCliEntry.HandleMcpRpcMessageAsync(rpc,null,timeout.Token);
        var reply=JsonNode.Parse(raw!)!["result"]!;
        if (reply["isError"]?.GetValue<bool>()==true) throw new InvalidDataException("Rejected "+name);
        return JsonNode.Parse(reply["content"]![0]!["text"]!.ToString())!.AsObject();
    }

    private static async Task ComplexAsync(string root,string provider,int limit,Guard guard,DeskBoxAiService ai,
        CustomWidgetAiGeneratorService generator)
    {
        string expected=Path.GetFullPath(Path.Combine(root,"data-root","data","custom-widgets"));
        var host=await Rpc("deskbox_list_widgets",new {});
        if (!string.Equals(host["widgetsRoot"]?.ToString(),expected,StringComparison.OrdinalIgnoreCase) ||
            host["widgets"] is not JsonArray {Count:0})
            throw new InvalidOperationException("Expected a fresh isolated preview host.");
        var resolved=ai.ResolveEffectiveSettings(provider,thinkingOverride:AiThinkingMode.Disabled);
        var results=new JsonArray();
        var summary=new JsonObject { ["model"]=resolved.Model,["limit"]=limit,["turns"]=results };
        Task Save()
        {
            summary["requests"]=guard.Sends;
            return File.WriteAllTextAsync(Path.Combine(root,"complex.json"),summary.ToJsonString(new JsonSerializerOptions {WriteIndented=true}));
        }

        async Task<JsonObject> CheckAsync(WidgetPreviewBundle bundle,string key,string steps)
        {
            var compiled=CustomWidgetCompilerPipeline.Compile(bundle.Manifest,bundle.Logic,bundle.Locales,runOnInitDryRun:false);
            if(compiled.HasHardErrors || compiled.Manifest is not {Script:null,Sources.Count:0} manifest ||
               manifest.EnumerateAllNodes().Any(n=>n.Type is "MediaPlayer" or "Image" or "RecycleBin") ||
               !WidgetRemix.CanEmbed(bundle)) throw new InvalidDataException("Invalid or nonlocal candidate.");
            var args=new JsonObject { ["manifestJson"]=bundle.Manifest };
            if(bundle.Locales is { HasAnyLocale:true } locales)
                args["locales"]=JsonNode.Parse(locales.SerializeToCanonicalJson());
            var staged=await Rpc("deskbox_upsert_widget",args);
            if(staged["committed"]?.GetValue<bool>()!=false) throw new InvalidOperationException("Preview only.");
            JsonObject? first=null;
            var views=new JsonArray();
            foreach(int width in new[]{280,480})
            foreach(string theme in new[]{"light","dark"})
            {
                var report=await Rpc("deskbox_test_widget",new {stageId=staged["stageId"]!.ToString(),
                    width,height=320,theme,steps=JsonNode.Parse(steps)});
                await File.WriteAllTextAsync(Path.Combine(root,$"{key}-{width}-{theme}.json"),report.ToJsonString());
                first??=report;
                views.Add((JsonNode)new JsonObject { ["complete"]=report["complete"]?.DeepClone(),
                    ["measured"]=report["measured"]?.DeepClone(),["failure"]=report["failure"]?.DeepClone(),
                    ["issues"]=report["issues"]?.DeepClone(),["width"]=width,["theme"]=theme,
                    ["assertions"]=report["assertions"]?.DeepClone(),["visual"]=report["visualReview"]?["issueCount"]?.DeepClone() });
                if (key.EndsWith("-injected",StringComparison.Ordinal)) return report;
            }
            first!["visualMatrix"]=views;
            return first;
        }

        foreach(string route in new[]{"studio","mcp"})
        {
            WidgetPreviewBundle? previous=null;
            var plan=StudioWorkPlan.Create([CreateCounter,ExtendCounter,RepairCounter]);
            var store=new CustomWidgetStudioSessionStore(Path.Combine(root,"checkpoint-"+route));
            for(int index=0;index<3;index++)
            {
                var row=new JsonObject {["route"]=route,["step"]=index+1,["passed"]=false};
                results.Add((JsonNode)row);
                var timer=Stopwatch.StartNew();
                int start=guard.Sends;
                guard.MaxForCase=start+2;
                ai.ResetTelemetry();
                try
                {
                    if(start>=limit) throw new InvalidOperationException("Budget exhausted.");
                    if(index==1)
                    {
                        var edit=new WidgetVisualEdit(previous!);
                        edit.Apply(JsonNode.Parse("""
                            {"preset":"focus","operations":[{"op":"add","parent":"body","id":"manualNote","type":"Text","index":0,"text":"每周目标 100 页"}]}
                            """)!.AsObject());
                        previous=edit.Build(null);
                        var manual=await CheckAsync(previous,route+"-manual",Checks);
                        row["manualVerified"]=WidgetDesignOptions.Verified(manual);
                        if(!WidgetDesignOptions.Verified(manual))throw new InvalidDataException("manual_check");
                    }
                    if(index==2)
                    {
                        // Controlled regression, not an error attributed to the model.
                        var broken=JsonNode.Parse(previous!.Manifest)!;
                        broken["elements"]!["add"]!["onClick"]=new JsonObject {["type"]="state.increment",["key"]="pages",["value"]=3};
                        previous=previous with {Manifest=broken.ToJsonString()};
                        var failed=await CheckAsync(previous,route+"-injected",ExtendedChecks);
                        row["injectedFailure"]=failed["failure"]?.DeepClone();
                        if(failed["failure"]?.ToString()!="state_mismatch") throw new InvalidDataException("injection_not_detected");
                        store.SaveCreateDraft(new StudioDraftSnapshot
                        {
                            WorkPlanJson=plan.Begin(plan.Head).Json().ToJsonString(),
                            Revisions=[new StudioPersistedRevision {RevisionId="paused",ManifestSha256=previous.Revision,
                                ManifestJson=previous.Manifest,Locales=previous.Locales}]
                        });
                        var recovered=new CustomWidgetStudioSessionStore(Path.Combine(root,"checkpoint-"+route)).TryLoadCreateDraft()!;
                        plan=StudioWorkPlan.Read(recovered.WorkPlanJson)!;
                        var draft=recovered.Revisions.Single();
                        previous=new(draft.ManifestJson,null,draft.Locales);
                        if(plan.Next!=2 || plan.Active?.Reason!="interrupted")throw new InvalidDataException("checkpoint_mismatch");
                        row["resumed"]=true;
                    }
                    plan=plan.Begin(previous?.Revision);
                    string prompt=plan.Active!.Title+" 仅用本地声明式控件，不使用脚本、图片、外部来源、文件或权限。所有控件直接写进 elements。用中文常量。";
                    using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(100));
                    WidgetPreviewBundle generated;
                    string reusable=Path.Combine(root,$"{route}-{index+1}-reuse.json");
                    if (File.Exists(reusable))
                    {
                        generated=new(await File.ReadAllTextAsync(reusable),null,null);
                        row["reused"]=true;
                    }
                    else if(route=="studio")
                    {
                        var response=await generator.RunStudioTurnAsync(provider,prompt,currentManifestJson:previous?.Manifest,
                            currentLocales:previous?.Locales,briefMarkdown:index==0?null:"## Pinned constraints\n- @lock #manualNote",
                            uiLanguage:"zh-CN",turnIntent:StudioTurnIntent.Edit,thinkingOverride:AiThinkingMode.Disabled,
                            requestBudget:new StudioRequestBudget(2),cancellationToken:timeout.Token);
                        if(!response.Success || response.Kind!="edit" || !string.IsNullOrWhiteSpace(response.LogicJs))
                            throw new InvalidDataException("generation_failed");
                        generated=new(response.ManifestJson,null,response.Locales??previous?.Locales);
                    }
                    else
                    {
                        string guide=await ReadTool("deskbox_get_widget_spec","{}");
                        int pos=guide.IndexOf("Use schemaVersion",StringComparison.Ordinal);
                        if(pos<0) throw new InvalidDataException("missing_contract");
                        string cap=await ReadTool("deskbox_get_capability_spec",JsonSerializer.Serialize(new{query=index==1?"composition":"Button"}));
                        var reply=await AiChatTransportClient.SendSingleNonStreamingCompletionAsync(ai,resolved,
                            "Return a single complete DeskBox JSON manifest with schemaVersion 1, id, name, defaultSize, string root ID and flat elements. No Markdown.\n"+guide[pos..]+"\n"+cap,
                            prompt+(previous is null?"":"\n原清单 "+previous.Manifest),true,false,timeout.Token,timeout.Token,2400);
                        if(!reply.Success)throw new InvalidDataException("provider_error");
                        string json=reply.Content.Trim();
                        if(json.StartsWith("```") && json.EndsWith("```"))json=json[(json.IndexOf('\n')+1)..^3].Trim();
                        generated=new(json,null,null);
                    }
                    await File.WriteAllTextAsync(Path.Combine(root,$"{route}-{index+1}-candidate.json"),generated.Manifest);
                    if(index>0 && WidgetEditConstraints.Check("## Pinned constraints\n- @lock #manualNote",
                        previous!.Manifest,null,generated.Manifest,null)!=null) throw new InvalidDataException("manual_edit_changed");
                    var original=JsonNode.Parse(generated.Manifest)!;
                    if (index>0 && original["design"]?["accent"]?.ToString()!="indigo") throw new InvalidDataException("appearance_changed");
                    var evidence=await CheckAsync(generated,route+"-"+(index+1),index==0?Checks:ExtendedChecks);
                    row["views"]=evidence["visualMatrix"]?.DeepClone();
                    string hash=evidence["revision"]!.ToString();
                    plan=plan.Reviewing(hash).Record(hash,evidence,generated.Manifest);
                    if(plan.Next!=index+1 || !WidgetDesignOptions.Verified(evidence)) throw new InvalidDataException("native_check_failed");
                    row["passed"]=true;
                    previous=generated;
                }
                catch(Exception ex)
                {
                    row["failure"]=ex is InvalidDataException ? ex.Message : ex.GetType().Name;
                }
                finally
                {
                    row["requests"]=guard.Sends-start;
                    row["elapsedMs"]=timer.ElapsedMilliseconds;
                    row["http"]=guard.Sends==start?0:guard.LastStatus;
                    row["inputTokens"]=ai.GetTelemetrySnapshot().TotalPromptTokens;
                    row["outputTokens"]=guard.Sends==start?0:Math.Max(guard.CompletionTokens,ai.GetTelemetrySnapshot().TotalCompletionTokens);
                    row["model"]=guard.ResponseModel??resolved.Model;
                    await Save();
                }
                if (guard.LastStatus is 401 or 402 or 403 or 404 or 429) return;
                if (!row["passed"]!.GetValue<bool>()) break;
            }
        }
    }
}
