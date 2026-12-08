using System.IO;
using System.Runtime.InteropServices;
using DeskBox.Helpers;
using DeskBox.Services;
using Microsoft.Win32.SafeHandles;

namespace DeskBox.Platform;

internal enum ShellFullscreenActivity
{
    None,
    Busy,
    ExclusiveOrPresentation
}

public static partial class Win32Helper
{
    public static bool IsExclusiveFullscreenOrPresentationActive() =>
        GetFullscreenActivity() == ShellFullscreenActivity.ExclusiveOrPresentation;

    internal static ShellFullscreenActivity ClassifyFullscreenActivity(int state) => state switch
    {
        QueryUserNotificationStateBusy => ShellFullscreenActivity.Busy,
        QueryUserNotificationStateRunningD3dFullScreen or QueryUserNotificationStatePresentationMode =>
            ShellFullscreenActivity.ExclusiveOrPresentation,
        _ => ShellFullscreenActivity.None
    };

    internal static string ResolveEffectiveOpenTargetAndDirectory(
        string path,
        out string directory,
        bool? isPackagedOverride = null)
    {
        string effectivePath = path;
        bool isPackaged = isPackagedOverride ?? DeskBox.Services.AppDistributionService.Current.IsPackaged;
        if (isPackaged &&
            !string.IsNullOrWhiteSpace(path) &&
            ShortcutTargetProbe.Classify(path) == ShortcutTargetKind.LocalFileSystem)
        {
            string unvirtualized = DeskBox.Services.DragDrop.StoreVirtualizedPathPolicy.ResolveOutboundShellSourcePath(
                path,
                isPackagedOverride: true);
            if (!string.IsNullOrWhiteSpace(unvirtualized) &&
                (File.Exists(unvirtualized) || Directory.Exists(unvirtualized)))
            {
                effectivePath = unvirtualized;
            }
        }

        directory = ResolveShellLaunchDirectory(effectivePath);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            if (isPackaged)
            {
                string unvirtualizedDir = DeskBox.Services.DragDrop.StoreVirtualizedPathPolicy.ResolveOutboundShellSourcePath(
                    directory,
                    isPackagedOverride: true);
                if (!string.IsNullOrWhiteSpace(unvirtualizedDir) && Directory.Exists(unvirtualizedDir))
                {
                    directory = unvirtualizedDir;
                }
            }

            if (!Directory.Exists(directory))
            {
                directory = string.Empty;
            }
        }

        return effectivePath;
    }

    internal static string ResolveEffectiveLocalLaunchPaths(
        string path,
        string? workingDirectory,
        out string? effectiveWorkingDirectory,
        bool? isPackagedOverride = null)
    {
        bool isPackaged = isPackagedOverride ?? DeskBox.Services.AppDistributionService.Current.IsPackaged;
        string effectivePath = path;
        if (isPackaged &&
            !string.IsNullOrWhiteSpace(path) &&
            ShortcutTargetProbe.Classify(path) == ShortcutTargetKind.LocalFileSystem)
        {
            string unvirtualized = DeskBox.Services.DragDrop.StoreVirtualizedPathPolicy.ResolveOutboundShellSourcePath(
                path,
                isPackagedOverride: true);
            if (!string.IsNullOrWhiteSpace(unvirtualized) &&
                (File.Exists(unvirtualized) || Directory.Exists(unvirtualized)))
            {
                effectivePath = unvirtualized;
            }
        }

        string? trimmedDir = workingDirectory?.Trim().Trim('"');
        if (!string.IsNullOrWhiteSpace(trimmedDir))
        {
            if (isPackaged)
            {
                string unvirtualizedDir = DeskBox.Services.DragDrop.StoreVirtualizedPathPolicy.ResolveOutboundShellSourcePath(
                    trimmedDir,
                    isPackagedOverride: true);
                if (!string.IsNullOrWhiteSpace(unvirtualizedDir) && Directory.Exists(unvirtualizedDir))
                {
                    trimmedDir = unvirtualizedDir;
                }
            }

            effectiveWorkingDirectory = Directory.Exists(trimmedDir) ? trimmedDir : null;
        }
        else
        {
            effectiveWorkingDirectory = null;
        }

        return effectivePath;
    }

    private static int? s_cachedCurrentProcessIntegrityRid;

    /// <summary>
    /// True when the active foreground window belongs to a process at a higher
    /// mandatory integrity level (or protected/inaccessible token) than DeskBox,
    /// where UIPI legitimately blocks low-level hooks and SendInput canaries.
    /// </summary>
    public static bool IsForegroundHigherIntegrityThanCurrentProcess()
    {
        try
        {
            IntPtr foreground = GetForegroundWindow();
            if (foreground == IntPtr.Zero)
            {
                return false;
            }

            _ = DragDropPermissionNativeMethods.GetWindowThreadProcessId(foreground, out uint pid);
            if (pid == 0 || pid == (uint)Environment.ProcessId)
            {
                return false;
            }

            int selfRid = s_cachedCurrentProcessIntegrityRid ??=
                TryReadProcessIntegrityRid(DragDropPermissionNativeMethods.GetCurrentProcess(), out int currentRid, out _)
                    ? currentRid
                    : 0x2000; // SECURITY_MANDATORY_MEDIUM_RID

            const uint ProcessQueryLimitedInformation = 0x1000;
            IntPtr hProcess = DragDropPermissionNativeMethods.OpenProcess(
                ProcessQueryLimitedInformation,
                inheritHandle: false,
                pid);
            if (hProcess == IntPtr.Zero)
            {
                return Marshal.GetLastPInvokeError() == 5;
            }

            try
            {
                if (!TryReadProcessIntegrityRid(hProcess, out int targetRid, out int win32Error))
                {
                    return win32Error == 5;
                }

                return targetRid > selfRid;
            }
            finally
            {
                _ = DragDropPermissionNativeMethods.CloseHandle(hProcess);
            }
        }
        catch
        {
            return false;
        }
    }

    internal static bool TryReadProcessIntegrityRid(
        IntPtr processHandle,
        out int integrityRid,
        out int win32Error)
    {
        integrityRid = 0;
        win32Error = 0;
        const uint TokenQuery = 0x0008;
        if (!DragDropPermissionNativeMethods.OpenProcessToken(processHandle, TokenQuery, out IntPtr tokenHandle))
        {
            win32Error = Marshal.GetLastPInvokeError();
            return false;
        }

        try
        {
            _ = DragDropPermissionNativeMethods.GetTokenInformation(
                tokenHandle,
                DragDropPermissionNativeMethods.TokenInformationClass.TokenIntegrityLevel,
                IntPtr.Zero,
                0,
                out int length);
            if (length <= 0)
            {
                win32Error = Marshal.GetLastPInvokeError();
                return false;
            }

            IntPtr buffer = Marshal.AllocHGlobal(length);
            try
            {
                if (!DragDropPermissionNativeMethods.GetTokenInformation(
                        tokenHandle,
                        DragDropPermissionNativeMethods.TokenInformationClass.TokenIntegrityLevel,
                        buffer,
                        length,
                        out _))
                {
                    win32Error = Marshal.GetLastPInvokeError();
                    return false;
                }

                var label = Marshal.PtrToStructure<DragDropPermissionNativeMethods.TokenMandatoryLabel>(buffer);
                IntPtr subAuthorityCountPtr = DragDropPermissionNativeMethods.GetSidSubAuthorityCount(label.Label.Sid);
                if (subAuthorityCountPtr == IntPtr.Zero)
                {
                    return false;
                }

                byte count = Marshal.ReadByte(subAuthorityCountPtr);
                if (count == 0)
                {
                    return false;
                }

                IntPtr ridPtr = DragDropPermissionNativeMethods.GetSidSubAuthority(label.Label.Sid, (uint)(count - 1));
                integrityRid = Marshal.ReadInt32(ridPtr);
                return true;
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }
        finally
        {
            _ = DragDropPermissionNativeMethods.CloseHandle(tokenHandle);
        }
    }

    private static readonly Lazy<bool> s_isRedirectionTrustEnforced = new(ProbeCurrentProcessRedirectionTrustEnforced);

    internal static bool HasEnforceRedirectionTrustFlag(uint flags) => (flags & 0x1u) != 0;

    internal static bool IsCurrentProcessRedirectionTrustEnforced() => s_isRedirectionTrustEnforced.Value;

    private static unsafe bool ProbeCurrentProcessRedirectionTrustEnforced()
    {
        try
        {
            uint flags = 0;
            if (!Kernel32NativeMethods.GetProcessMitigationPolicy(
                    unchecked((nint)(-1)),
                    Kernel32NativeMethods.ProcessRedirectionTrustPolicyId,
                    &flags,
                    sizeof(uint)))
            {
                return false;
            }

            return HasEnforceRedirectionTrustFlag(flags);
        }
        catch
        {
            return false;
        }
    }
}
