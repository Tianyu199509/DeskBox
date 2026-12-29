using System.Buffers.Binary;
using System.Runtime.InteropServices;
using DeskBox.Helpers;

namespace DeskBox.Platform;

/// <summary>Reads a packaged target from a stored Shell link PIDL, without resolving the link.</summary>
internal static partial class PackagedShortcutIdentity
{
    private static readonly Guid AppsFolder = new("4234D49B-0245-4DF3-B780-3893943456E1");
    private static readonly BoundedStaOperationRunner s_reader = new(
        maxConcurrency: 2, maxQueued: 16, queueTimeout: TimeSpan.FromSeconds(1),
        threadName: "DeskBox Packaged Shortcut");

    /// <summary>For background callers. The caller must still verify the installed app via AppInfo.</summary>
    internal static async Task<string?> TryGetAppUserModelIdAsync(string shortcutPath) =>
        (await ReadAsync(shortcutPath).ConfigureAwait(false)).AppId;

    // A failed PIDL read must not turn a generic Shell frame into a success.
    internal readonly record struct Lookup(bool Completed, string? AppId);

    internal static async Task<Lookup> ReadAsync(string shortcutPath)
    {
        if (string.IsNullOrWhiteSpace(shortcutPath) ||
            !shortcutPath.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase))
        {
            return new(true, null);
        }

        try
        {
            // The caller may be MTA. Keep both Shell calls on the same COM-initialized STA.
            var result = await s_reader.RunAsync(() => ReadOnSta(shortcutPath), CancellationToken.None)
                .WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            // Queue saturation is not evidence that a link has no package identity.
            return result.Started ? result.Value : default;
        }
        catch (Exception ex) when (ex is COMException or TimeoutException)
        {
            return default;
        }
    }

    private static unsafe Lookup ReadOnSta(string shortcutPath)
    {
        if (DriveMediaInterop.HasUnhydratedCloudAttributesOnDisk(shortcutPath)) return default;
        if (!ShellLinkVtableInterop.TryReadRawPidlBytes(shortcutPath, out byte[] pidl))
            return default;
        if (!IsDirectAppsFolderChild(pidl)) return new(true, null);

        // Name lookup can bind namespace extensions. Pass only the exact bytes checked above,
        // never reopen the link or use its own (self-declared) System.AppUserModel.ID.
        const uint SigdnDesktopAbsoluteParsing = 0x80028000;
        nint name = 0;
        try
        {
            fixed (byte* target = pidl)
            {
                if (OleDropTargetNativeMethods.SHGetNameFromIDList(
                        (nint)target, SigdnDesktopAbsoluteParsing, out name) < 0 || name == 0)
                {
                    return default;
                }
            }

            // Windows also returns bare AUMIDs for AppsFolder children, even with desktop-absolute
            // parsing. Desktop applications in the same folder can have arbitrary non-package IDs.
            return new(true, AppsFolderInterop.TryNormalizePackagedApplicationId(Marshal.PtrToStringUni(name), out string id) &&
                   VerifyApplicationUserModelId(id) == 0 ? id : null);
        }
        finally
        {
            Marshal.FreeCoTaskMem(name);
        }
    }

    private static bool IsDirectAppsFolderChild(ReadOnlySpan<byte> pidl)
    {
        // TryReadRawPidlBytes already validated the SHITEMID boundaries and final USHORT zero.
        const int rootSize = 20;
        if (pidl.Length < rootSize + 10 + sizeof(ushort) ||
            BinaryPrimitives.ReadUInt16LittleEndian(pidl) != rootSize || pidl[2] != 0x1F ||
            new Guid(pidl.Slice(4, 16)) != AppsFolder)
        {
            return false;
        }

        ReadOnlySpan<byte> child = pidl[rootSize..^2];
        return BinaryPrimitives.ReadUInt16LittleEndian(child) == child.Length &&
               child.Slice(6, 4).SequenceEqual("APPS"u8);
    }

    [LibraryImport("api-ms-win-appmodel-runtime-l1-1-1.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int VerifyApplicationUserModelId(string applicationUserModelId);
}
