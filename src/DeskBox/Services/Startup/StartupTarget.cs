namespace DeskBox.Services;

internal enum StartupTarget
{
    None,
    Current,
    Companion,
    Missing,
    OtherInstallation,
    Unknown
}

internal static class StartupTargetPolicy
{
    // File.Exists also returns false on access errors and offline volumes.
    // Only adopt an unambiguously missing DeskBox target on a ready local disk.
    internal static StartupTarget Classify(string? path, string current)
    {
        if (string.IsNullOrWhiteSpace(path)) return StartupTarget.None;
        if (DirectStartupTaskBackend.PathsEqual(path, current)) return StartupTarget.Current;
        if (AppExecutablePath.IsSameInstallCompanionExecutable(path, current)) return StartupTarget.Companion;
        try
        {
            if (!Path.IsPathFullyQualified(path) || !Path.IsPathRooted(path) ||
                !char.IsAsciiLetter(path[0]) || path[1] != ':' ||
                !string.Equals(Path.GetFileName(path), AppExecutablePath.MainExecutableFileName,
                    StringComparison.OrdinalIgnoreCase))
                return StartupTarget.Unknown;

            var drive = new DriveInfo(Path.GetPathRoot(path)!);
            if (drive.DriveType != DriveType.Fixed || !drive.IsReady) return StartupTarget.Unknown;
            try
            {
                return (File.GetAttributes(path) & FileAttributes.Directory) == 0
                    ? StartupTarget.OtherInstallation : StartupTarget.Unknown;
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                return StartupTarget.Missing;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return StartupTarget.Unknown;
        }
    }

    internal static bool IsOwned(this StartupTarget target) =>
        target is StartupTarget.Current or StartupTarget.Companion;

    internal static bool IsConflict(this StartupTarget target) =>
        target is StartupTarget.OtherInstallation or StartupTarget.Unknown;
}
