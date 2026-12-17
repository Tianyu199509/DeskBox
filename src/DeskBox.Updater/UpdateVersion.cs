using System.Diagnostics;

namespace DeskBox.Updater;

// Compare numeric PE version resources. The registry and feed normally omit
// the zero revision and the installer's localized FileVersion can be padded.
internal static class UpdateVersion
{
    private static readonly Version Unknown = new(0, 0, 0, 0);

    internal static bool TryGetTarget(
        string installerPath, string directory, string? offered, out Version target)
    {
        target = ReadFile(installerPath);
        Version current = ReadFile(Path.Combine(directory, "DeskBox.exe"));
        // A helper launched by an older app may lack the optional target.
        // The verified installer must still advance the on-disk version.
        return current != Unknown && target > current &&
               (offered is null || Matches(offered, target));
    }

    internal static bool MatchesInstallation(string directory, string? registered, Version target) =>
        Matches(registered, target) && ReadFile(Path.Combine(directory, "DeskBox.exe")) == target;

    private static bool Matches(string? value, Version expected) =>
        Version.TryParse(value, out Version? version) &&
        new Version(version.Major, version.Minor, Math.Max(0, version.Build), Math.Max(0, version.Revision)) == expected;

    private static Version ReadFile(string path)
    {
        try
        {
            var info = FileVersionInfo.GetVersionInfo(path);
            return new Version(info.FileMajorPart, info.FileMinorPart, info.FileBuildPart, info.FilePrivatePart);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            return Unknown;
        }
    }
}
