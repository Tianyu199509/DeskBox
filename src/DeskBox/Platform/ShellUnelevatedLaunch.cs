// Shared source file: compiled into DeskBox AND DeskBox.Updater (linked in
// DeskBox.Updater.csproj). Keep it self-contained — BCL and P/Invoke only,
// no app-project types. The updater compiles this source under the
// DeskBox.UpdaterPlatform namespace so test code that references both
// assemblies never sees two internals-visible copies of the same full type
// name (CS0433).

using System.Runtime.InteropServices;
using System.Security.Principal;

#if DESKBOX_UPDATER
namespace DeskBox.UpdaterPlatform;
#else
namespace DeskBox.Platform;
#endif

/// <summary>
/// Read-only elevation and shell-integrity probes shared by DeskBox and
/// DeskBox.Updater. Unelevated launches themselves are delegated to Explorer's
/// <c>IShellDispatch2::ShellExecute</c> COM automation in
/// <see cref="PackagedUnelevatedRelaunch"/> without parent-process handle
/// parenting or cross-process security descriptor mutation.
/// </summary>
internal static class ShellUnelevatedLaunch
{
    private const uint ProcessQueryLimitedInformation = 0x1000;
    private const uint TokenQuery = 0x0008;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(
        uint desiredAccess,
        [MarshalAs(UnmanagedType.Bool)] bool inheritHandle,
        uint processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenProcessToken(
        IntPtr processHandle,
        uint desiredAccess,
        out IntPtr tokenHandle);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetTokenInformation(
        IntPtr tokenHandle,
        int tokenInformationClass,
        IntPtr tokenInformation,
        int tokenInformationLength,
        out int returnLength);

    [DllImport("user32.dll")]
    private static extern IntPtr GetShellWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

    [StructLayout(LayoutKind.Sequential)]
    private struct TokenElevation
    {
        public int TokenIsElevated;
    }

    public static bool IsCurrentProcessElevated()
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Elevation of the shell (Explorer) process, or null when the shell
    /// cannot be probed (mid-restart, or no shell window exists). Callers
    /// pick their own conservative fallback for the null case.
    /// </summary>
    public static bool? IsShellWindowElevated()
    {
        IntPtr shellWindow = GetShellWindow();
        if (shellWindow == IntPtr.Zero)
        {
            return null;
        }

        _ = GetWindowThreadProcessId(shellWindow, out uint explorerProcessId);
        if (explorerProcessId == 0)
        {
            return null;
        }

        IntPtr processHandle = OpenProcess(
            ProcessQueryLimitedInformation,
            false,
            explorerProcessId);
        if (processHandle == IntPtr.Zero)
        {
            return null;
        }

        try
        {
            if (!OpenProcessToken(processHandle, TokenQuery, out IntPtr tokenHandle))
            {
                return null;
            }

            try
            {
                if (!GetTokenInformation(
                        tokenHandle,
                        20 /* TokenElevation */,
                        IntPtr.Zero,
                        0,
                        out int length) &&
                    Marshal.GetLastWin32Error() != 122 /* ERROR_INSUFFICIENT_BUFFER */)
                {
                    return null;
                }

                IntPtr buffer = Marshal.AllocHGlobal(Math.Max(length, sizeof(int)));
                try
                {
                    if (!GetTokenInformation(tokenHandle, 20, buffer, length, out _))
                    {
                        return null;
                    }

                    return Marshal.PtrToStructure<TokenElevation>(buffer).TokenIsElevated != 0;
                }
                finally
                {
                    Marshal.FreeHGlobal(buffer);
                }
            }
            finally
            {
                CloseHandle(tokenHandle);
            }
        }
        finally
        {
            CloseHandle(processHandle);
        }
    }

    /// <summary>
    /// The restart-level guard shared by the updater: hand the app to the
    /// shell's level only when the caller is elevated AND the shell really
    /// offers a standard-user context. On a fully elevated desktop (company
    /// policy) this returns false so the restart keeps inheriting — matching
    /// the shell is what keeps tray creation and drag/drop working there;
    /// forcing Medium would manufacture the ShellAboveApp breakage. A failed
    /// shell probe also returns false: the historical inherit-restart is the
    /// safe fallback, and the app-side launch gate still offers its one-click
    /// fix if the restart lands elevated.
    /// </summary>
    public static bool ShouldRestartAtShellIntegrity() =>
        DecideRestartAtShellIntegrity(IsCurrentProcessElevated(), IsShellWindowElevated());

    /// <summary>
    /// Pure form of the restart guard, so the safety property itself stays
    /// pinned by contract tests: the hand-down engages only for an elevated
    /// caller probing a genuinely unelevated shell.
    /// </summary>
    internal static bool DecideRestartAtShellIntegrity(bool callerElevated, bool? shellElevated) =>
        callerElevated && shellElevated == false;
}
