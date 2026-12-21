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
        out int tokenIsElevated,
        int tokenInformationLength,
        out int returnLength);

    [DllImport("user32.dll")]
    private static extern IntPtr GetShellWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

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
    public static bool? IsShellWindowElevated() => ProbeShell(out _);

    private static bool? ProbeShell(out int error)
    {
        error = 0;
        IntPtr shellWindow = GetShellWindow();
        if (shellWindow == IntPtr.Zero)
            return null;

        _ = GetWindowThreadProcessId(shellWindow, out uint explorerProcessId);
        if (explorerProcessId == 0)
            return null;

        IntPtr process = OpenProcess(ProcessQueryLimitedInformation, false, explorerProcessId);
        if (process == IntPtr.Zero)
        {
            error = Marshal.GetLastWin32Error();
            return null;
        }

        try { return ReadProcessElevation(process, out error); }
        finally { CloseHandle(process); }
    }

    internal static bool? ReadProcessElevation(IntPtr process, out int error)
    {
        error = 0;
        if (!OpenProcessToken(process, TokenQuery, out IntPtr token))
        {
            error = Marshal.GetLastWin32Error();
            return null;
        }

        try
        {
            // TOKEN_ELEVATION is one DWORD. A sizing call can fail with
            // ERROR_BAD_LENGTH (24), even when the token is readable (#1979).
            if (!GetTokenInformation(token, 20 /* TokenElevation */, out int elevated,
                    sizeof(int), out int written))
            {
                error = Marshal.GetLastWin32Error();
                return null;
            }

            if (written == sizeof(int)) return elevated != 0;
            error = 24;
            return null;
        }
        finally { CloseHandle(token); }
    }

    // During logon Explorer's process may exist before its desktop HWND.
    // Retry only read-only probes, never replay a dispatched launch.
    internal static bool CanRelaunchThroughDesktop(bool waitForShell, Action<string> log)
    {
        int attempts = waitForShell ? 7 : 1;
        for (int i = 0; i < attempts; i++)
        {
            if (i != 0) Thread.Sleep(200);
            bool? elevated = ProbeShell(out int error);
            if (elevated.HasValue || i == attempts - 1)
            {
                log($"[Elevation] Desktop probe attempts={i + 1} shellElevated={elevated?.ToString() ?? "unknown"} win32={error}");
                return elevated == false;
            }
        }

        return false;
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
