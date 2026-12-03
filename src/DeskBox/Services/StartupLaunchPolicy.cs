namespace DeskBox.Services;

internal static class StartupLaunchPolicy
{
    internal const long MaxImplicitOsLogonUptimeMilliseconds = 180_000;
    internal static readonly TimeSpan OsBootClockTolerance = TimeSpan.FromSeconds(30);

    private const string StartupArgument = "--startup";
    private const string StartupProtocolUri = "deskbox://startup";
    private const string WakeupProtocolUri = "deskbox://wakeup";

    public static bool IsStartupLaunch(
        IEnumerable<string> processArguments,
        string? activationArguments = null,
        bool isStartupTaskActivation = false)
    {
        return isStartupTaskActivation ||
               processArguments.Any(IsStartupArgument) ||
               ParseActivationArguments(activationArguments).Any(IsStartupArgument);
    }

    /// <summary>
    /// Detects an unattended OS session-init / logon launch that omitted <c>--startup</c>,
    /// such as Windows <c>Winlogon\RestartApps</c> restarting a bare <c>DeskBox.exe</c> or a
    /// bare Task Scheduler logon trigger firing within the initial OS boot window.
    /// Interactive shells (<c>explorer.exe</c>, <c>StartMenuExperienceHost.exe</c>, MSIX
    /// <c>svchost.exe</c> DCOM activation, terminals) and any launch carrying explicit
    /// command-line or packaged arguments are never matched.
    /// </summary>
    public static bool IsImplicitOsLogonBareLaunch(
        IReadOnlyList<string> processArguments,
        string? activationArguments,
        string? parentExecutablePath,
        long systemUptimeMilliseconds)
    {
        if (systemUptimeMilliseconds < 0 ||
            systemUptimeMilliseconds > MaxImplicitOsLogonUptimeMilliseconds)
        {
            return false;
        }

        if (processArguments is { Count: > 1 } ||
            !string.IsNullOrWhiteSpace(activationArguments))
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(parentExecutablePath))
        {
            return false;
        }

        string fileName;
        try
        {
            fileName = Path.GetFileName(parentExecutablePath.Trim().Trim('"'));
        }
        catch
        {
            return false;
        }

        return fileName.Equals("winlogon.exe", StringComparison.OrdinalIgnoreCase) ||
               fileName.Equals("userinit.exe", StringComparison.OrdinalIgnoreCase) ||
               fileName.Equals("taskhostw.exe", StringComparison.OrdinalIgnoreCase) ||
               fileName.Equals("taskeng.exe", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Determines whether a file-backed forwarded activation marker (such as a pending
    /// Jump List command, update install outcome, or pre-reboot notification envelope)
    /// predates the current Windows boot session or exceeds its maximum freshness window.
    /// </summary>
    public static bool IsForwardedMarkerStaleForCurrentBoot(
        DateTimeOffset markerTimestampUtc,
        DateTimeOffset nowUtc,
        long systemUptimeMilliseconds,
        TimeSpan maxAge)
    {
        if (markerTimestampUtc == default)
        {
            return true;
        }

        DateTimeOffset estimatedOsBootUtc =
            nowUtc - TimeSpan.FromMilliseconds(Math.Max(0, systemUptimeMilliseconds)) - OsBootClockTolerance;
        if (markerTimestampUtc < estimatedOsBootUtc)
        {
            return true;
        }

        return maxAge > TimeSpan.Zero && (nowUtc - markerTimestampUtc) > maxAge;
    }

    private static IEnumerable<string> ParseActivationArguments(string? arguments)
    {
        return string.IsNullOrWhiteSpace(arguments)
            ? []
            : arguments.Split(' ', StringSplitOptions.RemoveEmptyEntries);
    }

    private static bool IsStartupArgument(string argument)
    {
        string normalized = argument.Trim().Trim('"').TrimEnd('/');
        if (string.Equals(normalized, StartupArgument, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (Uri.TryCreate(normalized, UriKind.Absolute, out Uri? uri) &&
            string.Equals(uri.Scheme, "deskbox", StringComparison.OrdinalIgnoreCase))
        {
            return string.Equals(uri.Host, "startup", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(uri.Host, "wakeup", StringComparison.OrdinalIgnoreCase);
        }

        return false;
    }
}
