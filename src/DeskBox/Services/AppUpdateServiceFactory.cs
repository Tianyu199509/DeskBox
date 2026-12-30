namespace DeskBox.Services;

public static class AppUpdateServiceFactory
{
    public static IAppUpdateService Create(AppDistributionService distribution)
        => Create(distribution, static () => true);

    internal static IAppUpdateService Create(AppDistributionService distribution, Func<bool> autoSwitch)
    {
#if DESKBOX_STORE
        _ = distribution;
        return new StoreAppUpdateService();
#else
        var effective = distribution ?? AppDistributionService.Current;
        if (effective.IsPlatformManaged) return new Distribution.ExternalUpdateService();
        return effective.IsMicrosoftStore || effective.IsStorePackageIdentity
            ? new StoreAppUpdateService()
            : new AppUpdateService { AutoSwitchDownloadRoute = autoSwitch };
#endif
    }
}
