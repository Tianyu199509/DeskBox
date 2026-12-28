using DeskBox.Services.DragDrop;
using System.Runtime.InteropServices;
using static DeskBox.Platform.ShellIconNativeMethods;

namespace DeskBox.Platform;

// The Windows 10 desktop can reuse the last Explorer drag picture after
// crossing a browser. Give the current data object its own image up front.
// No file, icon handler, live selection or global clipboard is consulted.
internal static partial class ShellFileDragImage
{
    // ShObjIdl_core.h: SHDRAGIMAGE (SIZE, POINT, HBITMAP, COLORREF).
    [StructLayout(LayoutKind.Sequential)]
    private struct DragImage
    {
        public int Width, Height, OffsetX, OffsetY;
        public nint Bitmap;
        public uint ColorKey;
    }

    internal static unsafe bool TryAttach(nint data, DragIconFrame[]? frames, double scale)
    {
        if (data == 0 || frames is not { Length: > 0 } || !double.IsFinite(scale) || scale <= 0) return false;
        nint helper = 0;
        DragImage image = default;
        try
        {
            Guid clsid = new("4657278A-411B-11D2-839A-00C04FD918D0");
            Guid iid = new("83E07D0D-0C5F-4163-BF1A-60B274051E40");
            if (!ComVtable.TryCreateInProcessInstance(ref clsid, ref iid, out helper)) return false;
            image = Draw(DragIconComposer.Compose(frames, scale));
            if (image.Bitmap == 0) return false;

            // IDragSourceHelper::InitializeFromBitmap, first slot after IUnknown.
            var initialize = (delegate* unmanaged[Stdcall]<nint, DragImage*, nint, int>)ComVtable.SlotPointer(helper, 3);
            if (initialize(helper, &image, data) < 0) return false;
            image.Bitmap = 0; // The Shell now owns the detached bitmap.
            return true;
        }
        catch (Exception ex)
        {
            App.LogVerbose($"[DragC] stage=PreviewUnavailable hr=0x{ex.HResult:X8}");
            return false;
        }
        finally
        {
            if (image.Bitmap != 0) DeleteObject(image.Bitmap);
            if (helper != 0) Marshal.Release(helper);
        }
    }

    private static unsafe DragImage Draw(ShellDragImage image)
    {
        var info = new BITMAPINFO
        {
            bmiHeader = new BITMAPINFOHEADER
            {
                biSize = (uint)sizeof(BITMAPINFOHEADER), biWidth = image.Width, biHeight = -image.Height,
                biPlanes = 1, biBitCount = 32
            }
        };
        nint bitmap = CreateDIBSection(0, ref info, 0, out nint bits, 0, 0);
        try
        {
            if (bitmap == 0 || bits == 0) return default;
            DragIconComposer.WriteStraight(image.Pixels, new Span<byte>((void*)bits, image.Pixels.Length));
            var result = new DragImage
            {
                Width = image.Width, Height = image.Height, OffsetX = image.OffsetX, OffsetY = image.OffsetY,
                Bitmap = bitmap, ColorKey = 0xffffffff
            };
            bitmap = 0;
            return result;
        }
        finally
        {
            if (bitmap != 0) DeleteObject(bitmap);
        }
    }
}
