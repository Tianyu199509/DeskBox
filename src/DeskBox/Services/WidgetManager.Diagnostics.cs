using DeskBox.Controls.WidgetContents;
using DeskBox.Platform;

namespace DeskBox.Services;

public sealed partial class WidgetManager
{
    internal IReadOnlyList<FolderWatcherHealthSnapshot> GetFolderWatcherHealthSnapshots()
    {
        return _fileWidgets.Values
            .Select(entry => entry.ViewModel)
            .Concat(_contentWidgets.Values
                .Select(window => window.CurrentContent)
                .OfType<FileWidgetContentAdapter>()
                .Select(content => content.ViewModel))
            .Distinct()
            .SelectMany(viewModel => new[]
            {
                viewModel.FolderWatcherHealth,
                viewModel.PublicFolderWatcherHealth
            })
            .ToArray();
    }

    internal DeskBoxWidgetManagerDiagnostic CreateDiagnosticsSnapshot()
    {
        IReadOnlyList<IDesktopWidgetWindow> windows = GetLoadedDesktopWindows();
        DisplayLayoutTrace.Begin("export", _settingsService.Settings);
        DisplayLayoutTrace.Windows("exported", windows, 0);
        TrayToggleQueueSnapshot queue = _trayToggleRequestQueue.GetSnapshot();
        int loadedGroupedFileCount = _contentWidgets.Values
            .DistinctBy(window => window.WindowHandle)
            .Count(window =>
                window.Identity.IsGroupSurface &&
                window.CurrentContent is FileWidgetContentAdapter);
        DeskBoxFileHostDiagnostic fileHosts = _fileWidgetHostDiagnostics.CreateSnapshot(
            _fileWidgets.Values
                .DistinctBy(session => session.Host.WindowHandle)
                .Count(),
            loadedGroupedFileCount);
        DeskBoxWidgetHostDiagnostic[] hosts = windows
            .OrderBy(window => window.Identity.SurfaceId, StringComparer.Ordinal)
            .Select((window, index) =>
            {
                FileWidgetContentAdapter? fileSurface = _contentWidgets.Values
                    .FirstOrDefault(contentWindow =>
                        contentWindow.WindowHandle == window.WindowHandle)
                    ?.CurrentContent as FileWidgetContentAdapter;
                IntPtr handle = window.WindowHandle;
                bool nativeWindow = handle != IntPtr.Zero && Win32Helper.IsWindow(handle);
                return new DeskBoxWidgetHostDiagnostic(
                    index + 1,
                    window.Identity.WidgetKind,
                    window.Identity.LogKind,
                    window.Identity.IsGroupSurface,
                    window.Visible,
                    window.IsRaisedAboveDesktopLayer,
                    window.IsCompactArrangementActive,
                    fileSurface?.IsImportBusy == true,
                    fileSurface?.ImportBusyElapsedMilliseconds,
                    ToDiagnosticRect(window.AnimationBounds),
                    ToDiagnosticRect(window.RestingAnimationBounds),
                    InputSuppressed: window.IsTrayHideInputSuppressed,
                    NativeVisible: nativeWindow && Win32Helper.IsWindowVisible(handle),
                    DesktopOwned: nativeWindow && WidgetLayerService.IsWindowOwnedByDesktopIconLayer(handle),
                    TopMost: nativeWindow && Win32Helper.IsWindowTopMost(handle),
                    Cloaked: nativeWindow && Win32Helper.IsWindowCloaked(handle));
            })
            .ToArray();

        return new DeskBoxWidgetManagerDiagnostic(
            WidgetsRaisedFromTray,
            SessionState.ToString(),
            IsWidgetInteractionActive,
            LoadedSurfaceCount,
            windows.Count(window => window.Visible),
            fileHosts,
            new DeskBoxTrayQueueDiagnostic(
                queue.PendingCount,
                queue.WorkerRunning,
                queue.TotalRequests,
                queue.EffectiveToggles,
                queue.FoldedNoOpBatches,
                queue.LastSource,
                !string.IsNullOrWhiteSpace(queue.LastError)),
            hosts,
            DesktopHostTopMost: WidgetLayerService.IsDesktopHostTopMost());
    }

    private static DeskBoxDiagnosticRect ToDiagnosticRect(Windows.Foundation.Rect bounds)
    {
        return new DeskBoxDiagnosticRect(
            bounds.X,
            bounds.Y,
            bounds.Width,
            bounds.Height);
    }
}
