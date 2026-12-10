using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using DeskBox.Helpers;
using DeskBox.Platform;
using DeskBox.Services.DragDrop;
using Windows.Foundation;
using Windows.Graphics.Imaging;

namespace DeskBox.Tests;

public sealed class Win10InboundDragVisualTests
{
    [Theory]
    [InlineData(false, false, false, false, true, true)]
    [InlineData(true, false, false, false, true, false)]
    [InlineData(false, true, false, false, true, false)]
    [InlineData(false, false, true, false, true, false)]
    [InlineData(false, false, false, true, true, false)]
    [InlineData(false, false, false, false, false, false)]
    public void IsExternalShellFileDrag_OnlyMatchesWin10ExternalFileDragsWithoutNativeShellVisual(
        bool isWindows11OrLater,
        bool hasNativeShellDragVisual,
        bool hasActiveDeskBoxDrag,
        bool isDeskBoxPackage,
        bool containsStorageItems,
        bool expected)
    {
        Assert.Equal(
            expected,
            Win10ExternalDragVisualController.IsExternalShellFileDrag(
                isWindows11OrLater,
                hasNativeShellDragVisual,
                hasActiveDeskBoxDrag,
                isDeskBoxPackage,
                containsStorageItems));
    }

    [Theory]
    [InlineData(38, 38, 1.0, 38.0, 38.0)]
    [InlineData(57, 57, 1.5, 38.0, 38.0)]
    [InlineData(76, 40, 2.0, 38.0, 20.0)]
    [InlineData(38, 38, double.NaN, 38.0, 38.0)]
    public void ComputeAnchorDip_ConvertsSourcePixelOffsetToDips(
        int offsetX,
        int offsetY,
        double scale,
        double expectedX,
        double expectedY)
    {
        Point anchor = Win10ExternalDragVisualController.ComputeAnchorDip(offsetX, offsetY, scale);
        Assert.Equal(expectedX, anchor.X, 3);
        Assert.Equal(expectedY, anchor.Y, 3);
    }

    [Theory]
    [InlineData(24)]
    [InlineData(32)]
    public void TryParse_FlipsBottomUpRowsAndReadsOffset(int headerBytes)
    {
        // 2x2 image; stored bottom-up: first stored row is the visual bottom row.
        byte[] payload = BuildPayload(
            headerBytes,
            width: 2,
            height: 2,
            offsetX: 1,
            offsetY: 2,
            storedRows:
            [
                [0, 0, 0, 0, 0, 0, 0, 0],                     // bottom row: transparent
                [0, 0, 255, 255, 0, 0, 128, 128],             // top row: opaque red, half red
            ]);

        Assert.True(ShellDragImageBits.TryParse(payload, out ShellDragImage image));
        Assert.Equal(2, image.Width);
        Assert.Equal(2, image.Height);
        Assert.Equal(1, image.OffsetX);
        Assert.Equal(2, image.OffsetY);
        Assert.Equal(new byte[] { 0, 0, 255, 255, 0, 0, 128, 128 }, image.Pixels[..8]);
        Assert.Equal(new byte[8], image.Pixels[8..]);
    }

    [Fact]
    public void TryParse_PremultipliesStraightAlphaAndClampsOffset()
    {
        byte[] payload = BuildPayload(
            24,
            width: 1,
            height: 1,
            offsetX: 50,
            offsetY: -3,
            storedRows: [[255, 128, 64, 128]]);

        Assert.True(ShellDragImageBits.TryParse(payload, out ShellDragImage image));
        Assert.Equal(new byte[] { 128, 64, 32, 128 }, image.Pixels);
        Assert.Equal(1, image.OffsetX);
        Assert.Equal(0, image.OffsetY);
    }

    [Fact]
    public void TryParse_RejectsMalformedOrInvisiblePayloads()
    {
        Assert.False(ShellDragImageBits.TryParse(new byte[23], out _));
        Assert.False(ShellDragImageBits.TryParse(BuildPayload(24, 0, 1, 0, 0, []), out _));
        Assert.False(ShellDragImageBits.TryParse(BuildPayload(24, -1, 1, 0, 0, []), out _));

        byte[] oversize = new byte[24];
        BinaryPrimitives.WriteInt32LittleEndian(oversize, ShellDragImageBits.MaxDimension + 1);
        BinaryPrimitives.WriteInt32LittleEndian(oversize.AsSpan(4), 1);
        Assert.False(ShellDragImageBits.TryParse(oversize, out _));

        // Header length that matches neither known SHDRAGIMAGE layout.
        Assert.False(ShellDragImageBits.TryParse(
            BuildPayload(28, 1, 1, 0, 0, [[0, 0, 255, 255]]),
            out _));

        // Fully transparent (color-key-only) images are not shown.
        Assert.False(ShellDragImageBits.TryParse(
            BuildPayload(24, 1, 1, 0, 0, [[10, 20, 30, 0]]),
            out _));
    }

    [Fact]
    public void ShellSerializedDragImageBits_RoundTripThroughParserAndSoftwareBitmap()
    {
        // Ground truth from the real Shell drag-image manager: a known top-down
        // image (top half opaque red, bottom half transparent) goes in through
        // IDragSourceHelper::InitializeFromBitmap and is read back from the data
        // object's "DragImageBits" format exactly as a drop target receives it.
        const int width = 40;
        const int height = 24;
        byte[]? payload = null;
        Exception? error = null;
        var thread = new Thread(() =>
        {
            try
            {
                payload = ShellRoundTrip(width, height, offsetX: 5, offsetY: 7);
            }
            catch (Exception ex)
            {
                error = ex;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(15)));
        Assert.Null(error);
        Assert.NotNull(payload);

        Assert.True(ShellDragImageBits.TryParse(payload, out ShellDragImage image));
        Assert.Equal(width, image.Width);
        Assert.Equal(height, image.Height);
        Assert.Equal(5, image.OffsetX);
        Assert.Equal(7, image.OffsetY);

        // The Shell bakes its standard ghost opacity (~75%) into the serialized
        // bits, so assert orientation, not an exact alpha: the visual top half is
        // translucent red and the bottom half fully transparent.
        int stride = width * 4;
        for (int y = 0; y < height; y++)
        {
            int center = (y * stride) + ((width / 2) * 4);
            byte alpha = image.Pixels[center + 3];
            if (y < height / 2)
            {
                Assert.True(
                    alpha >= 128 && image.Pixels[center + 2] == alpha,
                    $"Row {y}: alpha {alpha}, red {image.Pixels[center + 2]}; top rows must hold the red half.");
            }
            else
            {
                Assert.True(alpha == 0, $"Row {y}: alpha {alpha}; bottom rows must be transparent.");
            }
        }

        using SoftwareBitmap bitmap = SoftwareBitmap.CreateCopyFromBuffer(
            image.Pixels.AsBuffer(),
            BitmapPixelFormat.Bgra8,
            image.Width,
            image.Height,
            BitmapAlphaMode.Premultiplied);
        Assert.Equal(width, bitmap.PixelWidth);
        Assert.Equal(height, bitmap.PixelHeight);
    }

    private static byte[] BuildPayload(
        int headerBytes,
        int width,
        int height,
        int offsetX,
        int offsetY,
        byte[][] storedRows)
    {
        int pixelBytes = storedRows.Sum(static row => row.Length);
        byte[] payload = new byte[headerBytes + pixelBytes];
        BinaryPrimitives.WriteInt32LittleEndian(payload, width);
        BinaryPrimitives.WriteInt32LittleEndian(payload.AsSpan(4), height);
        BinaryPrimitives.WriteInt32LittleEndian(payload.AsSpan(8), offsetX);
        BinaryPrimitives.WriteInt32LittleEndian(payload.AsSpan(12), offsetY);
        int cursor = headerBytes;
        foreach (byte[] row in storedRows)
        {
            row.CopyTo(payload, cursor);
            cursor += row.Length;
        }

        return payload;
    }

    private static byte[] ShellRoundTrip(int width, int height, int offsetX, int offsetY)
    {
        var header = new BitmapInfoHeader
        {
            Size = (uint)Marshal.SizeOf<BitmapInfoHeader>(),
            Width = width,
            Height = -height, // top-down
            Planes = 1,
            BitCount = 32,
        };
        nint bitmap = CreateDIBSection(0, ref header, 0, out nint bits, 0, 0);
        Assert.NotEqual(0, bitmap);
        bool bitmapOwned = true;
        nint dataObject = 0;
        nint helper = 0;
        try
        {
            byte[] pixels = new byte[width * height * 4];
            for (int y = 0; y < height / 2; y++)
            {
                for (int x = 0; x < width; x++)
                {
                    int i = ((y * width) + x) * 4;
                    pixels[i + 2] = 255; // premultiplied opaque red
                    pixels[i + 3] = 255;
                }
            }

            Marshal.Copy(pixels, 0, bits, pixels.Length);

            Guid dataObjectIid = new("0000010e-0000-0000-C000-000000000046");
            Assert.Equal(0, SHCreateDataObject(0, 0, 0, 0, in dataObjectIid, out dataObject));

            Guid helperClsid = new("4657278A-411B-11D2-839A-00C04FD918D0");
            Guid sourceHelperIid = new("DE5BF786-477A-11D2-839D-00C04FD918D0");
            Assert.Equal(0, CoCreateInstance(in helperClsid, 0, 1, in sourceHelperIid, out helper));

            // IDragSourceHelper vtable slot 3 = InitializeFromBitmap.
            nint slot = Marshal.ReadIntPtr(Marshal.ReadIntPtr(helper), 3 * IntPtr.Size);
            var initializeFromBitmap = Marshal.GetDelegateForFunctionPointer<InitializeFromBitmapFn>(slot);
            var dragImage = new ShDragImage
            {
                Width = width,
                Height = height,
                OffsetX = offsetX,
                OffsetY = offsetY,
                Bitmap = bitmap,
                ColorKey = 0xFFFFFFFF,
            };
            Assert.Equal(0, initializeFromBitmap(helper, ref dragImage, dataObject));
            bitmapOwned = false; // the helper owns the HBITMAP on success

            var reader = new NativeOleDataObject(dataObject);
            var format = new NativeFormatEtc
            {
                ClipboardFormat = Win32Helper.GetRegisteredClipboardFormat(ShellDragImageBits.FormatId),
                Aspect = 1,
                Index = -1,
                MediumType = 1,
            };
            Assert.Equal(0, reader.GetData(ref format, out NativeStorageMedium medium));
            try
            {
                int size = checked((int)OleDropTargetNativeMethods.GlobalSize(medium.Content));
                nint locked = OleDropTargetNativeMethods.GlobalLock(medium.Content);
                Assert.NotEqual(0, locked);
                try
                {
                    byte[] payload = new byte[size];
                    Marshal.Copy(locked, payload, 0, size);
                    return payload;
                }
                finally
                {
                    OleDropTargetNativeMethods.GlobalUnlock(medium.Content);
                }
            }
            finally
            {
                Win32Helper.ReleaseStorageMedium(ref medium);
            }
        }
        finally
        {
            if (helper != 0)
            {
                Marshal.Release(helper);
            }

            if (dataObject != 0)
            {
                Marshal.Release(dataObject);
            }

            if (bitmapOwned)
            {
                _ = DeleteObject(bitmap);
            }
        }
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int InitializeFromBitmapFn(nint self, ref ShDragImage dragImage, nint dataObject);

    [StructLayout(LayoutKind.Sequential)]
    private struct ShDragImage
    {
        public int Width;
        public int Height;
        public int OffsetX;
        public int OffsetY;
        public nint Bitmap;
        public uint ColorKey;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfoHeader
    {
        public uint Size;
        public int Width;
        public int Height;
        public ushort Planes;
        public ushort BitCount;
        public uint Compression;
        public uint SizeImage;
        public int XPelsPerMeter;
        public int YPelsPerMeter;
        public uint ClrUsed;
        public uint ClrImportant;
    }

    [DllImport("gdi32.dll")]
    private static extern nint CreateDIBSection(
        nint hdc,
        ref BitmapInfoHeader header,
        uint usage,
        out nint bits,
        nint section,
        uint offset);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(nint handle);

    [DllImport("shell32.dll")]
    private static extern int SHCreateDataObject(
        nint folder,
        uint count,
        nint children,
        nint inner,
        in Guid iid,
        out nint dataObject);

    [DllImport("ole32.dll")]
    private static extern int CoCreateInstance(
        in Guid clsid,
        nint outer,
        uint context,
        in Guid iid,
        out nint instance);
}
