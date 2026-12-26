using DeskBox.Platform;

namespace DeskBox.Services.Distribution;

internal static partial class ChannelMigrationService
{
    private static string? GetPackageCache(string storeRoot, Action<string>? log)
    {
        try { return ResolveStoreLocalCache(); }
        catch (IOException ex) when (StoreProfileUpgrade.HasSelectedProfile(storeRoot))
        {
            log?.Invoke($"[StoreMigration] Optional cache unavailable: {ex.Message}");
            return null;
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
            ManagedPath.RejectLink(Path.Combine(physical, "data"));
        }
        catch (ManagedPathException ex)
        {
            ex.Data["StoreRedirect"] = true;
            throw;
        }
    }

    // Read-only checks before asking the other edition to exit. No markers,
    // copies or recovery until we hold the primary mutex.
    internal static void PreflightStoreSwitch(DeskBoxDataPathService paths, Action<string>? log)
    {
        if (paths.IsConfiguredCustomRootUnavailable)
            throw new DirectoryNotFoundException("Configured Store profile is offline.");
        CheckProfileRoot(paths.RootPath);
        if (paths.IsCustomUserDataRoot && !StoreProfileUpgrade.HasProfileFiles(Path.Combine(paths.RootPath, "data")))
            throw new InvalidDataException("Configured Store profile is missing.");
        if (paths.IsCustomUserDataRoot || StoreProfileUpgrade.HasSelectedProfile(paths.RootPath)) return;
        string direct = ChannelCoexistenceService.GetSiblingDataRoot(true,
            Path.GetDirectoryName(paths.LegacyLocalAppDataRoot)!,
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
        string? cache = GetPackageCache(paths.RootPath, log);
        string cachePending = Path.Combine(paths.RootPath, ".store-cache-verified.v3.pending");
        if (!File.Exists(cachePending))
        {
            CheckProfileRoot(paths.LegacyStoreAppDataRoot);
            if (StoreProfileUpgrade.HasProfileFiles(Path.Combine(paths.LegacyStoreAppDataRoot, "data"))) return;
        }
        if (cache != null)
        {
            string physical = ResolvePackageLocal(cache, log);
            string source = Path.Combine(physical, "DeskBox");
            var pending = StoreProfileUpgrade.ResolvePendingSource(paths.RootPath,
                paths.LegacyStoreAppDataRoot, source, direct, Path.Combine(cache, "DeskBox"));
            if (pending != StoreProfileUpgrade.PendingSource.Direct)
            {
                CheckProfileRoot(source);
                if (StoreProfileUpgrade.HasProfileFiles(Path.Combine(source, "data"))) return;
            }
        }
        CheckProfileRoot(direct);
    }
}
