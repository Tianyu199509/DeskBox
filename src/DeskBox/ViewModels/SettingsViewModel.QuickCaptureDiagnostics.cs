using DeskBox.Services;

namespace DeskBox.ViewModels;

public partial class SettingsViewModel
{
    public async Task RefreshQuickCaptureImageCacheInfoAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken = cancellationToken.CanBeCanceled ? cancellationToken : _lifetimeCts.Token;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            await RefreshQuickCaptureMirrorFolderAsync(cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            await RefreshClearNotesAvailabilityAsync(cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            var info = await _dataActions.GetQuickCaptureImageCacheInfoAsync();
            cancellationToken.ThrowIfCancellationRequested();
            if (info is null)
            {
                _quickCaptureSettingsEditor.UpdateImageCachePresentation(
                    _localizationService.T("Settings.QuickCapture.ImageCacheUnavailable"),
                    canClear: false);
                return;
            }

            if (info.TotalFileCount == 0)
            {
                _quickCaptureSettingsEditor.UpdateImageCachePresentation(
                    _localizationService.T("Settings.QuickCapture.ImageCacheEmpty"),
                    canClear: false);
                return;
            }

            _quickCaptureSettingsEditor.UpdateImageCachePresentation(
                _localizationService.Format(
                    "Settings.QuickCapture.ImageCacheValue",
                    info.TotalFileCount,
                    FormatBytes(info.TotalBytes),
                    info.UnusedFileCount,
                    FormatBytes(info.UnusedBytes)),
                canClear: info.UnusedFileCount > 0);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            App.Log($"[QuickCapture] Failed to refresh image cache info: {ex}");
            _quickCaptureSettingsEditor.UpdateImageCachePresentation(
                _localizationService.T("Settings.QuickCapture.ImageCacheUnavailable"),
                canClear: false);
        }
    }

    // Only request counts when the user opens the file section. Never send
    // note bodies to the settings process, and never offer an empty wipe.
    private async Task RefreshClearNotesAvailabilityAsync(CancellationToken cancellationToken)
    {
        try
        {
            var counts = await _dataActions.GetQuickCaptureCountsAsync();
            cancellationToken.ThrowIfCancellationRequested();
            _quickCaptureSettingsEditor.UpdateNoteCount(counts.ActiveCount, counts.RecentCount);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _quickCaptureSettingsEditor.UpdateNoteCount(0, 0);
            App.LogVerbose($"[QuickCapture] Counts unavailable: {ex.HResult:X8}");
        }
    }

    public async Task RefreshQuickCaptureMirrorFolderAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            string? oldPath = _quickCaptureSettingsEditor.MirrorFolderPath;
            string? mirrorPath = await _dataActions.GetQuickCaptureMirrorFolderAsync();
            cancellationToken.ThrowIfCancellationRequested();
            if (oldPath == _quickCaptureSettingsEditor.MirrorFolderPath)
                _quickCaptureSettingsEditor.UpdateMirrorFolderPresentation(mirrorPath);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            App.Log($"[QuickCapture] Failed to refresh mirror folder path: {ex}");
            _quickCaptureSettingsEditor.UpdateMirrorFolderPresentation(null);
        }
    }
}
