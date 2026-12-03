using DeskBox.Platform;
using DeskBox.Services;
using Microsoft.Windows.AppLifecycle;

namespace DeskBox;

public partial class App
{
    private static bool DetectConstructorStartupLaunch(string[] commandLineArgs)
    {
        string? packagedStartupOrLaunchArgs =
            SingleInstanceAndActivationInterop.TryGetPackagedProtocolUri(Log) ??
            TryGetPackagedLaunchArguments();
        if (StartupLaunchPolicy.IsStartupLaunch(
                commandLineArgs,
                packagedStartupOrLaunchArgs,
                IsStartupTaskActivation()))
        {
            return true;
        }

        if (commandLineArgs.Length <= 1)
        {
            int? parentPid = TryGetParentProcessId(Environment.ProcessId, out uint rawParentPid) && rawParentPid != 0
                ? (int)rawParentPid
                : null;
            long effectiveSessionUptimeMs = GetEffectiveCurrentSessionUptimeMilliseconds(
                DateTimeOffset.UtcNow,
                parentPid);
            if (effectiveSessionUptimeMs <= StartupLaunchPolicy.MaxImplicitOsLogonUptimeMilliseconds &&
                StartupLaunchPolicy.IsImplicitOsLogonBareLaunch(
                    commandLineArgs,
                    packagedStartupOrLaunchArgs,
                    parentPid is > 0
                        ? SingleInstanceAndActivationInterop.TryQueryProcessExecutablePath(parentPid.Value)
                        : null,
                    effectiveSessionUptimeMs))
            {
                Log("[Startup] Implicit OS logon bare launch classified as silent startup launch");
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Clamps kernel uptime (<see cref="Environment.TickCount64"/>) by the age of the
    /// current interactive shell (<c>explorer.exe</c>) or logon parent process so
    /// Windows 10/11 Fast Startup (<c>Hiberboot</c>) — which keeps <c>TickCount64</c>
    /// across hybrid shutdowns — still accurately bounds the current user logon session.
    /// </summary>
    internal static long GetEffectiveCurrentSessionUptimeMilliseconds(
        DateTimeOffset nowUtc,
        int? logonParentPid = null)
    {
        long effectiveMs = Math.Max(0L, Environment.TickCount64);
        try
        {
            IntPtr shellHwnd = Win32Helper.GetShellWindow();
            if (shellHwnd != IntPtr.Zero)
            {
                _ = Win32Helper.GetWindowThreadProcessId(shellHwnd, out uint shellPid);
                if (shellPid != 0 &&
                    Kernel32NativeMethods.TryGetProcessAgeMilliseconds((int)shellPid, nowUtc, out long shellAgeMs))
                {
                    effectiveMs = Math.Min(effectiveMs, shellAgeMs);
                }
            }
            else if (logonParentPid is > 0 &&
                     Kernel32NativeMethods.TryGetProcessAgeMilliseconds(logonParentPid.Value, nowUtc, out long parentAgeMs))
            {
                effectiveMs = Math.Min(effectiveMs, parentAgeMs);
            }
        }
        catch
        {
        }

        return effectiveMs;
    }

    internal static string? TryQueryCurrentParentExecutablePath()
    {
        try
        {
            if (!TryGetParentProcessId(Environment.ProcessId, out uint parentProcessId) || parentProcessId == 0)
            {
                return null;
            }

            return SingleInstanceAndActivationInterop.TryQueryProcessExecutablePath((int)parentProcessId);
        }
        catch
        {
            return null;
        }
    }

    private static bool IsStartupTaskActivation()
    {
        if (!AppDistributionService.Current.IsPackaged)
        {
            return false;
        }

        try
        {
            // The platform API does not enter Windows App SDK notification
            // deserialization. Startup detection must also work if notifications
            // cannot be registered on this machine.
            if (Windows.ApplicationModel.AppInstance.GetActivatedEventArgs()?.Kind ==
                Windows.ApplicationModel.Activation.ActivationKind.StartupTask)
            {
                return true;
            }
        }
        catch (Exception ex)
        {
            Log($"Failed to inspect startup-task activation: {ex.Message}");
        }

        try
        {
            return AppInstance.GetCurrent().GetActivatedEventArgs()?.Kind ==
                   ExtendedActivationKind.StartupTask;
        }
        catch
        {
            return false;
        }
    }

    private static void StorePendingJumpListArgument(string argument)
    {
        try
        {
            Directory.CreateDirectory(DeskBoxDataPathService.Current.RootPath);
            File.WriteAllText(PendingJumpListArgumentPath, argument);
            Log($"[JumpList] Forwarded jump list activation to running instance arg={argument}");
        }
        catch (Exception ex)
        {
            Log($"[JumpList] Failed to forward jump list activation: {ex}");
        }
    }

    private static void StorePendingUpdateInstallResult(string outcome)
    {
        try
        {
            Directory.CreateDirectory(DeskBoxDataPathService.Current.RootPath);
            File.WriteAllText(PendingUpdateInstallResultPath, outcome);
            Log($"[Update] Forwarded update install result to running instance outcome={outcome}");
        }
        catch (Exception ex)
        {
            Log($"[Update] Failed to forward update install result: {ex}");
        }
    }

    private static string? TakePendingUpdateInstallResult()
    {
        try
        {
            if (!File.Exists(PendingUpdateInstallResultPath))
            {
                return null;
            }

            DateTimeOffset markerTimestampUtc = new(File.GetLastWriteTimeUtc(PendingUpdateInstallResultPath), TimeSpan.Zero);
            string outcome = File.ReadAllText(PendingUpdateInstallResultPath);
            CustomWidgetStorageFileOps.DeleteFileIfExists(PendingUpdateInstallResultPath);
            DateTimeOffset nowUtc = DateTimeOffset.UtcNow;
            if (StartupLaunchPolicy.IsForwardedMarkerStaleForCurrentBoot(
                    markerTimestampUtc,
                    nowUtc,
                    GetEffectiveCurrentSessionUptimeMilliseconds(nowUtc),
                    TimeSpan.FromMinutes(30)))
            {
                Log($"[Update] Discarded stale forwarded update install result (writtenUtc={markerTimestampUtc:O})");
                return null;
            }

            return NormalizeUpdateInstallOutcome(outcome);
        }
        catch (Exception ex)
        {
            Log($"[Update] Failed to take pending update install result: {ex.Message}");
            return null;
        }
    }

    private static string? TakePendingJumpListArgument()
    {
        try
        {
            if (!File.Exists(PendingJumpListArgumentPath))
            {
                return null;
            }

            DateTimeOffset markerTimestampUtc = new(File.GetLastWriteTimeUtc(PendingJumpListArgumentPath), TimeSpan.Zero);
            string argument = File.ReadAllText(PendingJumpListArgumentPath);
            CustomWidgetStorageFileOps.DeleteFileIfExists(PendingJumpListArgumentPath);
            DateTimeOffset nowUtc = DateTimeOffset.UtcNow;
            if (StartupLaunchPolicy.IsForwardedMarkerStaleForCurrentBoot(
                    markerTimestampUtc,
                    nowUtc,
                    GetEffectiveCurrentSessionUptimeMilliseconds(nowUtc),
                    TimeSpan.FromMinutes(2)))
            {
                Log($"[JumpList] Discarded stale forwarded jump list argument (writtenUtc={markerTimestampUtc:O})");
                return null;
            }

            return string.IsNullOrWhiteSpace(argument) ? null : argument;
        }
        catch (Exception ex)
        {
            Log($"[JumpList] Failed to read forwarded jump list activation: {ex}");
            return null;
        }
    }

    private bool ShouldDiscardPreBootNotificationEnvelopeOnStartup(NativeNotificationActivationEnvelope envelope)
    {
        if (!IsStartupMode || envelope.CreatedAtUtc == default)
        {
            return false;
        }

        DateTimeOffset nowUtc = DateTimeOffset.UtcNow;
        if (!StartupLaunchPolicy.IsForwardedMarkerStaleForCurrentBoot(
                envelope.CreatedAtUtc,
                nowUtc,
                GetEffectiveCurrentSessionUptimeMilliseconds(nowUtc),
                TimeSpan.FromHours(12)))
        {
            return false;
        }

        Log(
            $"[Notification] Discarded pre-boot forwarded activation envelope on startup launch " +
            $"envelope={envelope.EnvelopeId} createdUtc={envelope.CreatedAtUtc:O} sourcePid={envelope.SourceProcessId}");
        return true;
    }
}
