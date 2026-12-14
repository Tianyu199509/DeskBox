using System.Text.Json.Nodes;
using DeskBox.Models;
using DeskBox.Platform;

namespace DeskBox.Services;

public sealed partial class CustomWidgetDataStore
{
    // Caller owns _gate. Only a live runtime load may enter this path.
    private async Task<string> TryUpgradeOfficialAsync(string existing, CustomWidgetRemoteCatalogService catalog)
    {
        if (!CustomWidgetManifestMetadataStamper.ShouldAllowAutomaticOfficialUpgrade(existing) ||
            File.Exists(Path.Combine(_widgetDirectory,CustomWidgetStudioSessionStore.DraftFileName)))
            return existing;
        try
        {
            var previous = CustomWidgetManifestParser.Parse(existing).Manifest;
            if (previous is null || catalog.IsDeprecated(previous.Id)) return existing;
            TryResolveNewerBuiltInBundle(existing,out var selected);
            if (catalog.TryResolveNewerOfficialBundle(selected?.ManifestJson ?? existing,out var remote))
                selected = remote;
            if (selected is null) return existing;
            if (_useSharedSaveRelay) WidgetRemix.Remember(selected);

            string candidate = CustomWidgetManifestMetadataStamper.StampProvenance(
                CustomWidgetTemplates.ApplyCultureSpecificOfficialTemplateDefaults(selected.Id,selected.ManifestJson),
                origin:CustomWidgetOriginKinds.Official,isCustomized:false);
            var next = CustomWidgetManifestParser.Parse(candidate).Manifest;
            if (next is null || !string.Equals(previous.Id,next.Id,StringComparison.OrdinalIgnoreCase)) return existing;
            var payload = await EnsureCachedNoLockAsync().ConfigureAwait(false);
            if (CustomWidgetHealthAnalyzer.EvaluateStoreDataSafety(previous,payload,next).HasDataLossRisk ||
                !CompatibleDataDefinitions(existing,candidate)) return existing;

            string? script = File.Exists(_logicJsPath) ? await File.ReadAllTextAsync(_logicJsPath).ConfigureAwait(false) : null;
            var locales = CustomWidgetLocaleCatalog.LoadFromDirectory(_localesDirectory);
            string briefPath = Path.Combine(_widgetDirectory,CustomWidgetStudioSessionStore.BriefFileName);
            string? brief = File.Exists(briefPath) ? await File.ReadAllTextAsync(briefPath).ConfigureAwait(false) : null;
            if (WidgetEditConstraints.Check(brief,existing,script,candidate,selected.LogicJs) is not null) return existing;

            if (File.Exists(Path.Combine(_widgetDirectory,CustomWidgetStudioSessionStore.DraftFileName)) ||
                existing != await File.ReadAllTextAsync(_manifestPath).ConfigureAwait(false)) return existing;
            var backup = new JsonObject { ["manifestJson"]=existing, ["logicJs"]=script,
                ["locales"]=locales.SerializeToCanonicalJson(), ["previousVersion"]=previous.Version };
            CustomWidgetStorageFileOps.ReplaceTextFileAtomically(Path.Combine(_widgetDirectory,".prev-official.json"),backup.ToJsonString());
            try
            {
                WriteRelease(candidate,selected.LogicJs,selected.Locales);
                return candidate;
            }
            catch
            {
                WriteRelease(existing,script,locales);
                throw;
            }
        }
        catch (Exception ex)
        {
            App.Log($"[WidgetCatalog] Deferred upgrade ({ex.GetType().Name}).");
            return existing;
        }
    }

    private void WriteRelease(string manifest, string? logic, CustomWidgetLocaleCatalog? locales)
    {
        CustomWidgetLocaleCatalog.WriteOrDeleteDirectoryAtomically(locales,_localesDirectory);
        WriteOrDeleteSidecarNoLock(_logicJsPath,logic,MaxLogicJsBytes,"logic.js");
        CustomWidgetStorageFileOps.ReplaceTextFileAtomically(_manifestPath,manifest);
        CustomWidgetTrustStore.Shared.RecordExecutableSurfaceAfterWrite(WidgetId,manifest,logic,
            trustedLocalAuthoring:false,preserveTrustedAuthoringOnExternalWrite:true);
    }

    internal static bool CompatibleDataDefinitions(string oldJson, string newJson)
    {
        var before = JsonNode.Parse(oldJson)!;
        var next = JsonNode.Parse(newJson)!;
        foreach (string section in new[] {"state","collections"})
        {
            if (before[section] is not JsonObject values) continue;
            foreach (var (key,value) in values)
            {
                if (next[section] is not JsonObject updated || !updated.TryGetPropertyValue(key,out var replacement) ||
                    value?.GetValueKind() != replacement?.GetValueKind()) return false;
                if (section=="collections" && value is JsonObject prior && replacement is JsonObject now &&
                    (now["maxItems"]?.GetValue<int>() ?? int.MaxValue) < (prior["maxItems"]?.GetValue<int>() ?? int.MaxValue))
                    return false;
            }
        }
        if (before["settings"] is JsonArray settings)
            foreach (var setting in settings.OfType<JsonObject>())
                if (next["settings"] is not JsonArray available ||
                    !available.OfType<JsonObject>().Any(s=>s["key"]?.ToString()==setting["key"]?.ToString() &&
                        s["type"]?.ToString()==setting["type"]?.ToString())) return false;
        return true;
    }
}
