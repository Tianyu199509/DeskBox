using System.Text;
using System.Text.Json;
using DeskBox.Models;

namespace DeskBox.Services;

public sealed partial class CustomWidgetRemoteCatalogService
{
    // Publication is fail-closed. Never skip a broken record or fall back to a previously cached release.
    internal static int ValidatePublication(string raw, bool draft)
    {
        if (Encoding.UTF8.GetByteCount(raw) > MaxRemoteManifestBytes)
            throw new InvalidDataException("Catalog exceeds the 512 KiB client download limit.");
        using var document = JsonDocument.Parse(raw);
        var doc = JsonSerializer.Deserialize(raw,CustomWidgetRemoteCatalogJsonContext.Default.CustomWidgetRemoteCatalogDocument);
        if (doc is null || doc.SchemaVersion != SupportedCatalogSchemaVersion ||
            !document.RootElement.TryGetProperty("schemaVersion",out _) ||
            !document.RootElement.TryGetProperty("widgets",out var widgets) || widgets.ValueKind!=JsonValueKind.Array)
            throw new InvalidDataException("Expected a schema 2 catalog with widgets.");
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in doc.Widgets)
        {
            string id=NormalizeTemplateId(item.Id);
            if (string.IsNullOrWhiteSpace(id) || !ids.Add(id) || !Version.TryParse(item.Version,out _) ||
                !string.Equals(item.ManifestId,"deskbox."+id,StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"Duplicate or invalid template identity: {id}");
            if (item.BundleUrl is not null || item.ManifestUrl is not null || item.LogicUrl is not null)
                throw new InvalidDataException($"{id}: verify a materialized inline catalog before publication.");
            if (item.ManifestJson is not null && item.Manifest is not null)
                throw new InvalidDataException($"{id}: ambiguous manifest payload.");
            string? manifest=item.ManifestJson ?? item.Manifest?.GetRawText();
            var locales=BuildCatalogFromDto(item.Locales,item.BaseLocale);
            if (!draft || item.Signature is not null || item.ContentSha256 is not null)
            {
                if (!CustomWidgets.CustomWidgetCatalogSignatureVerifier.VerifyEntry(item,manifest,item.LogicJs,locales))
                    throw new InvalidDataException($"{id}: invalid signature or stale content digest.");
            }
            if (item.Deprecated) continue;
            if (string.IsNullOrWhiteSpace(manifest) || !WidgetFeatureRequirements.MeetsFloor(manifest,item.MinAppVersion))
                throw new InvalidDataException($"{id}: missing manifest or incompatible minimum version. Stamp both manifest and catalog.");
            var compiled=CustomWidgetCompilerPipeline.Compile(manifest,item.LogicJs,locales,
                runOnInitDryRun:false,normalizeDom:false,autoWireCapabilities:false,strictAuthoring:true);
            if (compiled.Manifest is null || compiled.HasHardErrors)
                throw new InvalidDataException($"{id}: {compiled.HardDiagnostics.FirstOrDefault()?.Message ?? "invalid manifest"}");
            if (!string.Equals(compiled.Manifest.Id,item.ManifestId,StringComparison.OrdinalIgnoreCase) ||
                compiled.Manifest.Version != item.Version)
                throw new InvalidDataException($"{id}: catalog and manifest must agree on ID and version.");
        }
        return ids.Count;
    }
}
