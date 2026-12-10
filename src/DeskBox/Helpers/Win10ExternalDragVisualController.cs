using System.Runtime.CompilerServices;
using System.Runtime.InteropServices.WindowsRuntime;
using DeskBox.Services;
using DeskBox.Services.DragDrop;
using Microsoft.UI.Xaml;
using Windows.ApplicationModel.DataTransfer;
using Windows.Foundation;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace DeskBox.Helpers;

/// <summary>
/// Windows 10 only: shows the drag source's own image while an external
/// Explorer/Desktop file drag is over a DeskBox window.
/// <para>
/// On Windows 10 the child <c>DesktopChildSiteBridge</c> stays registered to
/// WinUI's drop target so in-window XAML drops (Todo/QuickCapture reorder, tab
/// drops) keep working. That target never forwards to <c>IDropTargetHelper</c>,
/// so Explorer's drag image disappears on entry. This class reads the source's
/// <see cref="ShellDragImageBits"/> payload (a memory blob; no dragged file is
/// touched or materialized) and supplies it through
/// <c>DragUIOverride.SetContentFromSoftwareBitmap</c>.
/// </para>
/// <para>
/// Ordering rules (field-proven on Win10 19045): content changes are applied
/// only synchronously inside DragEnter/DragOver — never on deferred event args
/// after an await — and every event re-applies the current gesture's bitmap or
/// hides content, because WinUI keeps the previous gesture's override content
/// and would otherwise show it.
/// </para>
/// </summary>
internal static class Win10ExternalDragVisualController
{
    private const int FetchTimeoutMs = 500;

    private static readonly ConditionalWeakTable<UIElement, Host> s_hosts = new();

    internal static bool IsExternalShellFileDrag(
        bool isWindows11OrLater,
        bool hasNativeShellDragVisual,
        bool hasActiveDeskBoxDrag,
        bool isDeskBoxPackage,
        bool containsStorageItems) =>
        !isWindows11OrLater &&
        !hasNativeShellDragVisual &&
        !hasActiveDeskBoxDrag &&
        !isDeskBoxPackage &&
        containsStorageItems;

    /// <summary>
    /// <c>ptOffset</c> is the cursor position inside the source image in physical
    /// pixels; <c>DragUIOverride</c> anchors are DIPs.
    /// </summary>
    internal static Point ComputeAnchorDip(int offsetXPx, int offsetYPx, double rasterizationScale)
    {
        double scale = double.IsFinite(rasterizationScale)
            ? Math.Clamp(rasterizationScale, 0.5, 4.0)
            : 1.0;
        return new Point(offsetXPx / scale, offsetYPx / scale);
    }

    internal static void Attach(UIElement root)
    {
        if (WindowsCompatibilityService.IsWindows11OrLater ||
            s_hosts.TryGetValue(root, out _))
        {
            return;
        }

        s_hosts.Add(root, new Host(root));
    }

    internal static void Detach(UIElement? root)
    {
        if (root is not null && s_hosts.TryGetValue(root, out Host? host))
        {
            host.Dispose();
            s_hosts.Remove(root);
        }
    }

    private sealed class Host : IDisposable
    {
        private readonly UIElement _root;
        private readonly DragEventHandler _enterOrOverHandler;
        private readonly DragEventHandler _leaveHandler;
        private readonly DragEventHandler _dropHandler;

        private DataPackageView? _view;
        private SoftwareBitmap? _bitmap;
        private Point _anchor;
        private bool _fetching;
        private bool _unavailable;
        private bool _loggedApplied;
        private long _eventSequence;

        internal Host(UIElement root)
        {
            _root = root;
            _enterOrOverHandler = OnDragEnterOrOver;
            _leaveHandler = OnDragLeave;
            _dropHandler = (_, _) => Release();
            root.AddHandler(UIElement.DragEnterEvent, _enterOrOverHandler, handledEventsToo: true);
            root.AddHandler(UIElement.DragOverEvent, _enterOrOverHandler, handledEventsToo: true);
            root.AddHandler(UIElement.DragLeaveEvent, _leaveHandler, handledEventsToo: true);
            root.AddHandler(UIElement.DropEvent, _dropHandler, handledEventsToo: true);
        }

        public void Dispose()
        {
            _root.RemoveHandler(UIElement.DragEnterEvent, _enterOrOverHandler);
            _root.RemoveHandler(UIElement.DragOverEvent, _enterOrOverHandler);
            _root.RemoveHandler(UIElement.DragLeaveEvent, _leaveHandler);
            _root.RemoveHandler(UIElement.DropEvent, _dropHandler);
            Release();
        }

        private void OnDragEnterOrOver(object sender, DragEventArgs e)
        {
            if (e.DragUIOverride is not { } dragUi || !ShouldHandle(e.DataView))
            {
                return;
            }

            _eventSequence++;
            if (!ReferenceEquals(_view, e.DataView))
            {
                Release();
                _view = e.DataView;
            }

            if (_bitmap is { } bitmap)
            {
                try
                {
                    dragUi.SetContentFromSoftwareBitmap(bitmap, _anchor);
                    dragUi.IsContentVisible = true;
                    if (!_loggedApplied)
                    {
                        _loggedApplied = true;
                        App.Log($"[DragProtocol] stage=Win10InboundVisual result=applied size={bitmap.PixelWidth}x{bitmap.PixelHeight}");
                    }
                }
                catch (Exception ex)
                {
                    dragUi.IsContentVisible = false;
                    App.LogVerbose($"[DragProtocol] stage=Win10InboundVisual result=apply-failed hr=0x{ex.HResult:X8}");
                }

                return;
            }

            // Nothing for this gesture (yet): never let a previous gesture's
            // content show through.
            dragUi.IsContentVisible = false;
            if (!_fetching && !_unavailable)
            {
                _fetching = true;
                FetchAsync(e.DataView);
            }
        }

        private void OnDragLeave(object sender, DragEventArgs e)
        {
            // DragLeave also bubbles when the pointer moves between children;
            // the matching DragEnter arrives in the same input dispatch, so only
            // release when no further event followed.
            long sequence = _eventSequence;
            if (_root.DispatcherQueue?.TryEnqueue(() =>
                {
                    if (_eventSequence == sequence)
                    {
                        Release();
                    }
                }) != true)
            {
                Release();
            }
        }

        private static bool ShouldHandle(DataPackageView? view)
        {
            if (view is null)
            {
                return false;
            }

            try
            {
                return IsExternalShellFileDrag(
                    WindowsCompatibilityService.IsWindows11OrLater,
                    NativeDropTarget.HasAnyActiveShellDragWindow,
                    ActiveDeskBoxDragRegistry.HasActiveDrag,
                    isDeskBoxPackage:
                        view.Properties.ContainsKey(DeskBoxDragData.SourceWidgetIdProperty) ||
                        DeskBoxDragData.IsInternalFileDrag(view),
                    containsStorageItems: view.Contains(StandardDataFormats.StorageItems));
            }
            catch
            {
                return false;
            }
        }

        private async void FetchAsync(DataPackageView view)
        {
            try
            {
                if (!view.Contains(ShellDragImageBits.FormatId))
                {
                    MarkUnavailable(view, "missing-format", $"formats={string.Join(',', view.AvailableFormats)}");
                    return;
                }

                byte[]? payload = await ReadPayloadAsync(view)
                    .WaitAsync(TimeSpan.FromMilliseconds(FetchTimeoutMs));
                if (!ReferenceEquals(view, _view))
                {
                    return;
                }

                if (payload is null || !ShellDragImageBits.TryParse(payload, out ShellDragImage image))
                {
                    MarkUnavailable(view, "parse-failed", $"bytes={payload?.Length ?? 0}");
                    return;
                }

                double scale = _root.XamlRoot?.RasterizationScale ?? 1.0;
                if (!(scale > 0))
                {
                    scale = 1.0;
                }

                SoftwareBitmap bitmap = SoftwareBitmap.CreateCopyFromBuffer(
                    image.Pixels.AsBuffer(),
                    BitmapPixelFormat.Bgra8,
                    image.Width,
                    image.Height,
                    BitmapAlphaMode.Premultiplied);
                bitmap.DpiX = 96.0 * scale;
                bitmap.DpiY = 96.0 * scale;
                _bitmap = bitmap;
                _anchor = ComputeAnchorDip(image.OffsetX, image.OffsetY, scale);
                App.Log(
                    $"[DragProtocol] stage=Win10InboundVisual result=ready size={image.Width}x{image.Height} " +
                    $"offset={image.OffsetX},{image.OffsetY} scale={scale:0.##}");
            }
            catch (Exception ex)
            {
                MarkUnavailable(view, ex is TimeoutException ? "timeout" : "error", $"hr=0x{ex.HResult:X8}");
            }
            finally
            {
                if (ReferenceEquals(view, _view))
                {
                    _fetching = false;
                }
            }
        }

        private static async Task<byte[]?> ReadPayloadAsync(DataPackageView view)
        {
            if (await view.GetDataAsync(ShellDragImageBits.FormatId) is not IRandomAccessStream stream)
            {
                return null;
            }

            using (stream)
            {
                ulong size = stream.Size;
                if (size == 0 || size > ShellDragImageBits.MaxPayloadBytes)
                {
                    return null;
                }

                using IInputStream input = stream.GetInputStreamAt(0);
                using var reader = new DataReader(input);
                uint loaded = await reader.LoadAsync((uint)size);
                if (loaded != size)
                {
                    return null;
                }

                byte[] payload = new byte[loaded];
                reader.ReadBytes(payload);
                return payload;
            }
        }

        private void MarkUnavailable(DataPackageView view, string result, string detail)
        {
            if (!ReferenceEquals(view, _view))
            {
                return;
            }

            _unavailable = true;
            App.Log($"[DragProtocol] stage=Win10InboundVisual result={result} {detail}");
        }

        private void Release()
        {
            // Do not Dispose the bitmap: WinUI may still hold it for the
            // in-flight drag visual. Dropping the reference is enough.
            _view = null;
            _bitmap = null;
            _fetching = false;
            _unavailable = false;
            _loggedApplied = false;
        }
    }
}
