using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

namespace DeskBox.Platform;

internal readonly record struct EverythingIpcResultEntry(
    string FileName,
    string DirectoryPath,
    bool IsFolder,
    long? FileSize,
    long? DateModifiedFileTime);

internal readonly record struct EverythingIpcQueryReply(
    uint TotalResults,
    IReadOnlyList<EverythingIpcResultEntry> Items);

internal readonly record struct EverythingIpcProbeResult(
    bool WindowFound,
    bool Connected,
    string? Version,
    uint Error,
    uint OwnerProcessId,
    string? OwnerExecutablePath);

/// <summary>
/// Pure Win32 <c>WM_USER</c> + <c>WM_COPYDATA</c> client for the Everything 1.4/1.5
/// IPC v2 binary protocol with zero external SDK DLL or dynamic VC++ runtime dependencies
/// across Direct and Microsoft Store NativeAOT builds.
/// </summary>
internal static unsafe partial class EverythingNativeMethods
{
    internal const string DefaultIpcWindowClass = "EVERYTHING_TASKBAR_NOTIFICATION";
    private const string InstanceIpcWindowClassPrefix = "EVERYTHING_TASKBAR_NOTIFICATION_";
    private const string ReplyWindowClassName = "DeskBoxEverythingIpcReplyWindow";

    internal const uint ErrorOk = 0;
    internal const uint ErrorIpc = 2;

    internal const uint SearchFlagMatchPath = 0x00000004;

    internal const uint SortNameAscending = 1;
    internal const uint SortDateModifiedDescending = 14;

    internal const uint RequestFileName = 0x00000001;
    internal const uint RequestPath = 0x00000002;
    private const uint RequestFullPathAndFileName = 0x00000004;
    private const uint RequestExtension = 0x00000008;
    internal const uint RequestSize = 0x00000010;
    private const uint RequestDateCreated = 0x00000020;
    internal const uint RequestDateModified = 0x00000040;

    private const uint DefaultRequestFlags =
        RequestFileName | RequestPath | RequestSize | RequestDateModified;

    private const uint ItemFlagFolder = 0x00000001;
    private const uint ItemFlagDrive = 0x00000002;

    private const uint WmUser = 0x0400;
    private const uint WmCopyData = 0x004A;
    private const nuint IpcGetMajorVersion = 0;
    private const nuint IpcGetMinorVersion = 1;
    private const nuint IpcGetRevision = 2;
    private const nuint IpcGetBuildNumber = 3;
    private const nuint IpcIsDbLoaded = 401;
    private const nuint CopyDataQuery2W = 18;

    private const uint SmtoAbortIfHung = 0x0002;
    private const uint PmRemove = 0x0001;
    private const uint QsAllInput = 0x04FF;
    private const uint MsgfltAllow = 1;
    private const int GwlpUserData = -21;
    private const int MaxReplyPayloadBytes = 64 * 1024 * 1024;
    private static readonly nint HwndMessage = new(-3);

    private static readonly object ClassRegistrationGate = new();
    private static bool s_replyClassRegistered;
    private static int s_nextReplyToken = 0x2000;

    [StructLayout(LayoutKind.Sequential)]
    internal struct CopyDataStruct
    {
        public nuint dwData;
        public uint cbData;
        public nint lpData;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WndClassExW
    {
        public uint cbSize;
        public uint style;
        public delegate* unmanaged[Stdcall]<nint, uint, nuint, nint, nint> lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public nint hInstance;
        public nint hIcon;
        public nint hCursor;
        public nint hbrBackground;
        public char* lpszMenuName;
        public char* lpszClassName;
        public nint hIconSm;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeMsg
    {
        public nint hwnd;
        public uint message;
        public nuint wParam;
        public nint lParam;
        public uint time;
        public NativePoint pt;
    }

    private sealed class ReplyCaptureState(uint replyToken)
    {
        public uint ReplyToken { get; } = replyToken;
        public byte[]? RentedBuffer { get; set; }
        public int PayloadLength { get; set; }
        public volatile bool Received;
    }

    [LibraryImport("user32.dll", EntryPoint = "FindWindowW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint FindWindow(string? lpClassName, string? lpWindowName);

    [LibraryImport("user32.dll", EntryPoint = "EnumWindows")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool EnumWindows(
        delegate* unmanaged[Stdcall]<nint, nint, int> lpEnumFunc,
        nint lParam);

    [LibraryImport("user32.dll", EntryPoint = "GetClassNameW", SetLastError = true)]
    private static unsafe partial int GetClassName(
        nint hWnd,
        char* lpClassName,
        int nMaxCount);

    internal static bool IsEverythingIpcWindowClass(string? className) =>
        string.Equals(className, DefaultIpcWindowClass, StringComparison.Ordinal) ||
        (className is not null &&
         className.StartsWith(InstanceIpcWindowClassPrefix, StringComparison.Ordinal));

    private sealed class IpcWindowEnumState
    {
        public nint FoundHwnd;
    }

    [System.Runtime.InteropServices.UnmanagedCallersOnly(
        CallConvs = [typeof(System.Runtime.CompilerServices.CallConvStdcall)])]
    private static unsafe int EnumIpcWindowCallback(nint hWnd, nint lParam)
    {
        try
        {
            if (lParam == 0)
            {
                return 0;
            }

            var handle = GCHandle.FromIntPtr(lParam);
            if (handle.Target is not IpcWindowEnumState state)
            {
                return 0;
            }

            char* classBuffer = stackalloc char[128];
            int length = GetClassName(hWnd, classBuffer, 128);
            if (length > InstanceIpcWindowClassPrefix.Length)
            {
                var span = new ReadOnlySpan<char>(classBuffer, length);
                if (span.StartsWith(InstanceIpcWindowClassPrefix.AsSpan(), StringComparison.Ordinal))
                {
                    state.FoundHwnd = hWnd;
                    return 0;
                }
            }

            return 1;
        }
        catch
        {
            return 0;
        }
    }

    internal static unsafe nint FindIpcWindow(string ipcWindowClass = DefaultIpcWindowClass)
    {
        nint exact = FindWindow(ipcWindowClass, null);
        if (exact != 0)
        {
            return exact;
        }

        if (!string.Equals(ipcWindowClass, DefaultIpcWindowClass, StringComparison.Ordinal))
        {
            return 0;
        }

        // Everything 1.5 alpha registers named-instance IPC windows such as
        // "EVERYTHING_TASKBAR_NOTIFICATION_(1.5a)" by default (GH#669).
        var state = new IpcWindowEnumState();
        GCHandle stateHandle = GCHandle.Alloc(state);
        try
        {
            _ = EnumWindows(&EnumIpcWindowCallback, GCHandle.ToIntPtr(stateHandle));
        }
        finally
        {
            stateHandle.Free();
        }

        return state.FoundHwnd;
    }

    [LibraryImport("user32.dll", EntryPoint = "SendMessageTimeoutW", SetLastError = true)]
    private static partial nint SendMessageTimeout(
        nint hWnd,
        uint msg,
        nuint wParam,
        nint lParam,
        uint fuFlags,
        uint uTimeout,
        out nuint lpdwResult);

    [LibraryImport("kernel32.dll", EntryPoint = "GetModuleHandleW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint GetModuleHandle(string? lpModuleName);

    [LibraryImport("user32.dll", EntryPoint = "RegisterClassExW", SetLastError = true)]
    private static partial ushort RegisterClassEx(ref WndClassExW lpwcx);

    [LibraryImport("user32.dll", EntryPoint = "CreateWindowExW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint CreateWindowEx(
        uint dwExStyle,
        string lpClassName,
        string lpWindowName,
        uint dwStyle,
        int x,
        int y,
        int nWidth,
        int nHeight,
        nint hWndParent,
        nint hMenu,
        nint hInstance,
        nint lpParam);

    [LibraryImport("user32.dll", EntryPoint = "DestroyWindow", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DestroyWindow(nint hWnd);

    [LibraryImport("user32.dll", EntryPoint = "IsWindow")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool IsWindow(nint hWnd);

    [LibraryImport("user32.dll", EntryPoint = "GetWindowThreadProcessId")]
    private static partial uint GetWindowThreadProcessId(nint hWnd, out uint lpdwProcessId);

    [LibraryImport("kernel32.dll", EntryPoint = "GetCurrentThreadId")]
    private static partial uint GetCurrentThreadId();

    [LibraryImport("kernel32.dll", EntryPoint = "OpenProcess", SetLastError = true)]
    private static partial nint OpenProcess(
        uint dwDesiredAccess,
        [MarshalAs(UnmanagedType.Bool)] bool bInheritHandle,
        uint dwProcessId);

    [LibraryImport("kernel32.dll", EntryPoint = "QueryFullProcessImageNameW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool QueryFullProcessImageName(
        nint hProcess,
        uint dwFlags,
        char* lpExeName,
        ref uint lpdwSize);

    [LibraryImport("kernel32.dll", EntryPoint = "CloseHandle", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseHandle(nint hObject);

    [LibraryImport("user32.dll", EntryPoint = "DefWindowProcW")]
    private static partial nint DefWindowProc(nint hWnd, uint msg, nuint wParam, nint lParam);

    [LibraryImport("user32.dll", EntryPoint = "SetWindowLongPtrW", SetLastError = true)]
    private static partial nint SetWindowLongPtr(nint hWnd, int nIndex, nint dwNewLong);

    [LibraryImport("user32.dll", EntryPoint = "GetWindowLongPtrW", SetLastError = true)]
    private static partial nint GetWindowLongPtr(nint hWnd, int nIndex);

    [LibraryImport("user32.dll", EntryPoint = "ChangeWindowMessageFilterEx", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ChangeWindowMessageFilterEx(
        nint hwnd,
        uint message,
        uint action,
        nint pChangeFilterStruct);

    [LibraryImport("user32.dll", EntryPoint = "PeekMessageW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool PeekMessage(
        out NativeMsg lpMsg,
        nint hWnd,
        uint wMsgFilterMin,
        uint wMsgFilterMax,
        uint wRemoveMsg);

    [LibraryImport("user32.dll", EntryPoint = "TranslateMessage")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool TranslateMessage(ref NativeMsg lpMsg);

    [LibraryImport("user32.dll", EntryPoint = "DispatchMessageW")]
    private static partial nint DispatchMessage(ref NativeMsg lpMsg);

    [LibraryImport("user32.dll", EntryPoint = "MsgWaitForMultipleObjectsEx", SetLastError = true)]
    private static partial uint MsgWaitForMultipleObjectsEx(
        uint nCount,
        nint pHandles,
        uint dwMilliseconds,
        uint dwWakeMask,
        uint dwFlags);

    private const uint ProcessQueryLimitedInformation = 0x1000;

    internal static (bool Connected, string? Version, uint Error) ProbeConnection(
        string ipcWindowClass = DefaultIpcWindowClass)
    {
        EverythingIpcProbeResult detailed = ProbeConnectionDetailed(ipcWindowClass);
        return (detailed.Connected, detailed.Version, detailed.Error);
    }

    internal static EverythingIpcProbeResult ProbeConnectionDetailed(
        string ipcWindowClass = DefaultIpcWindowClass)
    {
        nint ipcHwnd = FindIpcWindow(ipcWindowClass);
        if (ipcHwnd == 0)
        {
            return new EverythingIpcProbeResult(false, false, null, ErrorIpc, 0, null);
        }

        _ = GetWindowThreadProcessId(ipcHwnd, out uint ownerPid);
        string? ownerPath = ownerPid != 0 ? TryQueryProcessImagePath(ownerPid) : null;

        if (!TryQueryUserUint(ipcHwnd, IpcIsDbLoaded, out uint dbLoaded))
        {
            return new EverythingIpcProbeResult(true, false, null, ErrorIpc, ownerPid, ownerPath);
        }

        if (dbLoaded == 0)
        {
            return new EverythingIpcProbeResult(true, false, null, ErrorOk, ownerPid, ownerPath);
        }

        _ = TryQueryUserUint(ipcHwnd, IpcGetMajorVersion, out uint major);
        _ = TryQueryUserUint(ipcHwnd, IpcGetMinorVersion, out uint minor);
        _ = TryQueryUserUint(ipcHwnd, IpcGetRevision, out uint revision);
        _ = TryQueryUserUint(ipcHwnd, IpcGetBuildNumber, out uint build);
        string version = $"{major}.{minor}.{revision}.{build}";
        return new EverythingIpcProbeResult(true, true, version, ErrorOk, ownerPid, ownerPath);
    }

    internal static string? TryQueryProcessImagePath(uint processId)
    {
        if (processId == 0)
        {
            return null;
        }

        nint handle = OpenProcess(ProcessQueryLimitedInformation, false, processId);
        if (handle == 0)
        {
            return null;
        }

        try
        {
            char* buffer = stackalloc char[1024];
            uint size = 1024;
            if (QueryFullProcessImageName(handle, 0, buffer, ref size) && size > 0 && size < 1024)
            {
                return new string(buffer, 0, (int)size);
            }

            return null;
        }
        finally
        {
            _ = CloseHandle(handle);
        }
    }

    internal static bool TryQuery(
        string searchText,
        uint offset,
        uint maxResults,
        CancellationToken cancellationToken,
        out EverythingIpcQueryReply reply,
        out uint errorCode,
        string ipcWindowClass = DefaultIpcWindowClass,
        int timeoutMilliseconds = 10_000,
        uint searchFlags = 0,
        uint sortType = SortNameAscending)
    {
        reply = new EverythingIpcQueryReply(0, []);
        errorCode = ErrorOk;

        cancellationToken.ThrowIfCancellationRequested();
        nint ipcHwnd = FindIpcWindow(ipcWindowClass);
        if (ipcHwnd == 0)
        {
            errorCode = ErrorIpc;
            return false;
        }

        EnsureReplyWindowClassRegistered();
        nint replyHwnd = CreateMessageOnlyReplyWindow();
        if (replyHwnd == 0)
        {
            errorCode = ErrorIpc;
            return false;
        }

        uint replyToken = unchecked((uint)Interlocked.Increment(ref s_nextReplyToken));
        if (replyToken == 0)
        {
            replyToken = 1;
        }

        var state = new ReplyCaptureState(replyToken);
        GCHandle stateHandle = GCHandle.Alloc(state);
        try
        {
            _ = SetWindowLongPtr(replyHwnd, GwlpUserData, GCHandle.ToIntPtr(stateHandle));

            byte[] queryPacket = BuildQuery2Packet(
                replyHwnd,
                replyToken,
                searchFlags,
                offset,
                maxResults,
                DefaultRequestFlags,
                sortType,
                searchText);

            uint sendTimeoutMs = (uint)Math.Clamp(timeoutMilliseconds, 500, 30_000);
            fixed (byte* packetPtr = queryPacket)
            {
                var cds = new CopyDataStruct
                {
                    dwData = CopyDataQuery2W,
                    cbData = (uint)queryPacket.Length,
                    lpData = (nint)packetPtr,
                };

                // Use SMTO_ABORTIFHUNG without SMTO_BLOCK so incoming inter-thread
                // SendMessage(WM_COPYDATA) replies from Everything dispatch directly
                // to ReplyWndProc while SendMessageTimeout is in flight.
                nint sent = SendMessageTimeout(
                    ipcHwnd,
                    WmCopyData,
                    (nuint)replyHwnd,
                    (nint)(&cds),
                    SmtoAbortIfHung,
                    sendTimeoutMs,
                    out nuint sendResult);
                if (sent == 0 || sendResult == 0)
                {
                    errorCode = ErrorIpc;
                    return false;
                }
            }

            var stopwatch = Stopwatch.StartNew();
            while (!state.Received)
            {
                PumpPendingMessages(replyHwnd);
                if (state.Received)
                {
                    break;
                }

                cancellationToken.ThrowIfCancellationRequested();
                long remaining = timeoutMilliseconds - stopwatch.ElapsedMilliseconds;
                if (remaining <= 0)
                {
                    errorCode = ErrorIpc;
                    return false;
                }

                uint sliceMs = (uint)Math.Min(50, remaining);
                _ = MsgWaitForMultipleObjectsEx(0, 0, sliceMs, QsAllInput, 0);
            }

            if (state.RentedBuffer is null ||
                state.PayloadLength < 20 ||
                !TryParseList2Reply(state.RentedBuffer.AsSpan(0, state.PayloadLength), out reply))
            {
                errorCode = ErrorIpc;
                return false;
            }

            return true;
        }
        finally
        {
            _ = SetWindowLongPtr(replyHwnd, GwlpUserData, 0);
            _ = DestroyWindow(replyHwnd);

            if (state.RentedBuffer is { } rentedBuffer)
            {
                state.RentedBuffer = null;
                ArrayPool<byte>.Shared.Return(rentedBuffer);
            }

            if (stateHandle.IsAllocated)
            {
                stateHandle.Free();
            }
        }
    }

    private static nint CreateMessageOnlyReplyWindow()
    {
        nint hInstance = GetModuleHandle(null);
        // Use HWND_MESSAGE (-3) so the reply window never participates in top-level
        // HWND_BROADCAST dispatches (WM_SETTINGCHANGE / DDE) and destroy per call
        // so non-pumping CLR ThreadPool threads never retain live USER HWNDs.
        nint created = CreateWindowEx(
            0,
            ReplyWindowClassName,
            string.Empty,
            0,
            0,
            0,
            0,
            0,
            HwndMessage,
            0,
            hInstance,
            0);
        if (created != 0)
        {
            _ = ChangeWindowMessageFilterEx(created, WmCopyData, MsgfltAllow, 0);
        }

        return created;
    }

    internal static byte[] BuildQuery2Packet(
        nint replyHwnd,
        uint replyCopyDataMessage,
        uint searchFlags,
        uint offset,
        uint maxResults,
        uint requestFlags,
        uint sortType,
        string searchText)
    {
        string normalized = searchText ?? string.Empty;
        int stringBytes = checked((normalized.Length + 1) * sizeof(char));
        byte[] packet = new byte[checked(28 + stringBytes)];
        Span<byte> span = packet;

        // EVERYTHING_IPC_QUERY2 header: 7 little-endian DWORDs (28 bytes),
        // followed immediately by the null-terminated UTF-16LE search string.
        BinaryPrimitives.WriteUInt32LittleEndian(span[0..4], unchecked((uint)replyHwnd.ToInt64()));
        BinaryPrimitives.WriteUInt32LittleEndian(span[4..8], replyCopyDataMessage);
        BinaryPrimitives.WriteUInt32LittleEndian(span[8..12], searchFlags);
        BinaryPrimitives.WriteUInt32LittleEndian(span[12..16], offset);
        BinaryPrimitives.WriteUInt32LittleEndian(span[16..20], maxResults);
        BinaryPrimitives.WriteUInt32LittleEndian(span[20..24], requestFlags);
        BinaryPrimitives.WriteUInt32LittleEndian(span[24..28], sortType);

        Encoding.Unicode.GetBytes(normalized.AsSpan(), span.Slice(28, normalized.Length * sizeof(char)));
        return packet;
    }

    internal static bool TryParseList2Reply(
        ReadOnlySpan<byte> buffer,
        out EverythingIpcQueryReply reply)
    {
        reply = new EverythingIpcQueryReply(0, []);
        if (buffer.Length < 20)
        {
            return false;
        }

        uint totalItems = BinaryPrimitives.ReadUInt32LittleEndian(buffer[0..4]);
        uint numItems = BinaryPrimitives.ReadUInt32LittleEndian(buffer[4..8]);
        uint replyFlags = BinaryPrimitives.ReadUInt32LittleEndian(buffer[12..16]);

        long tableEnd = 20L + ((long)numItems * 8L);
        if (tableEnd > buffer.Length)
        {
            return false;
        }

        var items = new List<EverythingIpcResultEntry>((int)Math.Min(numItems, 16_384));
        for (uint i = 0; i < numItems; i++)
        {
            int itemHeaderOffset = 20 + ((int)i * 8);
            uint itemFlags = BinaryPrimitives.ReadUInt32LittleEndian(buffer.Slice(itemHeaderOffset, 4));
            uint dataOffset = BinaryPrimitives.ReadUInt32LittleEndian(buffer.Slice(itemHeaderOffset + 4, 4));
            if (dataOffset >= (uint)buffer.Length)
            {
                return false;
            }

            int cursor = (int)dataOffset;
            string fileName = string.Empty;
            string directoryPath = string.Empty;
            long? fileSize = null;
            long? dateModified = null;

            if ((replyFlags & RequestFileName) != 0 &&
                !TryReadLengthPrefixedUtf16(buffer, ref cursor, out fileName))
            {
                return false;
            }

            if ((replyFlags & RequestPath) != 0 &&
                !TryReadLengthPrefixedUtf16(buffer, ref cursor, out directoryPath))
            {
                return false;
            }

            if ((replyFlags & RequestFullPathAndFileName) != 0 &&
                !TryReadLengthPrefixedUtf16(buffer, ref cursor, out _))
            {
                return false;
            }

            if ((replyFlags & RequestExtension) != 0 &&
                !TryReadLengthPrefixedUtf16(buffer, ref cursor, out _))
            {
                return false;
            }

            if ((replyFlags & RequestSize) != 0)
            {
                if (cursor + 8 > buffer.Length)
                {
                    return false;
                }

                long rawSize = BinaryPrimitives.ReadInt64LittleEndian(buffer.Slice(cursor, 8));
                cursor += 8;
                if (rawSize >= 0)
                {
                    fileSize = rawSize;
                }
            }

            if ((replyFlags & RequestDateCreated) != 0)
            {
                if (cursor + 8 > buffer.Length)
                {
                    return false;
                }

                cursor += 8;
            }

            if ((replyFlags & RequestDateModified) != 0)
            {
                if (cursor + 8 > buffer.Length)
                {
                    return false;
                }

                long rawModified = BinaryPrimitives.ReadInt64LittleEndian(buffer.Slice(cursor, 8));
                cursor += 8;
                if (rawModified > 0)
                {
                    dateModified = rawModified;
                }
            }

            bool isFolder = (itemFlags & (ItemFlagFolder | ItemFlagDrive)) != 0;
            items.Add(new EverythingIpcResultEntry(
                fileName,
                directoryPath,
                isFolder,
                isFolder ? null : fileSize,
                dateModified));
        }

        reply = new EverythingIpcQueryReply(totalItems, items);
        return true;
    }

    private static bool TryReadLengthPrefixedUtf16(
        ReadOnlySpan<byte> buffer,
        ref int cursor,
        out string value)
    {
        value = string.Empty;
        if (cursor < 0 || cursor + 4 > buffer.Length)
        {
            return false;
        }

        uint charLen = BinaryPrimitives.ReadUInt32LittleEndian(buffer.Slice(cursor, 4));
        if (charLen > 32_768)
        {
            return false;
        }

        long byteSpan = ((long)charLen + 1L) * sizeof(char);
        if ((long)cursor + 4L + byteSpan > buffer.Length)
        {
            return false;
        }

        int charBytes = (int)charLen * sizeof(char);
        value = charBytes == 0
            ? string.Empty
            : Encoding.Unicode.GetString(buffer.Slice(cursor + 4, charBytes));
        cursor += 4 + (int)byteSpan;
        return true;
    }

    private static bool TryQueryUserUint(nint ipcHwnd, nuint command, out uint value)
    {
        nint ok = SendMessageTimeout(
            ipcHwnd,
            WmUser,
            command,
            0,
            SmtoAbortIfHung,
            2000,
            out nuint rawResult);
        if (ok == 0)
        {
            value = 0;
            return false;
        }

        value = unchecked((uint)rawResult);
        return true;
    }

    private static void PumpPendingMessages(nint replyHwnd)
    {
        while (PeekMessage(out NativeMsg msg, replyHwnd, 0, 0, PmRemove))
        {
            _ = TranslateMessage(ref msg);
            _ = DispatchMessage(ref msg);
        }
    }

    private static void EnsureReplyWindowClassRegistered()
    {
        if (s_replyClassRegistered)
        {
            return;
        }

        lock (ClassRegistrationGate)
        {
            if (s_replyClassRegistered)
            {
                return;
            }

            nint hInstance = GetModuleHandle(null);
            fixed (char* classNamePtr = ReplyWindowClassName)
            {
                var wndClass = new WndClassExW
                {
                    cbSize = (uint)sizeof(WndClassExW),
                    lpfnWndProc = &ReplyWndProc,
                    hInstance = hInstance,
                    lpszClassName = classNamePtr,
                };
                ushort atom = RegisterClassEx(ref wndClass);
                if (atom != 0 || Marshal.GetLastWin32Error() == 1410) // ERROR_CLASS_ALREADY_EXISTS
                {
                    s_replyClassRegistered = true;
                }
            }
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static nint ReplyWndProc(nint hwnd, uint msg, nuint wParam, nint lParam)
    {
        try
        {
            if (msg == WmCopyData && lParam != 0)
            {
                nint statePtr = GetWindowLongPtr(hwnd, GwlpUserData);
                if (statePtr != 0)
                {
                    var handle = GCHandle.FromIntPtr(statePtr);
                    if (handle.Target is ReplyCaptureState { Received: false } state)
                    {
                        CopyDataStruct* cds = (CopyDataStruct*)lParam;
                        if (unchecked((uint)cds->dwData) == state.ReplyToken &&
                            cds->lpData != 0 &&
                            cds->cbData >= 20 &&
                            cds->cbData <= MaxReplyPayloadBytes)
                        {
                            int payloadLength = (int)cds->cbData;
                            byte[] rented = ArrayPool<byte>.Shared.Rent(payloadLength);
                            new ReadOnlySpan<byte>((void*)cds->lpData, payloadLength).CopyTo(rented);
                            state.RentedBuffer = rented;
                            state.PayloadLength = payloadLength;
                            state.Received = true;
                            return 1;
                        }
                    }
                }
            }

            return DefWindowProc(hwnd, msg, wParam, lParam);
        }
        catch
        {
            return 0;
        }
    }
}
