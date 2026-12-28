namespace DeskBox.Contracts;

using DeskBox.Models;
using DeskBox.Services;

/// <summary>
/// Settings-side surface for Quick Capture and Clipboard data management
/// (counts, clears, cache upkeep), which lives in the main process once the
/// settings UI runs in its own process.
/// </summary>
public interface ISettingsDataActions
{
    /// <summary>Counts of live records and recent items.</summary>
    Task<(int ActiveCount, int RecentCount)> GetQuickCaptureCountsAsync();

    /// <summary>
    /// Clears live notes and recent entries. The empty view supplies guidance without inserting any content.
    /// </summary>
    Task ClearQuickCaptureDataAsync();

    Task ClearQuickCaptureRecentAsync();

    Task<QuickCaptureImageCacheCleanupResult> ClearUnusedQuickCaptureImageCacheAsync();

    Task<QuickCaptureImageCacheInfo?> GetQuickCaptureImageCacheInfoAsync();

    Task<string?> GetQuickCaptureMirrorFolderAsync();

    Task SetQuickCaptureMirrorFolderAsync(string? folderPath);

    Task<ClipboardStorageStats?> GetClipboardStorageStatsAsync();

    Task<int> ClearClipboardUnpinnedAsync();

    Task<IReadOnlyList<ClipboardObservedApp>> GetClipboardObservedAppsAsync();

    Task<AppDataStorageOverviewSnapshot?> GetAppDataStorageOverviewAsync() =>
        Task.FromResult<AppDataStorageOverviewSnapshot?>(null);

    Task<AppDataRootTargetPreview?> PreviewAppDataRootChangeAsync(
        string? candidatePath,
        bool isResetToDefault = false) =>
        Task.FromResult<AppDataRootTargetPreview?>(null);

    Task<AppDataRootCommitResult> CommitAppDataRootChangeAsync(AppDataRootCommitRequest request) =>
        Task.FromResult(new AppDataRootCommitResult(false, string.Empty, 0, 0, "Unsupported", null));

    Task<AppDataLegacyCopyCleanupResult> CleanupLegacyAppDataCopyAsync() =>
        Task.FromResult(new AppDataLegacyCopyCleanupResult(false, 0L, 0));
}
