using System.Runtime.InteropServices;

namespace DeskBox.Platform;

internal enum LongShortcutLaunchResult
{
    UseShell,
    Started,
    WorkingDirectoryTooLong,
    Failed
}

public static partial class Win32Helper
{
    // Called only for ordinary local .lnk launches on the existing STA worker.
    // The application name is authoritative. A short argv[0] also accommodates
    // programs that still parse their own command line into a MAX_PATH buffer.
    internal static LongShortcutLaunchResult LaunchLongExecutableShortcut(string linkPath, string target)
    {
        target = ShortcutShellPath.NormalizePrefix(target);
        if (target.Length < 260 || !target.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ||
            !IsLocalDrivePath(target) || !IsLocalDrivePath(linkPath))
        {
            return LongShortcutLaunchResult.UseShell;
        }

        try
        {
            using var link = File.OpenHandle(linkPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (!IsUnmarkedLocalFile(linkPath) ||
                !ShellLinkVtableInterop.TryReadLongExecutableLink(
                    linkPath, target, out string directory, out string arguments, out int showCommand))
            {
                return LongShortcutLaunchResult.UseShell;
            }

            using var image = File.OpenHandle(target, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (!IsUnmarkedLocalFile(target))
            {
                return LongShortcutLaunchResult.UseShell;
            }

            directory = ShortcutShellPath.NormalizePrefix(ShortcutShellPath.Unquote(
                Environment.ExpandEnvironmentVariables(ShortcutShellPath.Unquote(directory))));
            if (directory.Length > 0 && !IsLocalDrivePath(directory))
            {
                return LongShortcutLaunchResult.UseShell;
            }

            if (directory.Length == 0)
            {
                directory = Path.GetDirectoryName(target)!;
            }
            else
            {
                try
                {
                    if ((File.GetAttributes(directory) & FileAttributes.Directory) == 0)
                    {
                        return LongShortcutLaunchResult.UseShell;
                    }
                }
                catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
                {
                    // Match the existing repair for a deleted Start in directory.
                    directory = Path.GetDirectoryName(target)!;
                }
            }

            if (!TryGetFinalPath(directory, out string finalDirectory) || !IsLocalDrivePath(finalDirectory))
            {
                return LongShortcutLaunchResult.UseShell;
            }

            if (directory.Length >= 259)
            {
                directory = VerifiedShortPath(directory);
                if (directory.Length == 0)
                {
                    return LongShortcutLaunchResult.WorkingDirectoryTooLong;
                }
            }

            var command = BuildLongShortcutCommand(target, arguments);
            if (command.CommandLine.Length >= 32767)
            {
                return LongShortcutLaunchResult.Failed;
            }

            return StartShortcutProcess(command.ApplicationName, command.CommandLine, directory, showCommand);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or
                                   NotSupportedException or COMException or System.Security.SecurityException)
        {
            App.Log($"[OpenItem] Long shortcut validation unavailable: {ex.GetType().Name}");
            return LongShortcutLaunchResult.UseShell;
        }
    }

    internal static (string ApplicationName, string CommandLine) BuildLongShortcutCommand(string target, string arguments)
    {
        string programName = VerifiedShortPath(target);
        if (programName.Length == 0)
        {
            programName = Path.GetFileName(target);
        }

        string commandLine = $"\"{programName}\"";
        if (arguments.Length > 0)
        {
            commandLine += " " + arguments;
        }

        // A separate application name alone still fails with ERROR_PATH_NOT_FOUND
        // under hosts that haven't opted in to Win32 long-path handling.
        return (StorageMigrationNativeMethods.Extended(target), commandLine);
    }

    private static bool IsLocalDrivePath(string path) =>
        path.Length >= 3 && char.IsAsciiLetter(path[0]) && path[1] == ':' && path[2] == '\\' &&
        !path.AsSpan(2).Contains(':') && new DriveInfo(path[..3]).DriveType == DriveType.Fixed;

    private static bool IsUnmarkedLocalFile(string path)
    {
        // Let Windows handle attachment policy and prompts for either marked
        // file. Unavailable stream metadata must not be interpreted as trusted.
        if (!TryGetFinalPath(path, out string finalPath) || !IsLocalDrivePath(finalPath))
        {
            return false;
        }

        var streams = StorageMigrationNativeMethods.ReadStreams(path);
        return streams.Count > 0 && !streams.Any(stream =>
            stream.Name.StartsWith(":Zone.Identifier:", StringComparison.OrdinalIgnoreCase));
    }

    private static string VerifiedShortPath(string path)
    {
        string alias = ShellLinkVtableInterop.TryGetShortShellPath(path);
        return alias.Length is > 0 and < 259 &&
               TryGetFinalPath(path, out string original) && TryGetFinalPath(alias, out string resolved) &&
               string.Equals(original, resolved, StringComparison.Ordinal)
            ? alias
            : string.Empty;
    }

    private static unsafe LongShortcutLaunchResult StartShortcutProcess(
        string target, string commandLine, string directory, int showCommand)
    {
        const uint CreateUnicodeEnvironment = 0x400;
        string environment = DeskBox.Services.ProcessEnvironmentSyncService.Current.UnicodeBlock;
        var startup = new ShortcutStartupInfo
        {
            Size = (uint)sizeof(ShortcutStartupInfo),
            Flags = 1, // STARTF_USESHOWWINDOW
            ShowWindow = (ushort)showCommand
        };

        // CreateProcessW can modify its command line. Never pass the address
        // of an immutable string, and never let it infer the executable.
        fixed (char* block = environment)
        fixed (char* buffer = (commandLine + '\0').ToCharArray())
        {
            if (!CreateProcessW(target, buffer, 0, 0, false, CreateUnicodeEnvironment, (nint)block, directory, ref startup, out var process))
            {
                int error = Marshal.GetLastPInvokeError();
                App.Log($"[OpenItem] Long shortcut launch failed win32={error}");
                // ERROR_ELEVATION_REQUIRED: the original link must handle UAC.
                return error == 740 ? LongShortcutLaunchResult.UseShell : LongShortcutLaunchResult.Failed;
            }

            ElevatedLaunchNativeMethods.CloseHandle(process.Thread);
            ElevatedLaunchNativeMethods.CloseHandle(process.Process);
            return LongShortcutLaunchResult.Started;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ShortcutStartupInfo
    {
        public uint Size;
        public nint Reserved, Desktop, Title;
        public uint X, Y, Width, Height, XChars, YChars, FillAttribute, Flags;
        public ushort ShowWindow, ReservedLength;
        public nint ReservedBytes, StdInput, StdOutput, StdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ShortcutProcessInfo
    {
        public nint Process, Thread;
        public uint ProcessId, ThreadId;
    }

    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool CreateProcessW(
        string applicationName, char* commandLine, nint processAttributes, nint threadAttributes,
        [MarshalAs(UnmanagedType.Bool)] bool inheritHandles, uint creationFlags, nint environment,
        string currentDirectory, ref ShortcutStartupInfo startupInfo, out ShortcutProcessInfo processInformation);
}
