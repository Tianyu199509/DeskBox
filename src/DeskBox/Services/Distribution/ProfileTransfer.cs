using DeskBox.Platform;

namespace DeskBox.Services.Distribution;

internal enum ProfileRelation { Empty, Identical, AlreadyOffered, SourceChanged, Diverged, Independent }

internal static class ProfileTransfer
{
    internal static ProfileRelation Compare(ProfileRevision source, ProfileRevision? target)
    {
        if (target == null) return ProfileRelation.Empty;
        if (source.Digest == target.Digest) return ProfileRelation.Identical;
        if (target.DeclinedDigest == source.Digest) return ProfileRelation.AlreadyOffered;
        // After round trips both sides can name the other as their parent.
        // Compare the last imported image before considering the older edge.
        if (source.SourceId == target.ProfileId && source.ImportedDigest == source.Digest &&
            source.Revision >= target.SourceRevision) return ProfileRelation.Identical;
        if (target.SourceId == source.ProfileId)
        {
            if (target.SourceDigest == source.Digest) return ProfileRelation.Identical;
            return target.Digest == target.ImportedDigest ? ProfileRelation.SourceChanged : ProfileRelation.Diverged;
        }
        if (source.SourceId == target.ProfileId)
        {
            if (source.ImportedDigest == source.Digest) return ProfileRelation.Identical;
            return source.SourceDigest == target.Digest ? ProfileRelation.SourceChanged : ProfileRelation.Diverged;
        }
        return ProfileRelation.Independent;
    }

    internal static bool HasUnfinishedWork(string root) =>
        new[] { "restore-pending.json", "data/desktop-organization-recovery.json",
            "data/desktop-organization-recovery.json.bak", ProfileDocuments.PendingName }
            .Any(name => ManagedPath.Attributes(Path.Combine(root, name)) != null);

    internal static void CheckIdle(string root)
    {
        if (HasUnfinishedWork(root))
            throw new IOException("Finish pending restore or desktop recovery in the original edition first.")
                    { Data = { ["ProfileBusy"] = true } };
    }

    internal static ProfileTransferReceipt Publish(string source, string target, ProfileRevision sourceState,
        ProfileRevision? targetState, string? recovery, Func<StoreRecoveryOffer, bool>? approve,
        AppDistributionChannel? fromChannel = null)
    {
        if (fromChannel is { } id && !ReleaseChannels.Get(id).MayOwnDesktop)
            throw new NotSupportedException("The source channel has no active platform adapter.");
        CheckIdle(source);
        CheckIdle(target);
        string token = Guid.NewGuid().ToString("N");
        string from = Path.Combine(source, "data");
        string live = Path.Combine(target, "data");
        string stage = Path.Combine(target, ".channel-stage-" + token);
        string previous = Path.Combine(target, ".channel-previous-" + token);
        ProfileCompatibility.RequireSupported(from);
        ProfileCompatibility.RequireSupported(live);
        var checkedSource = ChannelMigrationService.SourcePin.Capture(source);
        var checkedTarget = ChannelMigrationService.SourcePin.Capture(target);
        bool hadTarget = Directory.Exists(live);
        try
        {
            StoreProfileUpgrade.PrepareTransfer(from, stage, live, recovery, approve);
            string digest = ProfileFingerprint.Compute(stage);
            if (sourceState.Digest != ProfileFingerprint.Compute(from) ||
                (targetState != null && targetState.Digest != ProfileFingerprint.Compute(live)) ||
                (targetState == null && StoreProfileUpgrade.HasProfileFiles(live)))
                throw new IOException("The profile changed while the copy was being verified.");
            checkedSource.Verify(source);
            checkedTarget.Verify(target, target: true);
            CheckIdle(source);
            CheckIdle(target);
            var next = new ProfileRevision
            {
                ProfileId = targetState?.ProfileId ?? Guid.NewGuid().ToString("N"),
                Revision = checked(Math.Max(sourceState.Revision, targetState?.Revision ?? 0) + 1),
                SourceId = sourceState.ProfileId, SourceRevision = sourceState.Revision,
                SourceChannel = fromChannel is { } origin ? ReleaseChannels.Get(origin).Name : null,
                SourceDigest = sourceState.Digest, ImportedDigest = digest, Digest = digest,
                OwnerSid = ChannelRegistry.UserSid, CommittedTransfer = token
            };
            var transaction = new ProfileTransferReceipt(token, hadTarget, next, hadTarget ? previous : null);
            StoreProfileUpgrade.PublishTransfer(target, transaction);
            return transaction;
        }
        catch
        {
            StoreProfileUpgrade.RecoverTransfer(target);
            throw;
        }
        finally { StoreProfileUpgrade.RemoveTransferStage(target, token); }
    }

    // Reconnection can require a machine-local path rewrite and fresh
    // permissions. Transform a verified copy, never the selected original.
    internal static void Reconnect(string root, Action<string, string> rebase)
    {
        CheckIdle(root);
        var state = ProfileFingerprint.Observe(root);
        string live = Path.Combine(root, "data");
        string token = Guid.NewGuid().ToString("N");
        string stage = Path.Combine(root, ".channel-stage-" + token);
        ProfileCompatibility.RequireSupported(live);
        try
        {
            StoreProfileUpgrade.CopyTree(live, stage, keepBoth: false);
            SettingsFileCompatibility.CompleteStagedCopy(live, stage);
            if (state.OwnerSid != ChannelRegistry.UserSid)
                ProfileConsent.PrepareRestore(stage, portable: true, DateTimeOffset.UtcNow);
            rebase(stage, live);
            DeskBoxDataBackupService.VerifyChannelDocuments(stage, true);
            if (state.Digest != ProfileFingerprint.Compute(live))
                throw new IOException("The selected profile changed during reconnection.");
            var receipt = new ProfileTransferReceipt(token, true, state with
            {
                CommittedTransfer = token, Revision = checked(state.Revision + 1),
                OwnerSid = ChannelRegistry.UserSid, Build = null, WaitingFor = null
            }, Path.Combine(root, ".channel-previous-" + token));
            StoreProfileUpgrade.PublishTransfer(root, receipt);
            Confirm(root, receipt);
        }
        catch
        {
            StoreProfileUpgrade.RecoverTransfer(root);
            throw;
        }
        finally { StoreProfileUpgrade.RemoveTransferStage(root, token); }
    }

    internal static void Confirm(string root, ProfileTransferReceipt transfer)
    {
        string pending = Path.Combine(root, ProfileDocuments.PendingName);
        StoreProfileUpgrade.RequirePublishedTransfer(root, transfer);
        var digest = ProfileFingerprint.Compute(Path.Combine(root, "data"));
        ProfileDocuments.Save(root, transfer.Proposed with { Digest = digest, ImportedDigest = digest });
        StoreUserAssetMigrationFileOps.TryDeleteFileQuietly(pending);
    }
}
