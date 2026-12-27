using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

namespace DeskBox.Platform;

internal enum ClipboardPasteOutcome
{
    Pasted,
    CopiedFallback,
    CopiedFallbackElevatedTarget
}

internal readonly record struct ClipboardSourceAppInfo(
    string ExecutablePath,
    string DisplayName);

/// <summary>
/// Win32 clipboard monitoring, Windows privacy-format inspection, PNG/DIB
/// zero-loss extraction, source-process attribution, and safe Ctrl+V auto-paste.
/// All P/Invoke stays inside <c>DeskBox.Platform</c>.
/// </summary>
internal static partial class ClipboardPlatformInterop
{
    private const uint CF_DIB = 8;
    private const uint CF_UNICODETEXT = 13;
    private const uint CF_HDROP = 15;
    private const uint WM_CLIPBOARDUPDATE = 0x031D;
    private const uint EVENT_SYSTEM_FOREGROUND = 0x0003;
    private const uint WINEVENT_OUTOFCONTEXT = 0x0000;
    private const uint WINEVENT_SKIPOWNPROCESS = 0x0002;
    private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
    private const uint DROPEFFECT_COPY = 1;
    private const uint DROPEFFECT_MOVE = 2;
    private const ushort VK_SHIFT = 0x10;
    private const ushort VK_CONTROL = 0x11;
    private const ushort VK_MENU = 0x12;
    private const ushort VK_V = 0x56;
    private const ushort VK_LWIN = 0x5B;
    private const ushort VK_RWIN = 0x5C;
    private const ushort VK_LSHIFT = 0xA0;
    private const ushort VK_RSHIFT = 0xA1;
    private const ushort VK_LMENU = 0xA4;
    private const ushort VK_RMENU = 0xA5;
    private const uint INPUT_KEYBOARD = 1;
    private const uint KEYEVENTF_KEYUP = 0x0002;
    private const uint GA_ROOTOWNER = 3;
    private const int MaxFriendlyAppNameCacheEntries = 512;
    private static readonly IntPtr HWND_MESSAGE = new(-3);

    private static readonly int CurrentProcessId = Environment.ProcessId;
    private static readonly int[] RetryDelaysMs = [15, 35, 75];
    private static readonly ConcurrentDictionary<string, string> s_friendlyAppNameCache =
        new(StringComparer.OrdinalIgnoreCase);

    private static uint s_excludeMonitorFormat;
    private static uint s_privateTextFormat;
    private static uint s_canIncludeHistoryFormat;
    private static uint s_viewerIgnoreFormat;
    private static uint s_preferredDropEffectFormat;
    private static uint s_pngFormat;
    private static uint s_htmlFormat;
    private static uint s_rtfFormat;

    [LibraryImport("user32.dll", EntryPoint = "AddClipboardFormatListener", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool AddClipboardFormatListener(IntPtr hwnd);

    [LibraryImport("user32.dll", EntryPoint = "RemoveClipboardFormatListener", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool RemoveClipboardFormatListener(IntPtr hwnd);

    [LibraryImport("user32.dll", EntryPoint = "GetClipboardSequenceNumber")]
    internal static partial uint GetClipboardSequenceNumber();

    [LibraryImport("user32.dll", EntryPoint = "GetClipboardOwner")]
    private static partial IntPtr GetClipboardOwner();

    [LibraryImport("user32.dll", EntryPoint = "GetForegroundWindow")]
    internal static partial IntPtr GetForegroundWindow();

    [LibraryImport("user32.dll", EntryPoint = "SetForegroundWindow")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetForegroundWindow(IntPtr hWnd);

    [LibraryImport("user32.dll", EntryPoint = "IsWindow")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool IsWindow(IntPtr hWnd);

    [LibraryImport("user32.dll", EntryPoint = "IsWindowVisible")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool IsWindowVisible(IntPtr hWnd);

    [LibraryImport("user32.dll", EntryPoint = "GetWindowThreadProcessId")]
    private static partial uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [LibraryImport("user32.dll", EntryPoint = "GetAncestor")]
    private static partial IntPtr GetAncestor(IntPtr hwnd, uint gaFlags);

    [LibraryImport("user32.dll", EntryPoint = "GetClassNameW")]
    private static unsafe partial int GetClassName(IntPtr hWnd, char* lpClassName, int nMaxCount);

    [LibraryImport("user32.dll", EntryPoint = "GetAsyncKeyState")]
    private static partial short GetAsyncKeyState(int vKey);

    [LibraryImport("user32.dll", EntryPoint = "RegisterClassExW", SetLastError = true)]
    private static unsafe partial ushort RegisterClassExW(WNDCLASSEXW* lpwcx);

    [LibraryImport("user32.dll", EntryPoint = "CreateWindowExW",
        SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial IntPtr CreateWindowEx(
        uint dwExStyle,
        string lpClassName,
        string lpWindowName,
        uint dwStyle,
        int x,
        int y,
        int nWidth,
        int nHeight,
        IntPtr hWndParent,
        IntPtr hMenu,
        IntPtr hInstance,
        IntPtr lpParam);

    [LibraryImport("user32.dll", EntryPoint = "DestroyWindow", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DestroyWindow(IntPtr hWnd);

    [LibraryImport("user32.dll", EntryPoint = "DefWindowProcW")]
    private static partial IntPtr DefWindowProcW(IntPtr hWnd, uint msg, UIntPtr wParam, IntPtr lParam);

    [LibraryImport("user32.dll", EntryPoint = "SetWinEventHook")]
    private static unsafe partial IntPtr SetWinEventHook(
        uint eventMin,
        uint eventMax,
        IntPtr hmodWinEventProc,
        delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr, int, int, uint, uint, void> lpfnWinEventProc,
        uint idProcess,
        uint idThread,
        uint dwFlags);

    [LibraryImport("user32.dll", EntryPoint = "UnhookWinEvent")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool UnhookWinEvent(IntPtr hWinEventHook);

    [LibraryImport("kernel32.dll", EntryPoint = "GetModuleHandleW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial IntPtr GetModuleHandle(string? lpModuleName);

    [LibraryImport("kernel32.dll", EntryPoint = "OpenProcess", SetLastError = true)]
    private static partial IntPtr OpenProcess(
        uint dwDesiredAccess,
        [MarshalAs(UnmanagedType.Bool)] bool bInheritHandle,
        uint dwProcessId);

    [LibraryImport("kernel32.dll", EntryPoint = "CloseHandle", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseHandle(IntPtr hObject);

    [LibraryImport("kernel32.dll", EntryPoint = "QueryFullProcessImageNameW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool QueryFullProcessImageName(
        IntPtr hProcess,
        uint dwFlags,
        char* lpExeName,
        ref uint lpdwSize);

    [LibraryImport("user32.dll", EntryPoint = "SendInput", SetLastError = true)]
    private static unsafe partial uint SendInput(uint cInputs, INPUT* pInputs, int cbSize);

    [LibraryImport("user32.dll", EntryPoint = "GetGUIThreadInfo")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetGUIThreadInfo(uint idThread, ref GUITHREADINFO lpgui);

    [StructLayout(LayoutKind.Sequential)]
    private struct WNDCLASSEXW
    {
        public uint cbSize;
        public uint style;
        public IntPtr lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public IntPtr hInstance;
        public IntPtr hIcon;
        public IntPtr hCursor;
        public IntPtr hbrBackground;
        public IntPtr lpszMenuName;
        public IntPtr lpszClassName;
        public IntPtr hIconSm;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct INPUT
    {
        public uint Type;
        public INPUTUNION Data;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct GUITHREADINFO
    {
        public uint cbSize;
        public uint flags;
        public IntPtr hwndActive;
        public IntPtr hwndFocus;
        public IntPtr hwndCapture;
        public IntPtr hwndMenuOwner;
        public IntPtr hwndMoveSize;
        public IntPtr hwndCaret;
        public Win32Helper.RECT rcCaret;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct INPUTUNION
    {
        [FieldOffset(0)]
        public KEYBDINPUT Keyboard;
        [FieldOffset(0)]
        public MOUSEINPUT Mouse;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MOUSEINPUT
    {
        public int X;
        public int Y;
        public uint MouseData;
        public uint Flags;
        public uint Time;
        public UIntPtr ExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KEYBDINPUT
    {
        public ushort VirtualKey;
        public ushort ScanCode;
        public uint Flags;
        public uint Time;
        public UIntPtr ExtraInfo;
    }

    private static readonly object s_formatRegistrationGate = new();
    private static volatile bool s_formatsRegistered;

    private static void EnsureFormatsRegistered()
    {
        if (s_formatsRegistered)
        {
            return;
        }

        lock (s_formatRegistrationGate)
        {
            if (s_formatsRegistered)
            {
                return;
            }

            s_excludeMonitorFormat = ClipboardNativeMethods.RegisterClipboardFormat(ClipboardAccess.ExcludeFromMonitoring);
            s_privateTextFormat = ClipboardNativeMethods.RegisterClipboardFormat(ClipboardAccess.PrivateTextFormat);
            s_canIncludeHistoryFormat = ClipboardNativeMethods.RegisterClipboardFormat("CanIncludeInClipboardHistory");
            s_viewerIgnoreFormat = ClipboardNativeMethods.RegisterClipboardFormat("Clipboard Viewer Ignore");
            s_preferredDropEffectFormat = ClipboardNativeMethods.RegisterClipboardFormat("Preferred DropEffect");
            s_pngFormat = ClipboardNativeMethods.RegisterClipboardFormat("PNG");
            s_htmlFormat = ClipboardNativeMethods.RegisterClipboardFormat("HTML Format");
            s_rtfFormat = ClipboardNativeMethods.RegisterClipboardFormat("Rich Text Format");
            s_formatsRegistered = true;
        }
    }

    internal static bool IsShiftKeyPressed() =>
        (GetAsyncKeyState(VK_SHIFT) & 0x8000) != 0;

    internal static ReadOnlySpan<int> OpenRetryDelaysMs => RetryDelaysMs;

    internal static bool TryOpenClipboardOnce() =>
        ClipboardNativeMethods.OpenClipboard(IntPtr.Zero);

    // EmptyClipboard transfers ownership to the HWND passed to OpenClipboard.
    // Use a message-only window on this thread even before a tray HWND exists.
    // Only fully materialized formats are published. Never await while open.
    internal sealed class WriteOwner : IDisposable
    {
        private readonly IntPtr _window = CreateWindowEx(0, "STATIC", string.Empty, 0, 0, 0, 0, 0,
            HWND_MESSAGE, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
        private bool _opened;

        internal bool TryOpen() =>
            _window != IntPtr.Zero && (_opened = ClipboardNativeMethods.OpenClipboard(_window));

        public void Dispose()
        {
            if (_opened) ClipboardNativeMethods.CloseClipboard();
            if (_window != IntPtr.Zero) DestroyWindow(_window);
        }
    }

    /// <summary>
    /// Inspects standard Windows privacy clipboard formats and Explorer move-only drop flags
    /// in a single non-blocking OpenClipboard session, plus extracts UTF-16 text, HTML/RTF,
    /// or native PNG when no file/text payload takes precedence. Never blocks with Thread.Sleep
    /// and never eagerly copies CF_DIB into a multi-megabyte buffer.
    /// </summary>
    internal static bool TryReadNativeSnapshot(
        bool ignoreSystemPrivacyFormats,
        bool allowFiles,
        bool allowImages,
        long maxImageBytes,
        bool allowText,
        long maxTextBytes,
        out bool ignoredByPrivacyOrCut,
        out bool hasFilesFormat,
        out bool hasNonWhitespaceText,
        out string? unicodeText,
        out bool unicodeTextExceededLimit,
        out byte[]? rawPngBytes,
        out int pngWidth,
        out int pngHeight,
        out bool hasDibFormat,
        out string? htmlFragment,
        out string? rtfText)
    {
        ignoredByPrivacyOrCut = false;
        hasFilesFormat = false;
        hasNonWhitespaceText = false;
        unicodeText = null;
        unicodeTextExceededLimit = false;
        rawPngBytes = null;
        pngWidth = 0;
        pngHeight = 0;
        hasDibFormat = false;
        htmlFragment = null;
        rtfText = null;

        EnsureFormatsRegistered();

        if (!TryOpenClipboardOnce())
        {
            return false;
        }

        try
        {
            // Never capture a DeskBox-generated password, even when the user
            // chooses to keep history for other applications' private formats.
            if (s_privateTextFormat != 0 && ClipboardNativeMethods.IsClipboardFormatAvailable(s_privateTextFormat))
            {
                ignoredByPrivacyOrCut = true;
                return true;
            }

            if (ignoreSystemPrivacyFormats)
            {
                if ((s_excludeMonitorFormat != 0 && ClipboardNativeMethods.IsClipboardFormatAvailable(s_excludeMonitorFormat)) ||
                    (s_viewerIgnoreFormat != 0 && ClipboardNativeMethods.IsClipboardFormatAvailable(s_viewerIgnoreFormat)))
                {
                    ignoredByPrivacyOrCut = true;
                    return true;
                }

                if (s_canIncludeHistoryFormat != 0 &&
                    ClipboardNativeMethods.IsClipboardFormatAvailable(s_canIncludeHistoryFormat) &&
                    TryReadClipboardDword(s_canIncludeHistoryFormat, out uint canInclude) &&
                    canInclude == 0)
                {
                    ignoredByPrivacyOrCut = true;
                    return true;
                }
            }

            hasFilesFormat = ClipboardNativeMethods.IsClipboardFormatAvailable(CF_HDROP);

            // Never record Explorer Ctrl+X (Cut / DROPEFFECT_MOVE without COPY) file operations.
            if (hasFilesFormat &&
                s_preferredDropEffectFormat != 0 &&
                ClipboardNativeMethods.IsClipboardFormatAvailable(s_preferredDropEffectFormat) &&
                TryReadClipboardDword(s_preferredDropEffectFormat, out uint dropEffect) &&
                (dropEffect & DROPEFFECT_MOVE) != 0 &&
                (dropEffect & DROPEFFECT_COPY) == 0)
            {
                ignoredByPrivacyOrCut = true;
                return true;
            }

            if (hasFilesFormat && allowFiles)
            {
                return true;
            }

            if (ClipboardNativeMethods.IsClipboardFormatAvailable(CF_UNICODETEXT))
            {
                TryReadClipboardUnicodeText(
                    allowText,
                    maxTextBytes,
                    out hasNonWhitespaceText,
                    out unicodeText,
                    out unicodeTextExceededLimit);
            }

            if (allowText || !hasNonWhitespaceText)
            {
                if (s_htmlFormat != 0 && ClipboardNativeMethods.IsClipboardFormatAvailable(s_htmlFormat))
                {
                    byte[]? htmlBytes = TryReadClipboardBytes(s_htmlFormat, maxTextBytes);
                    if (htmlBytes is { Length: > 0 })
                    {
                        htmlFragment = TrimEmbeddedNulls(Encoding.UTF8.GetString(htmlBytes));
                    }
                }

                if (s_rtfFormat != 0 && ClipboardNativeMethods.IsClipboardFormatAvailable(s_rtfFormat))
                {
                    byte[]? rtfBytes = TryReadClipboardBytes(s_rtfFormat, maxTextBytes);
                    if (rtfBytes is { Length: > 0 })
                    {
                        rtfText = TrimEmbeddedNulls(Encoding.ASCII.GetString(rtfBytes));
                    }
                }
            }

            if (allowImages && !hasFilesFormat && !hasNonWhitespaceText)
            {
                // Fast path: native PNG buffer (preserves alpha, zero full-image decode/re-encode).
                if (s_pngFormat != 0 && ClipboardNativeMethods.IsClipboardFormatAvailable(s_pngFormat))
                {
                    byte[]? candidatePng = TryReadClipboardBytes(s_pngFormat, maxImageBytes);
                    if (candidatePng is not null &&
                        TryParsePngDimensions(candidatePng, out int w, out int h) &&
                        w > 0 && h > 0)
                    {
                        rawPngBytes = candidatePng;
                        pngWidth = w;
                        pngHeight = h;
                    }
                }

                if (rawPngBytes is null)
                {
                    hasDibFormat = ClipboardNativeMethods.IsClipboardFormatAvailable(CF_DIB);
                }
            }

            return true;
        }
        finally
        {
            ClipboardNativeMethods.CloseClipboard();
        }
    }

    /// <summary>
    /// Reads <c>CF_DIB</c> in a single non-blocking <c>OpenClipboard</c> session directly into
    /// a single buffer with the 14-byte <c>BITMAPFILEHEADER</c> prepended (zero double-LOH copy).
    /// Returns <see langword="false"/> only when <c>OpenClipboard</c> fails so callers can retry asynchronously.
    /// </summary>
    internal static unsafe bool TryReadClipboardDibAsBmpOnce(long maxImageBytes, out byte[]? bmpBytes)
    {
        bmpBytes = null;
        if (!TryOpenClipboardOnce())
        {
            return false;
        }

        try
        {
            if (!ClipboardNativeMethods.IsClipboardFormatAvailable(CF_DIB))
            {
                return true;
            }

            IntPtr handle = ClipboardNativeMethods.GetClipboardData(CF_DIB);
            if (handle == IntPtr.Zero)
            {
                return true;
            }

            nuint rawDibSize = ClipboardNativeMethods.GlobalSize(handle);
            if (rawDibSize < 12 || rawDibSize > (nuint)maxImageBytes || 14UL + rawDibSize > int.MaxValue)
            {
                return true;
            }
            long dibSize = (long)rawDibSize;

            IntPtr locked = ClipboardNativeMethods.GlobalLock(handle);
            if (locked == IntPtr.Zero)
            {
                return true;
            }

            try
            {
                int dibLength = (int)dibSize;
                int headerInspectLength = Math.Min(dibLength, 40);
                var headerSpan = new ReadOnlySpan<byte>((void*)locked, headerInspectLength);
                if (!TryComputeDibPixelOffset(headerSpan, dibLength, out uint pixelOffset))
                {
                    return true;
                }

                int totalLength = 14 + dibLength;
                var result = new byte[totalLength];
                result[0] = (byte)'B';
                result[1] = (byte)'M';
                BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(2, 4), (uint)totalLength);
                BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(10, 4), pixelOffset);
                Marshal.Copy(locked, result, 14, dibLength);
                bmpBytes = result;
                return true;
            }
            finally
            {
                ClipboardNativeMethods.GlobalUnlock(handle);
            }
        }
        finally
        {
            ClipboardNativeMethods.CloseClipboard();
        }
    }

    internal static unsafe bool TryRentClipboardDibAsBmpOnce(
        long maxImageBytes,
        out byte[]? rentedBuffer,
        out int totalByteLength)
    {
        rentedBuffer = null;
        totalByteLength = 0;
        if (!TryOpenClipboardOnce())
        {
            return false;
        }

        try
        {
            if (!ClipboardNativeMethods.IsClipboardFormatAvailable(CF_DIB))
            {
                return true;
            }

            IntPtr handle = ClipboardNativeMethods.GetClipboardData(CF_DIB);
            if (handle == IntPtr.Zero)
            {
                return true;
            }

            nuint rawDibSize = ClipboardNativeMethods.GlobalSize(handle);
            if (rawDibSize < 12 || rawDibSize > (nuint)maxImageBytes || 14UL + rawDibSize > int.MaxValue)
            {
                return true;
            }

            IntPtr locked = ClipboardNativeMethods.GlobalLock(handle);
            if (locked == IntPtr.Zero)
            {
                return true;
            }

            try
            {
                int dibLength = (int)rawDibSize;
                int headerInspectLength = Math.Min(dibLength, 40);
                var headerSpan = new ReadOnlySpan<byte>((void*)locked, headerInspectLength);
                if (!TryComputeDibPixelOffset(headerSpan, dibLength, out uint pixelOffset))
                {
                    return true;
                }

                int totalLength = 14 + dibLength;
                byte[] rented = System.Buffers.ArrayPool<byte>.Shared.Rent(totalLength);
                try
                {
                    rented[0] = (byte)'B';
                    rented[1] = (byte)'M';
                    BinaryPrimitives.WriteUInt32LittleEndian(rented.AsSpan(2, 4), (uint)totalLength);
                    BinaryPrimitives.WriteUInt32LittleEndian(rented.AsSpan(6, 4), 0u);
                    BinaryPrimitives.WriteUInt32LittleEndian(rented.AsSpan(10, 4), pixelOffset);
                    Marshal.Copy(locked, rented, 14, dibLength);
                    rentedBuffer = rented;
                    totalByteLength = totalLength;
                    return true;
                }
                catch
                {
                    System.Buffers.ArrayPool<byte>.Shared.Return(rented);
                    throw;
                }
            }
            finally
            {
                ClipboardNativeMethods.GlobalUnlock(handle);
            }
        }
        finally
        {
            ClipboardNativeMethods.CloseClipboard();
        }
    }

    internal static ClipboardSourceAppInfo? DetectSourceApp(IntPtr fallbackExternalHwnd)
    {
        IntPtr ownerHwnd = GetClipboardOwner();
        if (TryGetProcessInfoFromHwnd(ownerHwnd, allowOwnProcess: false, out var ownerInfo))
        {
            return ownerInfo;
        }

        IntPtr foregroundHwnd = GetForegroundWindow();
        if (TryGetProcessInfoFromHwnd(foregroundHwnd, allowOwnProcess: false, out var fgInfo))
        {
            return fgInfo;
        }

        if (fallbackExternalHwnd != IntPtr.Zero &&
            TryGetProcessInfoFromHwnd(fallbackExternalHwnd, allowOwnProcess: false, out var lastInfo))
        {
            return lastInfo;
        }

        return null;
    }

    internal static bool IsEligibleExternalPasteTarget(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero || !IsWindow(hwnd) || !IsWindowVisible(hwnd))
        {
            return false;
        }

        GetWindowThreadProcessId(hwnd, out uint pid);
        if (pid == 0 || pid == (uint)CurrentProcessId)
        {
            return false;
        }

        Span<char> classBuffer = stackalloc char[64];
        int len;
        unsafe
        {
            fixed (char* ptr = classBuffer)
            {
                len = GetClassName(hwnd, ptr, classBuffer.Length);
            }
        }
        if (len > 0 && IsExcludedExternalPasteTargetClass(classBuffer[..len]))
        {
            return false;
        }

        return true;
    }

    internal static bool IsExcludedExternalPasteTargetClass(ReadOnlySpan<char> className) =>
        className.SequenceEqual("Progman") ||
        className.SequenceEqual("WorkerW") ||
        className.SequenceEqual("Shell_TrayWnd") ||
        className.SequenceEqual("Shell_SecondaryTrayWnd") ||
        className.SequenceEqual("NotifyIconOverflowWindow") ||
        className.SequenceEqual("TopLevelWindowForOverflowXamlIsland");

    internal static bool IsWindowOrFocusedChildHigherIntegrityThanCurrentProcess(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero)
        {
            return false;
        }

        if (UIAccessPlatformInterop.IsWindowHigherIntegrityThanCurrentProcess(hwnd))
        {
            return true;
        }

        uint threadId = GetWindowThreadProcessId(hwnd, out _);
        if (threadId == 0)
        {
            return false;
        }

        var gui = new GUITHREADINFO
        {
            cbSize = (uint)Marshal.SizeOf<GUITHREADINFO>()
        };

        if (GetGUIThreadInfo(threadId, ref gui))
        {
            if (gui.hwndFocus != IntPtr.Zero &&
                gui.hwndFocus != hwnd &&
                UIAccessPlatformInterop.IsWindowHigherIntegrityThanCurrentProcess(gui.hwndFocus))
            {
                return true;
            }

            if (gui.hwndActive != IntPtr.Zero &&
                gui.hwndActive != hwnd &&
                gui.hwndActive != gui.hwndFocus &&
                UIAccessPlatformInterop.IsWindowHigherIntegrityThanCurrentProcess(gui.hwndActive))
            {
                return true;
            }
        }

        return false;
    }

    internal static unsafe ClipboardPasteOutcome TryPasteToActiveOrLastWindow(IntPtr lastExternalHwnd)
    {
        IntPtr preferredRelayTarget = IsEligibleExternalPasteTarget(lastExternalHwnd)
            ? lastExternalHwnd
            : GetForegroundWindow();
        if (IsEligibleExternalPasteTarget(preferredRelayTarget) &&
            IsWindowOrFocusedChildHigherIntegrityThanCurrentProcess(preferredRelayTarget))
        {
            if (DeskBox.Services.UIAccessRelayService.IsRelayActive &&
                DeskBox.Services.UIAccessRelayService.TryExecutePasteChordStatic(preferredRelayTarget))
            {
                return ClipboardPasteOutcome.Pasted;
            }

            if (GetForegroundWindow() != preferredRelayTarget)
            {
                _ = SetForegroundWindow(preferredRelayTarget);
            }

            // Windows UIPI silently drops SendInput keystrokes from lower-integrity
            // processes targeting elevated windows while still returning cInputs on
            // Win11. Short-circuit with CopiedFallbackElevatedTarget so callers can
            // surface an explicit Ctrl+V HUD prompt instead of a false paste success.
            return ClipboardPasteOutcome.CopiedFallbackElevatedTarget;
        }

        IntPtr targetHwnd = GetForegroundWindow();
        if (IsEligibleExternalPasteTarget(lastExternalHwnd) && targetHwnd != lastExternalHwnd)
        {
            if (SetForegroundWindow(lastExternalHwnd))
            {
                Thread.Sleep(24);
                targetHwnd = GetForegroundWindow();
            }
        }

        if (!IsEligibleExternalPasteTarget(targetHwnd))
        {
            if (!IsEligibleExternalPasteTarget(lastExternalHwnd))
            {
                return ClipboardPasteOutcome.CopiedFallback;
            }

            if (!SetForegroundWindow(lastExternalHwnd))
            {
                if (DeskBox.Services.UIAccessRelayService.IsRelayActive &&
                    DeskBox.Services.UIAccessRelayService.TryExecutePasteChordStatic(lastExternalHwnd))
                {
                    return ClipboardPasteOutcome.Pasted;
                }

                return IsWindowOrFocusedChildHigherIntegrityThanCurrentProcess(lastExternalHwnd)
                    ? ClipboardPasteOutcome.CopiedFallbackElevatedTarget
                    : ClipboardPasteOutcome.CopiedFallback;
            }

            Thread.Sleep(30);
            targetHwnd = GetForegroundWindow();
            if (!IsEligibleExternalPasteTarget(targetHwnd))
            {
                if (DeskBox.Services.UIAccessRelayService.IsRelayActive &&
                    DeskBox.Services.UIAccessRelayService.TryExecutePasteChordStatic(lastExternalHwnd))
                {
                    return ClipboardPasteOutcome.Pasted;
                }

                return IsWindowOrFocusedChildHigherIntegrityThanCurrentProcess(lastExternalHwnd)
                    ? ClipboardPasteOutcome.CopiedFallbackElevatedTarget
                    : ClipboardPasteOutcome.CopiedFallback;
            }
        }

        if (IsWindowOrFocusedChildHigherIntegrityThanCurrentProcess(targetHwnd))
        {
            if (DeskBox.Services.UIAccessRelayService.IsRelayActive &&
                DeskBox.Services.UIAccessRelayService.TryExecutePasteChordStatic(targetHwnd))
            {
                return ClipboardPasteOutcome.Pasted;
            }

            return ClipboardPasteOutcome.CopiedFallbackElevatedTarget;
        }

        // Release both left/right physical and generic Shift/Alt/Win keys if held
        // (e.g. user still releasing Alt+V or Shift+Enter) so win32k on Win10/11
        // delivers clean Ctrl+V rather than Ctrl+Alt+V or Ctrl+Shift+V.
        ReadOnlySpan<ushort> modifiersToClear =
        [
            VK_LSHIFT,
            VK_RSHIFT,
            VK_SHIFT,
            VK_LMENU,
            VK_RMENU,
            VK_MENU,
            VK_LWIN,
            VK_RWIN
        ];

        INPUT* inputs = stackalloc INPUT[16];
        int idx = 0;
        foreach (ushort vk in modifiersToClear)
        {
            if ((GetAsyncKeyState(vk) & 0x8000) != 0)
            {
                inputs[idx++] = CreateKeyInput(vk, KEYEVENTF_KEYUP);
            }
        }

        inputs[idx++] = CreateKeyInput(VK_CONTROL, 0);
        inputs[idx++] = CreateKeyInput(VK_V, 0);
        inputs[idx++] = CreateKeyInput(VK_V, KEYEVENTF_KEYUP);
        inputs[idx++] = CreateKeyInput(VK_CONTROL, KEYEVENTF_KEYUP);
        int count = idx;

        uint sent = SendInput((uint)count, inputs, sizeof(INPUT));
        if (sent == (uint)count)
        {
            return ClipboardPasteOutcome.Pasted;
        }

        int sendError = Marshal.GetLastPInvokeError();

        // Best-effort key-up safety so Ctrl or V can never stick on partial UIPI failure.
        INPUT* release = stackalloc INPUT[2];
        release[0] = CreateKeyInput(VK_V, KEYEVENTF_KEYUP);
        release[1] = CreateKeyInput(VK_CONTROL, KEYEVENTF_KEYUP);
        _ = SendInput(2, release, sizeof(INPUT));

        if (DeskBox.Services.UIAccessRelayService.IsRelayActive &&
            DeskBox.Services.UIAccessRelayService.TryExecutePasteChordStatic(targetHwnd))
        {
            return ClipboardPasteOutcome.Pasted;
        }

        return sendError == 5 || IsWindowOrFocusedChildHigherIntegrityThanCurrentProcess(targetHwnd)
            ? ClipboardPasteOutcome.CopiedFallbackElevatedTarget
            : ClipboardPasteOutcome.CopiedFallback;
    }

    /// <summary>
    /// Resolves the screen-space anchor point for the quick-paste popup:
    /// prefers the active text caret (<c>GetGUIThreadInfo.rcCaret</c>) when inside an
    /// external window, and falls back to the mouse cursor position.
    /// </summary>
    internal static bool TryGetActiveInputAnchorPoint(
        IntPtr preferredExternalHwnd,
        out Win32Helper.POINT anchorPoint,
        out bool isCaretAnchor)
    {
        isCaretAnchor = false;
        anchorPoint = default;

        IntPtr targetHwnd = IsEligibleExternalPasteTarget(preferredExternalHwnd)
            ? preferredExternalHwnd
            : GetForegroundWindow();
        if (IsEligibleExternalPasteTarget(targetHwnd))
        {
            uint threadId = GetWindowThreadProcessId(targetHwnd, out _);
            if (threadId != 0)
            {
                var gui = new GUITHREADINFO
                {
                    cbSize = (uint)Marshal.SizeOf<GUITHREADINFO>()
                };

                if (GetGUIThreadInfo(threadId, ref gui) &&
                    gui.hwndCaret != IntPtr.Zero &&
                    IsMeaningfulGuiCaret(gui.flags, gui.rcCaret))
                {
                    var caretBottomLeft = new Win32Helper.POINT
                    {
                        X = gui.rcCaret.Left,
                        Y = gui.rcCaret.Bottom
                    };

                    if (Win32Helper.ClientToScreen(gui.hwndCaret, ref caretBottomLeft) &&
                        Win32Helper.GetWindowRect(targetHwnd, out Win32Helper.RECT winRect) &&
                        caretBottomLeft.X >= winRect.Left - 32 &&
                        caretBottomLeft.X <= winRect.Right + 32 &&
                        caretBottomLeft.Y >= winRect.Top - 32 &&
                        caretBottomLeft.Y <= winRect.Bottom + 32)
                    {
                        anchorPoint = new Win32Helper.POINT
                        {
                            X = caretBottomLeft.X,
                            Y = caretBottomLeft.Y + 6
                        };
                        isCaretAnchor = true;
                        return true;
                    }
                }
            }
        }

        if (Win32Helper.GetCursorPos(out anchorPoint))
        {
            return true;
        }

        anchorPoint = new Win32Helper.POINT { X = 100, Y = 100 };
        return false;
    }

    internal static bool IsMeaningfulGuiCaret(uint guiFlags, Win32Helper.RECT rcCaret)
    {
        const uint GuiCaretBlinking = 0x00000001;
        if (rcCaret.Left < 0 ||
            rcCaret.Top < 0 ||
            rcCaret.Right < rcCaret.Left ||
            (rcCaret.Bottom - rcCaret.Top) < 6)
        {
            return false;
        }

        // Reject parked/hidden dummy carets sitting at client (0, 0) when GUI_CARETBLINKING is clear.
        if ((guiFlags & GuiCaretBlinking) == 0 && rcCaret.Left == 0 && rcCaret.Top == 0)
        {
            return false;
        }

        return true;
    }

    internal static bool ShouldKeepPopupOpenAfterFlyoutClose(IntPtr hostHwnd)
    {
        if (hostHwnd == IntPtr.Zero || !IsWindow(hostHwnd))
        {
            return false;
        }

        IntPtr fg = GetForegroundWindow();
        if (fg == hostHwnd)
        {
            return true;
        }

        if (fg == IntPtr.Zero)
        {
            return Win32Helper.GetCursorPos(out Win32Helper.POINT pt) &&
                   Win32Helper.GetWindowRect(hostHwnd, out Win32Helper.RECT hostRect) &&
                   pt.X >= hostRect.Left &&
                   pt.X < hostRect.Right &&
                   pt.Y >= hostRect.Top &&
                   pt.Y < hostRect.Bottom;
        }

        GetWindowThreadProcessId(fg, out uint pid);
        if (pid != (uint)CurrentProcessId)
        {
            return false;
        }

        if (GetAncestor(fg, GA_ROOTOWNER) == hostHwnd)
        {
            return true;
        }

        Span<char> classBuffer = stackalloc char[64];
        int len;
        unsafe
        {
            fixed (char* ptr = classBuffer)
            {
                len = GetClassName(fg, ptr, classBuffer.Length);
            }
        }
        return len > 0 &&
               classBuffer[..len].Contains("Popup".AsSpan(), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Computes physical screen coordinates for the quick-paste popup, flipping above
    /// the caret/cursor when near the bottom of the monitor work area and clamping
    /// strictly inside <paramref name="workArea"/>.
    /// </summary>
    internal static Win32Helper.POINT ComputeClampedPopupPosition(
        string? placementMode,
        Win32Helper.POINT caretOrFallbackPoint,
        Win32Helper.POINT mousePoint,
        Win32Helper.RECT workArea,
        int popupWidthPx,
        int popupHeightPx,
        int marginPx = 12,
        int caretLineHeightPx = 26)
    {
        int workWidth = Math.Max(1, workArea.Right - workArea.Left);
        int workHeight = Math.Max(1, workArea.Bottom - workArea.Top);
        int safeWidth = Math.Min(Math.Max(1, popupWidthPx), workWidth);
        int safeHeight = Math.Min(Math.Max(1, popupHeightPx), workHeight);
        int effectiveMargin = Math.Max(0, Math.Min(marginPx, Math.Min(workWidth, workHeight) / 4));

        int targetX;
        int targetY;
        if (string.Equals(placementMode, Models.ClipboardSettingsSlice.PopupScreenCenter, StringComparison.OrdinalIgnoreCase))
        {
            targetX = workArea.Left + (workWidth - safeWidth) / 2;
            targetY = workArea.Top + (workHeight - safeHeight) / 3;
        }
        else
        {
            Win32Helper.POINT rawAnchor = string.Equals(
                placementMode,
                Models.ClipboardSettingsSlice.PopupFollowMouse,
                StringComparison.OrdinalIgnoreCase)
                ? mousePoint
                : caretOrFallbackPoint;

            targetX = rawAnchor.X;
            targetY = rawAnchor.Y + 4;

            // If placing below the caret/cursor overflows the bottom of the work area,
            // flip above the anchor line if there is more room above.
            if (targetY + safeHeight > workArea.Bottom - effectiveMargin)
            {
                int flippedAboveY = rawAnchor.Y - caretLineHeightPx - safeHeight;
                if (flippedAboveY >= workArea.Top + effectiveMargin)
                {
                    targetY = flippedAboveY;
                }
            }
        }

        int minX = workArea.Left + effectiveMargin;
        int maxX = Math.Max(minX, workArea.Right - safeWidth - effectiveMargin);
        int minY = workArea.Top + effectiveMargin;
        int maxY = Math.Max(minY, workArea.Bottom - safeHeight - effectiveMargin);

        return new Win32Helper.POINT
        {
            X = Math.Clamp(targetX, minX, maxX),
            Y = Math.Clamp(targetY, minY, maxY)
        };
    }

    private static INPUT CreateKeyInput(ushort vk, uint flags) =>
        new()
        {
            Type = INPUT_KEYBOARD,
            Data = new INPUTUNION
            {
                Keyboard = new KEYBDINPUT
                {
                    VirtualKey = vk,
                    ScanCode = 0,
                    Flags = flags,
                    Time = 0,
                    ExtraInfo = UIntPtr.Zero
                }
            }
        };

    private static bool TryGetProcessInfoFromHwnd(
        IntPtr hwnd,
        bool allowOwnProcess,
        out ClipboardSourceAppInfo info)
    {
        info = default;
        if (hwnd == IntPtr.Zero)
        {
            return false;
        }

        GetWindowThreadProcessId(hwnd, out uint pid);
        if (pid == 0 || (!allowOwnProcess && pid == (uint)CurrentProcessId))
        {
            return false;
        }

        IntPtr hProcess = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (hProcess == IntPtr.Zero)
        {
            return false;
        }

        try
        {
            Span<char> pathBuffer = stackalloc char[1024];
            uint size = (uint)pathBuffer.Length;
            bool ok;
            unsafe
            {
                fixed (char* ptr = pathBuffer)
                {
                    ok = QueryFullProcessImageName(hProcess, 0, ptr, ref size);
                }
            }
            if (!ok || size == 0 || size > (uint)pathBuffer.Length)
            {
                return false;
            }

            string exePath = new string(pathBuffer[..(int)size]);
            if (string.IsNullOrWhiteSpace(exePath))
            {
                return false;
            }

            // Resolve the real UWP app hosted inside ApplicationFrameHost.exe so source
            // attribution and ClipboardExcludedApps match the actual UWP executable.
            string stem = Path.GetFileNameWithoutExtension(exePath);
            if (string.Equals(stem, "ApplicationFrameHost", StringComparison.OrdinalIgnoreCase))
            {
                IntPtr coreWindow = Win32Helper.FindWindowEx(hwnd, IntPtr.Zero, "Windows.UI.Core.CoreWindow", null);
                if (coreWindow != IntPtr.Zero && coreWindow != hwnd &&
                    TryGetProcessInfoFromHwnd(coreWindow, allowOwnProcess, out info))
                {
                    return true;
                }

                IntPtr child = Win32Helper.FindWindowEx(hwnd, IntPtr.Zero, null, null);
                for (int i = 0; i < 32 && child != IntPtr.Zero; i++)
                {
                    GetWindowThreadProcessId(child, out uint childPid);
                    if (childPid != 0 && childPid != pid &&
                        TryGetProcessInfoFromHwnd(child, allowOwnProcess, out info))
                    {
                        return true;
                    }

                    child = Win32Helper.FindWindowEx(hwnd, child, null, null);
                }

                return false;
            }

            string displayName = ResolveFriendlyAppName(exePath, stem);
            info = new ClipboardSourceAppInfo(exePath, displayName);
            return true;
        }
        finally
        {
            CloseHandle(hProcess);
        }
    }

    internal static void ClearFriendlyAppNameCacheForTesting() =>
        s_friendlyAppNameCache.Clear();

    internal static string ResolveFriendlyAppName(string exePath, string? fallbackStem = null)
    {
        if (string.IsNullOrWhiteSpace(exePath))
        {
            return fallbackStem ?? string.Empty;
        }

        if (s_friendlyAppNameCache.TryGetValue(exePath, out string? cached))
        {
            return cached;
        }

        string stem = fallbackStem ?? Path.GetFileNameWithoutExtension(exePath);
        string? resolved = null;
        try
        {
            if (File.Exists(exePath))
            {
                FileVersionInfo versionInfo = FileVersionInfo.GetVersionInfo(exePath);
                if (!string.IsNullOrWhiteSpace(versionInfo.FileDescription))
                {
                    resolved = versionInfo.FileDescription.Trim();
                }
                else if (!string.IsNullOrWhiteSpace(versionInfo.ProductName))
                {
                    resolved = versionInfo.ProductName.Trim();
                }
            }
        }
        catch
        {
            // Ignore locked or inaccessible binaries and fall back to stem.
        }

        string finalName = !string.IsNullOrWhiteSpace(resolved)
            ? resolved
            : string.IsNullOrWhiteSpace(stem)
                ? exePath
                : stem;

        finalName = NormalizeFriendlyAppDisplayName(finalName);

        if (s_friendlyAppNameCache.Count >= MaxFriendlyAppNameCacheEntries)
        {
            s_friendlyAppNameCache.Clear();
        }

        s_friendlyAppNameCache.TryAdd(exePath, finalName);
        return finalName;
    }

    internal static string NormalizeFriendlyAppDisplayName(string? rawName) =>
        DeskBox.Services.ClipboardClassifier.NormalizeFriendlyAppDisplayName(rawName);

    private static unsafe void TryReadClipboardUnicodeText(
        bool materializeText,
        long maxTextBytes,
        out bool hasNonWhitespaceText,
        out string? unicodeText,
        out bool exceededLimit)
    {
        hasNonWhitespaceText = false;
        unicodeText = null;
        exceededLimit = false;

        IntPtr handle = ClipboardNativeMethods.GetClipboardData(CF_UNICODETEXT);
        if (handle == IntPtr.Zero)
        {
            return;
        }

        nuint rawByteSize = ClipboardNativeMethods.GlobalSize(handle);
        if (rawByteSize < sizeof(char))
        {
            return;
        }
        long byteSize = rawByteSize > long.MaxValue ? long.MaxValue : (long)rawByteSize;

        IntPtr locked = ClipboardNativeMethods.GlobalLock(handle);
        if (locked == IntPtr.Zero)
        {
            return;
        }

        try
        {
            char* ptr = (char*)locked;
            int maxCharsInBuffer = (int)Math.Min(byteSize / sizeof(char), int.MaxValue);
            ReadOnlySpan<char> fullBuffer = new(ptr, maxCharsInBuffer);

            int scanLimitChars = maxTextBytes >= (long)maxCharsInBuffer * sizeof(char)
                ? maxCharsInBuffer
                : (int)Math.Max(0L, Math.Min(maxCharsInBuffer, (maxTextBytes / sizeof(char)) + 1));

            ReadOnlySpan<char> bounded = fullBuffer[..scanLimitChars];
            int nullIdx = bounded.IndexOf('\0');
            if (nullIdx >= 0)
            {
                ReadOnlySpan<char> textSpan = bounded[..nullIdx];
                if (IndexOfFirstNonWhitespace(textSpan) < 0)
                {
                    return;
                }

                hasNonWhitespaceText = true;
                if (!materializeText)
                {
                    return;
                }

                if ((long)textSpan.Length * sizeof(char) > maxTextBytes)
                {
                    exceededLimit = true;
                    return;
                }

                unicodeText = new string(textSpan);
                return;
            }

            if (scanLimitChars == maxCharsInBuffer)
            {
                if (IndexOfFirstNonWhitespace(fullBuffer) < 0)
                {
                    return;
                }

                hasNonWhitespaceText = true;
                if (!materializeText)
                {
                    return;
                }

                if ((long)fullBuffer.Length * sizeof(char) > maxTextBytes)
                {
                    exceededLimit = true;
                    return;
                }

                unicodeText = new string(fullBuffer);
                return;
            }

            // No '\0' within maxAllowedChars + 1: length definitely exceeds maxTextBytes if non-whitespace exists.
            if (IndexOfFirstNonWhitespace(bounded) >= 0)
            {
                hasNonWhitespaceText = true;
                if (materializeText)
                {
                    exceededLimit = true;
                }

                return;
            }

            ReadOnlySpan<char> remaining = fullBuffer[scanLimitChars..];
            int tailNull = remaining.IndexOf('\0');
            ReadOnlySpan<char> validTail = tailNull >= 0 ? remaining[..tailNull] : remaining;
            if (IndexOfFirstNonWhitespace(validTail) >= 0)
            {
                hasNonWhitespaceText = true;
                if (materializeText)
                {
                    exceededLimit = true;
                }
            }
        }
        finally
        {
            ClipboardNativeMethods.GlobalUnlock(handle);
        }
    }

    private static int IndexOfFirstNonWhitespace(ReadOnlySpan<char> span)
    {
        int offset = 0;
        while (offset < span.Length)
        {
            int rel = span[offset..].IndexOfAnyExcept(" \t\r\n");
            if (rel < 0)
            {
                return -1;
            }

            int idx = offset + rel;
            if (!char.IsWhiteSpace(span[idx]))
            {
                return idx;
            }

            offset = idx + 1;
        }

        return -1;
    }

    private static bool TryReadClipboardDword(uint format, out uint value)
    {
        value = 0;
        IntPtr handle = ClipboardNativeMethods.GetClipboardData(format);
        if (handle == IntPtr.Zero)
        {
            return false;
        }

        nuint size = ClipboardNativeMethods.GlobalSize(handle);
        if (size < sizeof(uint))
        {
            return false;
        }

        IntPtr locked = ClipboardNativeMethods.GlobalLock(handle);
        if (locked == IntPtr.Zero)
        {
            return false;
        }

        try
        {
            value = unchecked((uint)Marshal.ReadInt32(locked));
            return true;
        }
        finally
        {
            ClipboardNativeMethods.GlobalUnlock(handle);
        }
    }

    private static byte[]? TryReadClipboardBytes(uint format, long maxBytes)
    {
        IntPtr handle = ClipboardNativeMethods.GetClipboardData(format);
        if (handle == IntPtr.Zero)
        {
            return null;
        }

        nuint rawSize = ClipboardNativeMethods.GlobalSize(handle);
        if (rawSize == 0 || rawSize > (nuint)maxBytes || rawSize > int.MaxValue)
        {
            return null;
        }
        long size = (long)rawSize;

        IntPtr locked = ClipboardNativeMethods.GlobalLock(handle);
        if (locked == IntPtr.Zero)
        {
            return null;
        }

        try
        {
            var buffer = new byte[(int)size];
            Marshal.Copy(locked, buffer, 0, buffer.Length);
            return buffer;
        }
        finally
        {
            ClipboardNativeMethods.GlobalUnlock(handle);
        }
    }

    private static string TrimEmbeddedNulls(string value)
    {
        int nullIdx = value.IndexOf('\0');
        return nullIdx >= 0 ? value[..nullIdx] : value;
    }

    internal static bool TryParsePngDimensions(ReadOnlySpan<byte> bytes, out int width, out int height)
    {
        width = 0;
        height = 0;
        // PNG signature (8 bytes) + IHDR length (4) + "IHDR" (4) + width (4) + height (4) = 24 bytes
        if (bytes.Length < 24)
        {
            return false;
        }

        ReadOnlySpan<byte> signature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
        if (!bytes[..8].SequenceEqual(signature) ||
            bytes[12] != (byte)'I' ||
            bytes[13] != (byte)'H' ||
            bytes[14] != (byte)'D' ||
            bytes[15] != (byte)'R')
        {
            return false;
        }

        uint w = BinaryPrimitives.ReadUInt32BigEndian(bytes.Slice(16, 4));
        uint h = BinaryPrimitives.ReadUInt32BigEndian(bytes.Slice(20, 4));
        if (w == 0 || h == 0 || w > 32768 || h > 32768)
        {
            return false;
        }

        width = (int)w;
        height = (int)h;
        return true;
    }

    internal static bool TryProbeImageFileDimensions(string filePath, out int width, out int height)
    {
        width = 0;
        height = 0;
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            return false;
        }

        try
        {
            using var stream = new FileStream(
                filePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                bufferSize: 4096);

            Span<byte> header = stackalloc byte[32];
            int read = stream.ReadAtLeast(header, minimumBytes: 10, throwOnEndOfStream: false);
            if (read < 10)
            {
                return false;
            }

            ReadOnlySpan<byte> slice = header[..read];
            if (TryParsePngDimensions(slice, out width, out height))
            {
                return true;
            }

            // GIF87a / GIF89a
            if (slice.Length >= 10 &&
                slice[0] == (byte)'G' && slice[1] == (byte)'I' && slice[2] == (byte)'F')
            {
                int gw = BinaryPrimitives.ReadUInt16LittleEndian(slice.Slice(6, 2));
                int gh = BinaryPrimitives.ReadUInt16LittleEndian(slice.Slice(8, 2));
                if (gw is > 0 and <= 32768 && gh is > 0 and <= 32768)
                {
                    width = gw;
                    height = gh;
                    return true;
                }
            }

            // BMP
            if (slice.Length >= 26 && slice[0] == (byte)'B' && slice[1] == (byte)'M')
            {
                int bw = BinaryPrimitives.ReadInt32LittleEndian(slice.Slice(18, 4));
                int bh = Math.Abs(BinaryPrimitives.ReadInt32LittleEndian(slice.Slice(22, 4)));
                if (bw is > 0 and <= 32768 && bh is > 0 and <= 32768)
                {
                    width = bw;
                    height = bh;
                    return true;
                }
            }

            // WebP (RIFF....WEBP)
            if (slice.Length >= 30 &&
                slice[0] == (byte)'R' && slice[1] == (byte)'I' && slice[2] == (byte)'F' && slice[3] == (byte)'F' &&
                slice[8] == (byte)'W' && slice[9] == (byte)'E' && slice[10] == (byte)'B' && slice[11] == (byte)'P')
            {
                if (slice[12] == (byte)'V' && slice[13] == (byte)'P' && slice[14] == (byte)'8' && slice[15] == (byte)'X')
                {
                    int ww = 1 + (slice[24] | (slice[25] << 8) | (slice[26] << 16));
                    int wh = 1 + (slice[27] | (slice[28] << 8) | (slice[29] << 16));
                    if (ww is > 0 and <= 32768 && wh is > 0 and <= 32768)
                    {
                        width = ww;
                        height = wh;
                        return true;
                    }
                }
                else if (slice[12] == (byte)'V' && slice[13] == (byte)'P' && slice[14] == (byte)'8' && slice[15] == (byte)'L')
                {
                    uint bits = BinaryPrimitives.ReadUInt32LittleEndian(slice.Slice(21, 4));
                    int ww = (int)(bits & 0x3FFF) + 1;
                    int wh = (int)((bits >> 14) & 0x3FFF) + 1;
                    if (ww is > 0 and <= 32768 && wh is > 0 and <= 32768)
                    {
                        width = ww;
                        height = wh;
                        return true;
                    }
                }
            }

            // JPEG (FF D8) - scan markers up to 64 KB
            if (slice[0] == 0xFF && slice[1] == 0xD8)
            {
                stream.Position = 2;
                Span<byte> markerBuf = stackalloc byte[9];
                long limit = Math.Min(stream.Length, 65536);
                while (stream.Position + 4 < limit)
                {
                    int b = stream.ReadByte();
                    if (b != 0xFF)
                    {
                        continue;
                    }

                    int marker;
                    do
                    {
                        marker = stream.ReadByte();
                    } while (marker == 0xFF);

                    if (marker < 0 || marker == 0xD9 || marker == 0xDA)
                    {
                        break;
                    }

                    if (marker is 0x01 or (>= 0xD0 and <= 0xD8))
                    {
                        continue;
                    }

                    if (stream.ReadAtLeast(markerBuf[..2], 2, throwOnEndOfStream: false) < 2)
                    {
                        break;
                    }

                    ushort segLen = BinaryPrimitives.ReadUInt16BigEndian(markerBuf[..2]);
                    if (segLen < 2)
                    {
                        break;
                    }

                    if (marker is 0xC0 or 0xC1 or 0xC2 or 0xC3 or 0xC5 or 0xC6 or 0xC7 or 0xC9 or 0xCA or 0xCB or 0xCD or 0xCE or 0xCF)
                    {
                        if (segLen >= 7 && stream.ReadAtLeast(markerBuf[..5], 5, throwOnEndOfStream: false) == 5)
                        {
                            int jh = BinaryPrimitives.ReadUInt16BigEndian(markerBuf.Slice(1, 2));
                            int jw = BinaryPrimitives.ReadUInt16BigEndian(markerBuf.Slice(3, 2));
                            if (jw is > 0 and <= 32768 && jh is > 0 and <= 32768)
                            {
                                width = jw;
                                height = jh;
                                return true;
                            }
                        }

                        break;
                    }

                    stream.Position += segLen - 2;
                }
            }
        }
        catch
        {
            // Best-effort header probe only.
        }

        return false;
    }

    /// <summary>
    /// Synthesizes a valid 14-byte BITMAPFILEHEADER in front of a raw CF_DIB buffer
    /// so Windows Imaging Component (BitmapDecoder) can decode screenshots from WeChat/QQ/WPS.
    /// </summary>
    internal static bool TryBuildBmpFromDib(ReadOnlySpan<byte> dibBytes, out byte[]? bmpBytes)
    {
        bmpBytes = null;
        if (!TryComputeDibPixelOffset(dibBytes, dibBytes.Length, out uint pixelOffset))
        {
            return false;
        }

        long totalLength = 14L + dibBytes.Length;
        if (totalLength > int.MaxValue)
        {
            return false;
        }

        var result = new byte[(int)totalLength];
        result[0] = (byte)'B';
        result[1] = (byte)'M';
        BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(2, 4), (uint)totalLength);
        BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(10, 4), pixelOffset);
        dibBytes.CopyTo(result.AsSpan(14));
        bmpBytes = result;
        return true;
    }

    internal static bool TryComputeDibPixelOffset(
        ReadOnlySpan<byte> headerBytes,
        int fullDibLength,
        out uint pixelOffset)
    {
        pixelOffset = 0;
        if (fullDibLength < 12 || headerBytes.Length < 12)
        {
            return false;
        }

        uint headerSize = BinaryPrimitives.ReadUInt32LittleEndian(headerBytes[..4]);
        if (headerSize < 12 || headerSize > (uint)fullDibLength)
        {
            return false;
        }

        ushort bitCount;
        uint compression = 0;
        uint clrUsed = 0;

        if (headerSize == 12)
        {
            // BITMAPCOREHEADER
            ushort width = BinaryPrimitives.ReadUInt16LittleEndian(headerBytes.Slice(4, 2));
            ushort height = BinaryPrimitives.ReadUInt16LittleEndian(headerBytes.Slice(6, 2));
            if (width == 0 || height == 0)
            {
                return false;
            }

            bitCount = BinaryPrimitives.ReadUInt16LittleEndian(headerBytes.Slice(10, 2));
        }
        else
        {
            if (headerSize < 40 || fullDibLength < 40 || headerBytes.Length < 40)
            {
                return false;
            }

            int width = BinaryPrimitives.ReadInt32LittleEndian(headerBytes.Slice(4, 4));
            int height = BinaryPrimitives.ReadInt32LittleEndian(headerBytes.Slice(8, 4));
            if (width <= 0 || height == 0 || height == int.MinValue)
            {
                return false;
            }

            bitCount = BinaryPrimitives.ReadUInt16LittleEndian(headerBytes.Slice(14, 2));
            compression = BinaryPrimitives.ReadUInt32LittleEndian(headerBytes.Slice(16, 4));
            clrUsed = BinaryPrimitives.ReadUInt32LittleEndian(headerBytes.Slice(32, 4));
        }

        if (bitCount is not (0 or 1 or 2 or 4 or 8 or 16 or 24 or 32))
        {
            return false;
        }

        ulong paletteBytes = 0;
        try
        {
            checked
            {
                if (bitCount is 1 or 2 or 4 or 8)
                {
                    ulong entrySize = headerSize == 12 ? 3UL : 4UL;
                    ulong colors = clrUsed != 0 ? clrUsed : (1UL << bitCount);
                    paletteBytes = colors * entrySize;
                }
                else if (headerSize == 40 && compression == 3 /* BI_BITFIELDS */)
                {
                    paletteBytes = 12;
                }
                else if (headerSize == 40 && compression == 6 /* BI_ALPHABITFIELDS */)
                {
                    paletteBytes = 16;
                }
                else if (clrUsed != 0 && headerSize >= 40)
                {
                    paletteBytes = (ulong)clrUsed * 4UL;
                }
            }
        }
        catch (OverflowException)
        {
            return false;
        }

        if (paletteBytes > (ulong)uint.MaxValue)
        {
            return false;
        }

        ulong candidateOffset = 14UL + headerSize + paletteBytes;
        ulong totalLength = 14UL + (ulong)fullDibLength;
        if (totalLength > int.MaxValue || candidateOffset > totalLength || candidateOffset > uint.MaxValue)
        {
            return false;
        }

        pixelOffset = (uint)candidateOffset;
        return true;
    }

    /// <summary>
    /// Message-only Win32 listener window + on-demand foreground-window tracker bound to the UI thread.
    /// </summary>
    internal sealed class ListenerSession : IDisposable
    {
        private const string WindowClassName = "DeskBoxClipboardListenerWindow";
        private static readonly object s_classLock = new();
        private static bool s_windowClassRegistered;
        private static readonly ConcurrentDictionary<IntPtr, ListenerSession> s_sessionsByWindow = new();
        private static readonly ConcurrentDictionary<ListenerSession, byte> s_foregroundTrackingSessions = new();

        private readonly Action _onClipboardUpdate;
        private IntPtr _hwnd;
        private IntPtr _foregroundHook;
        private IntPtr _lastExternalHwnd;
        private uint _lastSequenceNumber;
        private bool _disposed;

        public ListenerSession(Action onClipboardUpdate)
        {
            _onClipboardUpdate = onClipboardUpdate;
            _lastSequenceNumber = GetClipboardSequenceNumber();

            CaptureCurrentExternalForeground();

            EnsureWindowClassRegistered();
            IntPtr hInstance = GetModuleHandle(null);
            _hwnd = CreateWindowEx(
                0,
                WindowClassName,
                string.Empty,
                0,
                0,
                0,
                0,
                0,
                HWND_MESSAGE,
                IntPtr.Zero,
                hInstance,
                IntPtr.Zero);

            if (_hwnd != IntPtr.Zero)
            {
                s_sessionsByWindow[_hwnd] = this;
                _ = AddClipboardFormatListener(_hwnd);
            }
        }

        private static unsafe void EnsureWindowClassRegistered()
        {
            lock (s_classLock)
            {
                if (s_windowClassRegistered)
                {
                    return;
                }

                IntPtr hInstance = GetModuleHandle(null);
                fixed (char* classNamePtr = WindowClassName)
                {
                    WNDCLASSEXW wc = new()
                    {
                        cbSize = (uint)sizeof(WNDCLASSEXW),
                        lpfnWndProc = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, uint, UIntPtr, IntPtr, IntPtr>)&ListenerWindowProc,
                        hInstance = hInstance,
                        lpszClassName = (IntPtr)classNamePtr,
                    };

                    ushort atom = RegisterClassExW(&wc);
                    if (atom != 0 || Marshal.GetLastWin32Error() == 1410)
                    {
                        s_windowClassRegistered = true;
                    }
                }
            }
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        private static IntPtr ListenerWindowProc(IntPtr hWnd, uint msg, UIntPtr wParam, IntPtr lParam)
        {
            try
            {
                if (msg == WM_CLIPBOARDUPDATE &&
                    s_sessionsByWindow.TryGetValue(hWnd, out ListenerSession? session) &&
                    !session._disposed)
                {
                    session.OnClipboardUpdateMessage();
                    return IntPtr.Zero;
                }

                return DefWindowProcW(hWnd, msg, wParam, lParam);
            }
            catch
            {
                return IntPtr.Zero;
            }
        }

        public IntPtr LastExternalForegroundWindow => _lastExternalHwnd;

        public bool IsForegroundTrackingHookInstalled => _foregroundHook != IntPtr.Zero;

        public void CaptureCurrentExternalForeground()
        {
            if (_disposed)
            {
                return;
            }

            CaptureExternalForeground(GetForegroundWindow());
        }

        public void CaptureExternalForeground(IntPtr candidateFg)
        {
            if (_disposed || candidateFg == IntPtr.Zero)
            {
                return;
            }

            if (IsEligibleExternalPasteTarget(candidateFg))
            {
                _lastExternalHwnd = candidateFg;
            }
        }

        public unsafe void SetForegroundTrackingEnabled(bool enabled)
        {
            if (_disposed)
            {
                return;
            }

            if (enabled)
            {
                CaptureCurrentExternalForeground();
                if (_foregroundHook == IntPtr.Zero)
                {
                    s_foregroundTrackingSessions[this] = 1;
                    _foregroundHook = SetWinEventHook(
                        EVENT_SYSTEM_FOREGROUND,
                        EVENT_SYSTEM_FOREGROUND,
                        IntPtr.Zero,
                        &OnForegroundWinEventStatic,
                        0,
                        0,
                        WINEVENT_OUTOFCONTEXT | WINEVENT_SKIPOWNPROCESS);
                    if (_foregroundHook == IntPtr.Zero)
                    {
                        s_foregroundTrackingSessions.TryRemove(this, out _);
                    }
                }
            }
            else if (_foregroundHook != IntPtr.Zero)
            {
                s_foregroundTrackingSessions.TryRemove(this, out _);
                _ = UnhookWinEvent(_foregroundHook);
                _foregroundHook = IntPtr.Zero;
            }
        }

        private void OnClipboardUpdateMessage()
        {
            uint seq = GetClipboardSequenceNumber();
            if (seq != _lastSequenceNumber)
            {
                _lastSequenceNumber = seq;
                _onClipboardUpdate();
            }
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        private static void OnForegroundWinEventStatic(
            IntPtr hWinEventHook,
            uint eventType,
            IntPtr hwnd,
            int idObject,
            int idChild,
            uint dwEventThread,
            uint dwmsEventTime)
        {
            try
            {
                if (!IsEligibleExternalPasteTarget(hwnd))
                {
                    return;
                }

                foreach ((ListenerSession session, _) in s_foregroundTrackingSessions)
                {
                    if (!session._disposed &&
                        (session._foregroundHook == hWinEventHook || session._foregroundHook == IntPtr.Zero))
                    {
                        session._lastExternalHwnd = hwnd;
                    }
                }
            }
            catch
            {
            }
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            s_foregroundTrackingSessions.TryRemove(this, out _);
            if (_foregroundHook != IntPtr.Zero)
            {
                _ = UnhookWinEvent(_foregroundHook);
                _foregroundHook = IntPtr.Zero;
            }

            if (_hwnd != IntPtr.Zero)
            {
                s_sessionsByWindow.TryRemove(_hwnd, out _);
                _ = RemoveClipboardFormatListener(_hwnd);
                _ = DestroyWindow(_hwnd);
                _hwnd = IntPtr.Zero;
            }
        }
    }
}
