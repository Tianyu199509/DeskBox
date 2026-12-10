using System.Diagnostics;
using System.Runtime.InteropServices.WindowsRuntime;
using DeskBox.Helpers;
using DeskBox.Platform.DragDrop;
using Windows.ApplicationModel.DataTransfer;
using Windows.Foundation;
using Windows.Graphics.Imaging;

namespace DeskBox.Tests;

public sealed class Win10InboundDragVisualTests : IDisposable
{
    private readonly string _tempRoot = Path.Combine(
        Path.GetTempPath(),
        "DeskBoxTests",
        nameof(Win10InboundDragVisualTests),
        Guid.NewGuid().ToString("N"));

    [Theory]
    [InlineData(false, false, false, false, true, true)]
    [InlineData(true, false, false, false, true, false)]
    [InlineData(false, true, false, false, true, false)]
    [InlineData(false, false, true, false, true, false)]
    [InlineData(false, false, false, true, true, false)]
    [InlineData(false, false, false, false, false, false)]
    public void ShouldSynthesizeExternalDragVisual_OnlyActivatesForWin10ExternalStorageItemDrags(
        bool isWindows11OrLater,
        bool hasActiveNativeShellDragWindow,
        bool hasActiveDeskBoxDrag,
        bool isInternalFileDrag,
        bool containsStorageItems,
        bool expected)
    {
        Assert.Equal(
            expected,
            Win10ExternalDragVisualController.ShouldSynthesizeExternalDragVisual(
                isWindows11OrLater,
                hasActiveNativeShellDragWindow,
                hasActiveDeskBoxDrag,
                isInternalFileDrag,
                containsStorageItems));
    }

    [Fact]
    public void ShouldReapplyCachedBitmap_ReappliesOnEnterFirstOverSourceChangeOrOperationChange()
    {
        object sourceA = new();
        object sourceB = new();

        // DragEnter always applies.
        Assert.True(Win10ExternalDragVisualController.ShouldReapplyCachedBitmap(
            isDragOver: false,
            appliedDuringDragOver: true,
            lastAppliedDragOverSource: sourceA,
            currentSource: sourceA,
            lastAppliedDragOverOperation: DataPackageOperation.Move,
            currentOperation: DataPackageOperation.Move));

        // First DragOver after DragEnter applies even when OriginalSource matches.
        Assert.True(Win10ExternalDragVisualController.ShouldReapplyCachedBitmap(
            isDragOver: true,
            appliedDuringDragOver: false,
            lastAppliedDragOverSource: null,
            currentSource: sourceA,
            lastAppliedDragOverOperation: DataPackageOperation.None,
            currentOperation: DataPackageOperation.Move));

        // Steady DragOver over the same element with the same operation skips redundant updates.
        Assert.False(Win10ExternalDragVisualController.ShouldReapplyCachedBitmap(
            isDragOver: true,
            appliedDuringDragOver: true,
            lastAppliedDragOverSource: sourceA,
            currentSource: sourceA,
            lastAppliedDragOverOperation: DataPackageOperation.Move,
            currentOperation: DataPackageOperation.Move));

        // Moving onto a different child element reapplies.
        Assert.True(Win10ExternalDragVisualController.ShouldReapplyCachedBitmap(
            isDragOver: true,
            appliedDuringDragOver: true,
            lastAppliedDragOverSource: sourceA,
            currentSource: sourceB,
            lastAppliedDragOverOperation: DataPackageOperation.Move,
            currentOperation: DataPackageOperation.Move));

        // Changing modifier / drop operation (e.g. Move -> Copy) reapplies.
        Assert.True(Win10ExternalDragVisualController.ShouldReapplyCachedBitmap(
            isDragOver: true,
            appliedDuringDragOver: true,
            lastAppliedDragOverSource: sourceA,
            currentSource: sourceA,
            lastAppliedDragOverOperation: DataPackageOperation.Move,
            currentOperation: DataPackageOperation.Copy));
    }

    [Theory]
    [InlineData(64, 64, 1.0, 32.0, 35.2)]
    [InlineData(80, 80, 1.25, 32.0, 35.2)]
    [InlineData(96, 96, 1.5, 32.0, 35.2)]
    [InlineData(128, 128, 2.0, 32.0, 35.2)]
    [InlineData(64, 64, double.NaN, 32.0, 35.2)]
    public void ComputeAnchorPointDip_ScalesPixelDimensionsBackToDips(
        int widthPx,
        int heightPx,
        double dpiScale,
        double expectedX,
        double expectedY)
    {
        Point anchor = Win10ExternalDragVisualController.ComputeAnchorPointDip(widthPx, heightPx, dpiScale);
        Assert.InRange(anchor.X, expectedX - 0.05, expectedX + 0.05);
        Assert.InRange(anchor.Y, expectedY - 0.05, expectedY + 0.05);
    }

    [Fact]
    public void NormalizeToPremultipliedBgra_PremultipliesStraightAlphaAndPreservesPremultipliedData()
    {
        // Straight alpha sample: semi-transparent bright pixel + transparent garbage + opaque pixel.
        byte[] straight =
        [
            255, 128, 64, 128,   // straight alpha (channel > alpha)
            200, 150, 100, 0,    // transparent with non-zero RGB
            10, 20, 30, 255,     // opaque
        ];

        Win10DragImageHelper.NormalizeToPremultipliedBgra(straight);

        Assert.Equal((byte)128, straight[0]);
        Assert.Equal((byte)64, straight[1]);
        Assert.Equal((byte)32, straight[2]);
        Assert.Equal((byte)128, straight[3]);

        Assert.Equal((byte)0, straight[4]);
        Assert.Equal((byte)0, straight[5]);
        Assert.Equal((byte)0, straight[6]);
        Assert.Equal((byte)0, straight[7]);

        Assert.Equal((byte)10, straight[8]);
        Assert.Equal((byte)20, straight[9]);
        Assert.Equal((byte)30, straight[10]);
        Assert.Equal((byte)255, straight[11]);

        // Already premultiplied buffer must remain identical (idempotent).
        byte[] snapshot = straight.ToArray();
        Win10DragImageHelper.NormalizeToPremultipliedBgra(straight);
        Assert.Equal(snapshot, straight);
    }

    [Fact]
    public async Task TryRenderInboundDragIconBgra_RendersLocalFileDirectoryMultiBadgeAndSoftwareBitmap()
    {
        Directory.CreateDirectory(_tempRoot);
        string sampleFile = Path.Combine(_tempRoot, "sample.txt");
        File.WriteAllText(sampleFile, "win10-inbound-drag");

        // Run on a ThreadPool thread to exercise COM initialization in TryRenderInboundDragIconBgra.
        InboundDragIconBgra single = await Task.Run(() =>
        {
            Assert.True(Win10DragImageHelper.TryRenderInboundDragIconBgra(
                sampleFile,
                isDirectoryHint: false,
                useFileAttributesOnly: false,
                itemCount: 1,
                dpiScale: 1.5,
                out InboundDragIconBgra rendered));
            return rendered;
        });

        Assert.Equal(96, single.Width);
        Assert.Equal(96, single.Height);
        Assert.Equal(96 * 96 * 4, single.Pixels.Length);
        Assert.True(Win10DragImageHelper.HasAnyVisibleAlpha(single.Pixels));
        AssertValidPremultipliedBgra(single.Pixels);

        // Verify WinRT SoftwareBitmap construction + DPI tagging succeeds cleanly.
        using (SoftwareBitmap bitmap = SoftwareBitmap.CreateCopyFromBuffer(
            single.Pixels.AsBuffer(),
            BitmapPixelFormat.Bgra8,
            single.Width,
            single.Height,
            BitmapAlphaMode.Premultiplied))
        {
            bitmap.DpiX = 96.0 * 1.5;
            bitmap.DpiY = 96.0 * 1.5;
            Assert.Equal(96, bitmap.PixelWidth);
            Assert.Equal(96, bitmap.PixelHeight);
            Assert.Equal(BitmapAlphaMode.Premultiplied, bitmap.BitmapAlphaMode);
            Assert.Equal(144.0, bitmap.DpiX);
            Assert.Equal(144.0, bitmap.DpiY);
        }

        // Multi-file badge must alter the pixels and remain valid premultiplied BGRA.
        Assert.True(Win10DragImageHelper.TryRenderInboundDragIconBgra(
            sampleFile,
            isDirectoryHint: false,
            useFileAttributesOnly: false,
            itemCount: 3,
            dpiScale: 1.5,
            out InboundDragIconBgra multi));
        Assert.Equal(single.Width, multi.Width);
        Assert.Equal(single.Height, multi.Height);
        Assert.NotEqual(single.Pixels, multi.Pixels);
        AssertValidPremultipliedBgra(multi.Pixels);

        // Real directory renders cleanly as well.
        Assert.True(Win10DragImageHelper.TryRenderInboundDragIconBgra(
            _tempRoot,
            isDirectoryHint: true,
            useFileAttributesOnly: false,
            itemCount: 1,
            dpiScale: 1.0,
            out InboundDragIconBgra folder));
        Assert.Equal(64, folder.Width);
        Assert.Equal(64, folder.Height);
        Assert.True(Win10DragImageHelper.HasAnyVisibleAlpha(folder.Pixels));
        AssertValidPremultipliedBgra(folder.Pixels);
    }

    [Fact]
    public void TryRenderInboundDragIconBgra_AttributeOnlyUncPathCompletesWithoutNetworkIo()
    {
        var sw = Stopwatch.StartNew();
        bool ok = Win10DragImageHelper.TryRenderInboundDragIconBgra(
            @"\\nonexistent-deskbox-host.invalid\share\quarterly-report.pdf",
            isDirectoryHint: false,
            useFileAttributesOnly: true,
            itemCount: 2,
            dpiScale: 1.0,
            out InboundDragIconBgra rendered);
        sw.Stop();

        Assert.True(ok);
        Assert.Equal("shgfi-attributes", rendered.Source);
        Assert.Equal(64, rendered.Width);
        Assert.Equal(64, rendered.Height);
        Assert.True(Win10DragImageHelper.HasAnyVisibleAlpha(rendered.Pixels));
        AssertValidPremultipliedBgra(rendered.Pixels);
        Assert.True(
            sw.Elapsed < TimeSpan.FromSeconds(2),
            $"Attribute-only icon render should not hit the network, took {sw.ElapsedMilliseconds} ms.");
    }

    [Fact]
    public void Win10InboundVisualController_IsWiredIntoContentWidgetWindowAndStackPopoverHost()
    {
        string contentDragDrop = File.ReadAllText(
            TestPaths.FromRepository("src/DeskBox/Views/ContentWidgetWindow.NativeDragDrop.cs"));
        string popoverHost = File.ReadAllText(
            TestPaths.FromRepository("src/DeskBox/Views/StackPopoverHostWindow.cs"));

        Assert.Contains("Win10ExternalDragVisualController.OnDragEnter(", contentDragDrop, StringComparison.Ordinal);
        Assert.Contains("Win10ExternalDragVisualController.OnDragOver(", contentDragDrop, StringComparison.Ordinal);
        Assert.Contains("Win10ExternalDragVisualController.OnDragLeave(RootGrid);", contentDragDrop, StringComparison.Ordinal);
        Assert.Contains("Win10ExternalDragVisualController.Reset(RootGrid);", contentDragDrop, StringComparison.Ordinal);

        Assert.Contains("Win10ExternalDragVisualController.Attach(", popoverHost, StringComparison.Ordinal);
        Assert.Contains("Win10ExternalDragVisualController.Reset(_hostRoot);", popoverHost, StringComparison.Ordinal);
        Assert.Contains("Win10ExternalDragVisualController.Detach(_hostRoot);", popoverHost, StringComparison.Ordinal);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
            {
                Directory.Delete(_tempRoot, recursive: true);
            }
        }
        catch
        {
            // Best-effort temp cleanup.
        }
    }

    private static void AssertValidPremultipliedBgra(ReadOnlySpan<byte> pixels)
    {
        Assert.Equal(0, pixels.Length % 4);
        for (int i = 0; i < pixels.Length; i += 4)
        {
            byte b = pixels[i];
            byte g = pixels[i + 1];
            byte r = pixels[i + 2];
            byte a = pixels[i + 3];
            Assert.True(
                b <= a && g <= a && r <= a,
                $"Pixel {i / 4} violated premultiplied BGRA invariant: B={b}, G={g}, R={r}, A={a}.");
        }
    }
}
