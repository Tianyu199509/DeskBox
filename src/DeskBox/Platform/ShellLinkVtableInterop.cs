using System.Runtime.InteropServices;

namespace DeskBox.Platform;

/// <summary>
/// Reads and stamps Shell link (.lnk) PIDLs and long-path properties through raw
/// vtable COM (see <see cref="ComVtable"/>): production metadata I/O runs
/// unconditionally on the Rust backend, while raw vtable calls cover PIDL and
/// <c>PKEY_Link_TargetParsingPath</c> interop without classic ComImport RCWs.
/// Only the Shell's own link object is created and loaded here; no third-party
/// shell extension runs in-process, so the shell-extension isolation contract holds.
/// Vtable slots verified against the Windows SDK 10.0.26100 headers:
/// IPersistFile — GetClassID 3, IsDirty 4, Load 5, Save 6; IShellLinkW —
/// GetPath 3, GetIDList 4, SetIDList 5; IShellItem — BindToHandler 3,
/// GetParent 4, GetDisplayName 5. Call from an STA thread (the menu-build
/// UI thread); Shell link parsing follows the Shell COM apartment rules.
/// </summary>
internal static class ShellLinkVtableInterop
{
    // CLSID_ShellLink, IID_IShellLinkW, IID_IPersistFile, IID_IShellItem,
    // IID_IShellLinkDataList, IID_IPropertyStore.
    private static readonly Guid s_clsidShellLink =
        new("00021401-0000-0000-C000-000000000046");
    private static readonly Guid s_iidIShellLinkW =
        new("000214F9-0000-0000-C000-000000000046");
    private static readonly Guid s_iidIPersistFile =
        new("0000010B-0000-0000-C000-000000000046");
    private static readonly Guid s_iidIShellItem =
        new("43826d1e-e718-42ee-bc55-a1e261c37bfe");
    private static readonly Guid s_iidIShellLinkDataList =
        new("45e2b4ae-b1c3-11d0-b92f-00a0c90312e1");
    private static readonly Guid s_iidIPropertyStore =
        new("886d8eeb-8cf2-4446-8d02-cdba1dbdcf99");
    private static readonly Guid s_fmtidLinkTargetParsingPath =
        new("B9B4B3FC-2B51-4A42-B5D8-324146AFCF25");

    // SIGDN_DESKTOPABSOLUTEPARSING from ShObjIdl_core.h — an enum value,
    // not a GUID, so it crosses as a plain int.
    private const int SigdnDesktopAbsoluteParsing = unchecked((int)0x80028000);
    private const uint StgmRead = 0;
    private const uint CoInitApartmentThreaded = 0x2;
    private const int RpcEChangedMode = unchecked((int)0x80010106);
    private const uint SlgpRawPath = 0x4;
    private const uint ExpSzIconSig = 0xA000_0007;
    private const uint SldfHasDarwinId = 0x0000_1000;
    private const ushort VtLpwstr = 31;
    private const int MaxValidatedPidlBytes = 64 * 1024;
    private const int ShellLinkStringBufferChars = 1024;

    private const int PersistFileLoadSlot = 5;
    private const int PersistFileSaveSlot = 6;
    private const int ShellLinkGetPathSlot = 3;
    private const int ShellLinkGetIdListSlot = 4;
    private const int ShellLinkSetIdListSlot = 5;
    private const int ShellLinkSetDescriptionSlot = 7;
    private const int ShellLinkGetWorkingDirectorySlot = 8;
    private const int ShellLinkSetWorkingDirectorySlot = 9;
    private const int ShellLinkGetIconLocationSlot = 16;
    private const int ShellLinkSetIconLocationSlot = 17;
    private const int ShellLinkSetRelativePathSlot = 18;
    private const int ShellLinkSetPathSlot = 20;
    private const int ShellItemGetDisplayNameSlot = 5;
    private const int ShellLinkDataListCopyDataBlockSlot = 4;
    private const int ShellLinkDataListRemoveDataBlockSlot = 5;
    private const int ShellLinkDataListGetFlagsSlot = 6;
    private const int PropertyStoreGetValueSlot = 5;
    private const int PropertyStoreSetValueSlot = 6;
    private const int PropertyStoreCommitSlot = 7;

    [StructLayout(LayoutKind.Sequential)]
    private struct PropertyKey
    {
        public Guid FmtId;
        public uint Pid;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PropVariant
    {
        public ushort Vt;
        public ushort Reserved1;
        public ushort Reserved2;
        public ushort Reserved3;
        public IntPtr PointerValue;
        public IntPtr Padding;
    }

    private readonly struct CoInitializeScope : IDisposable
    {
        private readonly bool _shouldUninitialize;

        private CoInitializeScope(bool shouldUninitialize)
        {
            _shouldUninitialize = shouldUninitialize;
        }

        public static CoInitializeScope Enter()
        {
            int hr = CoInitializeEx(IntPtr.Zero, CoInitApartmentThreaded);
            if (hr == 0 || hr == 1)
            {
                return new CoInitializeScope(shouldUninitialize: true);
            }

            if (hr == RpcEChangedMode)
            {
                return new CoInitializeScope(shouldUninitialize: false);
            }

            return new CoInitializeScope(shouldUninitialize: false);
        }

        public void Dispose()
        {
            if (_shouldUninitialize)
            {
                CoUninitialize();
            }
        }
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall, CharSet = CharSet.Unicode)]
    private delegate int PersistFileLoadInvoker(IntPtr self, string path, uint stgm);

    [UnmanagedFunctionPointer(CallingConvention.StdCall, CharSet = CharSet.Unicode)]
    private delegate int PersistFileSaveInvoker(
        IntPtr self,
        string path,
        [MarshalAs(UnmanagedType.Bool)] bool remember);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int ShellLinkGetPathInvoker(
        IntPtr self,
        IntPtr pszFile,
        int cch,
        IntPtr pfd,
        uint fFlags);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int ShellLinkGetIdListInvoker(IntPtr self, out IntPtr pidl);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int ShellLinkSetIdListInvoker(IntPtr self, IntPtr pidl);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int ShellLinkSetStringInvoker(IntPtr self, IntPtr value);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int ShellLinkGetStringInvoker(IntPtr self, IntPtr buffer, int cch);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int ShellLinkGetIconLocationInvoker(
        IntPtr self,
        IntPtr pszIconPath,
        int cch,
        out int piIcon);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int ShellLinkSetIconLocationInvoker(
        IntPtr self,
        IntPtr pszIconPath,
        int iIcon);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int ShellLinkSetRelativePathInvoker(
        IntPtr self,
        IntPtr pszPathRel,
        uint dwReserved);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int ShellItemGetDisplayNameInvoker(
        IntPtr self, int sigdn, out IntPtr displayName);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int ShellLinkDataListCopyDataBlockInvoker(
        IntPtr self,
        uint dwSig,
        out IntPtr ppDataBlock);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int ShellLinkDataListRemoveDataBlockInvoker(
        IntPtr self,
        uint dwSig);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int ShellLinkDataListGetFlagsInvoker(
        IntPtr self,
        out uint pdwFlags);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int PropertyStoreGetValueInvoker(
        IntPtr self,
        ref PropertyKey key,
        out PropVariant value);

    [DllImport("ole32.dll")]
    private static extern int CoInitializeEx(IntPtr pvReserved, uint dwCoInit);

    [DllImport("ole32.dll")]
    private static extern void CoUninitialize();

    [DllImport("ole32.dll")]
    private static extern int PropVariantClear(ref PropVariant pvar);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr hMem);

    [DllImport("shell32.dll", PreserveSig = false)]
    private static extern void SHCreateItemFromIDList(
        IntPtr pidl,
        ref Guid riid,
        out IntPtr shellItem);

    /// <summary>
    /// Persists a fresh, target-less Shell link at <paramref name="shortcutPath"/>
    /// — the New→Shortcut placeholder. The user completes it in the link's
    /// Properties sheet. Only the Shell's own link object runs here, on the
    /// menu-build STA thread like the reader.
    /// </summary>
    internal static bool TryCreateEmptyShortcut(string shortcutPath)
    {
        using CoInitializeScope comScope = CoInitializeScope.Enter();
        IntPtr link = IntPtr.Zero;
        IntPtr persistFile = IntPtr.Zero;
        try
        {
            Guid clsid = s_clsidShellLink;
            Guid linkIid = s_iidIShellLinkW;
            if (!ComVtable.TryCreateInProcessInstance(
                    ref clsid,
                    ref linkIid,
                    out link))
            {
                return false;
            }

            Guid persistIid = s_iidIPersistFile;
            if (ComVtable.QueryInterface(link, ref persistIid, out persistFile) < 0 ||
                persistFile == IntPtr.Zero)
            {
                return false;
            }

            int saveResult = SaveLink(link, persistFile, shortcutPath, remember: true);
            return saveResult >= 0;
        }
        catch
        {
            return false;
        }
        finally
        {
            if (persistFile != IntPtr.Zero)
            {
                _ = Marshal.Release(persistFile);
            }

            if (link != IntPtr.Zero)
            {
                _ = Marshal.Release(link);
            }
        }
    }

    /// <summary>
    /// The link's stored target as a desktop-absolute parsing name
    /// ("::{20D04FE0-…}" for a namespace target), or null when the link has
    /// no IDList or any step fails. Loading the .lnk only parses the stored
    /// bytes; it never resolves or searches the target, so the call cannot
    /// stall on a missing target.
    /// </summary>
    internal static string? TryReadTargetParsingName(string shortcutPath)
    {
        using CoInitializeScope comScope = CoInitializeScope.Enter();
        IntPtr link = IntPtr.Zero;
        IntPtr persistFile = IntPtr.Zero;
        IntPtr shellItem = IntPtr.Zero;
        IntPtr pidl = IntPtr.Zero;
        IntPtr displayName = IntPtr.Zero;
        try
        {
            Guid clsid = s_clsidShellLink;
            Guid linkIid = s_iidIShellLinkW;
            if (!ComVtable.TryCreateInProcessInstance(
                    ref clsid,
                    ref linkIid,
                    out link))
            {
                return null;
            }

            Guid persistIid = s_iidIPersistFile;
            if (ComVtable.QueryInterface(link, ref persistIid, out persistFile) < 0 ||
                persistFile == IntPtr.Zero)
            {
                return null;
            }

            int loadResult = ComVtable.Slot<PersistFileLoadInvoker>(
                persistFile,
                PersistFileLoadSlot)(persistFile, ResolveLoadableShortcutPath(shortcutPath), StgmRead);
            if (loadResult < 0)
            {
                return null;
            }

            int idListResult = ComVtable.Slot<ShellLinkGetIdListInvoker>(
                link,
                ShellLinkGetIdListSlot)(link, out pidl);
            if (idListResult < 0 || pidl == IntPtr.Zero)
            {
                // No stored IDList: a path-target link (or a broken one).
                return null;
            }

            try
            {
                Guid itemIid = s_iidIShellItem;
                SHCreateItemFromIDList(pidl, ref itemIid, out shellItem);
            }
            catch
            {
                return null;
            }

            if (shellItem == IntPtr.Zero)
            {
                return null;
            }

            int nameResult = ComVtable.Slot<ShellItemGetDisplayNameInvoker>(
                shellItem,
                ShellItemGetDisplayNameSlot)(
                shellItem,
                SigdnDesktopAbsoluteParsing,
                out displayName);
            if (nameResult < 0 || displayName == IntPtr.Zero)
            {
                return null;
            }

            return Marshal.PtrToStringUni(displayName);
        }
        catch
        {
            return null;
        }
        finally
        {
            if (displayName != IntPtr.Zero)
            {
                Marshal.FreeCoTaskMem(displayName);
            }

            if (pidl != IntPtr.Zero)
            {
                // PIDLs ride the COM task allocator; ILFree is a thin wrapper
                // over the same free.
                Marshal.FreeCoTaskMem(pidl);
            }

            if (shellItem != IntPtr.Zero)
            {
                _ = Marshal.Release(shellItem);
            }

            if (persistFile != IntPtr.Zero)
            {
                _ = Marshal.Release(persistFile);
            }

            if (link != IntPtr.Zero)
            {
                _ = Marshal.Release(link);
            }
        }
    }

    /// <summary>
    /// Copies a validated binary ITEMIDLIST (including its trailing 2-byte zero
    /// terminator) from unmanaged memory. Returns an empty array if the pointer
    /// is null, empty, or malformed.
    /// </summary>
    internal static byte[] CopyValidatedPidlBytes(IntPtr pidl)
    {
        if (!TryMeasureValidatedPidlByteLength(pidl, out int byteLength))
        {
            return [];
        }

        byte[] copy = new byte[byteLength];
        Marshal.Copy(pidl, copy, 0, byteLength);
        return copy;
    }

    internal static bool IsValidPidlBytes(ReadOnlySpan<byte> rawPidlBytes)
    {
        if (rawPidlBytes.Length < 4 || rawPidlBytes.Length > MaxValidatedPidlBytes)
        {
            return false;
        }

        int offset = 0;
        while (offset + 2 <= rawPidlBytes.Length)
        {
            ushort cb = (ushort)(rawPidlBytes[offset] | (rawPidlBytes[offset + 1] << 8));
            if (cb == 0)
            {
                return offset > 0 && offset + 2 == rawPidlBytes.Length;
            }

            if (cb < 2 || offset + cb + 2 > rawPidlBytes.Length)
            {
                return false;
            }

            offset += cb;
        }

        return false;
    }

    /// <summary>
    /// Persists a Shell link whose target is the exact binary ITEMIDLIST
    /// (<c>IShellLinkW::SetIDList</c>). Preserves embedded property stores in
    /// AppsFolder/UWP/PWA/Electron and virtual namespace PIDLs that string
    /// re-parsing would otherwise discard.
    /// </summary>
    internal static bool TryCreateShortcutFromPidlBytes(
        string shortcutPath,
        ReadOnlySpan<byte> rawPidlBytes,
        string? description = null)
    {
        if (string.IsNullOrWhiteSpace(shortcutPath) || !IsValidPidlBytes(rawPidlBytes))
        {
            return false;
        }

        using CoInitializeScope comScope = CoInitializeScope.Enter();
        IntPtr link = IntPtr.Zero;
        IntPtr persistFile = IntPtr.Zero;
        IntPtr nativePidl = IntPtr.Zero;
        IntPtr descriptionPtr = IntPtr.Zero;
        try
        {
            string? directory = Path.GetDirectoryName(shortcutPath);
            if (!string.IsNullOrWhiteSpace(directory))
            {
                Directory.CreateDirectory(directory);
            }

            Guid clsid = s_clsidShellLink;
            Guid linkIid = s_iidIShellLinkW;
            if (!ComVtable.TryCreateInProcessInstance(
                    ref clsid,
                    ref linkIid,
                    out link))
            {
                return false;
            }

            nativePidl = Marshal.AllocCoTaskMem(rawPidlBytes.Length);
            byte[] pidlManagedCopy = rawPidlBytes.ToArray();
            Marshal.Copy(pidlManagedCopy, 0, nativePidl, pidlManagedCopy.Length);

            int setIdListHr = ComVtable.Slot<ShellLinkSetIdListInvoker>(
                link,
                ShellLinkSetIdListSlot)(link, nativePidl);
            if (setIdListHr < 0)
            {
                return false;
            }

            if (!string.IsNullOrWhiteSpace(description))
            {
                descriptionPtr = Marshal.StringToCoTaskMemUni(description);
                _ = ComVtable.Slot<ShellLinkSetStringInvoker>(
                    link,
                    ShellLinkSetDescriptionSlot)(link, descriptionPtr);
            }

            Guid persistIid = s_iidIPersistFile;
            if (ComVtable.QueryInterface(link, ref persistIid, out persistFile) < 0 ||
                persistFile == IntPtr.Zero)
            {
                return false;
            }

            int saveResult = SaveLink(link, persistFile, shortcutPath, remember: true);
            return saveResult >= 0 && File.Exists(shortcutPath);
        }
        catch
        {
            return false;
        }
        finally
        {
            if (descriptionPtr != IntPtr.Zero)
            {
                Marshal.FreeCoTaskMem(descriptionPtr);
            }

            if (nativePidl != IntPtr.Zero)
            {
                Marshal.FreeCoTaskMem(nativePidl);
            }

            if (persistFile != IntPtr.Zero)
            {
                _ = Marshal.Release(persistFile);
            }

            if (link != IntPtr.Zero)
            {
                _ = Marshal.Release(link);
            }
        }
    }

    private static string ResolveLoadableShortcutPath(string shortcutPath)
    {
        if (string.IsNullOrWhiteSpace(shortcutPath) ||
            shortcutPath.StartsWith(@"\\?\", StringComparison.Ordinal))
        {
            return shortcutPath;
        }

        if (shortcutPath.Length >= 248 || !File.Exists(shortcutPath))
        {
            try
            {
                string extended = StorageMigrationNativeMethods.Extended(shortcutPath);
                if (File.Exists(extended))
                {
                    return extended;
                }
            }
            catch
            {
            }
        }

        return shortcutPath;
    }

    private static bool ShortcutFileExists(string? shortcutPath)
    {
        if (string.IsNullOrWhiteSpace(shortcutPath))
        {
            return false;
        }

        if (File.Exists(shortcutPath))
        {
            return true;
        }

        try
        {
            return File.Exists(StorageMigrationNativeMethods.Extended(shortcutPath));
        }
        catch
        {
            return false;
        }
    }

    internal static bool TryReadRawPidlBytes(
        string shortcutPath,
        out byte[] rawPidlBytes)
    {
        rawPidlBytes = [];
        if (!ShortcutFileExists(shortcutPath))
        {
            return false;
        }

        using CoInitializeScope comScope = CoInitializeScope.Enter();
        IntPtr link = IntPtr.Zero;
        IntPtr persistFile = IntPtr.Zero;
        IntPtr pidl = IntPtr.Zero;
        try
        {
            if (!TryLoadShellLink(shortcutPath, out link, out persistFile))
            {
                return false;
            }

            int hr = ComVtable.Slot<ShellLinkGetIdListInvoker>(
                link,
                ShellLinkGetIdListSlot)(link, out pidl);
            if (hr < 0 || pidl == IntPtr.Zero)
            {
                return false;
            }

            rawPidlBytes = CopyValidatedPidlBytes(pidl);
            return rawPidlBytes.Length >= 4;
        }
        catch
        {
            rawPidlBytes = [];
            return false;
        }
        finally
        {
            if (pidl != IntPtr.Zero)
            {
                Marshal.FreeCoTaskMem(pidl);
            }

            if (persistFile != IntPtr.Zero)
            {
                _ = Marshal.Release(persistFile);
            }

            if (link != IntPtr.Zero)
            {
                _ = Marshal.Release(link);
            }
        }
    }

    /// <summary>
    /// Reads the expandable icon block (<c>EXP_SZ_ICON_SIG</c>) and the full
    /// untruncated target parsing path (<c>PKEY_Link_TargetParsingPath</c>,
    /// including paths beyond 260 chars) from a Shell link without invoking
    /// third-party shell extensions.
    /// </summary>
    internal static bool TryReadExpandedShortcutPaths(
        string shortcutPath,
        out string? expandedIconLocation,
        out int iconIndex,
        out string? longTargetPath)
    {
        expandedIconLocation = null;
        iconIndex = 0;
        longTargetPath = null;
        if (!ShortcutFileExists(shortcutPath))
        {
            return false;
        }

        using CoInitializeScope comScope = CoInitializeScope.Enter();
        IntPtr link = IntPtr.Zero;
        IntPtr persistFile = IntPtr.Zero;
        IntPtr dataList = IntPtr.Zero;
        IntPtr textBuffer = IntPtr.Zero;
        try
        {
            if (!TryLoadShellLink(shortcutPath, out link, out persistFile))
            {
                return false;
            }

            textBuffer = Marshal.AllocCoTaskMem(ShellLinkStringBufferChars * sizeof(char));
            Marshal.WriteInt16(textBuffer, 0, 0);
            int iconHr = ComVtable.Slot<ShellLinkGetIconLocationInvoker>(
                link,
                ShellLinkGetIconLocationSlot)(
                link,
                textBuffer,
                ShellLinkStringBufferChars,
                out iconIndex);
            string? headerIcon = iconHr >= 0
                ? Marshal.PtrToStringUni(textBuffer)
                : null;

            Guid dataListIid = s_iidIShellLinkDataList;
            if (ComVtable.QueryInterface(link, ref dataListIid, out dataList) >= 0 &&
                dataList != IntPtr.Zero)
            {
                string? blockIcon = TryReadExpandedDataBlockString(dataList, ExpSzIconSig);
                if (!string.IsNullOrWhiteSpace(blockIcon))
                {
                    headerIcon = blockIcon;
                }
            }

            if (!string.IsNullOrWhiteSpace(headerIcon))
            {
                expandedIconLocation = ShortcutShellPath.Unquote(Environment.ExpandEnvironmentVariables(headerIcon));
            }

            if (dataList != IntPtr.Zero &&
                ComVtable.Slot<ShellLinkDataListGetFlagsInvoker>(dataList, ShellLinkDataListGetFlagsSlot)(
                    dataList, out uint flags) >= 0 && (flags & SldfHasDarwinId) == 0)
            {
                TryReadTargetEvidence(link, out longTargetPath);
            }

            return !string.IsNullOrWhiteSpace(expandedIconLocation) ||
                !string.IsNullOrWhiteSpace(longTargetPath);
        }
        catch
        {
            expandedIconLocation = null;
            longTargetPath = null;
            return false;
        }
        finally
        {
            if (textBuffer != IntPtr.Zero)
            {
                Marshal.FreeCoTaskMem(textBuffer);
            }

            if (dataList != IntPtr.Zero)
            {
                _ = Marshal.Release(dataList);
            }

            if (persistFile != IntPtr.Zero)
            {
                _ = Marshal.Release(persistFile);
            }

            if (link != IntPtr.Zero)
            {
                _ = Marshal.Release(link);
            }
        }
    }

    /// <summary>
    /// Updates a moved <c>.lnk</c> file in place when its target, working
    /// directory, or icon location moved in the same batch (or used a relative
    /// path anchored at <paramref name="originalShortcutPath"/>'s directory).
    /// Leaves MSI Darwin shortcuts and unmodified links untouched.
    /// </summary>
    internal static bool TryRebaseShortcutPathsInPlace(
        string shortcutPath,
        string originalShortcutPath,
        IReadOnlyList<(string OldPath, string NewPath)> movedEntries)
    {
        if (!HasSafeStoredFields(ResolveLoadableShortcutPath(shortcutPath)))
        {
            return false;
        }

        (string OldPath, string NewPath)[] normalizedEntries = movedEntries
            .Where(entry =>
                !string.IsNullOrWhiteSpace(entry.OldPath) &&
                !string.IsNullOrWhiteSpace(entry.NewPath) &&
                !PathsEqual(entry.OldPath, entry.NewPath))
            .Select(entry => (
                OldPath: NormalizeComparablePath(entry.OldPath),
                NewPath: NormalizeComparablePath(entry.NewPath)))
            .OrderByDescending(entry => entry.OldPath.Length)
            .ToArray();

        string? originalShortcutDir = SafeGetDirectoryName(originalShortcutPath);
        string? currentShortcutDir = SafeGetDirectoryName(shortcutPath);
        bool shortcutDirectoryChanged =
            !string.IsNullOrWhiteSpace(originalShortcutDir) &&
            !string.IsNullOrWhiteSpace(currentShortcutDir) &&
            !PathsEqual(originalShortcutDir, currentShortcutDir);

        if (normalizedEntries.Length == 0 && !shortcutDirectoryChanged)
        {
            return false;
        }

        using CoInitializeScope comScope = CoInitializeScope.Enter();
        IntPtr link = IntPtr.Zero;
        IntPtr persistFile = IntPtr.Zero;
        try
        {
            if (!TryLoadShellLink(shortcutPath, out link, out persistFile) ||
                !TryReadRebaseFields(link, out var original))
                return false;

            string rawTarget = original.Target;
            string rawWorkingDir = original.WorkingDirectory;
            string rawIconLocation = original.Icon;
            int iconIndex = original.IconIndex;
            string? updatedTarget = ComputeRebasedLinkField(
                rawTarget,
                originalShortcutDir,
                shortcutDirectoryChanged,
                normalizedEntries);
            string? updatedWorkingDir = ComputeRebasedLinkField(
                rawWorkingDir,
                originalShortcutDir,
                shortcutDirectoryChanged,
                normalizedEntries);
            string? updatedIconLocation = ComputeRebasedLinkField(
                rawIconLocation,
                originalShortcutDir,
                shortcutDirectoryChanged,
                normalizedEntries);

            if (updatedTarget is null &&
                updatedWorkingDir is null &&
                updatedIconLocation is null)
            {
                return false;
            }

            if (updatedTarget is not null)
            {
                if (!SetRebasedTarget(link, updatedTarget, original.Target.Length >= 258))
                    return false;
                IntPtr relPtr = Marshal.StringToCoTaskMemUni(shortcutPath);
                try
                {
                    if (ComVtable.Slot<ShellLinkSetRelativePathInvoker>(link, ShellLinkSetRelativePathSlot)(link, relPtr, 0) < 0)
                        return false;
                }
                finally { Marshal.FreeCoTaskMem(relPtr); }
            }

            if (updatedWorkingDir is not null)
            {
                updatedWorkingDir = NormalizeWorkingDirectoryForShortcut(updatedWorkingDir);
                if (!InvokeSetString(link, ShellLinkSetWorkingDirectorySlot, updatedWorkingDir)) return false;
            }

            if (updatedIconLocation is not null)
            {
                if (!updatedIconLocation.Contains('%') && original.HasExpandedIcon)
                {
                    Guid iid = s_iidIShellLinkDataList;
                    if (ComVtable.QueryInterface(link, ref iid, out IntPtr list) < 0) return false;
                    try
                    {
                        if (ComVtable.Slot<ShellLinkDataListRemoveDataBlockInvoker>(list, ShellLinkDataListRemoveDataBlockSlot)(
                            list, ExpSzIconSig) < 0) return false;
                    }
                    finally { Marshal.Release(list); }
                }

                IntPtr iconPtr = Marshal.StringToCoTaskMemUni(updatedIconLocation);
                try
                {
                    if (ComVtable.Slot<ShellLinkSetIconLocationInvoker>(link, ShellLinkSetIconLocationSlot)(
                        link, iconPtr, iconIndex) < 0) return false;
                }
                finally { Marshal.FreeCoTaskMem(iconPtr); }
            }

            var expected = original with
            {
                Target = updatedTarget ?? rawTarget,
                WorkingDirectory = updatedWorkingDir ?? rawWorkingDir,
                Icon = updatedIconLocation ?? rawIconLocation
            };
            string token = $"{Guid.NewGuid():N}.deskbox-tmp";
            string rawTempPath = Path.GetFileName(shortcutPath).Length + token.Length + 1 <= 255
                ? $"{shortcutPath}.{token}" : Path.Combine(Path.GetDirectoryName(shortcutPath)!, token);
            string tempPath = rawTempPath.Length >= 248
                ? StorageMigrationNativeMethods.Extended(rawTempPath)
                : rawTempPath;
            string commitTargetPath = shortcutPath.Length >= 248
                ? StorageMigrationNativeMethods.Extended(shortcutPath)
                : shortcutPath;
            try
            {
                int saveHr = SaveLink(link, persistFile, tempPath, remember: false);
                if (saveHr < 0)
                {
                    return false;
                }

                // Release COM handles before replacing shortcutPath so neither
                // the original link nor the staged temp file is held open.
                _ = Marshal.Release(persistFile);
                persistFile = IntPtr.Zero;
                _ = Marshal.Release(link);
                link = IntPtr.Zero;

                return CommitVerifiedRebase(tempPath, commitTargetPath, expected);
            }
            finally
            {
                TryDeleteTempFile(tempPath);
            }
        }
        catch
        {
            return false;
        }
        finally
        {
            if (persistFile != IntPtr.Zero)
            {
                _ = Marshal.Release(persistFile);
            }

            if (link != IntPtr.Zero)
            {
                _ = Marshal.Release(link);
            }
        }
    }

    [DllImport("shell32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SHGetPathFromIDListEx(IntPtr pidl, [Out] char[] path, uint count, uint flags);

    private static string NormalizeTargetEvidence(string path) =>
        StorageMigrationNativeMethods.TryExpandShortPath(path, out string expanded)
            ? expanded : ShortcutShellPath.NormalizePrefix(path);

    private static bool TryReadTargetEvidence(IntPtr link, out string? target, bool requireFileSystemPidl = false)
    {
        target = null;
        Guid iid = s_iidIPropertyStore;
        if (ComVtable.QueryInterface(link, ref iid, out IntPtr store) >= 0 && store != IntPtr.Zero)
        {
            try
            {
                PropertyKey key = new() { FmtId = s_fmtidLinkTargetParsingPath, Pid = 2 };
                if (ComVtable.Slot<PropertyStoreGetValueInvoker>(store, PropertyStoreGetValueSlot)(store, ref key, out var pv) >= 0)
                {
                    try
                    {
                        if (pv.Vt == VtLpwstr && Marshal.PtrToStringUni(pv.PointerValue) is { Length: > 0 } value &&
                            IsFilesystemLikePath(value))
                            target = NormalizeTargetEvidence(value);
                    }
                    finally { PropVariantClear(ref pv); }
                }
            }
            finally { Marshal.Release(store); }
        }

        if (ComVtable.Slot<ShellLinkGetIdListInvoker>(link, ShellLinkGetIdListSlot)(link, out var pidl) < 0 || pidl == IntPtr.Zero)
            return !requireFileSystemPidl;
        try
        {
            char[] buffer = new char[32768];
            if (!SHGetPathFromIDListEx(pidl, buffer, (uint)buffer.Length, 0)) return !requireFileSystemPidl;
            int length = Array.IndexOf(buffer, '\0');
            if (length <= 0) return !requireFileSystemPidl;
            string path = NormalizeTargetEvidence(new string(buffer, 0, length));
            if (target is not null && !string.Equals(target, path, StringComparison.OrdinalIgnoreCase) &&
                !(target.Length is 258 or 259 && path.StartsWith(target, StringComparison.OrdinalIgnoreCase)))
            {
                target = null;
                return false;
            }
            target = path;
            return true;
        }
        finally { Marshal.FreeCoTaskMem(pidl); }
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetHotkeyInvoker(IntPtr self, out ushort value);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetShowCommandInvoker(IntPtr self, out int value);

    internal readonly record struct RebaseFields(string Target, string WorkingDirectory, string Icon, int IconIndex,
        string Arguments, string Description, ushort Hotkey, int ShowCommand, bool RunAsUser, bool HasExpandedIcon);

    private static bool TryReadRebaseFields(IntPtr link, out RebaseFields fields)
    {
        fields = default;
        Guid iid = s_iidIShellLinkDataList;
        if (ComVtable.QueryInterface(link, ref iid, out IntPtr list) < 0 || list == IntPtr.Zero) return false;
        const int capacity = 65537; // StringData can contain up to 65535 UTF-16 code units.
        IntPtr buffer = Marshal.AllocCoTaskMem(capacity * sizeof(char));
        try
        {
            string ReadString(int slot)
            {
                Marshal.WriteInt16(buffer, 0);
                Marshal.ThrowExceptionForHR(ComVtable.Slot<ShellLinkGetStringInvoker>(link, slot)(link, buffer, capacity));
                return Marshal.PtrToStringUni(buffer) ?? string.Empty;
            }
            if (ComVtable.Slot<ShellLinkDataListGetFlagsInvoker>(list, ShellLinkDataListGetFlagsSlot)(list, out uint flags) < 0 ||
                (flags & SldfHasDarwinId) != 0)
                return false;
            Marshal.WriteInt16(buffer, 0);
            if (ComVtable.Slot<ShellLinkGetPathInvoker>(link, ShellLinkGetPathSlot)(
                link, buffer, capacity, IntPtr.Zero, SlgpRawPath) < 0) return false;
            string target = Marshal.PtrToStringUni(buffer) ?? string.Empty;
            if (!TryReadTargetEvidence(link, out string? verified)) return false;
            if (verified is null)
            {
                if (target.Length == 0 || target.Length >= 258) return false;
            }
            else if (target.Length == 0)
            {
                target = verified;
            }
            else if (IsFilesystemLikePath(target) && !target.Contains('%'))
            {
                string full = NormalizeTargetEvidence(target);
                bool couldBePrefix = target.Length is 258 or 259 &&
                    verified.StartsWith(full, StringComparison.OrdinalIgnoreCase);
                if (!couldBePrefix && !string.Equals(full, verified, StringComparison.OrdinalIgnoreCase))
                    return false;
                target = verified;
            }

            Marshal.WriteInt16(buffer, 0);
            if (ComVtable.Slot<ShellLinkGetIconLocationInvoker>(link, ShellLinkGetIconLocationSlot)(
                    link, buffer, capacity, out int index) < 0 ||
                ComVtable.Slot<GetHotkeyInvoker>(link, 12)(link, out ushort hotkey) < 0 ||
                ComVtable.Slot<GetShowCommandInvoker>(link, 14)(link, out int show) < 0) return false;
            string? block = TryReadExpandedDataBlockString(list, ExpSzIconSig);
            string icon = block ?? Marshal.PtrToStringUni(buffer) ?? string.Empty;
            fields = new(target, ReadString(ShellLinkGetWorkingDirectorySlot), icon, index,
                ReadString(10), ReadString(6), hotkey, show, (flags & 0x2000) != 0, block is not null);
            return true;
        }
        finally { Marshal.FreeCoTaskMem(buffer); Marshal.Release(list); }
    }

    internal static bool CommitVerifiedRebase(string staged, string destination, RebaseFields expected) =>
        HasSafeStoredFields(staged) && VerifyStagedFields(staged, expected) && CommitRebasedShortcutFile(staged, destination);

    private static bool VerifyStagedFields(string tempPath, RebaseFields expected)
    {
        if (!TryLoadShellLink(tempPath, out var link, out var persist)) return false;
        try
        {
            if (!TryReadRebaseFields(link, out var read)) return false;
            return string.Equals(NormalizeTargetEvidence(read.Target), NormalizeTargetEvidence(expected.Target), StringComparison.OrdinalIgnoreCase) &&
                string.Equals(read.WorkingDirectory, expected.WorkingDirectory, StringComparison.OrdinalIgnoreCase) &&
                IconLocationMatches(read.Icon, expected.Icon) &&
                read.IconIndex == expected.IconIndex && read.Arguments == expected.Arguments &&
                read.Description == expected.Description && read.Hotkey == expected.Hotkey &&
                read.ShowCommand == expected.ShowCommand && read.RunAsUser == expected.RunAsUser;
        }
        finally { Marshal.Release(persist); Marshal.Release(link); }
    }

    private static bool IconLocationMatches(string stored, string expected)
    {
        if (string.Equals(stored, expected, StringComparison.OrdinalIgnoreCase)) return true;
        // IShellLink can store an absolute icon under the profile as %USERPROFILE%.
        // Preserve an explicitly authored variable and accept Shell substitution
        // only when it expands back to the exact absolute path we requested.
        return Path.IsPathFullyQualified(expected) && !expected.Contains('%') &&
            stored.Contains('%') && string.Equals(Environment.ExpandEnvironmentVariables(stored),
                expected, StringComparison.OrdinalIgnoreCase);
    }

    private static bool SetRebasedTarget(IntPtr link, string target, bool previousWasLong)
    {
        target = ShortcutShellPath.NormalizePrefix(target);
        if (target.Length < 258)
        {
            if (!InvokeSetString(link, ShellLinkSetPathSlot, target)) return false;
            if (previousWasLong) _ = TryStampLongTargetParsingPropertyOnLink(link, string.Empty);
            return true;
        }
        if (TryParseDisplayNameWithLongPathFallback(target, out IntPtr pidl))
        {
            try
            {
                if (ComVtable.Slot<ShellLinkSetIdListInvoker>(link, ShellLinkSetIdListSlot)(link, pidl) < 0)
                    return false;
            }
            finally { Marshal.FreeCoTaskMem(pidl); }
        }
        else if (!InvokeSetString(link, ShellLinkSetPathSlot, target)) return false;
        // Some Shell versions expose a computed, read-only property. The staged
        // readback below verifies the persisted PIDL/property against the requested target.
        _ = TryStampLongTargetParsingPropertyOnLink(link, target);
        return true;
    }

    [DllImport("shlwapi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int SHCreateStreamOnFileEx(string fileName, uint mode, uint attributes,
        [MarshalAs(UnmanagedType.Bool)] bool create, IntPtr template, out IntPtr stream);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int PersistStreamSaveInvoker(IntPtr self, IntPtr stream, int clearDirty);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int StreamCommitInvoker(IntPtr self, uint flags);

    private static int SaveLink(IntPtr link, IntPtr persistFile, string path, bool remember)
    {
        if (path.Length < 260 && !path.StartsWith(@"\\?\", StringComparison.Ordinal))
            return ComVtable.Slot<PersistFileSaveInvoker>(persistFile, PersistFileSaveSlot)(persistFile, path, remember);

        // IPersistFile.Save can return S_OK after writing to a truncated filename.
        // Serialize to a stream opened at the exact destination instead.
        if (!remember) return WriteLinkStream(link, path);
        string staged = Path.Combine(Path.GetDirectoryName(path)!, $"{Guid.NewGuid():N}.deskbox-tmp");
        try
        {
            int saved = WriteLinkStream(link, staged);
            if (saved < 0) return saved;
            File.Move(staged, path, overwrite: true);
            return 0;
        }
        finally { TryDeleteTempFile(staged); }
    }

    private static int WriteLinkStream(IntPtr link, string path)
    {
        Guid iid = new("00000109-0000-0000-C000-000000000046"); // IPersistStream
        int hr = ComVtable.QueryInterface(link, ref iid, out var persist);
        if (hr < 0) return hr;
        try
        {
            const uint writeExclusive = 0x11;
            hr = SHCreateStreamOnFileEx(StorageMigrationNativeMethods.Extended(path), writeExclusive,
                0x80, true, IntPtr.Zero, out var stream);
            if (hr < 0) return hr;
            try
            {
                hr = ComVtable.Slot<PersistStreamSaveInvoker>(persist, 6)(persist, stream, 0);
                return hr < 0 ? hr : ComVtable.Slot<StreamCommitInvoker>(stream, 8)(stream, 0);
            }
            finally { Marshal.Release(stream); }
        }
        finally { Marshal.Release(persist); }
    }

    // Check the persisted length before asking Shell to interpret StringData. COM getters
    // can report success even when the original working directory exceeded their capacity.
    private static bool HasSafeStoredFields(string path) =>
        TryReadStoredFields(path, forLaunch: false, out _, out _);

    // Do not rely on cached path hints or MAX_PATH-sized COM string getters
    // when executing a link. Check its filesystem PIDL and read StringData
    // from the same, read-locked link, including the full working directory.
    internal static bool TryReadLongExecutableLink(
        string path, string expectedTarget, out string directory, out string arguments, out int showCommand)
    {
        directory = arguments = string.Empty;
        showCommand = 0;
        using var scope = CoInitializeScope.Enter();
        if (!TryLoadShellLink(path, out var link, out var persist))
        {
            return false;
        }

        try
        {
            return TryReadTargetEvidence(link, out var target, requireFileSystemPidl: true) &&
                   string.Equals(target, expectedTarget, StringComparison.Ordinal) &&
                   ComVtable.Slot<GetShowCommandInvoker>(link, 14)(link, out showCommand) >= 0 &&
                   showCommand is 1 or 3 or 7 &&
                   TryReadStoredFields(path, forLaunch: true, out directory, out arguments);
        }
        finally
        {
            Marshal.Release(persist);
            Marshal.Release(link);
        }
    }

    private static bool TryReadStoredFields(string path, bool forLaunch, out string directory, out string arguments)
    {
        directory = arguments = string.Empty;
        try
        {
            using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new BinaryReader(stream);
            Span<byte> clsid = stackalloc byte[16];
            if (stream.Length < 76 || reader.ReadUInt32() != 76 || stream.Read(clsid) != clsid.Length || new Guid(clsid) != s_clsidShellLink)
                return false;
            uint flags = reader.ReadUInt32();
            // ANSI strings are code-page dependent. Preserve Shell handling
            // for environment targets, RunAs, installers and compatibility flags.
            const uint hasExpandedTarget = 0x200;
            const uint runInSeparateVm = 0x400;
            const uint runAsUser = 0x2000;
            const uint forceUncName = 0x10000;
            const uint runWithShimLayer = 0x20000;
            const uint preferEnvironmentPath = 0x2000000;
            const uint shellOnly = SldfHasDarwinId | hasExpandedTarget | runInSeparateVm |
                runAsUser | forceUncName | runWithShimLayer | preferEnvironmentPath;
            if (forLaunch && ((flags & shellOnly) != 0 || (flags & 0x80) == 0))
            {
                return false;
            }
            stream.Position = 76;
            if ((flags & 1) != 0) stream.Seek(reader.ReadUInt16(), SeekOrigin.Current); // LinkTargetIDList
            if ((flags & 2) != 0)
            {
                long start = stream.Position;
                uint size = reader.ReadUInt32();
                if (size < 0x1C || size > stream.Length - start) return false;
                stream.Position = start + size;
            }
            int unit = (flags & 0x80) != 0 ? 2 : 1;
            // NAME_STRING through ICON_LOCATION, in their on-disk order.
            for (uint bit = 4; bit <= 0x40; bit <<= 1)
            {
                if ((flags & bit) == 0) continue;
                int count = reader.ReadUInt16();
                if ((!forLaunch && bit == 0x10 && count >= 260) || count * unit > stream.Length - stream.Position)
                    return false;
                if (forLaunch && bit is 0x10 or 0x20)
                {
                    byte[] bytes = reader.ReadBytes(count * unit);
                    if (bytes.Length != count * unit) return false;
                    string value = new(MemoryMarshal.Cast<byte, char>(bytes));
                    if (value.Contains('\0')) return false;
                    if (bit == 0x10) directory = value;
                    else arguments = value;
                }
                else
                {
                    stream.Seek(count * unit, SeekOrigin.Current);
                }
            }
            return stream.Position <= stream.Length;
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    private static bool CommitRebasedShortcutFile(string tempPath, string shortcutPath)
    {
        const int maxAttempts = 4;
        for (int attempt = 1; attempt <= maxAttempts; attempt++)
        {
            try
            {
                File.Replace(tempPath, shortcutPath, destinationBackupFileName: null, ignoreMetadataErrors: true);
                return true;
            }
            catch (Exception ex) when (
                ex is PlatformNotSupportedException ||
                (ex is IOException ioEx && attempt == maxAttempts && !IsTransientReplaceSharingViolation(ioEx)))
            {
                break;
            }
            catch (IOException ex) when (attempt < maxAttempts && IsTransientReplaceSharingViolation(ex))
            {
                Thread.Sleep(15 * attempt);
            }
            catch (IOException)
            {
                break;
            }
        }

        // Fallback for filesystems that do not support ReplaceFileW (such as
        // FAT32/exFAT): stage a durable backup before overwriting shortcutPath.
        string rawBackupPath = $"{shortcutPath}.{Guid.NewGuid():N}.deskbox-bak";
        string backupPath = rawBackupPath.Length >= 248
            ? StorageMigrationNativeMethods.Extended(rawBackupPath)
            : rawBackupPath;
        try
        {
            if (File.Exists(shortcutPath))
            {
                File.Copy(shortcutPath, backupPath, overwrite: true);
            }

            File.Move(tempPath, shortcutPath, overwrite: true);
            return true;
        }
        catch
        {
            try
            {
                if (!File.Exists(shortcutPath) && File.Exists(backupPath))
                {
                    File.Move(backupPath, shortcutPath, overwrite: true);
                }
            }
            catch
            {
            }

            return false;
        }
        finally
        {
            if (File.Exists(shortcutPath))
            {
                TryDeleteTempFile(backupPath);
            }
        }
    }

    private static bool IsTransientReplaceSharingViolation(IOException exception)
    {
        int code = exception.HResult & 0xFFFF;
        return code is 32 or 33 or 1175 or 1176;
    }

    internal static void CleanupStagedShortcutTempFiles(string shortcutPath)
    {
        try
        {
            string? parent = Path.GetDirectoryName(shortcutPath);
            string fileName = Path.GetFileName(shortcutPath);
            if (string.IsNullOrWhiteSpace(parent) ||
                string.IsNullOrWhiteSpace(fileName) ||
                !Directory.Exists(parent))
            {
                return;
            }

            // If an interrupted non-NTFS fallback left only .deskbox-bak while
            // shortcutPath vanished before File.Move finished, rescue it first.
            if (!File.Exists(shortcutPath))
            {
                string? backup = Directory.EnumerateFiles(parent, $"{fileName}.*.deskbox-bak")
                    .FirstOrDefault();
                if (!string.IsNullOrWhiteSpace(backup))
                {
                    File.Move(backup, shortcutPath, overwrite: false);
                }
            }

            if (!File.Exists(shortcutPath))
            {
                return;
            }

            foreach (string pattern in new[] { $"{fileName}.*.deskbox-tmp", $"{fileName}.*.deskbox-bak" })
            {
                foreach (string candidate in Directory.EnumerateFiles(parent, pattern))
                {
                    TryDeleteTempFile(candidate);
                }
            }
        }
        catch
        {
        }
    }

    private static void TryDeleteTempFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
        }
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int PropertyStoreSetValueInvoker(
        IntPtr self,
        ref PropertyKey key,
        ref PropVariant value);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int PropertyStoreCommitInvoker(IntPtr self);

    internal static bool TryStampLongTargetParsingPropertyOnLink(
        IntPtr shellLinkPtr,
        string normalizedTargetPath)
    {
        if (shellLinkPtr == IntPtr.Zero)
        {
            return false;
        }

        IntPtr propStore = IntPtr.Zero;
        IntPtr targetValuePtr = IntPtr.Zero;
        try
        {
            Guid propStoreIid = s_iidIPropertyStore;
            if (ComVtable.QueryInterface(shellLinkPtr, ref propStoreIid, out propStore) < 0 ||
                propStore == IntPtr.Zero)
            {
                return false;
            }

            PropertyKey key = new()
            {
                FmtId = s_fmtidLinkTargetParsingPath,
                Pid = 2
            };
            targetValuePtr = normalizedTargetPath.Length == 0 ? IntPtr.Zero : Marshal.StringToCoTaskMemUni(normalizedTargetPath);
            PropVariant pv = new()
            {
                Vt = targetValuePtr == IntPtr.Zero ? (ushort)0 : VtLpwstr,
                PointerValue = targetValuePtr
            };
            int setHr = ComVtable.Slot<PropertyStoreSetValueInvoker>(
                propStore,
                PropertyStoreSetValueSlot)(propStore, ref key, ref pv);
            if (setHr < 0)
            {
                return false;
            }

            int commitHr = ComVtable.Slot<PropertyStoreCommitInvoker>(
                propStore,
                PropertyStoreCommitSlot)(propStore);
            return commitHr >= 0;
        }
        catch
        {
            return false;
        }
        finally
        {
            if (targetValuePtr != IntPtr.Zero)
            {
                Marshal.FreeCoTaskMem(targetValuePtr);
            }

            if (propStore != IntPtr.Zero)
            {
                _ = Marshal.Release(propStore);
            }
        }
    }

    private static bool TryLoadShellLink(
        string shortcutPath,
        out IntPtr link,
        out IntPtr persistFile)
    {
        link = IntPtr.Zero;
        persistFile = IntPtr.Zero;
        Guid clsid = s_clsidShellLink;
        Guid linkIid = s_iidIShellLinkW;
        if (!ComVtable.TryCreateInProcessInstance(
                ref clsid,
                ref linkIid,
                out link))
        {
            return false;
        }

        Guid persistIid = s_iidIPersistFile;
        if (ComVtable.QueryInterface(link, ref persistIid, out persistFile) < 0 ||
            persistFile == IntPtr.Zero)
        {
            _ = Marshal.Release(link);
            link = IntPtr.Zero;
            return false;
        }

        int loadResult = ComVtable.Slot<PersistFileLoadInvoker>(
            persistFile,
            PersistFileLoadSlot)(persistFile, ResolveLoadableShortcutPath(shortcutPath), StgmRead);
        if (loadResult < 0)
        {
            _ = Marshal.Release(persistFile);
            _ = Marshal.Release(link);
            persistFile = IntPtr.Zero;
            link = IntPtr.Zero;
            return false;
        }

        return true;
    }

    private static bool InvokeSetString(IntPtr link, int slot, string value)
    {
        IntPtr valuePtr = Marshal.StringToCoTaskMemUni(value);
        try
        {
            return ComVtable.Slot<ShellLinkSetStringInvoker>(link, slot)(
                link,
                valuePtr) >= 0;
        }
        finally
        {
            Marshal.FreeCoTaskMem(valuePtr);
        }
    }

    private static string? TryReadExpandedDataBlockString(IntPtr dataList, uint signature)
    {
        IntPtr block = IntPtr.Zero;
        try
        {
            int hr = ComVtable.Slot<ShellLinkDataListCopyDataBlockInvoker>(
                dataList,
                ShellLinkDataListCopyDataBlockSlot)(dataList, signature, out block);
            if (hr < 0 || block == IntPtr.Zero)
            {
                return null;
            }

            int cbSize = Marshal.ReadInt32(block, 0);
            // EXP_SZ_LINK layout: DWORD cbSize (4) + DWORD dwSignature (4) +
            // CHAR szTarget[260] (260) + WCHAR swzTarget[260] (520) = 788 bytes.
            const int wideTargetOffset = 268;
            if (cbSize < wideTargetOffset + sizeof(char))
            {
                return null;
            }

            int maxChars = Math.Min(260, (cbSize - wideTargetOffset) / sizeof(char));
            string? text = Marshal.PtrToStringUni(block + wideTargetOffset, maxChars);
            if (text is null)
            {
                return null;
            }

            int terminator = text.IndexOf('\0');
            if (terminator >= 0)
            {
                text = text[..terminator];
            }

            return string.IsNullOrWhiteSpace(text) ? null : ShortcutShellPath.Unquote(text);
        }
        catch
        {
            return null;
        }
        finally
        {
            if (block != IntPtr.Zero)
            {
                _ = LocalFree(block);
            }
        }
    }

    private static bool TryMeasureValidatedPidlByteLength(
        IntPtr pidl,
        out int totalByteCount)
    {
        totalByteCount = 0;
        if (pidl == IntPtr.Zero)
        {
            return false;
        }

        int offset = 0;
        while (offset + 2 <= MaxValidatedPidlBytes)
        {
            ushort cb = (ushort)Marshal.ReadInt16(pidl, offset);
            if (cb == 0)
            {
                if (offset == 0)
                {
                    return false;
                }

                totalByteCount = offset + 2;
                return true;
            }

            if (cb < 2 || offset + cb + 2 > MaxValidatedPidlBytes)
            {
                return false;
            }

            offset += cb;
        }

        return false;
    }

    private static string? ComputeRebasedLinkField(
        string? rawFieldValue,
        string? originalShortcutDirectory,
        bool shortcutDirectoryChanged,
        (string OldPath, string NewPath)[] normalizedEntries)
    {
        if (string.IsNullOrWhiteSpace(rawFieldValue))
        {
            return null;
        }

        string trimmed = ShortcutShellPath.Unquote(rawFieldValue);
        if (string.IsNullOrWhiteSpace(trimmed) ||
            trimmed.StartsWith("::", StringComparison.Ordinal) ||
            trimmed.StartsWith("shell:", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        bool hasEnvVars = trimmed.Contains('%');
        string candidate = hasEnvVars
            ? ShortcutShellPath.Unquote(Environment.ExpandEnvironmentVariables(trimmed))
            : trimmed;
        if (string.IsNullOrWhiteSpace(candidate))
        {
            return null;
        }

        if (!Path.IsPathRooted(candidate))
        {
            if (string.IsNullOrWhiteSpace(originalShortcutDirectory))
            {
                return null;
            }

            string resolvedFromOldShortcutDir;
            try
            {
                resolvedFromOldShortcutDir = Path.GetFullPath(
                    Path.Combine(originalShortcutDirectory, candidate));
            }
            catch
            {
                return null;
            }

            if (TryMapMovedPath(
                    resolvedFromOldShortcutDir,
                    normalizedEntries,
                    out string? mappedRelative))
            {
                return mappedRelative;
            }

            if (shortcutDirectoryChanged &&
                (File.Exists(resolvedFromOldShortcutDir) ||
                 Directory.Exists(resolvedFromOldShortcutDir)))
            {
                return resolvedFromOldShortcutDir;
            }

            return null;
        }

        string normalizedCandidate = NormalizeComparablePath(candidate);
        if (TryMapMovedPath(
                normalizedCandidate,
                normalizedEntries,
                out string? mappedRooted) &&
            !PathsEqual(normalizedCandidate, mappedRooted))
        {
            return mappedRooted;
        }

        return null;
    }

    private static bool TryMapMovedPath(
        string candidatePath,
        (string OldPath, string NewPath)[] normalizedEntries,
        out string mappedPath)
    {
        foreach ((string oldPath, string newPath) in normalizedEntries)
        {
            if (string.Equals(candidatePath, oldPath, StringComparison.OrdinalIgnoreCase))
            {
                mappedPath = newPath;
                return true;
            }

            string oldPrefix = oldPath.EndsWith(Path.DirectorySeparatorChar)
                ? oldPath
                : oldPath + Path.DirectorySeparatorChar;
            if (candidatePath.StartsWith(oldPrefix, StringComparison.OrdinalIgnoreCase))
            {
                string suffix = candidatePath[oldPrefix.Length..];
                mappedPath = newPath.EndsWith(Path.DirectorySeparatorChar)
                    ? newPath + suffix
                    : newPath + Path.DirectorySeparatorChar + suffix;
                return true;
            }
        }

        mappedPath = string.Empty;
        return false;
    }

    private static bool IsFilesystemLikePath(string path)
    {
        return (path.Length >= 3 &&
                char.IsLetter(path[0]) &&
                path[1] == ':' &&
                (path[2] == '\\' || path[2] == '/')) ||
               path.StartsWith(@"\\", StringComparison.Ordinal);
    }

    private static string? SafeGetDirectoryName(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        try
        {
            return Path.GetDirectoryName(Path.GetFullPath(path));
        }
        catch
        {
            return Path.GetDirectoryName(path);
        }
    }

    private static string NormalizeComparablePath(string path)
    {
        string full;
        try
        {
            full = ShortcutShellPath.NormalizePrefix(Path.GetFullPath(path));
        }
        catch
        {
            full = ShortcutShellPath.Unquote(path).Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar);
        }

        string? root = Path.GetPathRoot(full);
        if (!string.IsNullOrEmpty(root) &&
            string.Equals(full, root, StringComparison.OrdinalIgnoreCase))
        {
            return full;
        }

        return full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }

    internal static string NormalizeWorkingDirectoryForShortcut(string workingDirectory)
    {
        if (string.IsNullOrWhiteSpace(workingDirectory))
        {
            return string.Empty;
        }

        string normalized = ShortcutShellPath.Unquote(workingDirectory);
        if (normalized.Length < 260)
        {
            return normalized;
        }

        normalized = ShortcutShellPath.NormalizePrefix(normalized);
        if (normalized.Length < 260) return normalized;

        return TryGetShortShellPath(normalized);
    }

    internal static string TryGetShortShellPath(string normalized)
    {
        string extended = StorageMigrationNativeMethods.Extended(normalized);
        char[] buffer = new char[1024];
        uint written = GetShortPathNameW(extended, buffer, (uint)buffer.Length);
        if (written > 0 && written < buffer.Length)
        {
            string shortPath = ShortcutShellPath.NormalizePrefix(new string(buffer, 0, (int)written));
            if (shortPath.Length < 260)
            {
                return shortPath;
            }
        }

        return string.Empty;
    }

    internal static bool TryParseDisplayNameWithLongPathFallback(
        string targetPath,
        out IntPtr pidl)
    {
        pidl = IntPtr.Zero;
        if (string.IsNullOrWhiteSpace(targetPath))
        {
            return false;
        }

        targetPath = ShortcutShellPath.NormalizePrefix(targetPath);
        int hr = Shell32NativeMethods.SHParseDisplayName(
            targetPath,
            IntPtr.Zero,
            out pidl,
            0,
            out _);
        if (hr >= 0 && pidl != IntPtr.Zero)
        {
            return true;
        }

        if (pidl != IntPtr.Zero)
        {
            Marshal.FreeCoTaskMem(pidl);
            pidl = IntPtr.Zero;
        }

        if (!targetPath.StartsWith(@"\\?\", StringComparison.Ordinal) &&
            targetPath.Length >= 248)
        {
            hr = Shell32NativeMethods.SHParseDisplayName(
                StorageMigrationNativeMethods.Extended(targetPath),
                IntPtr.Zero,
                out pidl,
                0,
                out _);
            if (hr >= 0 && pidl != IntPtr.Zero)
            {
                return true;
            }

            if (pidl != IntPtr.Zero)
            {
                Marshal.FreeCoTaskMem(pidl);
                pidl = IntPtr.Zero;
            }
        }

        return false;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetShortPathNameW(
        string lpszLongPath,
        [Out] char[] lpszShortPath,
        uint cchBuffer);

    private static bool PathsEqual(string left, string right) =>
        string.Equals(
            NormalizeComparablePath(left),
            NormalizeComparablePath(right),
            StringComparison.OrdinalIgnoreCase);
}
