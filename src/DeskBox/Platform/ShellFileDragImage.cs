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

    [StructLayout(LayoutKind.Sequential)]
    private struct Bounds
    {
        public int Left, Top, Right, Bottom;
    }

    internal static string Caption(IReadOnlyList<string> paths)
    {
        if (paths.Count == 0) return "";
        var name = Path.GetFileName(paths[0]);
        return paths.Count == 1 ? name : $"{paths.Count}  ·  {name}";
    }

    internal static unsafe bool TryAttach(nint data, IReadOnlyList<string> paths, double scale)
    {
        if (data == 0 || paths.Count == 0 || !double.IsFinite(scale) || scale <= 0) return false;
        nint helper = 0;
        DragImage image = default;
        try
        {
            Guid clsid = new("4657278A-411B-11D2-839A-00C04FD918D0");
            Guid iid = new("83E07D0D-0C5F-4163-BF1A-60B274051E40");
            if (!ComVtable.TryCreateInProcessInstance(ref clsid, ref iid, out helper)) return false;
            // IDragSourceHelper2::SetFlags follows the two base methods.
            // Let the receiving Shell view supply its own localized action.
            const uint allowDropDescriptionText = 1;
            var setFlags = (delegate* unmanaged[Stdcall]<nint, uint, int>)ComVtable.SlotPointer(helper, 5);
            if (setFlags(helper, allowDropDescriptionText) < 0) return false;
            image = Draw(Caption(paths), Math.Clamp(scale, 1, 4));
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

    private static unsafe DragImage Draw(string text, double scale)
    {
        if (string.IsNullOrEmpty(text)) return default;
        int Px(int dip) => (int)Math.Round(dip * scale);
        nint dc = CreateCompatibleDC(0);
        if (dc == 0) return default;
        nint font = 0, previousFont = 0, bitmap = 0, previousBitmap = 0;
        try
        {
            font = CreateFontW(-Px(13), 0, 0, 0, 500, 0, 0, 0, 1, 0, 0, 4, 0, "Segoe UI");
            if (font == 0 || (previousFont = SelectObject(dc, font)) == 0) return default;
            const uint singleLine = 0x20, noPrefix = 0x800, calcRect = 0x400, endEllipsis = 0x8000, centerY = 4;
            Bounds bounds = default;
            if (DrawTextW(dc, text, text.Length, ref bounds, singleLine | noPrefix | calcRect) == 0) return default;
            int width = Math.Clamp(bounds.Right + Px(26), Px(64), Px(236));
            int height = Px(32);
            var info = new BITMAPINFO
            {
                bmiHeader = new BITMAPINFOHEADER
                {
                    biSize = (uint)sizeof(BITMAPINFOHEADER), biWidth = width, biHeight = -height,
                    biPlanes = 1, biBitCount = 32
                }
            };
            bitmap = CreateDIBSection(dc, ref info, 0, out nint bits, 0, 0);
            if (bitmap == 0 || bits == 0 || (previousBitmap = SelectObject(dc, bitmap)) == 0) return default;
            var pixels = new Span<uint>((void*)bits, width * height);
            pixels.Fill(0xfff9fbfe);
            bounds = new Bounds { Left = Px(14), Right = width - Px(9), Bottom = height };
            if (SetBkMode(dc, 1) == 0 || SetTextColor(dc, 0x00392a18) == uint.MaxValue ||
                DrawTextW(dc, text, text.Length, ref bounds, singleLine | noPrefix | endEllipsis | centerY) == 0 ||
                GdiFlush() == 0) return default;

            // GDI clears alpha on touched pixels. The helper expects straight alpha.
            int radius = Px(6), stripe = Px(4);
            for (int y = 0; y < height; y++)
            {
                int dy = Math.Max(0, radius - 1 - Math.Min(y, height - 1 - y));
                int pad = (int)Math.Round(radius - Math.Sqrt(radius * radius - dy * dy));
                var row = pixels.Slice(y * width, width);
                row[..pad].Clear();
                row[(width - pad)..].Clear();
                for (int x = pad; x < width - pad; x++)
                    row[x] = x < stripe ? 0xff147d8c : row[x] | 0xff000000;
            }
            if (SelectObject(dc, previousBitmap) == 0) return default;
            previousBitmap = 0;
            var result = new DragImage
            {
                Width = width, Height = height, OffsetX = width / 2, OffsetY = height - 1,
                Bitmap = bitmap, ColorKey = 0xffffffff
            };
            bitmap = 0;
            return result;
        }
        finally
        {
            if (previousBitmap != 0) SelectObject(dc, previousBitmap);
            if (previousFont != 0) SelectObject(dc, previousFont);
            DeleteDC(dc);
            if (bitmap != 0) DeleteObject(bitmap);
            if (font != 0) DeleteObject(font);
        }
    }

    [LibraryImport("gdi32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint CreateFontW(int height, int width, int angle, int orientation, int weight,
        uint italic, uint underline, uint strike, uint charset, uint output, uint clip, uint quality,
        uint pitch, string name);
    [LibraryImport("gdi32.dll")]
    private static partial int SetBkMode(nint dc, int mode);
    [LibraryImport("gdi32.dll")]
    private static partial uint SetTextColor(nint dc, uint color);
    [LibraryImport("user32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int DrawTextW(nint dc, string text, int count, ref Bounds bounds, uint format);
    [LibraryImport("gdi32.dll")]
    private static partial int GdiFlush();
}
