namespace DeskBox.Services;

using DeskBox.Contracts;
using DeskBox.Models;

/// <summary>
/// In-process default of <see cref="ISettingsDataActions"/>: a thin wrapper
/// over the Quick Capture and Clipboard history services. Counting stays here
/// so a remote settings host never transfers the full store over the wire.
/// </summary>
public sealed class InProcessSettingsDataActions : ISettingsDataActions
{
    private readonly QuickCaptureService _quickCaptureService;
    private readonly LocalizationService _localizationService;
    private readonly Func<ClipboardHistoryService?>? _clipboardServiceProvider;
    private readonly AppDataRootMigrationService? _appDataRootMigrationService;

    public InProcessSettingsDataActions(
        QuickCaptureService quickCaptureService,
        LocalizationService localizationService,
        Func<ClipboardHistoryService?>? clipboardServiceProvider = null,
        SettingsService? settingsService = null,
        DeskBoxDataBackupService? backupService = null,
        Func<Task>? quiesceBeforeDataRootCommitAsync = null)
    {
        _quickCaptureService = quickCaptureService;
        _localizationService = localizationService;
        _clipboardServiceProvider = clipboardServiceProvider;
        if (settingsService is not null)
        {
            _appDataRootMigrationService = new AppDataRootMigrationService(
                activeSlotsProvider: () => new StoragePathSlotSnapshot(
                    FileWidgetStorageRoot: SettingsService.NormalizeManagedStorageRootPath(
                        settingsService.Settings.FileWidget.DefaultManagedStorageRootPath),
                    AppDataRoot: DeskBoxDataPathService.Current.RootPath,
                    AutomaticBackupRoot: backupService?.EffectiveAutomaticSnapshotDirectory
                                         ?? DeskBoxDataPathService.Current.RecoveryDirectory,
                    CustomWidgetExportRoot: SettingsService.NormalizeCustomWidgetExportRootPath(
                        settingsService.Settings.FileWidget.CustomWidgetExportRootPath)),
                quiesceBeforeCommitAsync: quiesceBeforeDataRootCommitAsync);
        }
    }

    public Task<(int ActiveCount, int RecentCount)> GetQuickCaptureCountsAsync() =>
        _quickCaptureService.GetCountsAsync();

    public async Task ClearQuickCaptureDataAsync()
    {
        await _quickCaptureService.ClearAsync();
        await WidgetFirstRunGuideFactory.EnsureQuickCaptureGuideAsync(
            _quickCaptureService,
            _localizationService);
    }

    public Task ClearQuickCaptureRecentAsync() =>
        _quickCaptureService.ClearRecentAsync();

    public Task<QuickCaptureImageCacheCleanupResult> ClearUnusedQuickCaptureImageCacheAsync() =>
        _quickCaptureService.CleanupUnusedImageCacheAsync();

    public async Task<QuickCaptureImageCacheInfo?> GetQuickCaptureImageCacheInfoAsync() =>
        await _quickCaptureService.GetImageCacheInfoAsync();

    public Task<string?> GetQuickCaptureMirrorFolderAsync() =>
        _quickCaptureService.GetMirrorFolderPathAsync();

    public Task SetQuickCaptureMirrorFolderAsync(string? folderPath) =>
        _quickCaptureService.SetMirrorFolderPathAsync(folderPath);

    public async Task<ClipboardStorageStats?> GetClipboardStorageStatsAsync()
    {
        ClipboardHistoryService? service = _clipboardServiceProvider?.Invoke();
        return service is not null
            ? await service.GetStorageStatsAsync()
            : await ClipboardStore.CalculateDiskStorageStatsAsync();
    }

    public async Task<int> ClearClipboardUnpinnedAsync()
    {
        ClipboardHistoryService? service = _clipboardServiceProvider?.Invoke();
        return service is not null
            ? await service.ClearUnpinnedAsync()
            : await ClipboardStore.ClearDiskUnpinnedAsync();
    }

    public async Task<IReadOnlyList<ClipboardObservedApp>> GetClipboardObservedAppsAsync()
    {
        ClipboardHistoryService? service = _clipboardServiceProvider?.Invoke();
        if (service is not null)
        {
            return await service.GetObservedAppsSnapshotAsync();
        }

        ClipboardStorageStats stats = await ClipboardStore.CalculateDiskStorageStatsAsync();
        return stats.ObservedApps;
    }

    public async Task<AppDataStorageOverviewSnapshot?> GetAppDataStorageOverviewAsync()
    {
        return _appDataRootMigrationService is not null
            ? await _appDataRootMigrationService.GetOverviewAsync()
            : null;
    }

    public async Task<AppDataRootTargetPreview?> PreviewAppDataRootChangeAsync(
        string? candidatePath,
        bool isResetToDefault = false)
    {
        return _appDataRootMigrationService is not null
            ? await _appDataRootMigrationService.PreviewTargetAsync(candidatePath, isResetToDefault)
            : null;
    }

    public Task<AppDataRootCommitResult> CommitAppDataRootChangeAsync(AppDataRootCommitRequest request)
    {
        return _appDataRootMigrationService is not null
            ? _appDataRootMigrationService.CommitChangeAsync(request)
            : Task.FromResult(new AppDataRootCommitResult(false, string.Empty, 0, 0, "Unavailable", null));
    }

    public Task<AppDataLegacyCopyCleanupResult> CleanupLegacyAppDataCopyAsync()
    {
        return _appDataRootMigrationService is not null
            ? _appDataRootMigrationService.CleanupLegacyCopyAsync()
            : Task.FromResult(new AppDataLegacyCopyCleanupResult(false, 0L, 0));
    }
}
