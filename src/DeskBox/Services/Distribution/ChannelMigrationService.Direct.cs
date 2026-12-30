using DeskBox.Platform;

namespace DeskBox.Services.Distribution;

internal static partial class ChannelMigrationService
{
    internal sealed record SourcePin(string Root, FileService.FileTransferSourceIdentity? Identity)
    {
        internal static SourcePin Capture(string root, string? data = null)
        {
            if (data == string.Empty) return new(root, null);
            data ??= Path.Combine(root, "data");
            if (ManagedPath.Attributes(data) == null) return new(root, null);
            ManagedPath.CheckTree(StoreMigrationPaths.Physical(data));
            var identity = FileService.TryCaptureSourceIdentity(data);
            if (identity?.FileId == null || identity.Value.VolumeSerialNumber == 0)
                throw StoreProfileUpgrade.MissingSource();
            return new(root, identity);
        }

        internal void Verify(string? selected, string? effective = null, bool target = false)
        {
            if (selected == null || !ManagedPath.Same(selected, Root)) throw StoreProfileUpgrade.MissingSource();
            if (Identity is not { } prior)
            {
                if (target && Capture(selected, effective).Identity != null) throw StoreProfileUpgrade.MissingSource();
                return;
            }
            var now = Capture(selected, effective);
            if (now.Identity is not { } current || !FileService.DirectoryFileIdMatches(current, prior))
                throw StoreProfileUpgrade.MissingSource();
        }
    }

    internal sealed record DirectSwitchPlan(SourcePin Source, SourcePin Destination)
    {
        internal void Verify(string source, string target)
        {
            Source.Verify(source);
            Destination.Verify(target, target: true);
        }
    }

    internal static void CheckSourceForSwitch(string root)
    {
        ProfileSession.ValidateOwner(root);
        ProfileTransfer.CheckIdle(root);
        ProfileCompatibility.RequireSupported(Path.Combine(root, "data"));
    }

    internal static DirectSwitchPlan PreflightDirectSwitch(DeskBoxDataPathService paths)
    {
        paths = paths.RefreshOfflineRoot();
        if (paths.IsConfiguredCustomRootUnavailable) throw StoreProfileUpgrade.MissingSource(offline: true);
        string source = ResolveStore(paths);
        var effective = StoreProfileUpgrade.InspectTransfer(paths.RootPath);
        var plan = new DirectSwitchPlan(SourcePin.Capture(source), SourcePin.Capture(paths.RootPath, effective));
        CheckSourceForSwitch(source);
        if (StoreProfileUpgrade.HasProfileFiles(Path.Combine(source, "data")))
            StoreProfileUpgrade.CheckImportReadiness(source, paths.RootPath, StoreRecovery(paths, source),
                split: false, pending: false, preflight: true);
        plan.Source.Verify(source);
        plan.Destination.Verify(paths.RootPath, effective, target: true);
        return plan;
    }

    private static string StoreRecovery(DeskBoxDataPathService paths, string source) =>
        ManagedPath.Same(source, paths.LegacyStoreAppDataRoot)
            ? paths.LegacyStoreRecoveryRoot
            : Path.Combine(paths.UserProfilePath, DeskBoxDataPathService.StoreDurableRecoveryDirectoryName);

    internal static string ResolveStore(DeskBoxDataPathService paths)
    {
        string local = Path.GetDirectoryName(paths.LegacyLocalAppDataRoot)!;
        string user = paths.UserProfilePath;
        string configured = AppDataRootBootstrapStore.MigrationRoot(true, local, user, paths.AllowRegistryBootstrap);
        CheckProfileRoot(configured);
        if (StoreProfileUpgrade.HasSelectedProfile(configured) ||
            ProfileDocuments.Stamp(configured) is { Build: not null } or { CommittedTransfer: not null } ||
            ProfileTransfer.HasUnfinishedWork(configured)) return configured;
        if (!ManagedPath.Same(configured, ChannelCoexistenceService.GetStoreDurableDataRoot(user)))
            throw StoreProfileUpgrade.MissingSource(offline: true);
        string legacy = ChannelCoexistenceService.GetLegacyStoreDurableDataRoot(user);
        return StoreProfileUpgrade.HasProfileFiles(Path.Combine(legacy, "data")) ? legacy : configured;
    }
}
