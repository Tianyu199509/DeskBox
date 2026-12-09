using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace DeskBox.Platform;

internal readonly record struct UIAccessAuthenticodeStatus(
    bool IsTrustedOfficialBinary,
    int WinTrustStatus,
    string? SignerCommonName,
    string? RootThumbprintHex,
    string Reason);

internal static partial class UIAccessPlatformInterop
{
    internal const string ExpectedSignerCommonName = "Tianyu Zhu";
    internal const string ExpectedSignerCountry = "CN";
    internal const string CodeSigningEkuOid = "1.3.6.1.5.5.7.3.3";

    private const uint PipeAccessOutbound = 0x0000_0002;
    private const uint PipeAccessDuplex = 0x0000_0003;
    private const uint FileFlagFirstPipeInstance = 0x0008_0000;
    private const uint FileFlagOverlapped = 0x4000_0000;
    private const uint PipeModeByteRejectRemote = 0x0000_0008;

    private const uint SeeMaskNoCloseProcess = 0x0000_0040;
    private const uint SeeMaskNoAsync = 0x0000_0100;
    private const uint SeeMaskFlagNoUi = 0x0000_0400;
    private const int SwHide = 0;
    private const int ErrorElevationRequired = 740;

    [StructLayout(LayoutKind.Sequential)]
    private struct SecurityAttributes
    {
        public uint Length;
        public IntPtr SecurityDescriptor;
        public int InheritHandle;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ShellExecuteInfoW
    {
        public int Size;
        public uint Mask;
        public IntPtr Hwnd;
        public IntPtr Verb;
        public IntPtr File;
        public IntPtr Parameters;
        public IntPtr Directory;
        public int Show;
        public IntPtr InstApp;
        public IntPtr IdList;
        public IntPtr Class;
        public IntPtr KeyClass;
        public uint HotKey;
        public IntPtr IconOrMonitor;
        public IntPtr Process;
    }

    [LibraryImport("advapi32.dll", EntryPoint = "ConvertStringSecurityDescriptorToSecurityDescriptorW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ConvertStringSecurityDescriptorToSecurityDescriptorW(
        string stringSecurityDescriptor,
        uint stringSdRevision,
        out IntPtr securityDescriptor,
        IntPtr securityDescriptorSize);

    [LibraryImport("kernel32.dll", EntryPoint = "LocalFree")]
    private static partial IntPtr LocalFree(IntPtr hMem);

    [LibraryImport("kernel32.dll", EntryPoint = "CreateNamedPipeW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial SafePipeHandle CreateNamedPipeW(
        string lpName,
        uint dwOpenMode,
        uint dwPipeMode,
        uint nMaxInstances,
        uint nOutBufferSize,
        uint nInBufferSize,
        uint nDefaultTimeOut,
        ref SecurityAttributes lpSecurityAttributes);

    [LibraryImport("shell32.dll", EntryPoint = "ShellExecuteExW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ShellExecuteExW(ref ShellExecuteInfoW execInfo);

    [LibraryImport("kernel32.dll", EntryPoint = "GetProcessId", SetLastError = true)]
    private static partial uint GetProcessId(IntPtr process);

    [LibraryImport("kernel32.dll", EntryPoint = "CloseHandle", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool CloseHandle(IntPtr handle);

    [LibraryImport("kernel32.dll", EntryPoint = "WaitForSingleObject", SetLastError = true)]
    internal static partial uint WaitForSingleObject(IntPtr handle, uint milliseconds);

    [LibraryImport("kernel32.dll", EntryPoint = "TerminateProcess", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool TerminateProcess(IntPtr processHandle, uint exitCode);

    internal static bool IsWindowHigherIntegrityThanCurrentProcess(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero)
        {
            return false;
        }

        try
        {
            _ = DragDropPermissionNativeMethods.GetWindowThreadProcessId(hwnd, out uint pid);
            if (pid == 0 || pid == (uint)Environment.ProcessId)
            {
                return false;
            }

            int selfRid = Win32Helper.TryReadProcessIntegrityRid(
                DragDropPermissionNativeMethods.GetCurrentProcess(),
                out int currentRid,
                out _)
                ? currentRid
                : 0x2000;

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
                if (!Win32Helper.TryReadProcessIntegrityRid(hProcess, out int targetRid, out int win32Error))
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

    internal static bool TryValidateLaunchPrerequisites(
        out string hostExePath,
        out string helperExePath,
        out string failureReason)
    {
        hostExePath = string.Empty;
        helperExePath = string.Empty;

#if DESKBOX_STORE
        failureReason = "store-compile-distribution";
        return false;
#else
        if (DeskBox.Services.AppDistributionService.Current.IsMicrosoftStore)
        {
            failureReason = "store-runtime-distribution";
            return false;
        }

        string? rawProcessPath = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(rawProcessPath))
        {
            failureReason = "process-path-unavailable";
            return false;
        }

        try
        {
            hostExePath = Path.GetFullPath(rawProcessPath);
        }
        catch
        {
            failureReason = "process-path-invalid";
            return false;
        }

        if (!string.Equals(Path.GetFileName(hostExePath), "DeskBox.exe", StringComparison.OrdinalIgnoreCase))
        {
            failureReason = "unexpected-host-executable-name";
            return false;
        }

        string? hostDir = Path.GetDirectoryName(hostExePath);
        if (string.IsNullOrWhiteSpace(hostDir))
        {
            failureReason = "host-directory-unavailable";
            return false;
        }

        helperExePath = Path.Combine(hostDir, "DeskBox.UIAccess.exe");
        if (!File.Exists(helperExePath))
        {
            failureReason = "helper-binary-missing";
            return false;
        }

        if (!IsProtectedSystemDirectoryPath(hostExePath) ||
            !IsProtectedSystemDirectoryPath(helperExePath))
        {
            failureReason = "not-in-protected-system-directory";
            return false;
        }

        if (HasReparsePointInHierarchy(hostExePath) ||
            HasReparsePointInHierarchy(helperExePath))
        {
            failureReason = "reparse-point-detected";
            return false;
        }

        UIAccessAuthenticodeStatus helperSig = VerifyOfficialAuthenticodeSignature(helperExePath);
        if (!helperSig.IsTrustedOfficialReleaseOrBinary())
        {
            failureReason = $"helper-signature-rejected:{helperSig.Reason}";
            return false;
        }

        UIAccessAuthenticodeStatus hostSig = VerifyOfficialAuthenticodeSignature(hostExePath);
        if (!hostSig.IsTrustedOfficialReleaseOrBinary())
        {
            failureReason = $"host-signature-rejected:{hostSig.Reason}";
            return false;
        }

        failureReason = "ok";
        return true;
#endif
    }

    private static bool IsTrustedOfficialReleaseOrBinary(this UIAccessAuthenticodeStatus status) =>
        status.IsTrustedOfficialBinary;

    internal static bool IsProtectedSystemDirectoryPath(
        string candidatePath,
        IReadOnlyList<string>? overrideTrustedRoots = null)
    {
        if (string.IsNullOrWhiteSpace(candidatePath))
        {
            return false;
        }

        string fullCandidate;
        try
        {
            fullCandidate = Path.GetFullPath(candidatePath);
        }
        catch
        {
            return false;
        }

        IReadOnlyList<string> roots = overrideTrustedRoots ?? GetSystemProtectedRoots();
        for (int i = 0; i < roots.Count; i++)
        {
            string root = roots[i];
            if (string.IsNullOrWhiteSpace(root))
            {
                continue;
            }

            if (IsStrictDescendantPath(fullCandidate, root))
            {
                return true;
            }
        }

        return false;
    }

    internal static bool IsStrictDescendantPath(string fullCandidatePath, string rootDirectory)
    {
        string normalizedRoot = rootDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string normalizedCandidate = fullCandidatePath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (normalizedRoot.Length == 0 || normalizedCandidate.Length <= normalizedRoot.Length)
        {
            return false;
        }

        if (!normalizedCandidate.StartsWith(normalizedRoot, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        char boundary = normalizedCandidate[normalizedRoot.Length];
        return boundary == Path.DirectorySeparatorChar || boundary == Path.AltDirectorySeparatorChar;
    }

    private static IReadOnlyList<string> GetSystemProtectedRoots()
    {
        List<string> roots = new(3);
        TryAddFolder(roots, Environment.SpecialFolder.ProgramFiles);
        TryAddFolder(roots, Environment.SpecialFolder.ProgramFilesX86);
        TryAddFolder(roots, Environment.SpecialFolder.System);
        return roots;

        static void TryAddFolder(List<string> list, Environment.SpecialFolder folder)
        {
            try
            {
                string path = Environment.GetFolderPath(folder);
                if (!string.IsNullOrWhiteSpace(path))
                {
                    list.Add(Path.GetFullPath(path));
                }
            }
            catch
            {
            }
        }
    }

    internal static bool HasReparsePointInHierarchy(string fullPath)
    {
        try
        {
            string? current = Path.GetFullPath(fullPath);
            while (!string.IsNullOrEmpty(current))
            {
                FileAttributes attributes = File.GetAttributes(current);
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                {
                    return true;
                }

                string? parent = Path.GetDirectoryName(current);
                if (string.Equals(parent, current, StringComparison.OrdinalIgnoreCase))
                {
                    break;
                }

                current = parent;
            }

            return false;
        }
        catch
        {
            return true;
        }
    }

    internal static UIAccessAuthenticodeStatus VerifyOfficialAuthenticodeSignature(string fullPath)
    {
        if (string.IsNullOrWhiteSpace(fullPath) || !File.Exists(fullPath))
        {
            return new UIAccessAuthenticodeStatus(false, -1, null, null, "file-not-found");
        }

        AuthenticodeVerificationResult result = AuthenticodeTrustVerifier.VerifyFile(fullPath);
        string reason = result.FailureReason is { Length: > 0 } failureReason
            ? failureReason
            : (result.IsTrustedOfficialRelease ? "ok" : "verification-failed");

        return new UIAccessAuthenticodeStatus(
            IsTrustedOfficialBinary: result.IsTrustedOfficialRelease,
            WinTrustStatus: result.WinTrustStatus,
            SignerCommonName: result.SignerCommonName,
            RootThumbprintHex: result.RootThumbprint,
            Reason: reason);
    }

    internal static void TryTerminateHelperProcess(IntPtr helperProcessHandle, uint helperPid)
    {
        if (helperProcessHandle == IntPtr.Zero ||
            helperPid == 0 ||
            helperPid == (uint)Environment.ProcessId)
        {
            return;
        }

        try
        {
            uint handlePid = GetProcessId(helperProcessHandle);
            if (handlePid == 0 || handlePid != helperPid || handlePid == (uint)Environment.ProcessId)
            {
                return;
            }

            _ = TerminateProcess(helperProcessHandle, 0);
        }
        catch
        {
        }
    }

    internal static NamedPipeServerStream? TryCreateExclusiveUIAccessPipe(
        string pipeLeafName,
        int bufferSize,
        bool outboundOnly = false)
    {
        string? sid;
        try
        {
            sid = WindowsIdentity.GetCurrent().User?.Value;
        }
        catch
        {
            return null;
        }

        if (string.IsNullOrEmpty(sid))
        {
            return null;
        }

        string fullPipePath = @"\\.\pipe\" + pipeLeafName;
        string sddl = $"D:(A;;GWGR;;;{sid})S:(ML;;NW;;;ME)";
        uint openMode = (outboundOnly ? PipeAccessOutbound : PipeAccessDuplex) |
                        FileFlagFirstPipeInstance |
                        FileFlagOverlapped;

        if (!ConvertStringSecurityDescriptorToSecurityDescriptorW(
                sddl,
                1,
                out IntPtr descriptor,
                IntPtr.Zero))
        {
            return null;
        }

        try
        {
            var attributes = new SecurityAttributes
            {
                Length = (uint)Marshal.SizeOf<SecurityAttributes>(),
                SecurityDescriptor = descriptor,
                InheritHandle = 0,
            };

            SafePipeHandle handle = CreateNamedPipeW(
                fullPipePath,
                openMode,
                PipeModeByteRejectRemote,
                nMaxInstances: 1,
                nOutBufferSize: (uint)bufferSize,
                nInBufferSize: (uint)bufferSize,
                nDefaultTimeOut: 0,
                ref attributes);
            if (handle.IsInvalid)
            {
                handle.Dispose();
                return null;
            }

            return new NamedPipeServerStream(
                outboundOnly ? PipeDirection.Out : PipeDirection.InOut,
                isAsync: true,
                isConnected: false,
                safePipeHandle: handle);
        }
        finally
        {
            _ = LocalFree(descriptor);
        }
    }

    /// <summary>
    /// Launches the helper and hands it the session token. The last tuple element is
    /// non-zero only when the direct-launch path started a helper that quit before reading
    /// the token, so the caller can classify the refusal.
    /// </summary>
    internal static async Task<(bool Ok, uint ChildPid, IntPtr ProcessHandle, int Win32Error, int HelperExitCode)> TryLaunchUIAccessHelperAsync(
        string helperExePath,
        string ipcPipeLeafName,
        ReadOnlyMemory<byte> sessionToken,
        string instanceScope,
        int sessionId,
        CancellationToken cancellationToken)
    {
        int parentPid = Environment.ProcessId;
        string hexToken = Convert.ToHexStringLower(sessionToken.Span) + "\n";
        byte[] hexTokenBytes = Encoding.ASCII.GetBytes(hexToken);

        try
        {
            // 1. Attempt direct CreateProcess with stdin token delivery first.
            try
            {
                var startInfo = new ProcessStartInfo
                {
                    FileName = helperExePath,
                    Arguments = $"--parent-pid {parentPid} --pipe {ipcPipeLeafName}",
                    WorkingDirectory = Path.GetDirectoryName(helperExePath) ?? string.Empty,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardInput = true,
                };

                Process? proc = Process.Start(startInfo);
                if (proc is not null)
                {
                    using Process helper = proc;
                    try
                    {
                        await helper.StandardInput.BaseStream.WriteAsync(hexTokenBytes, cancellationToken).ConfigureAwait(false);
                        await helper.StandardInput.BaseStream.FlushAsync(cancellationToken).ConfigureAwait(false);
                        helper.StandardInput.Close();
                    }
                    catch (Exception ex) when (ex is IOException or InvalidOperationException)
                    {
                        // The helper verifies its own trust and UIAccess token before it reads
                        // stdin, so a refused launch surfaces here as a broken pipe. Report how
                        // it exited instead of surfacing an unclassified handshake failure.
                        return (false, 0, IntPtr.Zero, 0, TryReadExitCodeAfterBrokenStdin(helper));
                    }

                    uint childPid = (uint)helper.Id;
                    IntPtr dupHandle = DragDropPermissionNativeMethods.OpenProcess(
                        0x0010_0000u | 0x1000u | 0x0001u, // SYNCHRONIZE | PROCESS_QUERY_LIMITED_INFORMATION | PROCESS_TERMINATE
                        inheritHandle: false,
                        childPid);
                    return (true, childPid, dupHandle, 0, 0);
                }
            }
            catch (Win32Exception ex) when (ex.NativeErrorCode == ErrorElevationRequired)
            {
                // Expected when DeskBox.exe runs with uiAccess="false" and DeskBox.UIAccess.exe
                // carries asInvoker + uiAccess="true": Windows requires ShellExecuteExW so the
                // AppInfo service silently brokers TokenUIAccess=1 without a UAC prompt.
            }
            catch (Win32Exception ex)
            {
                return (false, 0, IntPtr.Zero, ex.NativeErrorCode, 0);
            }

            // 2. AppInfo silent UIAccess broker via ShellExecuteExW + kernel-PID-gated one-shot token pipe.
            Span<byte> nonce = stackalloc byte[12];
            RandomNumberGenerator.Fill(nonce);
            string tokPipeLeaf = $"DeskBox_UIAccess_Tok_{instanceScope}_S{sessionId}_{Convert.ToHexStringLower(nonce)}";

            await using NamedPipeServerStream? tokPipe = TryCreateExclusiveUIAccessPipe(
                tokPipeLeaf,
                bufferSize: 256,
                outboundOnly: true);
            if (tokPipe is null)
            {
                return (false, 0, IntPtr.Zero, Marshal.GetLastWin32Error(), 0);
            }

            string parameters = $"--parent-pid {parentPid} --pipe {ipcPipeLeafName} --token-pipe {tokPipeLeaf}";
            if (!TryShellExecuteNoUi(
                    helperExePath,
                    parameters,
                    Path.GetDirectoryName(helperExePath) ?? string.Empty,
                    out IntPtr hProcess,
                    out int shellErr))
            {
                return (false, 0, IntPtr.Zero, shellErr, 0);
            }

            uint brokeredPid = GetProcessId(hProcess);
            if (brokeredPid == 0)
            {
                int err = Marshal.GetLastWin32Error();
                _ = CloseHandle(hProcess);
                return (false, 0, IntPtr.Zero, err, 0);
            }

            try
            {
                // The helper checks its own trust and UIAccess token before it connects this
                // pipe, so a refused launch shows up as a process exit the pipe never reports.
                if (!await WaitForTokenPipeClientOrHelperExitAsync(tokPipe, hProcess, cancellationToken).ConfigureAwait(false))
                {
                    int helperExitCode = TryReadProcessExitCode(hProcess);
                    _ = CloseHandle(hProcess);
                    return (false, 0, IntPtr.Zero, 0, helperExitCode);
                }

                if (!Win32Helper.GetNamedPipeClientProcessId(tokPipe.SafePipeHandle, out uint connectedPid) ||
                    connectedPid != brokeredPid)
                {
                    _ = CloseHandle(hProcess);
                    return (false, 0, IntPtr.Zero, 5, 0);
                }

                await tokPipe.WriteAsync(hexTokenBytes, cancellationToken).ConfigureAwait(false);
                await tokPipe.FlushAsync(cancellationToken).ConfigureAwait(false);
                return (true, brokeredPid, hProcess, 0, 0);
            }
            catch
            {
                int helperExitCode = TryReadProcessExitCode(hProcess);
                _ = CloseHandle(hProcess);
                return (false, 0, IntPtr.Zero, 1460, helperExitCode);
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(hexTokenBytes);
        }
    }

    /// <summary>
    /// Poll interval for a brokered helper that may refuse before connecting the token pipe.
    /// </summary>
    private const int HelperExitPollIntervalMs = 200;

    private const uint StillActiveExitCode = 259;

    /// <summary>
    /// Resolves when the brokered helper connects <paramref name="tokPipe"/> or when it exits,
    /// whichever comes first. Returns false for the exit case, after cancelling and observing
    /// the pending connection. Uses <c>GetExitCodeProcess</c> because it works on the handle
    /// ShellExecuteExW hands back, which carries no wait right.
    /// </summary>
    internal static async Task<bool> WaitForTokenPipeClientOrHelperExitAsync(
        NamedPipeServerStream tokPipe,
        IntPtr helperProcessHandle,
        CancellationToken cancellationToken)
    {
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        Task connection = tokPipe.WaitForConnectionAsync(linkedCts.Token);
        while (!connection.IsCompleted)
        {
            if (HasProcessExited(helperProcessHandle))
            {
                linkedCts.Cancel();
                try
                {
                    await connection.ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or IOException)
                {
                }

                return false;
            }

            if (cancellationToken.IsCancellationRequested)
            {
                break;
            }

            await Task.WhenAny(connection, Task.Delay(HelperExitPollIntervalMs, cancellationToken)).ConfigureAwait(false);
        }

        await connection.ConfigureAwait(false);
        return true;
    }

    /// <summary>
    /// Exit code of a helper that has already ended, or 0 when it is still running or the code
    /// cannot be read. 0 is the helper's own success code, which it cannot reach without a
    /// completed session, so callers treat 0 as "no information".
    /// </summary>
    internal static int TryReadProcessExitCode(IntPtr processHandle)
    {
        if (processHandle != IntPtr.Zero &&
            DragDropPermissionNativeMethods.GetExitCodeProcess(processHandle, out uint exitCode) &&
            exitCode != StillActiveExitCode)
        {
            return unchecked((int)exitCode);
        }

        return 0;
    }

    private static bool HasProcessExited(IntPtr processHandle) =>
        processHandle != IntPtr.Zero &&
        DragDropPermissionNativeMethods.GetExitCodeProcess(processHandle, out uint exitCode) &&
        exitCode != StillActiveExitCode;

    /// <summary>
    /// Exit code of a helper whose stdin write just failed, or 0 when it is still running
    /// or the code cannot be read. 0 is the helper's own success code, which it cannot
    /// have reached without completing a session, so callers treat 0 as "no information".
    /// </summary>
    private static int TryReadExitCodeAfterBrokenStdin(Process process)
    {
        try
        {
            // The broken pipe can surface a moment before the process object is signalled.
            return process.WaitForExit(100) ? unchecked((int)process.ExitCode) : 0;
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException)
        {
            return 0;
        }
    }

    private static bool TryShellExecuteNoUi(
        string filePath,
        string parameters,
        string workingDirectory,
        out IntPtr processHandle,
        out int win32Error)
    {
        processHandle = IntPtr.Zero;
        IntPtr filePtr = Marshal.StringToCoTaskMemUni(filePath);
        IntPtr paramsPtr = Marshal.StringToCoTaskMemUni(parameters);
        IntPtr dirPtr = Marshal.StringToCoTaskMemUni(workingDirectory);
        try
        {
            var sei = new ShellExecuteInfoW
            {
                Size = Marshal.SizeOf<ShellExecuteInfoW>(),
                Mask = SeeMaskNoCloseProcess | SeeMaskFlagNoUi | SeeMaskNoAsync,
                Hwnd = IntPtr.Zero,
                Verb = IntPtr.Zero,
                File = filePtr,
                Parameters = paramsPtr,
                Directory = dirPtr,
                Show = SwHide,
            };

            if (!ShellExecuteExW(ref sei) || sei.Process == IntPtr.Zero)
            {
                win32Error = Marshal.GetLastWin32Error();
                if (sei.Process != IntPtr.Zero)
                {
                    _ = CloseHandle(sei.Process);
                }

                return false;
            }

            win32Error = 0;
            processHandle = sei.Process;
            return true;
        }
        finally
        {
            Marshal.FreeCoTaskMem(filePtr);
            Marshal.FreeCoTaskMem(paramsPtr);
            Marshal.FreeCoTaskMem(dirPtr);
        }
    }
}
