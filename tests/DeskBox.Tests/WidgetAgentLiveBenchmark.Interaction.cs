using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using DeskBox.Models;
using DeskBox.Services;

namespace DeskBox.Tests;

public sealed partial class WidgetAgentLiveBenchmark
{
    // A short user request. Keep the acceptance oracle outside the model conversation.
    private static async Task InteractionAsync(string root,string provider,int limit,Guard guard,DeskBoxAiService ai,
        CustomWidgetAiGeneratorService generator,bool mcpOnly)
    {
        const string prompt="做一个计算器";
        var host=await Rpc("deskbox_list_widgets",new {});
        if(!string.Equals(host["widgetsRoot"]?.ToString(),Path.GetFullPath(Path.Combine(root,"data-root","data","custom-widgets")),
            StringComparison.OrdinalIgnoreCase) || host["widgets"] is not JsonArray {Count:0})
            throw new InvalidOperationException("Fresh isolated host required");
        var resolved=ai.ResolveEffectiveSettings(provider,thinkingOverride:AiThinkingMode.Disabled);
        var turns=new JsonArray();
        var summary=new JsonObject{["model"]=resolved.Model,["prompt"]=prompt,["turns"]=turns};
        foreach(string route in mcpOnly?new[]{"mcp"}:new[]{"studio","mcp"})
        {
            int start=guard.Sends;
            int budget=route=="studio"?Math.Min(6,Math.Max(0,limit-2)):Math.Min(mcpOnly?3:2,limit-start);
            guard.MaxForCase=start+budget;
            var row=new JsonObject{["route"]=route,["step"]="script",["passed"]=false};
            turns.Add((JsonNode)row);
            var elapsed=Stopwatch.StartNew();
            ai.ResetTelemetry();
            try
            {
                using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(170));
                string? hint=null;
                WidgetPreviewBundle? prior=null;
                for(int attempt=0;attempt<(mcpOnly?3:2) && guard.Sends<guard.MaxForCase;attempt++)
                {
                    string key=route+"-"+(attempt+1);
                    WidgetPreviewBundle bundle;
                    if(route=="studio")
                    {
                        var turn=await generator.RunStudioTurnAsync(provider,hint??prompt,currentManifestJson:prior?.Manifest,
                            currentLogicJs:prior?.Logic,currentLocales:prior?.Locales,uiLanguage:"zh-CN",turnIntent:StudioTurnIntent.Edit,
                            thinkingOverride:AiThinkingMode.Disabled,requestBudget:new StudioRequestBudget(guard.MaxForCase-guard.Sends),
                            cancellationToken:timeout.Token);
                        if(!turn.Success || turn.Kind!="edit"){row["failure"]="generation";break;}
                        string? logic=CustomWidgetAiGeneratorService.ResolveEffectiveLogicJs(prior?.Logic,turn.LogicJsPatchMode,turn.LogicJs);
                        bundle=new(turn.ManifestJson,logic,turn.Locales);
                    }
                    else
                    {
                        string guide=await ReadTool("deskbox_get_widget_spec","{}");
                        int pos=guide.IndexOf("Use schemaVersion",StringComparison.Ordinal);
                        if(pos<0)throw new InvalidDataException("Missing public spec");
                        string plan=await ReadTool("deskbox_get_widget_spec",JsonSerializer.Serialize(new{detail="plan",request=prompt}));
                        string cap=await ReadTool("deskbox_get_capability_spec",JsonSerializer.Serialize(new{query=prompt}));
                        string system="Return exactly two separate fenced blocks for the DeskBox MCP client. First ```json for a complete manifest (schemaVersion 1, id, name, defaultSize, string root ID, flat elements, script:{entry:'logic.js'}), then ```js for the raw unescaped module. Only local actions and offline JavaScript. No external sources or permissions. Use named exports.\n"+
                            guide[pos..]+"\n"+plan+"\n"+cap;
                        if(prior is not null)system+="\nRepair this generated draft: "+prior.Manifest+"\n"+prior.Logic;
                        if(hint!=null)system+="\n"+hint;
                        var reply=await AiChatTransportClient.SendSingleNonStreamingCompletionAsync(ai,resolved,system,prompt,
                            true,false,timeout.Token,timeout.Token,6144);
                        if(!reply.Success){row["failure"]="provider";break;}
                        string raw=reply.Content.Trim();
                        var blocks=StudioTurnResponseParser.ExtractTaggedFencedBlocks(raw,out _);
                        string? First(string tag)=>blocks.TryGetValue(tag,out var items)?items.FirstOrDefault():null;
                        try
                        {
                            var doc=JsonNode.Parse(First("json")??First("deskbox-manifest")??raw)!.AsObject();
                            var body=First("js")??First("javascript")??First("deskbox-script")??doc["logicJs"]?.ToString();
                            bundle=new(doc["manifest"]?.ToString()??doc["manifestJson"]?.ToString()??doc.ToJsonString(),body,null);
                        }
                        catch(JsonException)
                        {
                            row["failure"]="invalid_json";
                            hint="Invalid JSON. Keep the manifest short and complete. Use a separate JavaScript block.";
                            continue;
                        }
                    }
                    await File.WriteAllTextAsync(Path.Combine(root,key+"-manifest.json"),bundle.Manifest);
                    if(!string.IsNullOrWhiteSpace(bundle.Logic))
                        await File.WriteAllTextAsync(Path.Combine(root,key+"-logic.js"),bundle.Logic);
                    var compile=CustomWidgetCompilerPipeline.Compile(bundle.Manifest,bundle.Logic,bundle.Locales,runOnInitDryRun:false);
                    if(compile.Manifest is not {} manifest || compile.HasHardErrors)
                    {
                        row["failure"]="compile";
                        row["diagnostic"]=compile.HardDiagnostics.FirstOrDefault()?.Code;
                        hint="Compiler: "+compile.HardDiagnostics.FirstOrDefault()?.Message;
                        prior=bundle;
                        continue;
                    }
                    if(manifest.Sources.Count!=0 || manifest.Capabilities.Count!=0 ||
                        manifest.EnumerateAllNodes().Any(n=>n.Type is "Image" or "DropZone" or "MediaPlayer" or "RecycleBin" or "ControlTile" ||
                         n.OnClick.Any(a=>a.Type is not ("script.run" or "state.set" or "state.toggle" or "state.increment"))) ||
                        bundle.Manifest.Contains("://") || bundle.Logic?.Contains("://")==true)
                    {row["failure"]="outside_fixture";break;}
                    var args=new JsonObject{["manifestJson"]=bundle.Manifest,["logicJs"]=bundle.Logic};
                    if(bundle.Locales is {HasAnyLocale:true} locales)
                    {
                        args["locales"]=JsonNode.Parse(locales.SerializeToCanonicalJson());
                        await File.WriteAllTextAsync(Path.Combine(root,key+"-locales.json"),locales.SerializeToCanonicalJson());
                    }
                    var stage=await Rpc("deskbox_upsert_widget",args);
                    if(stage["committed"]?.GetValue<bool>()!=false)throw new InvalidOperationException("Preview only.");
                    string stageId=stage["stageId"]!.ToString();
                    var report=await Rpc("deskbox_test_widget",new {stageId,request=prompt,autoTest=true,refine=true});
                    await File.WriteAllTextAsync(Path.Combine(root,key+"-initial.json"),report.ToJsonString());
                    if(report["refinement"]?["edit"]?["upsertElements"] is JsonObject nodes)
                    {
                        var revised=await Rpc("deskbox_upsert_widget",new {baseStageId=stageId,upsertElements=nodes});
                        if(revised["committed"]?.GetValue<bool>()!=false)throw new InvalidOperationException("Preview only.");
                        stageId=revised["stageId"]!.ToString();
                        row["refined"]=true;
                        var snapshot=await Rpc("deskbox_get_studio_context",new{stageId,includeManifest=true});
                        if(snapshot["manifestJson"] is {} updated)bundle=bundle with {Manifest=updated.ToString()};
                    }
                    await File.WriteAllTextAsync(Path.Combine(root,key+"-final.json"),bundle.Manifest);
                    bool ok=true;
                    foreach(int width in new[]{280,480})
                    foreach(string theme in new[]{"light","dark"})
                    {
                        var frame=await Rpc("deskbox_test_widget",new{stageId,width,height=440,theme,request=prompt,autoTest=true});
                        await File.WriteAllTextAsync(Path.Combine(root,$"{key}-{width}-{theme}.json"),frame.ToJsonString());
                        if(frame["effectVerified"]?.GetValue<bool>()!=true ||
                            frame["goalReview"]?["checked"]?.AsArray().Any(s=>s?.ToString()=="arithmetic")!=true ||
                            frame["issues"]?.AsArray().Any(s=>s?["blocking"]?.GetValue<bool>()==true)==true)
                        {
                            ok=false;
                            hint=WidgetScriptAcceptance.Feedback(frame);
                            row["failure"]=frame["failure"]?.ToString()??"unverified";
                        }
                    }
                    row["attempt"]=attempt+1;
                    if(ok){row["passed"]=true;row.Remove("failure");break;}
                    prior=bundle;
                }
            }
            catch(Exception ex){row["failure"]=ex is InvalidDataException?ex.Message:ex.GetType().Name;}
            finally
            {
                row["requests"]=guard.Sends-start;
                row["elapsedMs"]=elapsed.ElapsedMilliseconds;
                row["inputTokens"]=ai.GetTelemetrySnapshot().TotalPromptTokens;
                row["outputTokens"]=Math.Max(guard.CompletionTokens,ai.GetTelemetrySnapshot().TotalCompletionTokens);
                summary["requests"]=guard.Sends;
                await File.WriteAllTextAsync(Path.Combine(root,"interaction.json"),summary.ToJsonString());
            }
        }
    }
}
