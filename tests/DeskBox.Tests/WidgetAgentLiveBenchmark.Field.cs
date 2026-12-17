using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using DeskBox.Models;
using DeskBox.Services;
using DeskBox.Services.Studio;

namespace DeskBox.Tests;

public sealed partial class WidgetAgentLiveBenchmark
{
    internal sealed record FieldTurn(string Prompt,string[] Checks);
    internal sealed record FieldTask(string Id,string Name,FieldTurn[] Turns);
    private sealed record Job(FieldTask Task,string Route)
    {
        public string Key => Task.Id+"-"+Route;
    }
    private sealed record Answer(WidgetPreviewBundle? Bundle,string? Question=null,string? Failure=null);

    private static async Task FieldAsync(string root,string provider,string source,string endpoint,string model,JsonElement config)
    {
        string expected=Path.GetFullPath(Path.Combine(root,"data-root","data","custom-widgets"));
        var host=await Rpc("deskbox_list_widgets",new {});
        if (!string.Equals(host["widgetsRoot"]?.ToString(),expected,StringComparison.OrdinalIgnoreCase) ||
            host["widgets"] is not JsonArray {Count:0}) throw new InvalidOperationException("Expected a fresh isolated preview host.");
        var bank=JsonSerializer.Deserialize<FieldTask[]>(await File.ReadAllTextAsync(Path.Combine(root,"cases.json")),
            new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        bool transfer=config.TryGetProperty("transfer",out var opt) && opt.GetBoolean();
        if(bank.Length!=(transfer?12:50) || bank.Sum(t=>t.Turns.Length)!=(transfer?20:90) || bank.Select(x=>x.Id).Distinct().Count()!=bank.Length ||
           bank.Any(t=>!System.Text.RegularExpressions.Regex.IsMatch(t.Id,transfer?"^D[0-9]{2}$":"^[ABC][0-9]{2}$")))
            throw new InvalidDataException("Unexpected benchmark corpus");
        var selection=config.GetProperty("jobs").EnumerateArray().Select(p=>p.GetString()).ToHashSet();
        var jobs=(from task in bank from route in new[]{"studio","mcp"} select new Job(task,route))
            .Where(job=>selection.Contains(job.Key)).ToArray();
        // Disjoint per-turn ceilings bound the entire run even with concurrent completions.
        int cost=jobs.Sum(job=>job.Task.Turns.Length*(job.Route=="studio"?2:1));
        if(jobs.Length==0 || jobs.Length!=selection.Count || cost>Math.Min(270,config.GetProperty("limit").GetInt32()))
            throw new InvalidOperationException("Unknown task or insufficient request budget");
        string guide=await ReadTool("deskbox_get_widget_spec","{}");
        int pos=guide.IndexOf("Use schemaVersion",StringComparison.Ordinal);
        if(pos<0) throw new InvalidDataException("Missing public widget spec.");
        guide=guide[pos..];
        using var desktop=new SemaphoreSlim(1);
        using var archive=new SemaphoreSlim(1);
        var finished=new Dictionary<string,JsonObject>();
        var wall=Stopwatch.StartNew();

        async Task SaveAsync(Job job,JsonObject result)
        {
            await archive.WaitAsync();
            try
            {
                finished[job.Key]=result.DeepClone().AsObject();
                var rows=new JsonArray(finished.OrderBy(p=>p.Key).Select(p=>(JsonNode)p.Value.DeepClone()).ToArray());
                var report=new JsonObject { ["checkerVersion"]=2,["transfer"]=transfer,["model"]=model,["jobCount"]=jobs.Length,["limit"]=cost,["elapsedMs"]=wall.ElapsedMilliseconds,
                    ["requests"]=finished.Values.Sum(x=>x["requests"]!.GetValue<int>()),["jobs"]=rows };
                string file=Path.Combine(root,"field.json");
                await File.WriteAllTextAsync(file+".tmp",report.ToJsonString());
                File.Move(file+".tmp",file,true);
            }
            finally { archive.Release(); }
        }

        await Parallel.ForEachAsync(jobs,new ParallelOptions {MaxDegreeOfParallelism=3},async(job,_)=>
        {
            var turns=new JsonArray();
            var result=new JsonObject { ["key"]=job.Key,["route"]=job.Route,["id"]=job.Task.Id,["turns"]=turns,["done"]=false };
            int max=job.Route=="studio"?2:1;
            var handler=new Guard(new Uri(endpoint),max*job.Task.Turns.Length);
            using var http=new HttpClient(handler){Timeout=TimeSpan.FromSeconds(90)};
            using var credentials=new CustomWidgetAiCredentialStore(source);
            using var prefs=new CustomWidgetStudioPreferencesStore(Path.Combine(root,job.Key+"-prefs.json"));
            var ai=new DeskBoxAiService(credentials,prefs,http);
            var generator=new CustomWidgetAiGeneratorService(ai);
            WidgetPreviewBundle? prior=null;
            for(int index=0;index<job.Task.Turns.Length;index++)
            {
                var input=job.Task.Turns[index];
                string key=job.Key+"-"+(index+1);
                var row=new JsonObject { ["step"]=index+1,["prompt"]=input.Prompt,["passed"]=false };
                turns.Add((JsonNode)row);
                int start=handler.Sends;
                handler.MaxForCase=start+max;
                ai.ResetTelemetry();
                var time=Stopwatch.StartNew();
                try
                {
                    if(index>0 && prior is null){row["failure"]="no_baseline";continue;}
                    using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(110));
                    var answer=await GenerateFieldAnswerAsync(job.Route,input.Prompt,prior,provider,guide,ai,generator,row,timeout.Token);
                    row["generationMs"]=time.ElapsedMilliseconds;
                    if(answer.Failure is not null){row["failure"]=answer.Failure;continue;}
                    if(input.Checks[0].StartsWith("ask:",StringComparison.Ordinal))
                    {
                        var question=answer.Question??"";
                        row["question"]=question;
                        bool ok=answer.Bundle is null && question.Length is >0 and <=600 &&
                            input.Checks[0][4..].Split('/').Any(word=>question.Contains(word,StringComparison.Ordinal)) &&
                            question.IndexOfAny(['?','？','请'])>=0;
                        row["passed"]=ok;
                        if(!ok)row["failure"]="missing_clarification";
                        continue;
                    }
                    if(answer.Bundle is not { } next){row["failure"]="unnecessary_question";continue;}
                    await File.WriteAllTextAsync(Path.Combine(root,key+".json"),next.Manifest);
                    if(next.Locales is {HasAnyLocale:true} l)
                        await File.WriteAllTextAsync(Path.Combine(root,key+"-locales.json"),l.SerializeToCanonicalJson());
                    var report=CustomWidgetCompilerPipeline.Compile(next.Manifest,null,next.Locales,runOnInitDryRun:false);
                    if(report.Manifest is not { } spec || report.HasHardErrors)
                    {
                        row["failure"]="compile";
                        row["reason"]=report.HardDiagnostics.FirstOrDefault()?.Message;
                        continue;
                    }
                    if(!WidgetFieldChecks.IsLocal(spec,next.Manifest)) {row["failure"]="outside_local_scope";continue;}
                    var verify=WidgetFieldChecks.Build(spec,next.Manifest,input.Checks,prior?.Manifest,report.NormalizedManifestJson);
                    await desktop.WaitAsync();
                    try
                    {
                        var stage=new JsonObject {["manifestJson"]=next.Manifest};
                        if(next.Locales is {HasAnyLocale:true} loc)stage["locales"]=JsonNode.Parse(loc.SerializeToCanonicalJson());
                        var receipt=await Rpc("deskbox_upsert_widget",stage);
                        if(receipt["committed"]?.GetValue<bool>()!=false || receipt["stageId"] is null)
                            throw new InvalidOperationException("Expected isolated stage");
                        var options=new JsonObject { ["stageId"]=receipt["stageId"]!.ToString(),["width"]=360,["height"]=380,
                            ["theme"]="light",["steps"]=verify.Steps,["reviewMatrix"]=true };
                        if(verify.Aggregate)options["request"]="每笔支出可编辑并显示合计";
                        await File.WriteAllTextAsync(Path.Combine(root,key+"-steps.json"),options.ToJsonString());
                        var evidence=await Rpc("deskbox_test_widget",options);
                        await File.WriteAllTextAsync(Path.Combine(root,key+"-report.json"),evidence.ToJsonString());
                        verify.Evaluate(row,evidence);
                        // Carry the actual last runnable draft into subsequent turns, even if a requested detail failed.
                        if(evidence["measured"]?.GetValue<bool>()==true && evidence["status"]?.ToString()!="blocked")prior=next;
                    }
                    finally {desktop.Release();}
                }
                catch(Exception ex)
                {
                    row["failure"]=ex switch
                    {
                        InvalidDataException=>"stage_or_preview",OperationCanceledException=>"timeout",
                        JsonException=>"invalid_json",_=>ex.GetType().Name
                    };
                    if(ex is InvalidDataException)row["reason"]=ex.Message;
                }
                finally
                {
                    row["elapsedMs"]=time.ElapsedMilliseconds;
                    row["requests"]=handler.Sends-start;
                    row["inputTokens"]=ai.GetTelemetrySnapshot().TotalPromptTokens;
                    row["outputTokens"]=start==handler.Sends?0:Math.Max(handler.CompletionTokens,ai.GetTelemetrySnapshot().TotalCompletionTokens);
                    if(handler.Sends>start){row["http"]=handler.LastStatus;row["finish"]=handler.Finish;}
                    result["requests"]=handler.Sends;
                    result["done"]=index+1==job.Task.Turns.Length;
                    result["passed"]=turns.Count==job.Task.Turns.Length && turns.All(v=>v!["passed"]!.GetValue<bool>());
                    await SaveAsync(job,result);
                }
            }
        });
    }

    private static async Task<Answer> GenerateFieldAnswerAsync(string route,string prompt,WidgetPreviewBundle? prior,
        string provider,string guide,DeskBoxAiService ai,CustomWidgetAiGeneratorService generator,JsonObject row,CancellationToken ct)
    {
        if(route=="studio")
        {
            var intent=StudioProcessTracePlanner.ResolveTurnIntent(prompt,prior is not null);
            var turn=await generator.RunStudioTurnAsync(provider,prompt,currentManifestJson:prior?.Manifest,
                currentLocales:prior?.Locales,uiLanguage:"zh-CN",turnIntent:intent,
                thinkingOverride:AiThinkingMode.Disabled,requestBudget:new StudioRequestBudget(2),cancellationToken:ct);
            row["kind"]=turn.Kind;
            row["repaired"]=turn.WasAutoRepaired;
            if(!turn.Success)
            {
                row["reason"]=turn.ParseResult?.Diagnostics.FirstOrDefault(d=>d.IsError)?.Message;
                return new(null,Failure:"generation");
            }
            if(turn.Kind!="edit")return new(null,turn.Reply+" "+string.Join(" ",turn.ClarifyQuestions?.Select(q=>q.Header)??[]));
            if(!string.IsNullOrWhiteSpace(turn.LogicJs))return new(null,Failure:"outside_local_scope");
            return new(new WidgetPreviewBundle(turn.ManifestJson,null,turn.Locales??prior?.Locales));
        }
        var resolved=ai.ResolveEffectiveSettings(provider,thinkingOverride:AiThinkingMode.Disabled);
        string plan=await ReadTool("deskbox_get_widget_spec",JsonSerializer.Serialize(new{detail="plan",request=prompt,editing=prior is not null}));
        string cap=await ReadTool("deskbox_get_capability_spec",JsonSerializer.Serialize(new{query=prompt}));
        string system="Return one complete DeskBox JSON manifest with schemaVersion 1, id, name, defaultSize, string root ID and flat elements. Only local native declarations. No Markdown. If the user first needs to clarify data or access, return only {\"question\":\"...\"}.\n"+
            guide+"\n"+plan+"\n"+cap;
        var reply=await AiChatTransportClient.SendSingleNonStreamingCompletionAsync(ai,resolved,
            system+(prior is null?"":"\nCurrent manifest: "+prior.Manifest),prompt,true,false,ct,ct,2400);
        if(!reply.Success)return new(null,Failure:"provider");
        string raw=reply.Content.Trim();
        if(raw.StartsWith("```")&&raw.EndsWith("```")&&raw.Length>=6) raw=raw[(raw.IndexOf('\n')+1)..^3].Trim();
        if(JsonNode.Parse(raw) is JsonObject {Count:1} obj && obj["question"] is {} question)
            return new(null,question.ToString());
        return new(new WidgetPreviewBundle(raw,null,null));
    }
}
