using System.Buffers.Binary;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using DeskBox.Helpers;
using DeskBox.Services;

namespace DeskBox.Platform;

/// <summary>
/// ShellExecuteEx has no environment-block argument. Use a short-lived instance
/// of the existing native STA host so Shell extensions and link resolution see
/// the same user environment as the program being launched. Run on a Shell worker.
/// </summary>
internal static class IsolatedShellLaunch
{
    private enum Operation : byte { Execute, ChooseApp, InvokeHandler }

    // Distinguish "no request sent" (the caller may still use local Shell)
    // from "accepted by the host, no reliable answer" (never replay).
    internal const int UnknownResult = -1;
    private const int InvalidParameter = 87; // terminal, unlike ERROR_FILENAME_EXCED_RANGE

    // Match the native field() reader before starting the helper or allowing a
    // local fallback. Size is measured in UTF-16 code units, including quotes
    // and separators inserted when multiple dropped paths are combined.
    private static bool IsValidRequest(string? file, string? verb, string? parameters, string? directory)
    {
        static bool Field(string? value) =>
            value is null || (value.Length <= 32767 && !value.Contains('\0'));

        return !string.IsNullOrEmpty(file) && Field(file) && Field(verb) && Field(parameters) && Field(directory);
    }

    internal static ShellLaunchOutcome Classify(int error) => error switch
    {
        0 => ShellLaunchOutcome.Launched,
        1223 => ShellLaunchOutcome.UserCancelled,
        // A missing target, invalid directory/name, untrusted mount point
        // or missing association cannot have started the requested program.
        2 or 3 or 15 or 53 or 67 or 123 or 161 or 206 or 267 or 448 or 1155 =>
            ShellLaunchOutcome.RetryableFailure,
        // Lost acknowledgement, ERROR_GEN_FAILURE, DDE failure, timeout
        // and RPC transport errors can all follow a successful dispatch.
        UnknownResult or 31 or 1156 or 1460 or (>= 1700 and <= 1799) =>
            ShellLaunchOutcome.Unconfirmed,
        // In particular, never work around a policy/permissions rejection.
        _ => ShellLaunchOutcome.Failed
    };

    // A recipient may still be reading staged drag files after losing the
    // acknowledgement. Keep their normal launch retention in that case.
    internal static bool MayHaveLaunched(this ShellLaunchOutcome outcome) =>
        outcome is ShellLaunchOutcome.Launched or ShellLaunchOutcome.Unconfirmed;

    internal static bool Handled(this ShellLaunchOutcome outcome) =>
        outcome.MayHaveLaunched() || outcome == ShellLaunchOutcome.UserCancelled;

    internal static int Win32Error(int hr) =>
        hr == 0 ? 0 : (uint)hr >> 16 == 0x8007 && (hr & 0xffff) != 0 ? hr & 0xffff : UnknownResult;

    internal static ShellLaunchOutcome ExplorerFailure(ExplorerShellLaunchNativeCallResult? result)
    {
        const uint executePhase = 1u << 6;
        if (result?.Failure == ExplorerShellLaunchNativeCallFailure.InvalidNativeResult)
            return ShellLaunchOutcome.Unconfirmed;
        if (result is null || (result.AttemptedPhases & executePhase) == 0)
            return ShellLaunchOutcome.RetryableFailure;
        return Classify(Win32Error(result.ExecuteHResult));
    }

    // An asInvoker helper inherits our token. Only a positively identified
    // elevated desktop can safely share that token for an ordinary open.
    internal static bool RequiresDesktop(bool elevated, bool? explorerElevated) =>
        elevated && explorerElevated != true;

    internal static bool RequiresDesktop()
    {
        // The process token is stable. Explorer can restart at another
        // level, so consult its live token only for elevated callers.
        bool elevated = DragDropPermissionService.IsCurrentProcessElevatedCached();
        return elevated && RequiresDesktop(elevated, ShellUnelevatedLaunch.IsShellWindowElevated());
    }

    internal static bool Execute(ref ElevatedLaunchNativeMethods.ShellExecuteInfo info, out int error)
    {
        // runas and callers requiring a process handle belong to Windows/UAC.
        bool useHost = info.Mask == 0x100 && info.Show == 1 &&
            !string.Equals(info.Verb, "runas", StringComparison.OrdinalIgnoreCase);
        if (TryDispatch(Operation.Execute, info.OwnerWindow, info.FileName!, info.Verb,
                info.Parameters, info.Directory, out error, useHost))
            return error == 0;

        long started = Stopwatch.GetTimestamp();
        bool result = ElevatedLaunchNativeMethods.ShellExecuteEx(ref info);
        error = result ? 0 : Marshal.GetLastWin32Error();
        if (!result && error == 0) error = UnknownResult;
        long elapsedMs = (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        if (elapsedMs >= 2000)
            App.Log($"[ShellLaunch] slow local pid={Environment.ProcessId} executeMs={elapsedMs} outcome={Classify(error)}");
        return result;
    }

    internal static bool? ChooseApp(nint owner, string path) =>
        TryDispatch(Operation.ChooseApp, owner, path, null, null, null, out int error)
            ? Classify(error).Handled() : null;

    internal static bool? InvokeHandler(string path, string name)
    {
        // A null result lets the caller invoke its STA-local COM handler.
        // There is no safe way to marshal that selection as a default verb.
        if (string.IsNullOrEmpty(name))
            return RequiresDesktop() ? false : null;
        return TryDispatch(Operation.InvokeHandler, 0, path, name, Path.GetExtension(path), null, out int error)
            ? Classify(error).Handled() : null;
    }

    private static bool TryDispatch(Operation operation, nint owner, string file, string? verb,
        string? parameters, string? directory, out int error, bool useHost = true)
    {
        if (!IsValidRequest(file, verb, parameters, directory))
        {
            error = InvalidParameter;
            return true; // rejected locally; never retry via Shell
        }

        error = 0;
        bool explicitAdmin = operation == Operation.Execute &&
            string.Equals(verb, "runas", StringComparison.OrdinalIgnoreCase);
        if (!explicitAdmin && RequiresDesktop())
        {
            // The ordinary open path normally reached Explorer already.
            // Parameterized drops and direct local callers still arrive here.
            // Never fall through to the local proxy, ShellExecuteEx or a local
            // association handler, including on failure or uncertain dispatch.
            bool opened = operation != Operation.InvokeHandler &&
                PackagedUnelevatedRelaunch.TryShellExecuteViaExplorer(
                    file, parameters, directory, App.Log,
                    operation == Operation.ChooseApp ? "openas" : verb);
            App.Log($"[ShellLaunch] Desktop-only operation={operation} accepted={opened}");
            error = opened ? 0 : 5; // terminal: local fallback is denied
            return true;
        }
        if (!useHost) return false;
        string host = Path.Combine(AppContext.BaseDirectory, ShellThumbnailProxy.ExecutableName);
        if (!File.Exists(host))
        {
            App.Log("[ShellLaunch] Native host missing, using local Shell.");
            return false;
        }

        var start = new ProcessStartInfo(host, "--shell-launch-v2")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = AppContext.BaseDirectory,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            StandardInputEncoding = new UnicodeEncoding(false, false)
        };
        long started = Stopwatch.GetTimestamp();
        ProcessEnvironmentSyncService.Apply(start);
        using var process = new Process { StartInfo = start };
        long prepared = Stopwatch.GetTimestamp();
        try
        {
            if (!process.Start()) return false;
        }
        catch (Exception ex) when (ex is Win32Exception or IOException or InvalidOperationException)
        {
            App.Log($"[ShellLaunch] Host unavailable hr={ex.HResult:X8}");
            return false;
        }

        // A missing or older binary, failed image load or COM initialization
        // cannot have launched anything: the helper has not received a path.
        long launched = Stopwatch.GetTimestamp();
        using Stream input = process.StandardInput.BaseStream;
        using Stream output = process.StandardOutput.BaseStream;
        try
        {
            byte[] ready = new byte[4];
            output.ReadExactlyAsync(ready).AsTask().WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
            if (!ready.AsSpan().SequenceEqual("DBR2"u8)) return false;
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or InvalidOperationException)
        {
            App.Log($"[ShellLaunch] No host handshake: {ex.GetType().Name} exit={ExitCode(process)}; using local Shell.");
            return false;
        }

        long readyAt = Stopwatch.GetTimestamp();
        _ = Win32Helper.AllowSetForegroundWindow((uint)process.Id);
        int result = Exchange(input, output, (byte)operation, owner, file, verb, parameters, directory);
        // Feedback 2065: the previous pending warning covered the entire
        // request, including process creation. Distinguish Shell dispatch
        // from a slow helper startup without recording files or arguments.
        long completed = Stopwatch.GetTimestamp();
        if (operation == Operation.Execute && Stopwatch.GetElapsedTime(started, completed).TotalMilliseconds >= 2000)
            App.Log($"[ShellLaunch] slow host pid={Environment.ProcessId} helperPid={process.Id} " +
                $"prepareMs={Stopwatch.GetElapsedTime(started, prepared).TotalMilliseconds:F0} " +
                $"startMs={Stopwatch.GetElapsedTime(prepared, launched).TotalMilliseconds:F0} " +
                $"readyMs={Stopwatch.GetElapsedTime(launched, readyAt).TotalMilliseconds:F0} " +
                $"receiptMs={Stopwatch.GetElapsedTime(readyAt, completed).TotalMilliseconds:F0} hr=0x{result:X8}");
        // Only the handler lookup has a documented pre-invocation rejection.
        if (operation == Operation.InvokeHandler && result == 1) return false;
        error = Win32Error(result);
        if (error != 0)
            App.Log($"[ShellLaunch] operation={operation} hr=0x{result:X8} exit={ExitCode(process)} outcome={Classify(error)}");
        return true;
    }

    private static string ExitCode(Process process)
    {
        try { return process.HasExited ? $"0x{process.ExitCode:X8}" : "running"; }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException) { return "unknown"; }
    }

    internal static int Exchange(Stream input, Stream output, byte operation, nint owner, string file,
        string? verb, string? parameters, string? directory)
    {
        // Reject malformed requests without emitting even a partial header.
        if (operation > (byte)Operation.InvokeHandler || !IsValidRequest(file, verb, parameters, directory))
            return unchecked((int)0x80070000) | InvalidParameter;

        // Once a write starts we can no longer prove that the host did not
        // receive the entire frame. Wait for its explicit result (not EOF
        // or a process exit code). Never time out a UAC or picker dialog.
        try
        {
            using (var writer = new BinaryWriter(input, Encoding.Unicode, leaveOpen: true))
            {
                writer.Write(operation);
                writer.Write(owner.ToInt64());
                WriteField(writer, file);
                WriteField(writer, verb);
                WriteField(writer, parameters);
                WriteField(writer, directory);
            }
            // No local fallback is safe once any bytes were accepted. Only
            // ordinary host requests have a deadline. A user can leave the
            // picker or an elevation prompt open indefinitely.
            byte[] reply = new byte[8];
            if (operation == (byte)Operation.Execute)
            {
                var read = output.ReadExactlyAsync(reply).AsTask();
                try { read.WaitAsync(TimeSpan.FromSeconds(30)).GetAwaiter().GetResult(); }
                catch (TimeoutException)
                {
                    _ = read.ContinueWith(static task => _ = task.Exception, CancellationToken.None,
                        TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
                    return UnknownResult;
                }
            }
            else output.ReadExactly(reply);
            return reply.AsSpan(0, 4).SequenceEqual("DBA2"u8)
                ? BinaryPrimitives.ReadInt32LittleEndian(reply.AsSpan(4)) : UnknownResult;
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or Win32Exception)
        {
            return UnknownResult;
        }
    }

    // Length-prefixed UTF-16, independent of console code page or quoting.
    private static void WriteField(BinaryWriter writer, string? text)
    {
        writer.Write(text?.Length ?? 0);
        writer.Write(MemoryMarshal.AsBytes(text.AsSpan()));
    }
}
