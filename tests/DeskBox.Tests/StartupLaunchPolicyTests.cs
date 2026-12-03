using DeskBox.Services;

namespace DeskBox.Tests;

public sealed class StartupLaunchPolicyTests
{
    [Theory]
    [InlineData("--startup")]
    [InlineData("--STARTUP")]
    [InlineData("\"--startup\"")]
    public void IsStartupLaunch_AcceptsProcessArgument(string argument)
    {
        Assert.True(StartupLaunchPolicy.IsStartupLaunch(["DeskBox.exe", argument]));
    }

    [Fact]
    public void IsStartupLaunch_AcceptsActivationArguments()
    {
        Assert.True(StartupLaunchPolicy.IsStartupLaunch(
            ["DeskBox.exe"],
            "--some-argument --startup"));
    }

    [Fact]
    public void IsStartupLaunch_AcceptsStartupTaskActivation()
    {
        Assert.True(StartupLaunchPolicy.IsStartupLaunch(
            ["DeskBox.exe"],
            isStartupTaskActivation: true));
    }

    [Fact]
    public void IsStartupLaunch_AcceptsScheduledTaskCommandLine()
    {
        Assert.True(StartupLaunchPolicy.IsStartupLaunch(
            ["DeskBox.exe", "--startup", "--startup-source=scheduled-task"]));
    }

    [Fact]
    public void IsStartupLaunch_RejectsOrdinaryLaunch()
    {
        Assert.False(StartupLaunchPolicy.IsStartupLaunch(
            ["DeskBox.exe"],
            "--some-argument"));
    }

    [Theory]
    [InlineData(@"C:\Windows\System32\winlogon.exe", 45_000, true)]
    [InlineData(@"C:\Windows\System32\userinit.exe", 120_000, true)]
    [InlineData(@"C:\Windows\System32\taskhostw.exe", 180_000, true)]
    [InlineData(@"C:\Windows\System32\taskeng.exe", 10_000, true)]
    [InlineData(@"C:\Windows\explorer.exe", 30_000, false)]
    [InlineData(@"C:\Windows\System32\svchost.exe", 30_000, false)]
    [InlineData(@"C:\Windows\System32\winlogon.exe", 180_001, false)]
    public void IsImplicitOsLogonBareLaunch_ClassifiesUnattendedSessionInitOnlyWithinBootWindow(
        string parentExePath,
        long uptimeMs,
        bool expected)
    {
        Assert.Equal(
            expected,
            StartupLaunchPolicy.IsImplicitOsLogonBareLaunch(
                ["DeskBox.exe"],
                activationArguments: null,
                parentExePath,
                uptimeMs));
    }

    [Fact]
    public void IsImplicitOsLogonBareLaunch_NeverMatchesExplicitCliOrPackagedArguments()
    {
        Assert.False(StartupLaunchPolicy.IsImplicitOsLogonBareLaunch(
            ["DeskBox.exe", "--open-settings"],
            activationArguments: null,
            @"C:\Windows\System32\taskhostw.exe",
            systemUptimeMilliseconds: 15_000));
        Assert.False(StartupLaunchPolicy.IsImplicitOsLogonBareLaunch(
            ["DeskBox.exe"],
            activationArguments: "--open-settings",
            @"C:\Windows\System32\winlogon.exe",
            systemUptimeMilliseconds: 15_000));
    }

    [Fact]
    public void IsForwardedMarkerStaleForCurrentBoot_RejectsPreBootAndExpiredMarkersWhileAcceptingFreshOnes()
    {
        var nowUtc = new DateTimeOffset(2026, 12, 1, 14, 0, 0, TimeSpan.Zero);
        long uptimeMs = 60_000; // OS booted 60s ago at 13:59:00Z (tolerance allows >= 13:58:30Z)

        // Leftover marker written 5 minutes before reboot must be rejected.
        Assert.True(StartupLaunchPolicy.IsForwardedMarkerStaleForCurrentBoot(
            markerTimestampUtc: nowUtc.AddMinutes(-5),
            nowUtc: nowUtc,
            systemUptimeMilliseconds: uptimeMs,
            maxAge: TimeSpan.FromHours(12)));

        // Marker written 5 seconds ago in current boot session within TTL is accepted.
        Assert.False(StartupLaunchPolicy.IsForwardedMarkerStaleForCurrentBoot(
            markerTimestampUtc: nowUtc.AddSeconds(-5),
            nowUtc: nowUtc,
            systemUptimeMilliseconds: uptimeMs,
            maxAge: TimeSpan.FromMinutes(2)));

        // Marker written in current long-running session but past its 2-minute TTL is rejected.
        Assert.True(StartupLaunchPolicy.IsForwardedMarkerStaleForCurrentBoot(
            markerTimestampUtc: nowUtc.AddMinutes(-3),
            nowUtc: nowUtc,
            systemUptimeMilliseconds: 3_600_000,
            maxAge: TimeSpan.FromMinutes(2)));
    }

    [Fact]
    public void CompanionHostBootValidation_RejectsDeadRecycledOrMismatchedPrimaryPidAndOptsOutOfOsRestart()
    {
        // Dead main PID from prior OS session -> rejected.
        Assert.False(App.IsValidCompanionMainProcess(
            mainProcessId: 8420,
            currentProcessId: 9100,
            isMainProcessAlive: false,
            queriedMainExecutablePath: null,
            primaryOwnerProcessId: 4200,
            out string deadReason));
        Assert.Equal("main-process-not-alive", deadReason);

        // PID recycled at boot by a system process -> rejected even if primary owner hasn't written yet.
        Assert.False(App.IsValidCompanionMainProcess(
            mainProcessId: 8420,
            currentProcessId: 9100,
            isMainProcessAlive: true,
            queriedMainExecutablePath: @"C:\Windows\System32\svchost.exe",
            primaryOwnerProcessId: null,
            out string recycledReason));
        Assert.Contains("recycled-pid-image", recycledReason, StringComparison.Ordinal);

        // Live DeskBox PID from another instance that does NOT match PrimaryInstanceOwner -> rejected.
        Assert.False(App.IsValidCompanionMainProcess(
            mainProcessId: 8420,
            currentProcessId: 9100,
            isMainProcessAlive: true,
            queriedMainExecutablePath: @"C:\Program Files\DeskBox\DeskBox.exe",
            primaryOwnerProcessId: 4200,
            out string mismatchReason));
        Assert.Contains("primary-owner-mismatch", mismatchReason, StringComparison.Ordinal);

        // Live matching primary DeskBox.exe -> accepted.
        Assert.True(App.IsValidCompanionMainProcess(
            mainProcessId: 4200,
            currentProcessId: 9100,
            isMainProcessAlive: true,
            queriedMainExecutablePath: @"C:\Program Files\DeskBox\DeskBox.exe",
            primaryOwnerProcessId: 4200,
            out string okReason));
        Assert.Equal(string.Empty, okReason);

        string settingsHostSource = File.ReadAllText(TestPaths.FromRepository("src/DeskBox/App.SettingsHost.cs"));
        string studioHostSource = File.ReadAllText(TestPaths.FromRepository("src/DeskBox/App.StudioHost.cs"));
        Assert.Contains("OptOutCompanionProcessFromOsRestart();", settingsHostSource, StringComparison.Ordinal);
        Assert.Contains("ValidateLiveCompanionMainProcess(_settingsHostMainProcessId", settingsHostSource, StringComparison.Ordinal);
        Assert.Contains("OptOutCompanionProcessFromOsRestart();", studioHostSource, StringComparison.Ordinal);
        Assert.Contains("ValidateLiveCompanionMainProcess(_studioHostMainProcessId", studioHostSource, StringComparison.Ordinal);
    }
}
