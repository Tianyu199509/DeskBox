using System.Text.Json;
using DeskBox.FileSafety;
using DeskBox.Models;
using DeskBox.Platform;

namespace DeskBox.Services;

public sealed partial class DeskBoxAgentBridgeServer
{
    private static async Task<WidgetReferenceProfile?> ReadReferenceAsync(JsonElement root, JsonElement context, CancellationToken ct)
    {
        string? id = WidgetPreviewPlan.String(root,"referenceId");
        string? encoded = WidgetPreviewPlan.String(root,"referenceBase64");
        if (id is not null && encoded is not null) throw new ArgumentException("Choose one reference source.");
        if (id is not null)
        {
            if (context.ValueKind != JsonValueKind.Object || !context.TryGetProperty("referenceImages",out var images) ||
                images.ValueKind != JsonValueKind.Array) throw new ArgumentException("Open the Studio draft with this attachment.");
            foreach (var item in images.EnumerateArray())
            {
                if (ReadOptionalString(item,"id") != id || ReadOptionalString(item,"path") is not { } path) continue;
                // Only resolve IDs from the host's attachment inventory. No client-supplied paths.
                var att = new StudioReferenceImageAttachment(id,Path.GetFileName(path),ReadOptionalString(item,"mimeType") ?? "image/png",
                    0,0,0,FullFilePath:path);
                encoded = StudioImageAttachmentProcessor.TryLoadAsChatImagePart(att,Path.GetDirectoryName(path))?.Base64Data;
                break;
            }
            if (encoded is null) throw new ArgumentException("Reference not found in this Studio session.");
        }
        if (encoded is null) return null;
        return await StudioImageAttachmentProcessor.AnalyzeReferenceAsync(encoded,ct);
    }

    private async Task<string> AnalyzeStudioReferenceAsync(JsonElement root,CancellationToken ct)
    {
        var context = root.TryGetProperty("referenceId",out _) ? await ReadPreviewContextAsync(false) : default;
        var reference = await ReadReferenceAsync(root,context,ct);
        if (reference is null) return BuildErrorJson("Provide referenceId or referenceBase64.");
        return BuildSuccessJson(writer =>
        {
            writer.WritePropertyName("reference");
            reference.Describe().WriteTo(writer);
        });
    }

    private async Task<string> TestStagedWidgetAsync(JsonElement request, CancellationToken token)
    {
        string? stageId = WidgetPreviewPlan.String(request, "stageId");
        if (stageId is null) return BuildErrorJson("stageId is required. Test a pending stage, never a live widget.");
        var plan = WidgetPreviewPlan.Parse(request);
        if (!CustomWidgetAgentStageStore.TryReadBundle(stageId, out var stage, out string error, null) || stage is null)
            return BuildErrorJson(error);
        var manager = _widgetManagerProvider();
        if (manager is null) return BuildErrorJson("Desktop host unavailable.");
        var context = await ReadPreviewContextAsync(includeManifest: plan.Revision is not null);
        if (await ReadReferenceAsync(request,context,token) is { } image)
            plan = plan with { Reference = image, Theme = request.TryGetProperty("theme",out _) ? plan.Theme : image.Dark ? "dark" : "light" };
        bool active = string.Equals(ReadOptionalString(context, "pendingPreviewStageId"), stageId, StringComparison.OrdinalIgnoreCase);
        string manifest = stage.ManifestJson;
        string? logic = stage.LogicJs;
        string? locales = stage.LocalesJson;
        if (active)
        {
            plan = plan with { Brief=ReadOptionalString(context,"briefMarkdown") };
            string? current = ReadOptionalString(context, "revision");
            if (string.IsNullOrEmpty(current) || current != (plan.Revision ?? ReadOptionalString(context, "stageRevision")))
                return BuildErrorJson("Studio preview changed. Read the current revision before testing.");
            if (plan.Revision is not null)
            {
                manifest = ReadOptionalString(context, "manifestJson") ?? "";
                logic = ReadOptionalString(context, "logicJs");
                locales = context.TryGetProperty("locales", out var cat) ? cat.GetRawText() : null;
            }
        }
        if ((!active || plan.Revision is null) && !string.IsNullOrWhiteSpace(stage.WidgetId))
        {
            string? id = await UiDispatch.RunAsync(() => Task.FromResult(manager.ResolveCustomWidgetConfig(stage.WidgetId)?.Id));
            if (id is not null)
            {
                if (!active)
                    plan = plan with { Brief=string.Equals(id,ReadOptionalString(context,"targetWidgetId"),StringComparison.OrdinalIgnoreCase)
                        ? ReadOptionalString(context,"briefMarkdown") : WidgetEditConstraints.ReadStored(id).Brief };
                var existing = CustomWidgetDataStore.ForWidget(id);
                if (!stage.HasLogicJs) logic = existing.ReadLogicJsOrNull();
                if (!stage.HasLocales) locales = existing.ReadLocaleCatalog()?.SerializeToCanonicalJson();
            }
        }
        var catalog = string.IsNullOrEmpty(locales) ? null : CustomWidgetLocaleCatalog.ParseCatalogJson(locales);
        var result = await WidgetPreviewRunner.RunAsync(new(manifest, logic, catalog), plan, token);
        result["stageId"] = stageId;
        return BuildSuccessJson(writer =>
        {
            foreach (var field in result)
            {
                writer.WritePropertyName(field.Key);
                if (field.Value is null) writer.WriteNullValue();
                else field.Value.WriteTo(writer);
            }
        });
    }
}
