using System.Buffers;
using System.Runtime.InteropServices;

namespace DeskBox.Platform.DragDrop;

internal readonly record struct InboundDragIconBgra(
    byte[] Pixels,
    int Width,
    int Height,
    string Source);

internal static unsafe partial class Win10DragImageHelper
{
    private const int SiigbfIconOnly = 0x4;
    private const uint DiMask = 0x0001;

    // ShObjIdl_core.h: MIDL_INTERFACE("bcc18b79-ba16-442f-80c4-8a59c30c463b")
    private static readonly Guid IidIShellItemImageFactory =
        new("BCC18B79-BA16-442F-80C4-8A59C30C463B");

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeSize
    {
        public int Cx;
        public int Cy;
    }

    /// <summary>
    /// Renders a DPI-scaled, premultiplied BGRA8 drag icon for WinUI
    /// <c>DragUIOverride.SetContentFromSoftwareBitmap</c> on Windows 10 when
    /// WinUI's <c>DataExchange!CDropTargetAdapter</c> owns the child bridge
    /// HWND and does not display Explorer's native Shell drag image.
    /// </summary>
    internal static bool TryRenderInboundDragIconBgra(
        string representativePath,
        bool isDirectoryHint,
        bool useFileAttributesOnly,
        int itemCount,
        double dpiScale,
        out InboundDragIconBgra result)
    {
        result = default;
        if (string.IsNullOrWhiteSpace(representativePath))
        {
            return false;
        }

        double scale = double.IsFinite(dpiScale) ? Math.Clamp(dpiScale, 1.0, 4.0) : 1.0;
        int canvasPx = Math.Clamp((int)Math.Round(64.0 * scale), 64, 256);
        int iconPx = Math.Clamp((int)Math.Round(48.0 * scale), 48, canvasPx - 8);
        byte[] canvas = new byte[canvasPx * canvasPx * 4];
        string? source = null;

        // ThreadPool workers may not have COM initialized yet; initialize MTA
        // when needed and leave existing STA apartments untouched (RPC_E_CHANGED_MODE).
        int coInitHr = Ole32NativeMethods.CoInitializeEx(0, 0);
        bool shouldUninitializeCom = coInitHr >= 0;
        try
        {
            if (!useFileAttributesOnly &&
                TryRenderShellItemFactoryIconOntoCanvas(representativePath, iconPx, canvas, canvasPx))
            {
                source = "shell-factory";
            }
            else if (TryRenderShellHIconOntoCanvas(
                representativePath,
                isDirectoryHint,
                useFileAttributesOnly,
                iconPx,
                canvas,
                canvasPx))
            {
                source = useFileAttributesOnly ? "shgfi-attributes" : "shgfi-icon";
            }
        }
        finally
        {
            if (shouldUninitializeCom)
            {
                Ole32NativeMethods.CoUninitialize();
            }
        }

        if (source is null)
        {
            return false;
        }

        if (itemCount > 1)
        {
            DrawMultiFileCountBadge(
                MemoryMarshal.Cast<byte, uint>(canvas.AsSpan()),
                canvasPx,
                canvasPx,
                itemCount,
                useAlphaChannel: true);
        }

        result = new InboundDragIconBgra(canvas, canvasPx, canvasPx, source);
        return true;
    }

    private static bool TryRenderShellItemFactoryIconOntoCanvas(
        string path,
        int iconPx,
        byte[] canvas,
        int canvasPx)
    {
        nint factoryPtr = 0;
        nint hBitmap = 0;
        try
        {
            Guid iid = IidIShellItemImageFactory;
            int hr = Shell32NativeMethods.SHCreateItemFromParsingName(
                path,
                0,
                in iid,
                out factoryPtr);
            if (hr < 0 || factoryPtr == 0)
            {
                return false;
            }

            // IShellItemImageFactory inherits IUnknown: slot 3 = GetImage(SIZE, SIIGBF, HBITMAP*).
            var getImage = (delegate* unmanaged[Stdcall]<nint, NativeSize, int, nint*, int>)
                (*(nint**)factoryPtr)[3];
            var desired = new NativeSize { Cx = iconPx, Cy = iconPx };
            hr = getImage(factoryPtr, desired, SiigbfIconOnly, &hBitmap);
            if (hr < 0 || hBitmap == 0)
            {
                return false;
            }

            if (ShellIconNativeMethods.GetObjectBitmap(
                    hBitmap,
                    Marshal.SizeOf<ShellIconNativeMethods.BITMAP>(),
                    out ShellIconNativeMethods.BITMAP bmp) == 0)
            {
                return false;
            }

            int srcWidth = bmp.bmWidth;
            int srcHeight = Math.Abs(bmp.bmHeight);
            if (srcWidth <= 0 || srcHeight <= 0 || srcWidth > 1024 || srcHeight > 1024)
            {
                return false;
            }

            int srcByteLen = checked(srcWidth * srcHeight * 4);
            byte[] srcBytes = ArrayPool<byte>.Shared.Rent(srcByteLen);
            nint memDc = ShellIconNativeMethods.CreateCompatibleDC(IntPtr.Zero);
            try
            {
                if (memDc == 0)
                {
                    return false;
                }

                var bmi = new ShellIconNativeMethods.BITMAPINFO
                {
                    bmiHeader = new ShellIconNativeMethods.BITMAPINFOHEADER
                    {
                        biSize = (uint)Marshal.SizeOf<ShellIconNativeMethods.BITMAPINFOHEADER>(),
                        biWidth = srcWidth,
                        biHeight = -srcHeight, // top-down 32-bit BGRA
                        biPlanes = 1,
                        biBitCount = 32,
                        biCompression = ShellIconNativeMethods.BI_RGB,
                    },
                };

                int scanLines;
                fixed (byte* srcPtr = srcBytes)
                {
                    scanLines = ShellIconNativeMethods.GetDIBits(
                        memDc,
                        hBitmap,
                        0,
                        (uint)srcHeight,
                        (IntPtr)srcPtr,
                        ref bmi,
                        ShellIconNativeMethods.DIB_RGB_COLORS);
                }

                if (scanLines == 0)
                {
                    return false;
                }

                Span<byte> srcSpan = srcBytes.AsSpan(0, srcByteLen);
                if (!HasAnyVisibleAlpha(srcSpan))
                {
                    // Fall back to the HICON path, which reconstructs legacy 1-bit mask alpha.
                    return false;
                }

                NormalizeToPremultipliedBgra(srcSpan);
                BlitCenteredOntoCanvas(srcSpan, srcWidth, srcHeight, canvas, canvasPx, iconPx);
                return true;
            }
            finally
            {
                if (memDc != 0)
                {
                    _ = ShellIconNativeMethods.DeleteDC(memDc);
                }

                ArrayPool<byte>.Shared.Return(srcBytes);
            }
        }
        catch
        {
            return false;
        }
        finally
        {
            if (hBitmap != 0)
            {
                _ = DeleteObject(hBitmap);
            }

            if (factoryPtr != 0)
            {
                ((delegate* unmanaged[Stdcall]<nint, uint>)(*(nint**)factoryPtr)[2])(factoryPtr);
            }
        }
    }

    private static bool TryRenderShellHIconOntoCanvas(
        string path,
        bool isDirectoryHint,
        bool useFileAttributesOnly,
        int iconPx,
        byte[] canvas,
        int canvasPx)
    {
        nint hIcon = TryExtractFallbackIcon(path, isDirectoryHint, useFileAttributesOnly, out int nativeSize);
        if (hIcon == 0)
        {
            return false;
        }

        nint screenDc = GetDC(0);
        nint memDc = 0;
        nint colorBmp = 0;
        nint oldBmp = 0;
        try
        {
            if (screenDc == 0)
            {
                return false;
            }

            memDc = CreateCompatibleDC(screenDc);
            if (memDc == 0)
            {
                return false;
            }

            // Never upscale a small fallback icon (e.g. 48 px) into a larger box:
            // keep it crisp at its native pixel size centered inside the canvas.
            int drawSize = Math.Clamp(Math.Min(nativeSize, iconPx), 16, canvasPx);
            var bmi = new BitmapInfo
            {
                Header = new BitmapInfoHeader
                {
                    BiSize = (uint)sizeof(BitmapInfoHeader),
                    BiWidth = drawSize,
                    BiHeight = -drawSize,
                    BiPlanes = 1,
                    BiBitCount = 32,
                    BiCompression = BiRgb,
                },
            };

            colorBmp = CreateDIBSection(memDc, &bmi, DibRgbColors, out nint colorBitsPtr, 0, 0);
            if (colorBmp == 0 || colorBitsPtr == 0)
            {
                return false;
            }

            int byteLen = drawSize * drawSize * 4;
            Span<byte> colorBytes = new((void*)colorBitsPtr, byteLen);
            colorBytes.Clear();

            oldBmp = SelectObject(memDc, colorBmp);
            if (!DrawIconEx(memDc, 0, 0, hIcon, drawSize, drawSize, 0, 0, DiNormal))
            {
                return false;
            }

            if (!HasAnyVisibleAlpha(colorBytes))
            {
                // Legacy 1-bit-mask icon: reconstruct alpha from DI_MASK on white.
                nint maskBmp = CreateDIBSection(memDc, &bmi, DibRgbColors, out nint maskBitsPtr, 0, 0);
                if (maskBmp != 0 && maskBitsPtr != 0)
                {
                    try
                    {
                        Span<uint> maskPixels = new((void*)maskBitsPtr, drawSize * drawSize);
                        maskPixels.Fill(0x00FFFFFFu);
                        _ = SelectObject(memDc, maskBmp);
                        if (DrawIconEx(memDc, 0, 0, hIcon, drawSize, drawSize, 0, 0, DiMask))
                        {
                            Span<uint> colorPixels = new((void*)colorBitsPtr, drawSize * drawSize);
                            for (int i = 0; i < colorPixels.Length; i++)
                            {
                                colorPixels[i] = (maskPixels[i] & 0x00FFFFFFu) == 0
                                    ? (colorPixels[i] | 0xFF000000u)
                                    : 0u;
                            }
                        }
                    }
                    finally
                    {
                        _ = SelectObject(memDc, colorBmp);
                        _ = DeleteObject(maskBmp);
                    }
                }
            }

            _ = SelectObject(memDc, oldBmp);
            oldBmp = 0;

            if (!HasAnyVisibleAlpha(colorBytes))
            {
                return false;
            }

            NormalizeToPremultipliedBgra(colorBytes);
            BlitCenteredOntoCanvas(colorBytes, drawSize, drawSize, canvas, canvasPx, iconPx);
            return true;
        }
        catch
        {
            return false;
        }
        finally
        {
            if (oldBmp != 0 && memDc != 0)
            {
                _ = SelectObject(memDc, oldBmp);
            }

            if (colorBmp != 0)
            {
                _ = DeleteObject(colorBmp);
            }

            if (memDc != 0)
            {
                _ = DeleteDC(memDc);
            }

            if (screenDc != 0)
            {
                _ = ReleaseDC(0, screenDc);
            }

            _ = DestroyIcon(hIcon);
        }
    }

    private static nint TryExtractFallbackIcon(
        string path,
        bool isDirectoryHint,
        bool useFileAttributesOnly,
        out int nativeSize)
    {
        nativeSize = 48;
        if (!useFileAttributesOnly)
        {
            nint extraLarge = TryExtractExtraLargeShellIcon(path);
            if (extraLarge != 0)
            {
                return extraLarge;
            }
        }
        else
        {
            nint attrExtraLarge = TryExtractAttributeExtraLargeShellIcon(path, isDirectoryHint);
            if (attrExtraLarge != 0)
            {
                return attrExtraLarge;
            }
        }

        nativeSize = 32;
        ShFileInfoW info = default;
        uint flags = ShgfiIcon | ShgfiLargeIcon;
        if (!useFileAttributesOnly)
        {
            nint res = SHGetFileInfoW(path, 0, &info, (uint)sizeof(ShFileInfoW), flags);
            if (res != 0 && info.HIcon != 0)
            {
                return info.HIcon;
            }
        }

        uint attrs = isDirectoryHint || (!useFileAttributesOnly && Directory.Exists(path))
            ? FileAttributeDirectory
            : FileAttributeNormal;
        nint attrRes = SHGetFileInfoW(
            path,
            attrs,
            &info,
            (uint)sizeof(ShFileInfoW),
            flags | ShgfiUseFileAttributes);
        return attrRes != 0 ? info.HIcon : 0;
    }

    private static nint TryExtractAttributeExtraLargeShellIcon(string path, bool isDirectoryHint)
    {
        nint imageListPtr = 0;
        try
        {
            var shinfo = new ShellIconNativeMethods.SHFILEINFO();
            uint attrs = isDirectoryHint ? FileAttributeDirectory : FileAttributeNormal;
            IntPtr sysIndexRes = ShellIconNativeMethods.SHGetFileInfo(
                path,
                attrs,
                ref shinfo,
                ShellIconNativeMethods.ShFileInfoSize,
                ShellIconNativeMethods.SHGFI_SYSICONINDEX | ShellIconNativeMethods.SHGFI_USEFILEATTRIBUTES);
            if (sysIndexRes == IntPtr.Zero)
            {
                return 0;
            }

            Guid iid = ShellIconNativeMethods.IImageListIid;
            IntPtr listHandle = IntPtr.Zero;
            int hr = ShellIconNativeMethods.SHGetImageList(
                ShellIconNativeMethods.SHIL_EXTRALARGE,
                ref iid,
                ref listHandle);
            if (hr != 0 || listHandle == IntPtr.Zero)
            {
                return 0;
            }

            imageListPtr = listHandle;
            IntPtr hIcon = IntPtr.Zero;
            int iconHr = ShellIconNativeMethods.ImageListGetIcon(
                listHandle,
                shinfo.iIcon,
                ShellIconNativeMethods.ILD_TRANSPARENT,
                ref hIcon);
            return iconHr == 0 ? hIcon : 0;
        }
        catch
        {
            return 0;
        }
        finally
        {
            if (imageListPtr != 0)
            {
                ((delegate* unmanaged[Stdcall]<nint, uint>)(*(nint**)imageListPtr)[2])(imageListPtr);
            }
        }
    }

    internal static bool HasAnyVisibleAlpha(ReadOnlySpan<byte> bgra)
    {
        for (int i = 3; i < bgra.Length; i += 4)
        {
            if (bgra[i] != 0)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Ensures valid premultiplied BGRA8 for <c>SoftwareBitmap</c>: if any pixel
    /// carries straight alpha (<c>channel &gt; alpha</c>), premultiplies the
    /// entire image; always guarantees <c>B, G, R &lt;= A</c>.
    /// </summary>
    internal static void NormalizeToPremultipliedBgra(Span<byte> bgra)
    {
        bool isStraightAlpha = false;
        for (int i = 0; i + 3 < bgra.Length; i += 4)
        {
            byte a = bgra[i + 3];
            if (bgra[i] > a || bgra[i + 1] > a || bgra[i + 2] > a)
            {
                isStraightAlpha = true;
                break;
            }
        }

        if (!isStraightAlpha)
        {
            return;
        }

        for (int i = 0; i + 3 < bgra.Length; i += 4)
        {
            byte a = bgra[i + 3];
            if (a == 0)
            {
                bgra[i] = 0;
                bgra[i + 1] = 0;
                bgra[i + 2] = 0;
            }
            else if (a < 255)
            {
                bgra[i] = (byte)((bgra[i] * a + 127) / 255);
                bgra[i + 1] = (byte)((bgra[i + 1] * a + 127) / 255);
                bgra[i + 2] = (byte)((bgra[i + 2] * a + 127) / 255);
            }
        }
    }

    private static void BlitCenteredOntoCanvas(
        ReadOnlySpan<byte> src,
        int srcWidth,
        int srcHeight,
        byte[] dst,
        int canvasPx,
        int maxTargetPx)
    {
        if (srcWidth <= canvasPx && srcHeight <= canvasPx)
        {
            int offsetX = (canvasPx - srcWidth) / 2;
            int offsetY = (canvasPx - srcHeight) / 2;
            for (int y = 0; y < srcHeight; y++)
            {
                int srcRow = y * srcWidth * 4;
                int dstRow = ((offsetY + y) * canvasPx + offsetX) * 4;
                src.Slice(srcRow, srcWidth * 4).CopyTo(dst.AsSpan(dstRow, srcWidth * 4));
            }

            return;
        }

        // Preserve aspect ratio when downscaling an oversized Shell bitmap.
        double ratio = Math.Min((double)maxTargetPx / srcWidth, (double)maxTargetPx / srcHeight);
        int dstWidth = Math.Max(1, (int)Math.Round(srcWidth * ratio));
        int dstHeight = Math.Max(1, (int)Math.Round(srcHeight * ratio));
        int ox = (canvasPx - dstWidth) / 2;
        int oy = (canvasPx - dstHeight) / 2;

        for (int y = 0; y < dstHeight; y++)
        {
            int y0 = (int)((long)y * srcHeight / dstHeight);
            int y1 = Math.Max(y0 + 1, (int)((long)(y + 1) * srcHeight / dstHeight));
            y1 = Math.Min(y1, srcHeight);
            for (int x = 0; x < dstWidth; x++)
            {
                int x0 = (int)((long)x * srcWidth / dstWidth);
                int x1 = Math.Max(x0 + 1, (int)((long)(x + 1) * srcWidth / dstWidth));
                x1 = Math.Min(x1, srcWidth);

                int bSum = 0, gSum = 0, rSum = 0, aSum = 0, count = 0;
                for (int sy = y0; sy < y1; sy++)
                {
                    int rowBase = sy * srcWidth * 4;
                    for (int sx = x0; sx < x1; sx++)
                    {
                        int p = rowBase + sx * 4;
                        bSum += src[p];
                        gSum += src[p + 1];
                        rSum += src[p + 2];
                        aSum += src[p + 3];
                        count++;
                    }
                }

                int dstIdx = ((oy + y) * canvasPx + (ox + x)) * 4;
                int half = count / 2;
                byte a = (byte)((aSum + half) / count);
                dst[dstIdx] = Math.Min(a, (byte)((bSum + half) / count));
                dst[dstIdx + 1] = Math.Min(a, (byte)((gSum + half) / count));
                dst[dstIdx + 2] = Math.Min(a, (byte)((rSum + half) / count));
                dst[dstIdx + 3] = a;
            }
        }
    }
}
