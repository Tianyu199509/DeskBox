using System.Runtime.InteropServices.WindowsRuntime;
using DeskBox.Helpers;
using DeskBox.Models;
using DeskBox.ViewModels;
using DeskBox.Services.DragDrop;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Graphics.Imaging;

namespace DeskBox.Controls.WidgetContents;

public sealed partial class FileSurfaceContent
{
    // The only retained artwork is a small, per-gesture snapshot of at most
    // three icons. Never render the tile (label, selection, badges) or reopen
    // user files, shell handlers or the system clipboard to draw a preview.
    private IconCapture? _platformCapture;
    private SoftwareBitmap? _platformDragBitmap;

    private sealed record IconLayer(string Path, long Version, FileIconArtwork.Kind Fallback,
        Task<DragIconFrame?>? Rendering);

    private sealed class IconCapture(IconLayer[] layers)
    {
        internal async Task GiveFirstFrameAsync(CancellationToken token)
        {
            if (layers[0].Rendering is { IsCompleted: false } first)
            {
                // A slow composition frame must never stall the drag. Other
                // layers can fall back independently if they aren't ready.
                await Task.WhenAny(first, Task.Delay(28, token));
                token.ThrowIfCancellationRequested();
            }
        }

        internal DragIconFrame[]? Resolve(IReadOnlyList<WidgetItem> items, WidgetItem? pressed)
        {
            if (items.Count == 0 || layers.Length != Math.Min(DragIconComposer.MaxLayers, items.Count) ||
                (pressed != null && !string.Equals(pressed.Path, layers[0].Path, StringComparison.Ordinal)))
                return null;
            var output = new DragIconFrame[layers.Length];
            for (int i = 0; i < layers.Length; i++)
            {
                IconLayer layer = layers[i];
                bool matches = false;
                foreach (var item in items)
                    if (item.Path == layer.Path && item.LastWriteTimeUtcTicks == layer.Version)
                    {
                        matches = true;
                        break;
                    }
                if (!matches) return null;
                output[i] = layer.Rendering is { IsCompletedSuccessfully: true, Result: { } frame }
                    ? frame : DragIconFrame.Fallback(layer.Fallback);
            }
            return output;
        }
    }

    private IconCapture? BeginIconCapture(WidgetItem pressed, IReadOnlyList<WidgetItem> selection)
    {
        if (!Win10FileDragPolicy.Enabled || pressed is WidgetStackItem || selection.Count == 0) return null;
        try
        {
            int edge = (int)Math.Round(DragIconComposer.IconDip * Math.Clamp(XamlRoot?.RasterizationScale ?? 1, 1, 4));
            var layers = new IconLayer[Math.Min(DragIconComposer.MaxLayers, selection.Count)];
            int index = 0;
            void Add(WidgetItem item)
            {
                Image? icon = null;
                foreach (var border in _itemSurfaces)
                {
                    if (!ReferenceEquals(border.DataContext, item) || !border.IsLoaded) continue;
                    icon = FileItemSurface.FindOwner(border)?.DragArtwork;
                    if (icon is not null) break;
                }
                var kind = FileIconArtwork.ForFile(item.Path, item.IsFolder, item.IsShortcut);
                layers[index++] = new(item.Path, item.LastWriteTimeUtcTicks, kind,
                    icon is null ? null : SnapshotIconAsync(icon, item, edge));
            }

            Add(pressed);
            foreach (var item in selection)
            {
                if (index == layers.Length) break;
                if (!ReferenceEquals(item, pressed)) Add(item);
            }
            return index == layers.Length ? new(layers) : null;
        }
        catch (Exception ex)
        {
            App.LogVerbose($"[DragProtocol] stage=IconCaptureUnavailable hr={ex.HResult:X8}");
            return null;
        }
    }

    private static async Task<DragIconFrame?> SnapshotIconAsync(Image image, WidgetItem item, int edge)
    {
        try
        {
            var source = image.Source;
            if (!image.IsLoaded || !ReferenceEquals(image.DataContext, item) ||
                !ReferenceEquals(source, item.DisplayIcon)) return null;
            if (source is not BitmapSource bitmap) return null;
            var (width, height) = DragIconComposer.RenderSize(bitmap.PixelWidth, bitmap.PixelHeight, edge);
            if (width == 0 || height == 0) return null;
            var snapshot = new RenderTargetBitmap();
            await snapshot.RenderAsync(image, width, height);
            if (!image.IsLoaded || !ReferenceEquals(image.DataContext, item) ||
                !ReferenceEquals(image.Source, source)) return null;
            var pixels = (await snapshot.GetPixelsAsync()).ToArray();
            if (!ReferenceEquals(image.DataContext, item) || !ReferenceEquals(image.Source, source)) return null;
            var frame = new DragIconFrame(pixels, snapshot.PixelWidth, snapshot.PixelHeight);
            if (frame.Valid)
                for (int i = 3; i < pixels.Length; i += 4)
                    if (pixels[i] != 0) return frame;
        }
        catch (Exception ex)
        {
            App.LogVerbose($"[DragProtocol] stage=IconSnapshotUnavailable hr={ex.HResult:X8}");
        }
        return null;
    }

    private static DragIconFrame[] ResolveDragIcons(IconCapture? capture,
        IReadOnlyList<WidgetItem> items, WidgetItem? pressed)
    {
        if (capture?.Resolve(items, pressed) is { } snapshot) return snapshot;
        var icons = new DragIconFrame[Math.Min(DragIconComposer.MaxLayers, items.Count)];
        for (int i = 0; i < icons.Length; i++)
        {
            var item = items[i];
            icons[i] = DragIconFrame.Fallback(FileIconArtwork.ForFile(item.Path, item.IsFolder, item.IsShortcut));
        }
        return icons;
    }

    private bool TryUseWin10Preview(DragStartingEventArgs e, WidgetItem[] items)
    {
        if (!Win10FileDragPolicy.Enabled || items.Length == 0) return false;
        try
        {
            var capture = _platformCapture;
            _platformCapture = null;
            if (items.Length == 1 && items[0].Icon is { PixelWidth: > 0, PixelHeight: > 0 } displayed)
            {
                e.DragUI.SetContentFromBitmapImage(displayed);
                return true;
            }
            var frames = capture?.Resolve(items, null);
            if (frames is null) return false;
            double scale = Math.Clamp(XamlRoot?.RasterizationScale ?? 1, 1, 4);
            var image = DragIconComposer.Compose(frames, scale);
            _platformDragBitmap?.Dispose();
            _platformDragBitmap = SoftwareBitmap.CreateCopyFromBuffer(image.Pixels.AsBuffer(),
                BitmapPixelFormat.Bgra8, image.Width, image.Height, BitmapAlphaMode.Premultiplied);
            e.DragUI.SetContentFromSoftwareBitmap(_platformDragBitmap,
                new Windows.Foundation.Point(image.OffsetX / scale, image.OffsetY / scale));
            return true;
        }
        catch (Exception ex)
        {
            Interlocked.Exchange(ref _platformDragBitmap, null)?.Dispose();
            App.LogVerbose($"[DragProtocol] stage=IconPreviewUnavailable hr={ex.HResult:X8}");
            return false;
        }
    }
}
