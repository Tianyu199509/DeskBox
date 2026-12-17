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

    internal static bool Execute(ref ElevatedLaunchNativeMethods.ShellExecuteInfo info, out int error)
    {
        // runas and callers requiring a process handle belong to Windows/UAC.
        if (info.Mask == 0x100 && info.Show == 1 &&
            !string.Equals(info.Verb, "runas", StringComparison.OrdinalIgnoreCase) &&
            TryDispatch(Operation.Execute, info.OwnerWindow, info.FileName!, info.Verb,
                info.Parameters, info.Directory, out error))
            return error == 0;

        bool result = ElevatedLaunchNativeMethods.ShellExecuteEx(ref info);
        error = result ? 0 : Marshal.GetLastWin32Error();
        return result;
    }

    internal static bool? ChooseApp(nint owner, string path) =>
        TryDispatch(Operation.ChooseApp, owner, path, null, null, null, out int error)
            ? error is 0 or 1223 : null;

    internal static bool? InvokeHandler(string path, string name) =>
        !string.IsNullOrEmpty(name) && TryDispatch(Operation.InvokeHandler, 0, path, name,
            Path.GetExtension(path), null, out int error) ? error is 0 or 1223 : null;

    private static bool TryDispatch(Operation operation, nint owner, string file, string? verb,
        string? parameters, string? directory, out int error)
    {
        error = 0;
        string host = Path.Combine(AppContext.BaseDirectory, ShellThumbnailProxy.ExecutableName);
        if (!File.Exists(host))
        {
            App.Log("[ShellLaunch] Native host missing, using local Shell.");
            return false;
        }

        var start = new ProcessStartInfo(host, "--shell-launch-v1")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = AppContext.BaseDirectory,
            RedirectStandardInput = true,
            StandardInputEncoding = new UnicodeEncoding(false, false)
        };
        ProcessEnvironmentSyncService.Apply(start);
        using var process = new Process { StartInfo = start };
        try
        {
            if (!process.Start()) return false;
        }
        catch (Exception ex) when (ex is Win32Exception or IOException or InvalidOperationException)
        {
            App.Log($"[ShellLaunch] Host unavailable hr={ex.HResult:X8}");
            return false;
        }

        // Once submitted, never repeat a potentially successful action on lost
        // acknowledgement. UAC and association prompts may stay open indefinitely.
        try
        {
            _ = Win32Helper.AllowSetForegroundWindow((uint)process.Id);
            using (var input = process.StandardInput)
            using (var writer = new BinaryWriter(input.BaseStream, Encoding.Unicode, leaveOpen: true))
            {
                writer.Write((byte)operation);
                writer.Write(owner.ToInt64());
                WriteField(writer, file);
                WriteField(writer, verb);
                WriteField(writer, parameters);
                WriteField(writer, directory);
            }
            process.WaitForExit();
            int result = process.ExitCode;
            if (operation == Operation.InvokeHandler && result == 1) return false;
            error = result switch
            {
                0 => 0,
                _ when (uint)result >> 16 == 0x8007 => result & 0xffff,
                _ => 31 // ERROR_GEN_FAILURE
            };
        }
        catch (IOException)
        {
            error = 31;
        }
        return true;
    }

    // Length-prefixed UTF-16, independent of console code page or quoting.
    private static void WriteField(BinaryWriter writer, string? text)
    {
        writer.Write(text?.Length ?? 0);
        writer.Write(MemoryMarshal.AsBytes(text.AsSpan()));
    }
}
