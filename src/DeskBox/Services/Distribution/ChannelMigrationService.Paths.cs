using DeskBox.Platform;
using Source = DeskBox.Platform.StoreProfileUpgrade.PendingSource;

namespace DeskBox.Services.Distribution;

internal static partial class ChannelMigrationService
{
    // Source describes the initial import. Existing profiles may still receive
    // optional archives, or a separately confirmed update from a newer Direct.
    internal sealed record StoreMigrationPlan(
        Source Owner, string? SourcePath, string Target, string? Direct,
        string? CacheLocal, string? CacheAlias, Source Pending, bool Existing,
        FileService.FileTransferSourceIdentity? SourceIdentity)
    {
        internal string? CacheRoot => CacheLocal == null ? null : Path.Combine(CacheLocal, "DeskBox");

        internal void Revalidate(StoreMigrationPlan? prior)
        {
            if (prior == null) return;
            // A running Direct instance may save a new file on exit. Never
            // switch to a replacement folder, a different edition or a new owner.
            if (!ManagedPath.Same(Target, prior.Target) || prior.Existing != Existing || Pending != prior.Pending)
                throw StoreProfileUpgrade.MissingSource();
            if (prior.Owner == Source.None)
            {
                if (Owner == Source.None) return;
                if (Owner == Source.Direct && prior.Direct != null && Direct != null && ManagedPath.Same(Direct, prior.Direct)) return;
                throw StoreProfileUpgrade.MissingSource();
            }
            if (prior.Owner != Owner || SourcePath == null || prior.SourcePath == null ||
                !ManagedPath.Same(SourcePath, prior.SourcePath) ||
                prior.SourceIdentity is not { } expected || SourceIdentity is not { } current ||
                !FileService.DirectoryFileIdMatches(current, expected))
                throw StoreProfileUpgrade.MissingSource();
        }
    }

    private static string ResolvePackageLocal(string local, Action<string>? log)
    {
        string? family = null;
#if DESKBOX_STORE
        if (AppDistributionService.Current.IsStorePackageIdentity)
            family = Windows.ApplicationModel.Package.Current.Id.FamilyName;
#endif
        string? resolved = null;
        try
        {
            resolved = StoreMigrationPaths.ResolveCacheLocal(local, family);
            return resolved;
        }
        finally
        {
            log?.Invoke($"[StoreMigration] phase=resolve source=LocalCache tag={ManagedPath.DescribeRedirect(Path.GetDirectoryName(local)!)} " +
                $"volume={(resolved == null ? "unknown" : Path.GetPathRoot(resolved))}");
        }
    }

    private static void CheckProfileRoot(string root)
    {
        try
        {
            string physical = StoreMigrationPaths.Physical(root);
            ManagedPath.CheckTree(physical);
            string data = Path.Combine(physical, "data");
            ManagedPath.RejectLink(data);
            if (ManagedPath.Attributes(data) is { } attrs && !attrs.HasFlag(FileAttributes.Directory))
                throw new InvalidDataException("Expected a profile directory.");
        }
        catch (ManagedPathException ex)
        {
            ex.Data["StoreRedirect"] = true;
            throw;
        }
    }

    private static string ResolveDirect(DeskBoxDataPathService paths) =>
        ChannelCoexistenceService.GetSiblingDataRoot(true,
            Path.GetDirectoryName(paths.LegacyLocalAppDataRoot)!, paths.UserProfilePath, paths.AllowRegistryBootstrap);

    internal static StoreMigrationPlan PreflightStoreSwitch(DeskBoxDataPathService paths, Action<string>? log,
        Func<string?>? packageCacheProvider = null)
    {
        paths = paths.RefreshOfflineRoot();
        if (paths.IsConfiguredCustomRootUnavailable)
            throw new DirectoryNotFoundException("Configured Store profile is offline.") { Data = { ["VolumeUnavailable"] = true } };
        return PlanStoreMigration(paths.LegacyLocalAppDataRoot, () => ResolveDirect(paths), paths.RootPath,
            paths.LegacyStoreAppDataRoot, paths.IsCustomUserDataRoot, packageCacheProvider ?? ResolveStoreLocalCache,
            paths.LegacyRecoveryRoot, paths.LegacyStoreRecoveryRoot, preflight: true, log);
    }

    // Both phases call this read-only selector. Do not query an optional cache
    // broker before determining whether a journal already pins Direct.
    private static StoreMigrationPlan PlanStoreMigration(
        string anchor, Func<string>? directProvider, string target, string? legacy, bool custom,
        Func<string?> cacheProvider, string directRecovery, string? legacyRecovery, bool preflight, Action<string>? log)
    {
        CheckProfileRoot(target);
        string? previous = StoreProfileUpgrade.InspectSwap(target, custom ? null : legacy);
        string live = previous ?? Path.Combine(target, "data");
        if (custom && !StoreProfileUpgrade.HasProfileFiles(live))
            throw new InvalidDataException("Configured Store profile is missing.");

        bool existing = custom || previous != null || StoreProfileUpgrade.HasSelectedProfile(target);
        bool resumeV1 = !custom && StoreProfileUpgrade.NeedsLegacyFill(target);
        bool resumeV2 = !custom && StoreProfileUpgrade.NeedsLegacyFill(target, split: true);
        string? direct = anchor;
        Exception? directError = null;
        try { direct = directProvider?.Invoke() ?? anchor; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            direct = null;
            directError = ex;
        }

        bool pinnedDirect = !existing && direct != null && StoreProfileUpgrade.IsPendingDirect(target, direct);
        bool legacyAvailable = !custom && !pinnedDirect && (!existing || resumeV2) &&
            !string.IsNullOrWhiteSpace(legacy) && !StoreProfileUpgrade.HasPendingCache(target) && HasData(legacy);
        string? cacheLocal = null, alias = null;
        if (!custom && !pinnedDirect)
        {
            try
            {
                if (cacheProvider() is { } local)
                {
                    alias = Path.Combine(local, "DeskBox");
                    cacheLocal = ResolvePackageLocal(local, log);
                }
            }
            catch (Exception ex) when ((ex is IOException or UnauthorizedAccessException) &&
                (existing || legacyAvailable || StoreProfileUpgrade.HasPendingSplit(target)))
            {
                log?.Invoke($"[StoreMigration] Optional cache deferred: {ex.Message}");
            }
        }

        string? cache = cacheLocal == null ? null : Path.Combine(cacheLocal, "DeskBox");
        var pending = existing ? Source.None :
            StoreProfileUpgrade.ResolvePendingSource(target, legacy, cache, direct ?? anchor, alias);
        var owner = pending;
        if (owner == Source.None && (!existing || resumeV1 || resumeV2))
        {
            if (legacyAvailable && (!existing || resumeV2)) owner = Source.Store;
            else if (cache != null && HasData(cache)) owner = Source.Cache;
            else if (!existing || resumeV1) owner = Source.Direct;
        }

        if (owner == Source.Direct || (existing && !preflight))
        {
            try
            {
                if (directError != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(directError);
                if (direct == null) throw StoreProfileUpgrade.MissingSource();
                bool present = HasData(direct);
                if (!present && (!ManagedPath.Same(anchor, direct) || pinnedDirect || resumeV1))
                    throw StoreProfileUpgrade.MissingSource(offline: !ManagedPath.Same(anchor, direct));
                if (!present && owner == Source.Direct) owner = Source.None;
            }
            catch (Exception ex) when (owner != Source.Direct &&
                ex is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                log?.Invoke($"[StoreMigration] Optional Direct comparison deferred: {ex.Message}");
                direct = null;
            }
        }

        string? source = owner switch
        {
            Source.Store => legacy,
            Source.Cache => cache,
            Source.Direct => direct,
            _ => null
        };
        FileService.FileTransferSourceIdentity? identity = null;
        if (owner != Source.None)
        {
            if (source == null || !HasData(source)) throw StoreProfileUpgrade.MissingSource();
            identity = FileService.TryCaptureSourceIdentity(Path.Combine(source, "data"));
            if (preflight && (identity?.FileId == null || identity.Value.VolumeSerialNumber == 0))
                throw StoreProfileUpgrade.MissingSource();
            var recovery = owner switch
            {
                Source.Store => legacyRecovery,
                Source.Cache => Path.Combine(cacheLocal!, "DeskBox-Recovery"),
                _ => directRecovery
            };
            StoreProfileUpgrade.CheckImportReadiness(source, target, recovery, owner == Source.Store,
                pending != Source.None, preflight);
        }

        // An empty legacy cache must not consume a partial Direct v1 receipt.
        if (resumeV1 && owner == Source.Direct) cacheLocal = null;
        log?.Invoke($"[StoreMigration] phase={(preflight ? "preflight" : "selection")} owner={owner} pending={pending} existing={existing}");
        return new(owner, source, target, direct, cacheLocal, alias, pending, existing, identity);

        static bool HasData(string root)
        {
            CheckProfileRoot(root);
            return StoreProfileUpgrade.HasProfileFiles(Path.Combine(root, "data"));
        }
    }
}
