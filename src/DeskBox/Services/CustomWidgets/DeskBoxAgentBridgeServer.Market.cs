using System.Text.Json;
using System.Text.Json.Nodes;
using DeskBox.Models;
using DeskBox.Platform;
using DeskBox.Services.Studio;

namespace DeskBox.Services;

public sealed partial class DeskBoxAgentBridgeServer
{
    private async Task<string> MarketAsync(JsonElement request,CancellationToken ct)
    {
        var catalog=CustomWidgetRemoteCatalogService.Shared;
        string? id=ReadOptionalString(request,"templateId");
        if (id is null)
        {
            string? category=ReadOptionalString(request,"category"), query=ReadOptionalString(request,"query");
            var rows=new JsonArray();
            foreach (var card in catalog.GetMergedOfficialTemplates().OrderByDescending(c=>c.Market?.Featured==true)
                         .ThenBy(c=>c.Market?.Order??1000))
            {
                var name=card.ResolveDisplayName();
                var section=card.Market?.Category ?? StudioManifestInspector.InferRemoteTemplateCategory(card.Id,name).ToString().ToLowerInvariant();
                if (!string.IsNullOrWhiteSpace(category) && !string.Equals(section,category,StringComparison.OrdinalIgnoreCase)) continue;
                string tags=string.Join(" ",card.Market?.Tags??[]);
                if (!string.IsNullOrWhiteSpace(query) && !(card.Id+" "+name+" "+card.ResolveDescription()+" "+tags)
                    .Contains(query,StringComparison.OrdinalIgnoreCase)) continue;
                rows.Add((JsonNode)new JsonObject { ["templateId"]=card.Id,["name"]=name,["version"]=card.Version,
                    ["category"]=section,["tags"]=tags,["featured"]=card.Market?.Featured==true,
                    ["requiresUpgrade"]=card.RequiresClientUpgrade,["minAppVersion"]=card.MinAppVersion,
                    ["packageRequired"]=card.PackageRequired });
            }
            return BuildSuccessJson(w=>{w.WritePropertyName("templates");rows.WriteTo(w);});
        }
        var template=await catalog.OpenMarketTemplateAsync(id,ct);
        if (template is null) return BuildErrorJson("No compatible verified template. Refresh the market and check client version.");
        var fork=CustomWidgetOnboardingHelper.CreateForkBundle(template.ManifestJson,template.LogicJs,template.Locales,Localized.ActiveCultureName);
        return DraftResponse(new(fork.ManifestJson,fork.LogicJs,fork.Locales),null,"fork");
    }

    private async Task<string> RemixAsync(JsonElement request,CancellationToken ct)
    {
        var manager=_widgetManagerProvider();
        if (manager is null) return BuildErrorJson("Desktop host unavailable.");
        async Task<(string Id,WidgetPreviewBundle Content)> Read(string? key)
        {
            if (string.IsNullOrWhiteSpace(key)) throw new ArgumentException("widgetId is required.");
            var id=await UiDispatch.RunAsync(()=>Task.FromResult(manager.ResolveCustomWidgetConfig(key)?.Id));
            if (string.IsNullOrEmpty(id)) throw new ArgumentException("Unknown widget.");
            var store=CustomWidgetDataStore.ForWidget(id);
            var raw=await store.TryReadExistingManifestJsonAsync() ?? throw new ArgumentException("No saved widget.");
            return (id,new WidgetPreviewBundle(raw,await store.ReadLogicJsOrNullAsync(),await store.ReadLocaleCatalogAsync()));
        }
        var (target,primary)=await Read(ReadOptionalString(request,"widgetId"));
        var active=await ReadPreviewContextAsync(true);
        string? brief;
        if (string.Equals(ReadOptionalString(active,"targetWidgetId"),target,StringComparison.OrdinalIgnoreCase) &&
            ReadOptionalString(active,"manifestJson") is { } current)
        {
            primary=new(current,ReadOptionalString(active,"logicJs"),
                active.TryGetProperty("locales",out var locales) && locales.ValueKind==JsonValueKind.Object
                    ? CustomWidgetLocaleCatalog.ParseCatalogElement(locales) : null);
            brief=ReadOptionalString(active,"briefMarkdown");
        }
        else
        {
            var stored=WidgetEditConstraints.ReadStored(target);
            if (stored.Revision is { } revision) primary=new(revision.ManifestJson,revision.LogicJs,revision.Locales);
            brief=stored.Brief;
        }
        var manifest=JsonNode.Parse(primary.Manifest)!;
        if (manifest["id"]?.ToString() is { } baseId && baseId.StartsWith("deskbox.",StringComparison.Ordinal) &&
            CustomWidgetTemplates.IsKnownBuiltInTemplate(baseId))
            WidgetRemix.Remember(CustomWidgetTemplates.GetTemplateBundle(baseId));
        if (new[] { "templateId","extraWidgetId","mergeUpdate" }.Count(key=>request.TryGetProperty(key,out var x) &&
                x.ValueKind is not (JsonValueKind.False or JsonValueKind.Null))>1)
            return BuildErrorJson("Choose one of templateId, extraWidgetId or mergeUpdate.");
        if (ReadOptionalString(request,"templateId") is { } templateId)
        {
            var incoming=await CustomWidgetRemoteCatalogService.Shared.OpenMarketTemplateAsync(templateId,ct);
            if (incoming is null) return BuildErrorJson("No compatible verified template.");
            return DraftResponse(WidgetRemix.Combine(primary,WidgetRemix.From(incoming),brief),primary.Revision,"combine");
        }
        if (ReadOptionalString(request,"extraWidgetId") is { } extra)
        {
            var (other,additional)=await Read(extra);
            if (other==target) return BuildErrorJson("Choose a different widget.");
            return DraftResponse(WidgetRemix.Combine(primary,additional,brief),primary.Revision,"combine");
        }
        if (request.TryGetProperty("mergeUpdate",out var update) && update.ValueKind==JsonValueKind.True)
        {
            var result=await WidgetRemix.UpdateAsync(primary,brief,ct);
            if (result is null) return BuildErrorJson("No newer compatible release or no matching base. Existing draft unchanged.");
            if (result.Conflicts.Count>0) return BuildErrorJson("Conflicting paths: "+string.Join(", ",result.Conflicts.Take(10)));
            return DraftResponse(result.Draft,primary.Revision,"merge");
        }
        var fork=CustomWidgetOnboardingHelper.CreateForkBundle(primary.Manifest,primary.Logic,primary.Locales,
            Localized.ActiveCultureName,preserveUntrustedOrigin:true);
        return DraftResponse(new(fork.ManifestJson,fork.LogicJs,fork.Locales),primary.Revision,"fork");
    }

    private static string DraftResponse(WidgetPreviewBundle draft,string? original,string kind) =>
        BuildSuccessJson(w=>
        {
            w.WriteString("operation",kind);
            w.WriteString("sourceRevision",original);
            w.WriteString("manifestJson",draft.Manifest);
            if (draft.Logic is not null) w.WriteString("logicJs",draft.Logic);
            if (draft.Locales is {HasAnyLocale:true} locales)
            {
                w.WritePropertyName("locales");
                locales.WriteCatalogObjectTo(w);
            }
            w.WriteBoolean("committed",false);
            w.WriteString("next","Review against sourceRevision. Stage the draft with its sidecars and test it before requesting approval.");
        });
}
