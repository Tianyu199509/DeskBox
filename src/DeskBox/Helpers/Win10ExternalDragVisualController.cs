using System.Runtime.CompilerServices;
using System.Runtime.InteropServices.WindowsRuntime;
using DeskBox.Platform.DragDrop;
using DeskBox.Services;
using Microsoft.UI.Xaml;
using Windows.ApplicationModel.DataTransfer;
using Windows.Foundation;
using Windows.Graphics.Imaging;
using Windows.Storage;

namespace DeskBox.Helpers;

/// <summary>
/// Restores a visible file/folder icon during external Explorer/Desktop drags
/// over DeskBox widgets on Windows 10. On Windows 10, <c>DesktopChildSiteBridge</c>
/// stays with WinUI's <c>DataExchange!CDropTargetAdapter</c> so in-app XAML
/// <c>AllowDrop</c> handlers (Todo/QuickCapture/File reorder, tab drops) remain
/// functional, but that Win10 adapter does not invoke <c>IDropTargetHelper</c>
/// to keep Explorer's <c>SysDragImage</c> alive. Supplying the dragged item's
/// icon via <c>DragUIOverride.SetContentFromSoftwareBitmap</c> restores the
/// icon inside WinUI's own visual pipeline without touching Win11 or internal drags.
/// </summary>
internal sealed class Win10ExternalDragVisualController
{
    private const int StorageItemsProbeTimeoutMs = 200;
    private const int IconRenderTimeoutMs = 250;

    private static readonly ConditionalWeakTable<UIElement, Win10ExternalDragVisualController> s_controllers = new();

    private long _generation;
    private long _eventSequence;
    private long _activeGestureEpoch = -1;
    private bool _resolveStarted;
    private bool _appliedDuringDragOver;
    private object? _lastAppliedDragOverSource;
    private DataPackageOperation _lastAppliedDragOverOperation = DataPackageOperation.None;
    private SoftwareBitmap? _cachedBitmap;
    private Point _cachedAnchor;

    private DragEventHandler? _attachedDragEnterHandler;
    private DragEventHandler? _attachedDragOverHandler;
    private DragEventHandler? _attachedDragLeaveHandler;
    private DragEventHandler? _attachedDropHandler;

    internal static bool ShouldSynthesizeExternalDragVisual(
        bool isWindows11OrLater,
        bool hasActiveNativeShellDragWindow,
        bool hasActiveDeskBoxDrag,
        bool isInternalFileDrag,
        bool containsStorageItems) =>
        !isWindows11OrLater &&
        !hasActiveNativeShellDragWindow &&
        !hasActiveDeskBoxDrag &&
        !isInternalFileDrag &&
        containsStorageItems;

    internal static bool ShouldReapplyCachedBitmap(
        bool isDragOver,
        bool appliedDuringDragOver,
        object? lastAppliedDragOverSource,
        object? currentSource,
        DataPackageOperation lastAppliedDragOverOperation,
        DataPackageOperation currentOperation) =>
        !isDragOver ||
        !appliedDuringDragOver ||
        !ReferenceEquals(lastAppliedDragOverSource, currentSource) ||
        lastAppliedDragOverOperation != currentOperation;

    internal static Point ComputeAnchorPointDip(int widthPx, int heightPx, double dpiScale)
    {
        double scale = double.IsFinite(dpiScale) ? Math.Clamp(dpiScale, 1.0, 4.0) : 1.0;
        double widthDip = widthPx / scale;
        double heightDip = heightPx / scale;
        return new Point(widthDip * 0.5, heightDip * 0.55);
    }

    internal static void Attach(
        UIElement hostRoot,
        Func<bool> hasActiveNativeShellDragWindowProbe)
    {
        if (WindowsCompatibilityService.IsWindows11OrLater)
        {
            return;
        }

        Win10ExternalDragVisualController controller = GetOrCreate(hostRoot);
        controller.AttachHandlers(hostRoot, hasActiveNativeShellDragWindowProbe);
    }

    internal static void Detach(UIElement? hostRoot)
    {
        if (hostRoot is not null && s_controllers.TryGetValue(hostRoot, out Win10ExternalDragVisualController? controller))
        {
            controller.DetachHandlers(hostRoot);
            controller.ResetCore();
        }
    }

    internal static void OnDragEnter(
        UIElement hostRoot,
        DragEventArgs e,
        bool hasActiveNativeShellDragWindow,
        long gestureEpoch = 0)
    {
        if (!ShouldActivate(e, hasActiveNativeShellDragWindow))
        {
            return;
        }

        Win10ExternalDragVisualController controller = GetOrCreate(hostRoot);
        controller.HandleDragEvent(hostRoot, e, gestureEpoch, isDragOver: false);
    }

    internal static void OnDragOver(
        UIElement hostRoot,
        DragEventArgs e,
        bool hasActiveNativeShellDragWindow,
        long gestureEpoch = 0)
    {
        if (!ShouldActivate(e, hasActiveNativeShellDragWindow))
        {
            return;
        }

        Win10ExternalDragVisualController controller = GetOrCreate(hostRoot);
        controller.HandleDragEvent(hostRoot, e, gestureEpoch, isDragOver: true);
    }

    internal static void OnDragLeave(UIElement? hostRoot)
    {
        if (hostRoot is not null && s_controllers.TryGetValue(hostRoot, out Win10ExternalDragVisualController? controller))
        {
            controller.ScheduleLeaveReset(hostRoot);
        }
    }

    internal static void Reset(UIElement? hostRoot)
    {
        if (hostRoot is not null && s_controllers.TryGetValue(hostRoot, out Win10ExternalDragVisualController? controller))
        {
            controller.ResetCore();
        }
    }

    private static Win10ExternalDragVisualController GetOrCreate(UIElement hostRoot) =>
        s_controllers.GetValue(hostRoot, static _ => new Win10ExternalDragVisualController());

    private void AttachHandlers(
        UIElement hostRoot,
        Func<bool> hasActiveNativeShellDragWindowProbe)
    {
        if (_attachedDragEnterHandler is not null)
        {
            return;
        }

        _attachedDragEnterHandler = (_, e) => OnDragEnter(
            hostRoot,
            e,
            hasActiveNativeShellDragWindowProbe());
        _attachedDragOverHandler = (_, e) => OnDragOver(
            hostRoot,
            e,
            hasActiveNativeShellDragWindowProbe());
        _attachedDragLeaveHandler = (_, _) => OnDragLeave(hostRoot);
        _attachedDropHandler = (_, _) => Reset(hostRoot);

        hostRoot.AddHandler(UIElement.DragEnterEvent, _attachedDragEnterHandler, handledEventsToo: true);
        hostRoot.AddHandler(UIElement.DragOverEvent, _attachedDragOverHandler, handledEventsToo: true);
        hostRoot.AddHandler(UIElement.DragLeaveEvent, _attachedDragLeaveHandler, handledEventsToo: true);
        hostRoot.AddHandler(UIElement.DropEvent, _attachedDropHandler, handledEventsToo: true);
    }

    private void DetachHandlers(UIElement hostRoot)
    {
        if (_attachedDragEnterHandler is null)
        {
            return;
        }

        hostRoot.RemoveHandler(UIElement.DragEnterEvent, _attachedDragEnterHandler);
        hostRoot.RemoveHandler(UIElement.DragOverEvent, _attachedDragOverHandler!);
        hostRoot.RemoveHandler(UIElement.DragLeaveEvent, _attachedDragLeaveHandler!);
        hostRoot.RemoveHandler(UIElement.DropEvent, _attachedDropHandler!);
        _attachedDragEnterHandler = null;
        _attachedDragOverHandler = null;
        _attachedDragLeaveHandler = null;
        _attachedDropHandler = null;
    }

    private static bool ShouldActivate(DragEventArgs e, bool hasActiveNativeShellDragWindow)
    {
        if (WindowsCompatibilityService.IsWindows11OrLater ||
            hasActiveNativeShellDragWindow ||
            NativeDropTarget.HasAnyActiveShellDragWindow ||
            ActiveDeskBoxDragRegistry.HasActiveDrag ||
            e.DataView is null)
        {
            return false;
        }

        bool containsStorageItems;
        try
        {
            containsStorageItems = e.DataView.Contains(StandardDataFormats.StorageItems);
        }
        catch
        {
            return false;
        }

        return ShouldSynthesizeExternalDragVisual(
            isWindows11OrLater: false,
            hasActiveNativeShellDragWindow: false,
            hasActiveDeskBoxDrag: false,
            isInternalFileDrag: DeskBoxDragData.IsInternalFileDrag(e.DataView),
            containsStorageItems: containsStorageItems);
    }

    private void HandleDragEvent(
        UIElement hostRoot,
        DragEventArgs e,
        long gestureEpoch,
        bool isDragOver)
    {
        _eventSequence++;
        if (gestureEpoch > 0 && _activeGestureEpoch != gestureEpoch)
        {
            ResetCore();
            _activeGestureEpoch = gestureEpoch;
        }

        if (_cachedBitmap is not null)
        {
            if (ShouldReapplyCachedBitmap(
                isDragOver,
                _appliedDuringDragOver,
                _lastAppliedDragOverSource,
                e.OriginalSource,
                _lastAppliedDragOverOperation,
                e.AcceptedOperation))
            {
                ApplyCachedBitmap(e, isDragOver);
            }

            return;
        }

        if (_resolveStarted)
        {
            return;
        }

        _resolveStarted = true;
        ResolveAndApplyAsync(hostRoot, e, _generation, isDragOver);
    }

    private void ScheduleLeaveReset(UIElement hostRoot)
    {
        long capturedGeneration = _generation;
        long capturedSequence = _eventSequence;
        if (hostRoot.DispatcherQueue is { } dispatcher)
        {
            _ = dispatcher.TryEnqueue(() =>
            {
                if (_generation == capturedGeneration && _eventSequence == capturedSequence)
                {
                    ResetCore();
                }
            });
            return;
        }

        ResetCore();
    }

    private async void ResolveAndApplyAsync(
        UIElement hostRoot,
        DragEventArgs e,
        long capturedGeneration,
        bool isDragOver)
    {
        DragOperationDeferral? deferral = null;
        try
        {
            deferral = e.GetDeferral();
            DataPackageView dataView = e.DataView;
            double dpiScale = hostRoot.XamlRoot?.RasterizationScale is > 0.5 and <= 4.0
                ? hostRoot.XamlRoot.RasterizationScale
                : 1.0;

            IReadOnlyList<IStorageItem>? items = await TryGetStorageItemsBoundedAsync(dataView);
            if (capturedGeneration != _generation || items is null || items.Count == 0)
            {
                return;
            }

            IStorageItem representative = items[0];
            string pathOrName = !string.IsNullOrWhiteSpace(representative.Path)
                ? representative.Path
                : representative.Name;
            if (string.IsNullOrWhiteSpace(pathOrName))
            {
                return;
            }

            bool isDirectory = representative.IsOfType(StorageItemTypes.Folder);
            bool useFileAttributesOnly =
                string.IsNullOrWhiteSpace(representative.Path) ||
                DesktopOutboundDropCoordinator.IsFastNetworkCandidatePath(representative.Path);
            int itemCount = items.Count;

            InboundDragIconBgra? rendered = await TryRenderBgraBoundedAsync(
                pathOrName,
                isDirectory,
                useFileAttributesOnly,
                itemCount,
                dpiScale);
            if (capturedGeneration != _generation || rendered is not { } bgra)
            {
                return;
            }

            SoftwareBitmap bitmap = SoftwareBitmap.CreateCopyFromBuffer(
                bgra.Pixels.AsBuffer(),
                BitmapPixelFormat.Bgra8,
                bgra.Width,
                bgra.Height,
                BitmapAlphaMode.Premultiplied);
            bitmap.DpiX = 96.0 * dpiScale;
            bitmap.DpiY = 96.0 * dpiScale;

            if (capturedGeneration != _generation)
            {
                bitmap.Dispose();
                return;
            }

            _cachedBitmap?.Dispose();
            _cachedBitmap = bitmap;
            _cachedAnchor = ComputeAnchorPointDip(bgra.Width, bgra.Height, dpiScale);
            bool applied = ApplyCachedBitmap(e, isDragOver);
            App.Log(
                $"[DragProtocol] stage=Win10InboundVisual applied={applied} " +
                $"items={itemCount} size={bgra.Width}x{bgra.Height} source={bgra.Source}");
        }
        catch (Exception ex)
        {
            App.LogVerbose($"[DragProtocol] stage=Win10InboundVisualFailed hr=0x{ex.HResult:X8}: {ex.Message}");
        }
        finally
        {
            deferral?.Complete();
        }
    }

    private bool ApplyCachedBitmap(DragEventArgs e, bool isDragOver)
    {
        if (_cachedBitmap is not { } bitmap || e.DragUIOverride is null)
        {
            return false;
        }

        try
        {
            e.DragUIOverride.SetContentFromSoftwareBitmap(bitmap, _cachedAnchor);
            e.DragUIOverride.IsContentVisible = true;
            if (isDragOver)
            {
                _appliedDuringDragOver = true;
                _lastAppliedDragOverSource = e.OriginalSource;
                _lastAppliedDragOverOperation = e.AcceptedOperation;
            }

            return true;
        }
        catch (Exception ex)
        {
            App.LogVerbose($"[DragProtocol] stage=Win10InboundVisualApplyFailed hr=0x{ex.HResult:X8}: {ex.Message}");
            return false;
        }
    }

    private void ResetCore()
    {
        _generation++;
        _activeGestureEpoch = -1;
        _resolveStarted = false;
        _appliedDuringDragOver = false;
        _lastAppliedDragOverSource = null;
        _lastAppliedDragOverOperation = DataPackageOperation.None;
        _cachedBitmap?.Dispose();
        _cachedBitmap = null;
    }

    private static async Task<IReadOnlyList<IStorageItem>?> TryGetStorageItemsBoundedAsync(
        DataPackageView dataView)
    {
        Task<IReadOnlyList<IStorageItem>> task = dataView.GetStorageItemsAsync().AsTask();
        try
        {
            return await task.WaitAsync(TimeSpan.FromMilliseconds(StorageItemsProbeTimeoutMs));
        }
        catch
        {
            _ = task.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
            return null;
        }
    }

    private static async Task<InboundDragIconBgra?> TryRenderBgraBoundedAsync(
        string representativePath,
        bool isDirectory,
        bool useFileAttributesOnly,
        int itemCount,
        double dpiScale)
    {
        Task<InboundDragIconBgra?> task = Task.Run<InboundDragIconBgra?>(() =>
            Win10DragImageHelper.TryRenderInboundDragIconBgra(
                representativePath,
                isDirectory,
                useFileAttributesOnly,
                itemCount,
                dpiScale,
                out InboundDragIconBgra rendered)
                ? rendered
                : null);
        try
        {
            return await task.WaitAsync(TimeSpan.FromMilliseconds(IconRenderTimeoutMs));
        }
        catch
        {
            _ = task.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
            return null;
        }
    }
}
