using System.Text.Json;
using DeskBox.FileSafety;
using DeskBox.Models;
using DeskBox.Platform;

namespace DeskBox.Services;

public sealed partial class DeskBoxAgentBridgeServer
{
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
        bool active = string.Equals(ReadOptionalString(context, "pendingPreviewStageId"), stageId, StringComparison.OrdinalIgnoreCase);
        string manifest = stage.ManifestJson;
        string? logic = stage.LogicJs;
        string? locales = stage.LocalesJson;
        if (active)
        {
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
        if ((!active || plan.Revision is null) && !string.IsNullOrWhiteSpace(stage.WidgetId) &&
            (!stage.HasLogicJs || !stage.HasLocales))
        {
            string? id = await UiDispatch.RunAsync(() => Task.FromResult(manager.ResolveCustomWidgetConfig(stage.WidgetId)?.Id));
            if (id is not null)
            {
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
