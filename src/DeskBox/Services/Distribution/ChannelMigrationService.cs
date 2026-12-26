using System.Globalization;
using System.Text;
using System.Text.Json;
using DeskBox.Models;
using DeskBox.Platform;

namespace DeskBox.Services.Distribution;

internal enum ChannelMigrationOutcomeKind
{
    None = 0,
    MigratedFromLegacyStoreLocalCache = 1,
    MigratedFromDirectToStoreInitial = 2,
    MigratedFromDirectToStoreNewer = 3,
    ImportedFromStoreToDirect = 4,
    DeclinedByUser = 5,
    SkippedNewerSchema = 6,
    MigratedFromLegacyStoreAppData = 7,
}

internal sealed record ChannelMigrationOutcome(
    ChannelMigrationOutcomeKind Kind,
    bool OtherChannelInstalled = false,
    string? BackupDirectory = null,
    bool NotifiedPreUi = false)
{
    internal static ChannelMigrationOutcome None { get; } = new(ChannelMigrationOutcomeKind.None);
}

/// <summary>
/// Orchestrates primary-instance-only, bidirectional, non-destructive data
/// migration between the Direct installer edition (<c>%LOCALAPPDATA%\DeskBox</c>)
/// and the Microsoft Store edition (<c>%USERPROFILE%\.deskbox</c>).
/// Runs strictly AFTER primary single-instance lock acquisition so a secondary
/// launch never freezes a stale snapshot or writes migration sentinels while
/// the other edition is still running.
/// </summary>
internal static partial class ChannelMigrationService
{
    internal const string DirectSyncWatermarkFileName = ".direct-sync-watermark.v1";
    internal const string StoreImportDeclinedMarkerFileName = ".store-import-declined.v1";
    private static readonly TimeSpan NewerSourceSkewTolerance = TimeSpan.FromSeconds(60);

    internal static ChannelMigrationOutcome RunStartupChannelMigration(
        DeskBoxDataPathService dataPaths,
        AppDistributionChannel currentChannel,
        bool isInteractiveLaunch,
        string? cultureName = null,
        Func<string, string, bool>? confirmPrompt = null,
        Func<bool>? otherChannelInstalledProbe = null,
        Func<string, string?>? physicalPathResolver = null,
        Action<string>? log = null,
        Action<string, string>? infoNotice = null,
        int maxSupportedSchemaVersion = SettingsMigrationPipeline.CurrentSchemaVersion)
    {
        if (dataPaths.IsDevelopmentRoot || dataPaths.IsConfiguredCustomRootUnavailable)
        {
            return ChannelMigrationOutcome.None;
        }

        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string storeDurableRoot = currentChannel == AppDistributionChannel.MicrosoftStore
            ? dataPaths.RootPath
            : ChannelCoexistenceService.GetSiblingDataRoot(
                isCurrentMicrosoftStore: false,
                localAppData,
                userProfile);
        string directEffectiveRoot = currentChannel == AppDistributionChannel.MicrosoftStore
            ? ChannelCoexistenceService.GetSiblingDataRoot(
                isCurrentMicrosoftStore: true,
                dataPaths.LegacyLocalAppDataRoot.EndsWith("DeskBox", StringComparison.OrdinalIgnoreCase)
                    ? (Path.GetDirectoryName(dataPaths.LegacyLocalAppDataRoot) ?? localAppData)
                    : localAppData,
                userProfile)
            : dataPaths.RootPath;
        string primarySettingsPath = currentChannel == AppDistributionChannel.MicrosoftStore
            ? Path.Combine(dataPaths.RootPath, "data", "settings.json")
            : Path.Combine(storeDurableRoot, "data", "settings.json");
        string fallbackSettingsPath = currentChannel == AppDistributionChannel.MicrosoftStore
            ? Path.Combine(directEffectiveRoot, "data", "settings.json")
            : Path.Combine(dataPaths.RootPath, "data", "settings.json");

        string? lazyEffectiveCulture = string.IsNullOrWhiteSpace(cultureName) ? null : cultureName;
        string ResolveEffectiveCulture() =>
            lazyEffectiveCulture ??= ResolveMigrationCulture(null, primarySettingsPath, fallbackSettingsPath);
        Func<string, string, bool> prompt = confirmPrompt ??
            ((title, message) => SingleInstanceAndActivationInterop.ShowPreUiConfirmation(
                title,
                message,
                yesNo: true,
                isRtl: CustomWidgetLocaleCatalog.IsRightToLeftCulture(ResolveEffectiveCulture())));
        Action<string, string> notice = infoNotice ??
            ((title, message) => SingleInstanceAndActivationInterop.ShowPreUiConfirmation(
                title,
                message,
                yesNo: false,
                isRtl: CustomWidgetLocaleCatalog.IsRightToLeftCulture(ResolveEffectiveCulture())));
        Func<string, string?> resolveFinalPath = physicalPathResolver ?? TryResolvePhysicalPath;

        return currentChannel == AppDistributionChannel.MicrosoftStore
            ? RunStoreStartupMigration(
                directEffectiveRoot,
                dataPaths.RootPath,
                dataPaths.LegacyRecoveryRoot,
                dataPaths.RecoveryDirectory,
                isInteractiveLaunch,
                lazyEffectiveCulture,
                prompt,
                otherChannelInstalledProbe ?? (() => ChannelCoexistenceService.DetectOtherChannelInstalled(isCurrentMicrosoftStore: true).OtherChannelInstalled),
                resolveFinalPath,
                log,
                notice,
                maxSupportedSchemaVersion,
                dataPaths.LegacyStoreAppDataRoot,
                dataPaths.LegacyStoreRecoveryRoot,
                dataPaths.IsCustomUserDataRoot ? null : GetPackageCache(dataPaths.RootPath, log),
                dataPaths.IsCustomUserDataRoot)
            : RunDirectStartupImportFromStore(
                dataPaths.RootPath,
                storeDurableRoot,
                isInteractiveLaunch,
                lazyEffectiveCulture,
                prompt,
                otherChannelInstalledProbe ?? (() => ChannelCoexistenceService.DetectOtherChannelInstalled(isCurrentMicrosoftStore: false).OtherChannelInstalled),
                log,
                notice,
                maxSupportedSchemaVersion);
    }

    private static string? ResolveStoreLocalCache()
    {
#if DESKBOX_STORE
        if (AppDistributionService.Current.IsStorePackageIdentity)
        {
            // The virtual %LocalAppData% view can merge the Direct and Store
            // profiles. Look at the package's own cache first.
            try
            {
                return Path.Combine(Windows.Storage.ApplicationData.Current.LocalCacheFolder.Path, "Local");
            }
            catch (System.Runtime.InteropServices.COMException ex)
            {
                // The virtual view alone cannot establish which profile owns this data.
                throw new IOException("Package cache unavailable.", ex) { Data = { ["StoreEntry"] = "LocalCache" } };
            }
        }
#endif
        return null;
    }

    internal static ChannelMigrationOutcome RunStoreStartupMigration(
        string directOrLegacyRoot,
        string storeDurableRoot,
        string legacyRecoveryRoot,
        string storeRecoveryRoot,
        bool isInteractiveLaunch,
        string? cultureName,
        Func<string, string, bool> confirmPrompt,
        Func<bool> otherChannelInstalledProbe,
        Func<string, string?> resolveFinalPath,
        Action<string>? log = null,
        Action<string, string>? infoNotice = null,
        int maxSupportedSchemaVersion = SettingsMigrationPipeline.CurrentSchemaVersion,
        string? legacyStoreAppDataRoot = null,
        string? legacyStoreRecoveryRoot = null,
        string? packageLocalCache = null,
        bool customProfile = false)
    {
        CheckProfileRoot(storeDurableRoot);
        StoreProfileUpgrade.RecoverInterruptedSwap(storeDurableRoot, customProfile ? null : legacyStoreAppDataRoot);
        // A relocated profile has already been selected. Only a confirmed
        // import from a newer Direct installation may replace it.
        if (customProfile && !StoreProfileUpgrade.HasProfileFiles(Path.Combine(storeDurableRoot, "data")))
            throw new InvalidDataException("Configured Store profile is missing.");
        bool ApproveRecovery(StoreRecoveryOffer offer)
        {
            string culture = cultureName ?? CultureInfo.CurrentUICulture.Name;
            return confirmPrompt(
                LocalizationService.TranslateForCulture(culture, "Settings.Recovery.OfferTitle"),
                LocalizationService.FormatForCulture(culture, "Store.Upgrade.Restore",
                    offer.Documents, offer.Created.LocalDateTime, offer.WidgetCount));
        }

        string? cacheAlias = packageLocalCache == null ? null : Path.Combine(packageLocalCache, "DeskBox");
        string? cacheLocal = null;
        if (!customProfile && packageLocalCache != null)
        {
            try
            {
                cacheLocal = ResolvePackageLocal(packageLocalCache, log);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // A bad archive must not strand an already selected profile or
                // an in-progress import from another source.
                var owner = StoreProfileUpgrade.ResolvePendingSource(storeDurableRoot, legacyStoreAppDataRoot,
                    cacheAlias, directOrLegacyRoot);
                if (!StoreProfileUpgrade.HasSelectedProfile(storeDurableRoot) &&
                    owner is not (StoreProfileUpgrade.PendingSource.Direct or StoreProfileUpgrade.PendingSource.Store) &&
                    (legacyStoreAppDataRoot == null || !StoreProfileUpgrade.HasProfileFiles(Path.Combine(legacyStoreAppDataRoot, "data"))))
                    throw;
                log?.Invoke($"[StoreMigration] Optional package cache deferred: {ex.Message}");
            }
        }
        string? physicalCache = cacheLocal == null ? null : Path.Combine(cacheLocal, "DeskBox");
        string logicalData = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "DeskBox", "data");
        var pending = customProfile ? StoreProfileUpgrade.PendingSource.None :
            StoreProfileUpgrade.ResolvePendingSource(storeDurableRoot, legacyStoreAppDataRoot, physicalCache, directOrLegacyRoot, cacheAlias);
        bool migratedFromLegacyStoreSubfolder = false;
        if (!customProfile && !string.IsNullOrWhiteSpace(legacyStoreAppDataRoot) &&
            pending is StoreProfileUpgrade.PendingSource.None or StoreProfileUpgrade.PendingSource.Store)
        {
            migratedFromLegacyStoreSubfolder = StoreProfileUpgrade.Import(
                legacyStoreAppDataRoot,
                legacyStoreRecoveryRoot,
                storeDurableRoot,
                storeRecoveryRoot, split: true,
                approveRecovery: isInteractiveLaunch ? ApproveRecovery : null);
            if (migratedFromLegacyStoreSubfolder)
            {
                log?.Invoke("[ChannelMigration] Migrated legacy Store DeskBox\\.appdata profile into standalone .deskbox root.");
            }
        }

        if (!customProfile && physicalCache != null && cacheLocal != null && pending != StoreProfileUpgrade.PendingSource.Direct)
        {
            if (!string.IsNullOrWhiteSpace(legacyStoreAppDataRoot))
                StoreProfileUpgrade.RepairInterruptedAttachments(legacyStoreAppDataRoot, physicalCache,
                    storeDurableRoot, storeRecoveryRoot, logicalData, cacheAlias);
            bool adoptedCache = StoreProfileUpgrade.Import(physicalCache,
                Path.Combine(cacheLocal, "DeskBox-Recovery"), storeDurableRoot, storeRecoveryRoot,
                split: false, logicalData: logicalData,
                approveRecovery: isInteractiveLaunch ? ApproveRecovery : null, sourceAlias: cacheAlias);
            if (adoptedCache)
                return new ChannelMigrationOutcome(ChannelMigrationOutcomeKind.MigratedFromLegacyStoreLocalCache);
        }

        string legacyDataDir = Path.Combine(directOrLegacyRoot, "data");
        string storeDataDir = Path.Combine(storeDurableRoot, "data");
        string legacySettingsPath = Path.Combine(legacyDataDir, "settings.json");
        string storeSettingsPath = Path.Combine(storeDataDir, "settings.json");
        string inProgressMarker = Path.Combine(storeDurableRoot, StoreUserAssetMigrationFileOps.MigrationInProgressMarkerFileName);

        bool legacySettingsExists = File.Exists(legacySettingsPath);
        bool storeSettingsExists = File.Exists(storeSettingsPath);
        // Probe settings.json itself (not legacyDataDir): under Win10 MSIX bindflt
        // merge semantics, an empty LocalCache\Local\DeskBox\data directory resolves
        // to LocalCache even when settings.json falls through to Direct's real
        // %LOCALAPPDATA%\DeskBox\data\settings.json.
        bool sourceIsLegacyLocalCache = legacySettingsExists && IsLegacyStoreLocalCachePath(legacySettingsPath, resolveFinalPath);

        // A Store upgrade takes precedence over importing a co-installed
        // Direct profile. Never silently replace settings during that boot.
        if (migratedFromLegacyStoreSubfolder)
            return new ChannelMigrationOutcome(ChannelMigrationOutcomeKind.MigratedFromLegacyStoreAppData);

        // A surviving layout, attachment store or settings backup belongs to
        // this channel. Let the normal loaders recover it before considering Direct.
        if (!storeSettingsExists && StoreProfileUpgrade.HasSelectedProfile(storeDurableRoot) &&
            (customProfile || !File.Exists(inProgressMarker)))
            return ChannelMigrationOutcome.None;

        if (!customProfile && (!storeSettingsExists || File.Exists(inProgressMarker)))
        {
            if (legacySettingsExists &&
                !sourceIsLegacyLocalCache &&
                TryReadSettingsSchemaVersion(legacySettingsPath) is int initialDirectSchema &&
                initialDirectSchema > maxSupportedSchemaVersion)
            {
                log?.Invoke(
                    $"[ChannelMigration] Skipped Direct-to-Store initial migration: source schemaVersion={initialDirectSchema} " +
                    $"exceeds supported ceiling {maxSupportedSchemaVersion}.");
                bool notified = false;
                if (isInteractiveLaunch && infoNotice is not null)
                {
                    string noticeCulture = ResolveMigrationCulture(cultureName, storeSettingsPath, legacySettingsPath);
                    NotifyNewerSchemaSkipped(noticeCulture, AppDistributionChannel.Direct, infoNotice);
                    notified = true;
                }

                return new ChannelMigrationOutcome(
                    ChannelMigrationOutcomeKind.SkippedNewerSchema,
                    OtherChannelInstalled: otherChannelInstalledProbe(),
                    NotifiedPreUi: notified);
            }

            StoreUserAssetMigrationFileOps.EnsureStoreDurableRootInitialized(
                directOrLegacyRoot,
                storeDurableRoot,
                legacyRecoveryRoot,
                storeRecoveryRoot);

            if (!legacySettingsExists || !File.Exists(storeSettingsPath))
            {
                return ChannelMigrationOutcome.None;
            }

            DateTime? directStamp = TryGetProfileLastWriteUtc(legacyDataDir);
            if (directStamp is not null && !sourceIsLegacyLocalCache)
            {
                WriteDirectWatermarkUtc(storeDurableRoot, directStamp.Value);
            }

            if (sourceIsLegacyLocalCache)
            {
                log?.Invoke("[ChannelMigration] Migrated legacy Store LocalCache profile into durable .deskbox root.");
                return new ChannelMigrationOutcome(ChannelMigrationOutcomeKind.MigratedFromLegacyStoreLocalCache);
            }

            bool directStillInstalled = otherChannelInstalledProbe();
            log?.Invoke($"[ChannelMigration] Migrated Direct profile into Store .deskbox root (directInstalled={directStillInstalled}).");
            return new ChannelMigrationOutcome(
                ChannelMigrationOutcomeKind.MigratedFromDirectToStoreInitial,
                OtherChannelInstalled: directStillInstalled);
        }

        // Durable Store profile already exists: check if an unvirtualized Direct
        // profile was modified more recently than both the Store profile and our
        // last import/dismiss watermark.
        if (!legacySettingsExists || sourceIsLegacyLocalCache)
        {
            // Preserve old LocalCache snapshots even if another Store profile
            // is already active. Never retire an unverified or mixed VFS tree.
            if (!customProfile && sourceIsLegacyLocalCache && packageLocalCache is null)
                StoreProfileUpgrade.Import(directOrLegacyRoot, legacyRecoveryRoot,
                    storeDurableRoot, storeRecoveryRoot, split: false);
            return ChannelMigrationOutcome.None;
        }

        DateTime? latestDirectUtc = TryGetProfileLastWriteUtc(legacyDataDir);
        DateTime? latestStoreUtc = TryGetProfileLastWriteUtc(storeDataDir);
        if (latestDirectUtc is null || latestStoreUtc is null)
        {
            return ChannelMigrationOutcome.None;
        }

        DateTime? watermarkUtc = ReadDirectWatermarkUtc(storeDurableRoot);
        DateTime baselineUtc = watermarkUtc is not null && watermarkUtc.Value > latestStoreUtc.Value
            ? watermarkUtc.Value
            : latestStoreUtc.Value;

        if (latestDirectUtc.Value <= baselineUtc + NewerSourceSkewTolerance)
        {
            return ChannelMigrationOutcome.None;
        }

        if (TryReadSettingsSchemaVersion(legacySettingsPath) is int newerDirectSchema &&
            newerDirectSchema > maxSupportedSchemaVersion)
        {
            log?.Invoke(
                $"[ChannelMigration] Skipped Direct-to-Store re-import: source schemaVersion={newerDirectSchema} " +
                $"exceeds supported ceiling {maxSupportedSchemaVersion}.");
            return new ChannelMigrationOutcome(
                ChannelMigrationOutcomeKind.SkippedNewerSchema,
                OtherChannelInstalled: otherChannelInstalledProbe(),
                NotifiedPreUi: false);
        }

        if (!isInteractiveLaunch)
        {
            log?.Invoke("[ChannelMigration] Direct profile is newer than Store profile; deferring re-import prompt until interactive launch.");
            return ChannelMigrationOutcome.None;
        }

        string effectiveCulture = ResolveMigrationCulture(cultureName, storeSettingsPath, legacySettingsPath);
        string formattedTime = latestDirectUtc.Value.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
        string title = LocalizationService.TranslateForCulture(effectiveCulture, "ChannelCoexistence.DirectNewerPrompt.Title");
        string bodyTemplate = LocalizationService.TranslateForCulture(effectiveCulture, "ChannelCoexistence.DirectNewerPrompt.Body");
        string body = string.Format(CultureInfo.CurrentCulture, bodyTemplate, formattedTime);

        if (!confirmPrompt(title, body))
        {
            WriteDirectWatermarkUtc(storeDurableRoot, latestDirectUtc.Value);
            log?.Invoke("[ChannelMigration] User declined re-importing newer Direct profile into Store.");
            return new ChannelMigrationOutcome(
                ChannelMigrationOutcomeKind.DeclinedByUser,
                OtherChannelInstalled: otherChannelInstalledProbe());
        }

        string backupDir = Path.Combine(storeRecoveryRoot, $"pre-channel-migration-{Guid.NewGuid():N}");
        StoreProfileUpgrade.CopyTree(storeDataDir, backupDir, keepBoth: false);
        StoreProfileUpgrade.Import(directOrLegacyRoot, legacyRecoveryRoot, storeDurableRoot,
            storeRecoveryRoot, split: false, replace: true);
        WriteDirectWatermarkUtc(storeDurableRoot, latestDirectUtc.Value);
        log?.Invoke($"[ChannelMigration] Imported newer Direct profile. Prior profile: {backupDir}");
        return new ChannelMigrationOutcome(
            ChannelMigrationOutcomeKind.MigratedFromDirectToStoreNewer,
            OtherChannelInstalled: otherChannelInstalledProbe(),
            BackupDirectory: backupDir);
    }

    internal const string StoreImportDeferredMarkerFileName = ".store-import-deferred.v1";

    internal static ChannelMigrationOutcome RunDirectStartupImportFromStore(
        string directRoot,
        string storeDurableRoot,
        bool isInteractiveLaunch,
        string? cultureName,
        Func<string, string, bool> confirmPrompt,
        Func<bool> otherChannelInstalledProbe,
        Action<string>? log = null,
        Action<string, string>? infoNotice = null,
        int maxSupportedSchemaVersion = SettingsMigrationPipeline.CurrentSchemaVersion)
    {
        if (string.IsNullOrWhiteSpace(directRoot) || string.IsNullOrWhiteSpace(storeDurableRoot))
        {
            return ChannelMigrationOutcome.None;
        }

        string directDataDir = Path.Combine(directRoot, "data");
        string storeDataDir = Path.Combine(storeDurableRoot, "data");
        string directSettingsPath = Path.Combine(directDataDir, "settings.json");
        string storeSettingsPath = Path.Combine(storeDataDir, "settings.json");
        string declinedMarker = Path.Combine(directRoot, StoreImportDeclinedMarkerFileName);
        string deferredMarker = Path.Combine(directRoot, StoreImportDeferredMarkerFileName);
        bool hadDeferredPrompt = File.Exists(deferredMarker);

        if ((File.Exists(directSettingsPath) && !hadDeferredPrompt) ||
            !File.Exists(storeSettingsPath) ||
            File.Exists(declinedMarker))
        {
            return ChannelMigrationOutcome.None;
        }

        if (TryReadSettingsSchemaVersion(storeSettingsPath) is int storeSchema &&
            storeSchema > maxSupportedSchemaVersion)
        {
            log?.Invoke(
                $"[ChannelMigration] Skipped Store-to-Direct import: source schemaVersion={storeSchema} " +
                $"exceeds supported ceiling {maxSupportedSchemaVersion}.");
            bool notified = false;
            if (isInteractiveLaunch && infoNotice is not null)
            {
                string noticeCulture = ResolveMigrationCulture(cultureName, storeSettingsPath, directSettingsPath);
                NotifyNewerSchemaSkipped(noticeCulture, AppDistributionChannel.MicrosoftStore, infoNotice);
                notified = true;
                StoreUserAssetMigrationFileOps.TryDeleteFileQuietly(deferredMarker);
            }

            return new ChannelMigrationOutcome(
                ChannelMigrationOutcomeKind.SkippedNewerSchema,
                OtherChannelInstalled: otherChannelInstalledProbe(),
                NotifiedPreUi: notified);
        }

        if (!isInteractiveLaunch)
        {
            try
            {
                Directory.CreateDirectory(directRoot);
                File.WriteAllText(deferredMarker, "v1\n", Encoding.UTF8);
            }
            catch
            {
            }

            log?.Invoke("[ChannelMigration] Store profile detected on empty Direct launch; deferring import prompt until interactive launch.");
            return ChannelMigrationOutcome.None;
        }

        string effectiveCulture = ResolveMigrationCulture(cultureName, storeSettingsPath, directSettingsPath);
        string title = LocalizationService.TranslateForCulture(effectiveCulture, "ChannelCoexistence.StoreImportPrompt.Title");
        string body = LocalizationService.TranslateForCulture(effectiveCulture, "ChannelCoexistence.StoreImportPrompt.Body");
        if (!confirmPrompt(title, body))
        {
            try
            {
                Directory.CreateDirectory(directRoot);
                File.WriteAllText(declinedMarker, "v1\n", Encoding.UTF8);
                StoreUserAssetMigrationFileOps.TryDeleteFileQuietly(deferredMarker);
            }
            catch
            {
            }

            log?.Invoke("[ChannelMigration] User declined importing Store profile into Direct edition.");
            return new ChannelMigrationOutcome(
                ChannelMigrationOutcomeKind.DeclinedByUser,
                OtherChannelInstalled: otherChannelInstalledProbe());
        }

        bool copiedCleanly = StoreUserAssetMigrationFileOps.CopyDirectoryNonDestructive(
            storeDataDir,
            directDataDir,
            overwriteExisting: hadDeferredPrompt);
        StoreUserAssetMigrationFileOps.RebaseMigratedJsonStorePaths(storeDataDir, directDataDir);
        StoreUserAssetMigrationFileOps.TryDeleteFileQuietly(deferredMarker);

        log?.Invoke($"[ChannelMigration] Imported Store profile into Direct edition (clean={copiedCleanly}).");
        return new ChannelMigrationOutcome(
            ChannelMigrationOutcomeKind.ImportedFromStoreToDirect,
            OtherChannelInstalled: otherChannelInstalledProbe());
    }

    internal static int? TryReadSettingsSchemaVersion(string settingsPath)
    {
        if (string.IsNullOrWhiteSpace(settingsPath) || !File.Exists(settingsPath))
        {
            return null;
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(settingsPath, Encoding.UTF8));
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            if ((root.TryGetProperty("schemaVersion", out JsonElement el) ||
                 root.TryGetProperty("SchemaVersion", out el)) &&
                el.ValueKind == JsonValueKind.Number &&
                el.TryGetInt32(out int version))
            {
                return version;
            }
        }
        catch
        {
        }

        return null;
    }

    private static string ResolveCultureOrDefault(string? cultureName) =>
        string.IsNullOrWhiteSpace(cultureName)
            ? LocalizationService.ResolvePersistedOrAmbientCultureName()
            : cultureName;

    private static string ResolveMigrationCulture(
        string? explicitCulture,
        string primarySettingsPath,
        string fallbackSettingsPath)
    {
        if (!string.IsNullOrWhiteSpace(explicitCulture))
        {
            return explicitCulture;
        }

        return LocalizationService.TryReadPersistedCultureNameFromFile(primarySettingsPath)
               ?? LocalizationService.TryReadPersistedCultureNameFromFile(fallbackSettingsPath)
               ?? LocalizationService.ResolvePersistedOrAmbientCultureName();
    }

    private static void RemoveStaleSplitStoreFilesWhenSourcePredatesSplit(
        string sourceDataDir,
        string targetDataDir)
    {
        // When importing an older profile that predates widget-layout.json or
        // desktop-organization-history.json, remove any stale split files in the
        // destination so they do not shadow the imported settings.json keys.
        foreach (string splitFileName in new[] { "widget-layout.json", "desktop-organization-history.json" })
        {
            string sourcePath = Path.Combine(sourceDataDir, splitFileName);
            if (!File.Exists(sourcePath))
            {
                string staleTargetPath = Path.Combine(targetDataDir, splitFileName);
                StoreUserAssetMigrationFileOps.TryDeleteFileQuietly(staleTargetPath);
                StoreUserAssetMigrationFileOps.TryDeleteFileQuietly(staleTargetPath + ".bak");
            }
        }
    }

    private static void NotifyNewerSchemaSkipped(
        string? cultureName,
        AppDistributionChannel sourceChannel,
        Action<string, string> infoNotice)
    {
        string effectiveCulture = ResolveCultureOrDefault(cultureName);
        string sourceLabel = LocalizationService.TranslateForCulture(
            effectiveCulture,
            sourceChannel == AppDistributionChannel.MicrosoftStore
                ? "ChannelCoexistence.ChannelName.Store"
                : "ChannelCoexistence.ChannelName.Direct");
        string title = LocalizationService.TranslateForCulture(effectiveCulture, "ChannelCoexistence.NewerSchemaSkipped.Title");
        string bodyTemplate = LocalizationService.TranslateForCulture(effectiveCulture, "ChannelCoexistence.NewerSchemaSkipped.Body");
        string body = string.Format(CultureInfo.CurrentCulture, bodyTemplate, sourceLabel);
        infoNotice(title, body);
    }

    internal static bool IsLegacyStoreLocalCachePath(string directoryPath, Func<string, string?> resolveFinalPath)
    {
        string? finalPath = resolveFinalPath(directoryPath);
        if (string.IsNullOrWhiteSpace(finalPath))
        {
            return false;
        }

        return finalPath.Contains(@"\LocalCache\", StringComparison.OrdinalIgnoreCase) &&
               finalPath.Contains(@"\Packages\", StringComparison.OrdinalIgnoreCase);
    }

    private static string? TryResolvePhysicalPath(string path) =>
        Win32Helper.TryGetFinalPath(path, out string physical) && !string.IsNullOrWhiteSpace(physical)
            ? physical
            : null;

    private static DateTime? TryGetProfileLastWriteUtc(string dataDir)
    {
        DateTime? latest = null;
        foreach (string fileName in new[] { "settings.json", "widget-layout.json" })
        {
            string filePath = Path.Combine(dataDir, fileName);
            try
            {
                if (File.Exists(filePath))
                {
                    DateTime utc = File.GetLastWriteTimeUtc(filePath);
                    if (latest is null || utc > latest.Value)
                    {
                        latest = utc;
                    }
                }
            }
            catch
            {
            }
        }

        return latest;
    }

    private static DateTime? ReadDirectWatermarkUtc(string storeDurableRoot)
    {
        string markerPath = Path.Combine(storeDurableRoot, DirectSyncWatermarkFileName);
        try
        {
            if (File.Exists(markerPath) &&
                long.TryParse(File.ReadAllText(markerPath, Encoding.UTF8).Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long ticks) &&
                ticks > 0)
            {
                return new DateTime(ticks, DateTimeKind.Utc);
            }
        }
        catch
        {
        }

        return null;
    }

    private static void WriteDirectWatermarkUtc(string storeDurableRoot, DateTime utcStamp)
    {
        string markerPath = Path.Combine(storeDurableRoot, DirectSyncWatermarkFileName);
        try
        {
            Directory.CreateDirectory(storeDurableRoot);
            File.WriteAllText(markerPath, utcStamp.ToUniversalTime().Ticks.ToString(CultureInfo.InvariantCulture), Encoding.UTF8);
        }
        catch
        {
        }
    }
}
