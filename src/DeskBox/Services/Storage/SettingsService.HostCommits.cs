using DeskBox.Models;

namespace DeskBox.Services;

public sealed partial class SettingsService
{
    private readonly HostPreferenceSession _preferences = new();
    private Action? _reloadAfterSave;

    internal bool NeedsPreferenceConfirmation { get { lock (_lock) return _preferences.NeedsConfirmation; } }
    internal bool SupportsHostPreferenceCommits { get { lock (_lock) return _preferences.Negotiated; } }

    private bool HasUnresolvedPreferenceDraft()
    {
        lock (_lock) return _preferences.MustKeepDraft(_settings, LastPersistenceFailure is not null);
    }

    // Host commit ids increase for this pipe's lifetime. A delayed echo
    // can arrive after the next commit has already started.
    internal bool IsHostReloadEcho(string? payload) =>
        SettingsIpcReloadPayload.TryParse(payload, out _, out var hostId) &&
        hostId is > 0 && hostId.Value <= LatestOutboundCommitId;

    // The callback only posts to the host dispatcher. Keep one pending
    // notification across edits until the newest save actually succeeds.
    // Do not retry a read error, a failed save, or a missing status.
    internal async Task<bool> TryReloadFromPushAsync(Action postReload)
    {
        long generation;
        lock (_debounceLock)
        {
            if (Defer()) return false;
            generation = _debounceGeneration;
        }
        if (await TryReloadFromDiskAsync()) return true;

        // An edit may have arrived while reading the file or waiting for
        // its matching status. A completed newer save also needs one read.
        lock (_debounceLock)
        {
            if (generation == _debounceGeneration || Defer()) return false;
        }
        postReload();
        return false;

        bool Defer()
        {
            if (!HasPendingSave && LastPersistenceFailure is null) return false;
            _reloadAfterSave = postReload;
            return true;
        }
    }

    private void FinishSaveAttempt(long generation, bool saved, CancellationTokenSource? debounce = null)
    {
        Action? post = null;
        lock (_debounceLock)
        {
            if (generation != _debounceGeneration) return;
            if (debounce is not null)
            {
                if (!ReferenceEquals(_debounceCts, debounce)) return;
                _debounceCts = null;
                debounce.Dispose();
            }
            Volatile.Write(ref _hasPendingSave, 0);
            if (saved)
            {
                post = _reloadAfterSave;
                _reloadAfterSave = null;
            }
        }
        // A closed dispatcher cannot invalidate a completed disk write.
        try { post?.Invoke(); }
        catch (Exception ex) { App.Log($"[SettingsHost] Deferred reload unavailable hr=0x{ex.HResult:X8}"); }
    }

    // The in-process fallback edits the live graph before its debounced
    // commit. File operations must use the last durable storage choices.
    private readonly record struct CommittedStorage(bool SyncShortcuts, string ExportRoot)
    {
        internal static CommittedStorage Read(AppSettings settings) =>
            new(settings.FileWidget.SyncMappedWidgetShortcuts, settings.FileWidget.CustomWidgetExportRootPath ?? "");
    }

    private CommittedStorage _committedStorage = new(true, "");
    internal bool CommittedMappedShortcutSync { get { lock (_lock) return _committedStorage.SyncShortcuts; } }
    internal string CommittedExportRoot { get { lock (_lock) return _committedStorage.ExportRoot; } }

    private void RememberCommittedChoices(SettingsHostPreferences saved)
    {
        lock (_lock)
        {
            _preferences.ObserveSaved(saved, _settings);
            _committedStorage = new(saved.SyncShortcuts, saved.ExportRoot);
        }
    }

    internal (string Body, HostPreferenceCommit? Commit) BeginHostWrite()
    {
        lock (_lock) return _preferences.BeginWrite(SerializeSettingsSnapshot(_settings), SettingsHostPreferences.Read(_settings));
    }

    internal string? DescribeHostWrite(long id, bool requireStable)
    {
        lock (_lock) return _preferences.Describe(id, SettingsHostPreferences.Read(_settings), requireStable);
    }

    internal bool ConfirmHostWrite(Guid revision, HostPreferenceStatus observed)
    {
        lock (_lock)
        {
            if (_preferences.Confirm(revision, observed, _settings) is not { } saved) return false;
            _committedStorage = new(saved.SyncShortcuts, saved.ExportRoot);
            return true;
        }
    }

    internal bool UpdateManagedStoragePreferences(bool? sync = null, string? exportRoot = null)
    {
        lock (_lock)
        {
            var file = _settings.FileWidget;
            if ((!sync.HasValue || file.SyncMappedWidgetShortcuts == sync.Value) &&
                (exportRoot is null || string.Equals(file.CustomWidgetExportRootPath, exportRoot,
                    StringComparison.OrdinalIgnoreCase))) return false;
            if (_persistenceSink is RemoteSettingsPersistenceSink) _preferences.InitializeMirror(_settings);
            if (sync.HasValue) file.SyncMappedWidgetShortcuts = sync.Value;
            if (exportRoot is not null) file.CustomWidgetExportRootPath = exportRoot;
            _preferences.ObserveLocal(_settings);
        }
        SaveDebounced();
        return true;
    }

    // The main window and settings host both edit the search surface. Capture
    // the mutation and its local version under the lock used by Publish so
    // neither a snapshot swap nor a second click can hide an intervening edit.
    internal T EditSearchSettings<T>(Func<SearchSettingsSlice, T> edit)
    {
        lock (_lock)
        {
            if (_persistenceSink is RemoteSettingsPersistenceSink) _preferences.InitializeMirror(_settings);
            var value = edit(_settings.Search);
            _preferences.ObserveLocal(_settings);
            return value;
        }
    }

    private StoragePathSlotSnapshot CurrentStorageSlots()
    {
        var data = DataDirectoryPath;
        string root = Path.GetFileName(data).Equals("data", StringComparison.OrdinalIgnoreCase)
            ? Path.GetDirectoryName(data)! : data;
        string automatic = _settings.Backup.AutomaticBackupDirectory;
        return new(_settings.FileWidget.DefaultManagedStorageRootPath, root,
            string.IsNullOrWhiteSpace(automatic)
                ? Path.Combine(DeskBoxDataPathService.Current.RecoveryDirectory, "automatic") : automatic,
            _settings.FileWidget.CustomWidgetExportRootPath);
    }

    private async Task<bool> ValidateExportChangeAsync(string value)
    {
        // The folder picker may have run before a migration, an external
        // path change, or a backup location change. Check the current slots
        // without holding the live settings graph lock during filesystem I/O.
        StoragePathSlotSnapshot slots;
        lock (_lock)
        {
            if (_committedStorage.ExportRoot == value) return true;
            slots = CurrentStorageSlots();
        }
        if (!await Task.Run(() =>
        {
            string path = value.Length == 0 ? GetDefaultCustomWidgetExportRootPath() : value;
            if (!Path.IsPathFullyQualified(path) || path.StartsWith(@"\\", StringComparison.Ordinal) ||
                !string.Equals(path, NormalizeCustomWidgetExportRootPath(path), StringComparison.OrdinalIgnoreCase))
                return false;
            return StoragePathMutualExclusionValidator.ValidateCandidate(
                StoragePathSlot.CustomWidgetExport, path, slots, AppDistributionService.Current.IsMicrosoftStore).IsValid;
        }).ConfigureAwait(false)) return false;
        lock (_lock) return slots == CurrentStorageSlots();
    }

    // Keep the proposed settings private until the durable write succeeds.
    // A failed sink must not leave a new export destination live for local
    // file actions, or let a later layout-only save publish a refused change.
    private sealed class HostCommit(AppSettings proposal, SettingsHostEdits? edits, HostPreferenceCommit? transaction,
        bool preservePresentation)
    {
        private HostPreferenceStatus _staged;
        private (bool Mask, bool Details, bool Header) _requestedSearch;
        internal AppSettings Proposal => proposal;
        internal AppSettings Before { get; private set; } = null!;
        internal bool AnimationOnly { get; private set; }

        private static (bool, bool, bool) SearchChoices(SearchSettingsSlice search) =>
            (search.SearchDesktopPrivacyMask, search.SearchShowDetailsPane, search.SearchShowSortHeader);

        internal async Task<bool> PrepareAsync(SettingsService owner)
        {
            if (edits is { ChangesExport: true } &&
                !await owner.ValidateExportChangeAsync(edits.After.ExportRoot).ConfigureAwait(false)) return false;

            lock (owner._lock)
            {
                owner._preferences.ObserveLocal(owner._settings);
                if (!owner.CanMutateProfile || owner.LoadCommitFailed ||
                    !owner._preferences.CanAccept(transaction, edits)) return false;
                Before = owner._prePreviewSettings ?? owner._settings;
                _staged = new(owner._preferences.Versions, SettingsHostPreferences.Read(owner._settings));
                if (edits?.Matches(_staged.Choices) == false) return false;
                _requestedSearch = SearchChoices(proposal.Search);
                PreserveMainOwnedState(owner._settings, proposal, edits, current: _staged.Versions,
                    preservePresentation: preservePresentation);
                if (!ReferenceEquals(Before, owner._settings))
                    PreserveMainOwnedState(owner._settings, Before);
                AnimationOnly = IsUnchangedOutsideWidgetAnimation(Before, proposal);
                return true;
            }
        }

        internal bool Publish(SettingsService owner)
        {
            lock (owner._lock)
            {
                // Preserve runtime markers and layout changes which occurred
                // while the writer was waiting on disk.
                PreserveMainOwnedState(owner._settings, proposal, staged: _staged, current: owner._preferences.Versions,
                    preservePresentation: preservePresentation);
                owner._settings = proposal;
                if (edits is not null) owner._preferences.Advance(transaction, proposal);
                owner._prePreviewSettings = null;
                return _requestedSearch != SearchChoices(proposal.Search);
            }
        }
    }
}
