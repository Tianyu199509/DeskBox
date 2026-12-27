using DeskBox.Platform;

namespace DeskBox.Services.Distribution;

// Both the user lock and the physical profile lock must outlive every writer.
// FileShare.None works across interactive sessions, including disconnected RDP.
internal sealed class ProfileSession : IDisposable
{
    private readonly ChannelRegistry _registry;
    private readonly FileStream _userLease;
    private readonly FileStream _profileLease;
    private readonly string _root;
    private readonly AppDistributionChannel _channel;
    private readonly string _build;
    private string? _safetySnapshot;
    private UpgradeFileDigests? _verifiedAttachments;
    internal bool Ready { get; private set; }
    internal string? SafetySnapshot => _safetySnapshot;

    internal ProfileSession(ChannelRegistry registry, string root, AppDistributionChannel channel, string build)
    {
        _registry = registry;
        _root = root;
        _channel = channel;
        _build = build;
        if (!ReleaseChannels.Get(channel).MayOwnDesktop) throw new NotSupportedException("Channel not available.");
        _userLease = ChannelRegistry.Lock(registry.DirectoryPath, "writer.lock");
        try
        {
            _profileLease = ChannelRegistry.Lock(root, ".deskbox-writer.lock");
        }
        catch { _userLease.Dispose(); throw; }
    }

    internal static void ValidateOwner(string root)
    {
        if (ProfileDocuments.Stamp(root)?.OwnerSid is { Length: > 0 } owner &&
            !string.Equals(owner, ChannelRegistry.UserSid, StringComparison.OrdinalIgnoreCase))
            throw new UnauthorizedAccessException("This profile is owned by a different Windows account.");
    }

    internal void Prepare(string recovery)
    {
        ValidateOwner(_root);
        StoreProfileUpgrade.RecoverTransfer(_root);
        string data = Path.Combine(_root, "data");
        var stamp = ProfileDocuments.Stamp(_root);
        if (stamp?.Build != _build) ManagedPath.CheckTree(StoreMigrationPaths.Physical(data));
        if (stamp?.Build != _build && StoreProfileUpgrade.HasProfileFiles(data))
        {
            // This runs before bootstrap imports, pending restores, store
            // normalization or migration can replace the user's last snapshot.
            var backup = new DeskBoxDataBackupService(_root, recovery);
            var receipts = new UpgradeFileDigests();
            _safetySnapshot = Task.Run(() => backup.CreateUpgradeCheckpointAsync(receipts)).GetAwaiter().GetResult();
            if (_safetySnapshot == null) throw new IOException("The profile disappeared before upgrade protection.");
            _verifiedAttachments = receipts;
        }
        else ProfileCompatibility.RequireSupported(data);
    }

    internal void ValidateLoad(SettingsService settings, ChannelMigrationOutcome migration)
    {
        settings.RequireWritableProfile();
        if (settings.LoadCommitFailed ||
            (migration.Pending != null && settings.LastLoadRecoveryState == SettingsLoadRecoveryState.DefaultsAfterFailure))
            throw new IOException("The new profile failed to load or persist.");
    }

    internal void Complete(SettingsService settings, ChannelMigrationOutcome outcome)
    {
        var verified = _verifiedAttachments;
        _verifiedAttachments = null;
        ValidateLoad(settings, outcome);
        if (outcome.Pending != null) ProfileTransfer.Confirm(_root, outcome.Pending);
        var stamp = ProfileDocuments.Stamp(_root);
        // Observe content at a transfer boundary. Do not scan every attachment
        // on routine starts of an unchanged edition.
        if (stamp == null || stamp.Build != _build ||
            _registry.Read().Active != ReleaseChannels.Get(_channel).Name)
        {
            if (outcome.Pending == null || stamp == null)
            {
                var timer = System.Diagnostics.Stopwatch.StartNew();
                stamp = ProfileFingerprint.Observe(_root, outcome.Kind == ChannelMigrationOutcomeKind.None ? verified : null);
                if (verified != null)
                    App.Log($"[UpgradeCheckpoint] fingerprintMs={timer.ElapsedMilliseconds} reused={verified.Reused}");
            }
            ProfileDocuments.Save(_root, stamp with
            {
                Build = _build, OwnerSid = ChannelRegistry.UserSid,
                ImportedDigest = outcome.Pending != null ? stamp.Digest : stamp.ImportedDigest
            });
        }
        _registry.Acknowledge(_channel, _root, stamp.ProfileId, stamp.Revision,
            AppDistributionService.Current.Installation.Key, _build);
        if (outcome.Kind is ChannelMigrationOutcomeKind.ImportedFromStoreToDirect or
            ChannelMigrationOutcomeKind.MigratedFromDirectToStoreInitial or
            ChannelMigrationOutcomeKind.MigratedFromDirectToStoreNewer or ChannelMigrationOutcomeKind.DeclinedByUser)
            _registry.FinishReview(_channel);
        Ready = true;
    }

    public void Dispose()
    {
        _verifiedAttachments = null;
        _profileLease.Dispose();
        _userLease.Dispose();
    }
}
