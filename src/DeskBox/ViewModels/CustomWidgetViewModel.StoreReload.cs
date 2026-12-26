using DeskBox.Services;

namespace DeskBox.ViewModels;

public sealed partial class CustomWidgetViewModel
{
    // Serialize reads through application, not just disk I/O. Two concurrent
    // notifications must not invalidate the newer read when the older one
    // finishes hydrating. Actions and persistence never wait on this gate.
    private readonly SemaphoreSlim _storeReloadGate = new(1, 1);
    private long _localStoreWrite;
    private string _appliedStoreHash = string.Empty;

    internal void RememberAppliedStore() =>
        Volatile.Write(ref _appliedStoreHash, _store.LastSavedStoreContentHash);

    private (long State, long Settings, long Collections, long Write) CaptureStoreRevision() =>
        (StateMutationVersion, SettingsMutationVersion, CollectionsMutationVersion, Volatile.Read(ref _localStoreWrite));

    private async Task<bool> ApplyStoreReadAsync(
        bool onlyIfChanged, bool reloadManifest, Action<CustomWidgetStorePayload> apply)
    {
        await _storeReloadGate.WaitAsync();
        try
        {
            if (_isDisposed) return false;
            var revision = CaptureStoreRevision();
            var (payload, hash) = await _store.ReadForReloadAsync(
                onlyIfChanged ? Volatile.Read(ref _appliedStoreHash) : null);
            if (payload == null || _isDisposed) return false;

            bool applied = false;
            RunWithHeadlessStateGate(() =>
            {
                if (_isDisposed || (onlyIfChanged && hash.Length != 0 &&
                    hash == Volatile.Read(ref _appliedStoreHash))) return;
                bool changed = revision != CaptureStoreRevision();
                if (changed && !reloadManifest) return;
                // Do not lose a code edit when the data read is stale.
                apply(changed ? BuildStorePayloadSnapshot() : payload);
                if (!changed) Volatile.Write(ref _appliedStoreHash, hash);
                applied = true;
            });
            return applied;
        }
        finally { _storeReloadGate.Release(); }
    }
}
