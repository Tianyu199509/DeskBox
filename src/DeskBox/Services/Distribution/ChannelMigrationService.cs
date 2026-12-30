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
    bool NotifiedPreUi = false,
    bool RequiresSource = false,
    ProfileTransferReceipt? Pending = null)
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
        int maxSupportedSchemaVersion = SettingsMigrationPipeline.CurrentSchemaVersion,
        Func<string?>? packageCacheProvider = null,
        StoreMigrationPlan? expectedPlan = null,
        bool awaitActivation = false, DirectSwitchPlan? directSource = null)
    {
        if (dataPaths.IsDevelopmentRoot || dataPaths.IsConfiguredCustomRootUnavailable)
        {
            return ChannelMigrationOutcome.None;
        }

        if (!ReleaseChannels.Get(currentChannel).MayOwnDesktop) throw new NotSupportedException();
        var registry = ChannelRegistry.ForUser(dataPaths.UserProfilePath);
        var state = awaitActivation ? registry.Read() : null;
        bool review = isInteractiveLaunch && state?.ReviewOnLaunch == ReleaseChannels.Get(currentChannel).Name;
        string storeDurableRoot = dataPaths.RootPath;
        if (currentChannel == AppDistributionChannel.Direct)
        {
            try
            {
                storeDurableRoot = ResolveStore(dataPaths);
                directSource?.Verify(storeDurableRoot, dataPaths.RootPath);
            }
            catch (Exception ex) when (!review && directSource == null &&
                (ex is IOException or UnauthorizedAccessException or InvalidDataException) &&
                StoreProfileUpgrade.HasProfileFiles(dataPaths.DataDirectory))
            {
                log?.Invoke($"[ChannelMigration] Optional Store comparison deferred: {ex.Message}");
                return ChannelMigrationOutcome.None;
            }
        }
        string directEffectiveRoot = currentChannel == AppDistributionChannel.MicrosoftStore
            ? dataPaths.LegacyLocalAppDataRoot
            : dataPaths.RootPath;
        // Routine starts of an already active edition do not re-hash the
        // other installation. Compare on actual switches and explicit retry.
        if (awaitActivation && !review && expectedPlan is null && directSource is null &&
            ProfileDocuments.Stamp(dataPaths.RootPath) is { WaitingFor: null, Build: not null } &&
            state?.Active == ReleaseChannels.Get(currentChannel).Name &&
            StoreProfileUpgrade.HasProfileFiles(dataPaths.DataDirectory) &&
            !StoreProfileUpgrade.NeedsLegacyFill(dataPaths.RootPath) &&
            !StoreProfileUpgrade.NeedsLegacyFill(dataPaths.RootPath, split: true) &&
            !StoreProfileUpgrade.HasPendingSplit(dataPaths.RootPath) &&
            !StoreProfileUpgrade.HasPendingCache(dataPaths.RootPath) &&
            StoreProfileUpgrade.InspectSwap(dataPaths.RootPath, dataPaths.LegacyStoreAppDataRoot) == null)
            return ChannelMigrationOutcome.None;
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
                isRtl: CustomWidgetLocaleCatalog.IsRightToLeftCulture(ResolveEffectiveCulture()), defaultNo: true));
        Action<string, string> notice = infoNotice ??
            ((title, message) => SingleInstanceAndActivationInterop.ShowPreUiConfirmation(
                title,
                message,
                yesNo: false,
                isRtl: CustomWidgetLocaleCatalog.IsRightToLeftCulture(ResolveEffectiveCulture())));
        Func<string, string?> resolveFinalPath = physicalPathResolver ?? TryResolvePhysicalPath;

        var result = currentChannel == AppDistributionChannel.MicrosoftStore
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
                customProfile: dataPaths.IsCustomUserDataRoot,
                directProvider: () => ResolveDirect(dataPaths),
                cacheProvider: packageCacheProvider ?? ResolveStoreLocalCache,
                expectedPlan: expectedPlan, awaitActivation: awaitActivation, review: review, lastActive: state?.Active)
            : RunDirectStartupImportFromStore(
                dataPaths.RootPath,
                storeDurableRoot,
                isInteractiveLaunch,
                lazyEffectiveCulture,
                prompt,
                otherChannelInstalledProbe ?? (() => ChannelCoexistenceService.DetectOtherChannelInstalled(isCurrentMicrosoftStore: false).OtherChannelInstalled),
                log,
                notice,
                maxSupportedSchemaVersion, awaitActivation, review, StoreRecovery(dataPaths, storeDurableRoot));
        if (review && result.Kind == ChannelMigrationOutcomeKind.None && !result.RequiresSource)
            registry.FinishReview(currentChannel);
        return result;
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
        bool customProfile = false,
        Func<string>? directProvider = null,
        Func<string?>? cacheProvider = null,
        StoreMigrationPlan? expectedPlan = null,
        bool awaitActivation = false, bool review = false, string? lastActive = null)
    {
        StoreProfileUpgrade.RecoverTransfer(storeDurableRoot);
        ProfileCompatibility.RequireSupported(Path.Combine(storeDurableRoot, "data"), maxSupportedSchemaVersion);
        var plan = PlanStoreMigration(directOrLegacyRoot, directProvider, storeDurableRoot, legacyStoreAppDataRoot,
            customProfile, cacheProvider ?? (() => packageLocalCache), legacyRecoveryRoot, legacyStoreRecoveryRoot,
            preflight: false, log);
        plan.Revalidate(expectedPlan);
        if (expectedPlan is { Existing: true, Owner: StoreProfileUpgrade.PendingSource.None, Comparison: null })
            plan = plan with { Direct = null }; // an unavailable optional source was never checked
        StoreProfileUpgrade.RecoverInterruptedSwap(storeDurableRoot, customProfile ? null : legacyStoreAppDataRoot);

        bool ApproveRecovery(StoreRecoveryOffer offer) => ConfirmRecovery(offer, cultureName, confirmPrompt);

        var pending = plan.Pending;
        string? cacheLocal = plan.CacheLocal;
        string? physicalCache = plan.CacheRoot;
        string? cacheAlias = plan.CacheAlias;
        string logicalData = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "DeskBox", "data");
        bool migratedFromLegacyStoreSubfolder = false;
        if (!customProfile && !string.IsNullOrWhiteSpace(legacyStoreAppDataRoot) &&
            pending is StoreProfileUpgrade.PendingSource.None or StoreProfileUpgrade.PendingSource.Store)
        {
            migratedFromLegacyStoreSubfolder = StoreProfileUpgrade.Import(
                legacyStoreAppDataRoot,
                legacyStoreRecoveryRoot,
                storeDurableRoot,
                storeRecoveryRoot, split: true,
                approveRecovery: isInteractiveLaunch ? ApproveRecovery : null,
                archiveOnly: plan.Owner != StoreProfileUpgrade.PendingSource.Store);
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
                approveRecovery: isInteractiveLaunch ? ApproveRecovery : null, sourceAlias: cacheAlias,
                archiveOnly: plan.Owner != StoreProfileUpgrade.PendingSource.Cache);
            if (adoptedCache)
                return new ChannelMigrationOutcome(ChannelMigrationOutcomeKind.MigratedFromLegacyStoreLocalCache);
        }

        // A Store upgrade takes precedence over importing a co-installed Direct profile.
        if (migratedFromLegacyStoreSubfolder)
            return new ChannelMigrationOutcome(ChannelMigrationOutcomeKind.MigratedFromLegacyStoreAppData);
        if (plan.Direct == null || plan.Owner is StoreProfileUpgrade.PendingSource.Store or StoreProfileUpgrade.PendingSource.Cache)
            return ChannelMigrationOutcome.None;
        // A previously selected Store profile and its legacy receipts take
        // priority over discovery of a co-installed edition. A missing data
        // tree goes through wipe recovery, never a fallback import.
        string storeData = Path.Combine(storeDurableRoot, "data");
        bool explicitSwitch = review || expectedPlan != null || (awaitActivation &&
            lastActive == ReleaseChannels.Get(AppDistributionChannel.Direct).Name);
        if (plan.Existing && !StoreProfileUpgrade.NeedsLegacyFill(storeDurableRoot) &&
            (StoreProfileUpgrade.PreferredSettingsFile(storeData) == null ||
             (!explicitSwitch && (plan.CacheAlias != null && plan.CacheLocal == null ||
               StoreProfileUpgrade.HasSelectionReceipt(storeDurableRoot) &&
               ProfileDocuments.Stamp(storeDurableRoot)?.WaitingFor == null))))
            return ChannelMigrationOutcome.None;
        directOrLegacyRoot = plan.Direct;
        string legacyDataDir = Path.Combine(directOrLegacyRoot, "data");
        string legacySettingsPath = Path.Combine(legacyDataDir, "settings.json");
        bool sourceIsLegacyLocalCache = File.Exists(legacySettingsPath) &&
            IsLegacyStoreLocalCachePath(legacySettingsPath, resolveFinalPath);
        if (!customProfile && (sourceIsLegacyLocalCache || plan.Pending == StoreProfileUpgrade.PendingSource.Direct ||
            StoreProfileUpgrade.NeedsLegacyFill(storeDurableRoot)))
        {
            ProfileCompatibility.RequireSupported(legacyDataDir, maxSupportedSchemaVersion);
            bool adopted = StoreProfileUpgrade.Import(directOrLegacyRoot, legacyRecoveryRoot,
                storeDurableRoot, storeRecoveryRoot, split: false,
                approveRecovery: isInteractiveLaunch ? ApproveRecovery : null);
            return !adopted ? ChannelMigrationOutcome.None :
                new(sourceIsLegacyLocalCache ? ChannelMigrationOutcomeKind.MigratedFromLegacyStoreLocalCache :
                    ChannelMigrationOutcomeKind.MigratedFromDirectToStoreInitial);
        }
        if (!StoreProfileUpgrade.HasProfileFiles(legacyDataDir))
        {
            if (!plan.Existing && ProfileDocuments.Stamp(storeDurableRoot)?.WaitingFor != null)
                throw StoreProfileUpgrade.MissingSource(offline: true);
            if (!customProfile && !plan.Existing)
                StoreProfileUpgrade.Import(directOrLegacyRoot, legacyRecoveryRoot,
                    storeDurableRoot, storeRecoveryRoot, split: false, archiveOnly: true);
            return ChannelMigrationOutcome.None;
        }
        return Exchange(directOrLegacyRoot, storeDurableRoot, AppDistributionChannel.Direct,
            isInteractiveLaunch, cultureName, confirmPrompt, otherChannelInstalledProbe, log, infoNotice,
            maxSupportedSchemaVersion, awaitActivation, legacyRecoveryRoot, isInteractiveLaunch ? ApproveRecovery : null, review);
    }

    internal const string StoreImportDeferredMarkerFileName = ".store-import-deferred.v1";

    private static bool ConfirmRecovery(StoreRecoveryOffer offer, string? cultureName, Func<string, string, bool> prompt)
    {
        string culture = cultureName ?? CultureInfo.CurrentUICulture.Name;
        return prompt(LocalizationService.TranslateForCulture(culture, "Settings.Recovery.OfferTitle"),
            LocalizationService.FormatForCulture(culture, "Store.Upgrade.Restore",
                offer.Documents, offer.Created.LocalDateTime, offer.WidgetCount));
    }

    internal static ChannelMigrationOutcome RunDirectStartupImportFromStore(
        string directRoot,
        string storeDurableRoot,
        bool isInteractiveLaunch,
        string? cultureName,
        Func<string, string, bool> confirmPrompt,
        Func<bool> otherChannelInstalledProbe,
        Action<string>? log = null,
        Action<string, string>? infoNotice = null,
        int maxSupportedSchemaVersion = SettingsMigrationPipeline.CurrentSchemaVersion,
        bool awaitActivation = false, bool review = false, string? sourceRecovery = null) =>
        Exchange(storeDurableRoot, directRoot, AppDistributionChannel.MicrosoftStore,
            isInteractiveLaunch, cultureName, confirmPrompt, otherChannelInstalledProbe, log,
            infoNotice, maxSupportedSchemaVersion, awaitActivation, sourceRecovery,
            isInteractiveLaunch ? offer => ConfirmRecovery(offer, cultureName, confirmPrompt) : null, review);

    internal static void AcceptIndependentProfile(string root)
    {
        var state = ProfileDocuments.Stamp(root);
        if (state?.WaitingFor == null || StoreProfileUpgrade.HasProfileFiles(Path.Combine(root, "data")))
            throw new IOException("The destination changed before the independent profile was confirmed.");
        ProfileDocuments.Save(root, state with { IndependentOf = state.WaitingFor, WaitingFor = null });
    }

    internal static ChannelMigrationOutcome Exchange(
        string source, string target, AppDistributionChannel from, bool interactive, string? cultureName,
        Func<string, string, bool> prompt, Func<bool> installed, Action<string>? log,
        Action<string, string>? notice, int maxSchema, bool awaitActivation,
        string? sourceRecovery = null, Func<StoreRecoveryOffer, bool>? approveRecovery = null, bool review = false)
    {
        if (!ReleaseChannels.Get(from).MayOwnDesktop)
            throw new NotSupportedException("The source channel has no active platform adapter.");
        if (string.IsNullOrWhiteSpace(source) || string.IsNullOrWhiteSpace(target))
            return ChannelMigrationOutcome.None;

        string data = Path.Combine(target, "data");
        string input = Path.Combine(source, "data");
        StoreProfileUpgrade.RecoverTransfer(target);
        ProfileCompatibility.RequireSupported(data, maxSchema);
        bool existing = StoreProfileUpgrade.HasProfileFiles(data);
        var prior = ProfileDocuments.Stamp(target);
        bool waiting = prior?.WaitingFor != null;
        if (!review && prior?.IndependentOf is { } separate && ManagedPath.Same(source, separate))
            return ChannelMigrationOutcome.None;
        bool fromStore = from == AppDistributionChannel.MicrosoftStore;
        string deferred = Path.Combine(target, StoreImportDeferredMarkerFileName);
        string declined = Path.Combine(target, StoreImportDeclinedMarkerFileName);
        if (ManagedPath.Same(StoreMigrationPaths.Physical(source), StoreMigrationPaths.Physical(target)))
            return ChannelMigrationOutcome.None;
        if (!StoreProfileUpgrade.HasProfileFiles(input))
        {
            if (waiting && !existing) throw StoreProfileUpgrade.MissingSource(offline: true);
            return ChannelMigrationOutcome.None;
        }
        ProfileSession.ValidateOwner(source);
        ProfileSession.ValidateOwner(target);
        if (prior is { Build: not null, WaitingFor: null } && !existing)
            return ChannelMigrationOutcome.None; // offer the target's own wipe recovery first
        if (!review && fromStore && File.Exists(declined) && !waiting && prior?.DeclinedDigest == null)
            return ChannelMigrationOutcome.None;

        string Culture() => ResolveMigrationCulture(cultureName, Path.Combine(data, "settings.json"),
            Path.Combine(input, "settings.json"));
        try
        {
            ProfileCompatibility.RequireSupported(input, maxSchema);
        }
        catch (ProfileVersionException ex)
        {
            // A placeholder settings file would hide the offer forever. Save
            // only a retry marker outside the data directory.
            ProfileDocuments.Save(target, (prior ?? new ProfileRevision()) with { WaitingFor = source });
            log?.Invoke($"[ChannelMigration] Waiting for compatible reader: {ex.Message}");
            bool notified = !existing && interactive && !awaitActivation && notice != null;
            if (notified) NotifyNewerSchemaSkipped(Culture(), from, notice!);
            return new(ChannelMigrationOutcomeKind.SkippedNewerSchema, installed(),
                NotifiedPreUi: notified, RequiresSource: !existing);
        }
        if (waiting && !ManagedPath.Same(source, prior!.WaitingFor!))
            throw StoreProfileUpgrade.MissingSource();
        if (!interactive && (existing || fromStore))
        {
            if (!existing)
            {
                Directory.CreateDirectory(target);
                ProfileDocuments.Save(target, (prior ?? new ProfileRevision()) with { WaitingFor = source });
                if (fromStore) File.WriteAllText(deferred, "v1\n", Encoding.UTF8);
            }
            return ChannelMigrationOutcome.None with { RequiresSource = !existing };
        }
        // Do not replace a profile that still has local recovery work.
        // Let its own recovery run first. The source is not marked accepted.
        if (existing && ProfileTransfer.HasUnfinishedWork(target)) return ChannelMigrationOutcome.None;
        ProfileTransfer.CheckIdle(source);
        var checkedSource = SourcePin.Capture(source);
        var checkedTarget = SourcePin.Capture(target);
        var origin = ProfileFingerprint.Observe(source);
        var current = existing ? ProfileFingerprint.Observe(target) :
            prior is null ? null : prior with { Digest = ProfileFingerprint.Compute(data) };
        var relation = ProfileTransfer.Compare(origin, current);
        if (origin.Digest == current?.Digest ||
            (!review && relation is ProfileRelation.Identical or ProfileRelation.AlreadyOffered))
        {
            if (waiting) ProfileDocuments.Save(target, current! with { WaitingFor = null });
            return ChannelMigrationOutcome.None;
        }

        if (existing || fromStore || waiting)
        {
            string locale = Culture();
            string channel = ChannelLabel(locale, from);
            string title = LocalizationService.TranslateForCulture(locale,
                existing ? "Channel.ProfileChoice" : "ChannelCoexistence.StoreImportPrompt.Title");
            string body = existing
                ? LocalizationService.FormatForCulture(locale, "Channel.ProfileConflict", channel)
                : fromStore
                    ? LocalizationService.TranslateForCulture(locale, "ChannelCoexistence.StoreImportPrompt.Body")
                    : LocalizationService.FormatForCulture(locale, "Channel.ProfileResume", channel);
            bool accepted = prompt(title, body);
            checkedSource.Verify(source);
            checkedTarget.Verify(target, target: true);
            if (!accepted)
            {
                ProfileDocuments.Save(target, (current ?? new ProfileRevision()) with
                {
                    WaitingFor = null, IndependentOf = null, DeclinedDigest = origin.Digest
                });
                if (fromStore && !existing) File.WriteAllText(declined, "v1\n", Encoding.UTF8);
                StoreUserAssetMigrationFileOps.TryDeleteFileQuietly(deferred);
                return new(ChannelMigrationOutcomeKind.DeclinedByUser, installed());
            }
        }

        var receipt = ProfileTransfer.Publish(source, target, origin, current, sourceRecovery, approveRecovery, from);
        if (!awaitActivation) ProfileTransfer.Confirm(target, receipt);
        StoreProfileUpgrade.ArchiveTransfer(source, target, sourceRecovery, ReleaseChannels.Get(from).Name);
        StoreUserAssetMigrationFileOps.TryDeleteFileQuietly(deferred);
        StoreUserAssetMigrationFileOps.TryDeleteFileQuietly(declined);
        log?.Invoke($"[ChannelMigration] Verified {from} transfer {receipt.Token}, relation={relation}, activationPending={awaitActivation}.");
        return new(fromStore ? ChannelMigrationOutcomeKind.ImportedFromStoreToDirect :
            existing ? ChannelMigrationOutcomeKind.MigratedFromDirectToStoreNewer :
                ChannelMigrationOutcomeKind.MigratedFromDirectToStoreInitial, installed(), receipt.BackupDirectory,
                Pending: awaitActivation ? receipt : null);
    }

    private static string ChannelLabel(string locale, AppDistributionChannel channel) =>
        channel == AppDistributionChannel.Steam ? "Steam" : LocalizationService.TranslateForCulture(locale,
            channel == AppDistributionChannel.MicrosoftStore
                ? "ChannelCoexistence.ChannelName.Store" : "ChannelCoexistence.ChannelName.Direct");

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

            // Backup consent is a property of the writer, not the reader
            // floor. A missing/tampered stamp must not confer legacy trust.
            int? version = null;
            foreach (var p in root.EnumerateObject())
            {
                if (p.Name.Equals("desktopAutoOrganizePublicShortcuts", StringComparison.OrdinalIgnoreCase) ||
                    p.Name.Equals("desktopAutoOrganizationMasterEnabled", StringComparison.OrdinalIgnoreCase))
                    version = Math.Max(version ?? 0, 23);
                if (p.Name.Equals(SettingsFileCompatibility.WriterKey, StringComparison.OrdinalIgnoreCase))
                    version = Math.Max(version ?? 0, SettingsFileCompatibility.WriterSchema);
                if ((p.Name.Equals("schemaVersion", StringComparison.OrdinalIgnoreCase) ||
                     p.Name.Equals(SettingsFileCompatibility.WriterKey, StringComparison.OrdinalIgnoreCase)) &&
                    p.Value.ValueKind == JsonValueKind.Number && p.Value.TryGetInt32(out int value))
                    version = Math.Max(version ?? 0, value);
            }
            return version;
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

}
