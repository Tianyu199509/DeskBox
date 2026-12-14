using System.Text.Json.Nodes;
using DeskBox.Models;
using DeskBox.Platform;

namespace DeskBox.Services;

public sealed partial class CustomWidgetDataStore
{
    private string ReceiptPath => Path.Combine(_widgetDirectory, ".official.sha256");
    private string PendingPath => Path.Combine(_widgetDirectory, ".pending-official.json");
    private string BackupPath => Path.Combine(_widgetDirectory, ".prev-official.json");

    private FileStream LockRelease() => new(Path.Combine(_widgetDirectory, ".official.lock"),
        FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);

    // Record the supplied host installation, never adopt content found on disk at first read.
    private void RecordInitialInstallation(string manifest, string? logic, CustomWidgetLocaleCatalog? locales)
    {
        if (!CustomWidgetManifestMetadataStamper.ShouldAllowAutomaticOfficialUpgrade(manifest)) return;
        try
        {
            CustomWidgetStorageFileOps.ReplaceTextFileAtomically(ReceiptPath,
                OfficialWidgetInstallation.Fingerprint(manifest, logic, locales));
        }
        catch (Exception ex)
        {
            // A missing receipt defers updates. Installation itself already succeeded.
            App.Log($"[WidgetCatalog] Could not record installed release ({ex.GetType().Name}).");
        }
    }

    private bool MatchesInstallation(string digest) =>
        File.Exists(ReceiptPath) ? File.ReadAllText(ReceiptPath) == digest :
            OfficialWidgetInstallation.IsLegacyOriginal(digest);

    private CustomWidgetLocaleCatalog ReadUpgradeLocales()
    {
        var catalog = CustomWidgetLocaleCatalog.LoadFromDirectory(_localesDirectory);
        if (!Directory.Exists(_localesDirectory)) return catalog;
        // The runtime loader tolerates broken translations. Never discard them during an upgrade.
        foreach (string entry in Directory.EnumerateFileSystemEntries(_localesDirectory))
        {
            string name = Path.GetFileName(entry);
            if ((File.GetAttributes(entry) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0 ||
                !(name == CustomWidgetLocaleCatalog.MetaFileName ? catalog.Meta is not null :
                    name.EndsWith(".json", StringComparison.OrdinalIgnoreCase) &&
                    catalog.Locales.ContainsKey(Path.GetFileNameWithoutExtension(name))))
                throw new InvalidDataException("Unrecognized or unreadable locale file.");
        }
        return catalog;
    }

    // Caller holds _gate. Only a live runtime load may enter this path.
    private async Task<string> TryUpgradeOfficialAsync(string existing, CustomWidgetRemoteCatalogService catalog)
    {
        string draftPath = Path.Combine(_widgetDirectory, CustomWidgetStudioSessionStore.DraftFileName);
        if (!CustomWidgetManifestMetadataStamper.ShouldAllowAutomaticOfficialUpgrade(existing) ||
            File.Exists(draftPath)) return existing;

        try
        {
            var previous = CustomWidgetManifestParser.Parse(existing).Manifest;
            if (previous is null || catalog.IsDeprecated(previous.Id)) return existing;
            TryResolveNewerBuiltInBundle(existing, out var selected);
            if (catalog.TryResolveNewerOfficialBundle(selected?.ManifestJson ?? existing, out var remote))
                selected = remote;
            if (selected is null) return existing;

            string candidate = CustomWidgetManifestMetadataStamper.StampProvenance(
                CustomWidgetTemplates.ApplyCultureSpecificOfficialTemplateDefaults(selected.Id, selected.ManifestJson),
                origin: CustomWidgetOriginKinds.Official, isCustomized: false, createdAtUtc: previous.CreatedAtUtc);
            var next = CustomWidgetManifestParser.Parse(candidate).Manifest;
            if (next is null || !string.Equals(previous.Id, next.Id, StringComparison.OrdinalIgnoreCase) ||
                CustomWidgetHealthAnalyzer.IncompatibleDefinitions(previous, next).Any()) return existing;
            var payload = await EnsureCachedNoLockAsync().ConfigureAwait(false);
            if (CustomWidgetHealthAnalyzer.EvaluateStoreDataSafety(previous, payload, next).HasDataLossRisk) return existing;

            using var lease = LockRelease();
            if (File.Exists(PendingPath)) return existing;
            string? script = File.Exists(_logicJsPath) ? File.ReadAllText(_logicJsPath) : null;
            var locales = ReadUpgradeLocales();
            string originalDigest = OfficialWidgetInstallation.Fingerprint(existing, script, locales);
            if (!MatchesInstallation(originalDigest)) return existing;

            string briefPath = Path.Combine(_widgetDirectory, CustomWidgetStudioSessionStore.BriefFileName);
            string? brief = File.Exists(briefPath) ? File.ReadAllText(briefPath) : null;
            if (WidgetEditConstraints.Check(brief, existing, script, candidate, selected.LogicJs) is not null) return existing;

            var backup = new JsonObject
            {
                ["manifestJson"] = existing, ["logicJs"] = script, ["locales"] = locales.SerializeToCanonicalJson(),
                ["previousVersion"] = previous.Version, ["installedDigest"] = originalDigest
            };
            string snapshot = backup.ToJsonString();
            if (File.Exists(draftPath) || existing != File.ReadAllText(_manifestPath) ||
                brief != (File.Exists(briefPath) ? File.ReadAllText(briefPath) : null) ||
                script != (File.Exists(_logicJsPath) ? File.ReadAllText(_logicJsPath) : null) ||
                originalDigest != OfficialWidgetInstallation.Fingerprint(existing, script, ReadUpgradeLocales()) ||
                catalog.IsDeprecated(previous.Id)) return existing;

            if (_useSharedSaveRelay) WidgetRemix.Remember(selected);
            CustomWidgetStorageFileOps.ReplaceTextFileAtomically(PendingPath, snapshot);
            try
            {
                WriteRelease(candidate, selected.LogicJs, selected.Locales);
                // The journal stays recoverable until every sidecar and the receipt have been written.
                CustomWidgetStorageFileOps.MoveFileOverwrite(PendingPath, BackupPath);
                return candidate;
            }
            catch
            {
                RestorePendingRelease();
                throw;
            }
        }
        catch (Exception ex) when (!File.Exists(PendingPath))
        {
            App.Log($"[WidgetCatalog] Deferred upgrade ({ex.GetType().Name}).");
            return existing;
        }
    }

    private bool RecoverInterruptedRelease()
    {
        if (!File.Exists(PendingPath)) return false;
        using var lease = LockRelease();
        if (!File.Exists(PendingPath)) return false;
        RestorePendingRelease();
        return true;
    }

    private void RestorePendingRelease()
    {
        var backup = JsonNode.Parse(File.ReadAllText(PendingPath))!.AsObject();
        string manifest = backup["manifestJson"]!.GetValue<string>();
        string? logic = backup["logicJs"]?.GetValue<string>();
        var locales = CustomWidgetLocaleCatalog.ParseCatalogJson(backup["locales"]?.GetValue<string>());
        if (OfficialWidgetInstallation.Fingerprint(manifest, logic, locales) != backup["installedDigest"]?.GetValue<string>())
            throw new InvalidDataException("Cannot recover an incomplete widget snapshot.");
        WriteRelease(manifest, logic, locales);
        CustomWidgetStorageFileOps.DeleteFileIfExists(PendingPath);
    }

    private void WriteRelease(string manifest, string? logic, CustomWidgetLocaleCatalog? locales)
    {
        CustomWidgetLocaleCatalog.WriteOrDeleteDirectoryAtomically(locales, _localesDirectory);
        WriteOrDeleteSidecarNoLock(_logicJsPath, logic, MaxLogicJsBytes, "logic.js");
        CustomWidgetStorageFileOps.ReplaceTextFileAtomically(_manifestPath, manifest);
        if (_useSharedSaveRelay)
            CustomWidgetTrustStore.Shared.RecordExecutableSurfaceAfterWrite(WidgetId, manifest, logic,
                trustedLocalAuthoring: false, preserveTrustedAuthoringOnExternalWrite: true);
        CustomWidgetStorageFileOps.ReplaceTextFileAtomically(ReceiptPath,
            OfficialWidgetInstallation.Fingerprint(manifest, logic, locales));
    }

    internal static bool CompatibleDataDefinitions(string oldJson, string newJson)
    {
        var before = CustomWidgetManifestParser.Parse(oldJson).Manifest;
        var next = CustomWidgetManifestParser.Parse(newJson).Manifest;
        return before is not null && next is not null &&
            !CustomWidgetHealthAnalyzer.IncompatibleDefinitions(before, next).Any();
    }
}
