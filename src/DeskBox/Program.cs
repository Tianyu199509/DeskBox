using DeskBox.Platform;
using DeskBox.Services;
using DeskBox.Services.ShellIntegration;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using WinRT;

namespace DeskBox;

internal static class DeskBoxMainProgram
{
    private const string EscapedSparseIdentitySentinelArg = "--escaped-sparse-identity";

    [STAThread]
    private static int Main(string[] args)
    {
        // Pre-retirement health probe. It must not construct App, register
        // global services, migrate settings or interfere with a running user.
        if (args is ["--verify-installed-payload"])
        {
            string root = AppContext.BaseDirectory;
            return new[] { "DeskBox.exe", "DeskBox.Updater.exe", "DeskBox.ThumbnailProxy.exe", "deskbox_native.dll" }
                .All(file => File.Exists(Path.Combine(root, file))) &&
                AppUpdateService.GetCurrentAppVersion() != "0.0.0" ? 0 : 12;
        }

        // Store packages do not contain DeskBox.Updater. This role must never
        // activate XAML, signal the tray or take the primary-instance mutex.
        if (CrashRecovery.TryWatch(args, out int watchResult))
            return watchResult;

        if (DirectShellSparsePackageRegistrar.TryHandleUninstallCli(args, out int sparseUninstallExitCode))
        {
            return sparseUninstallExitCode;
        }

        if (DeskBoxAgentCliEntry.TryIntercept(args, out int cliExitCode))
        {
            return cliExitCode;
        }

#if DESKBOX_PGO_INSTRUMENTATION
        if (PgoProfileSeedRunner.TryIntercept(args, out int pgoExitCode))
        {
            return pgoExitCode;
        }
#endif

        // A native startup failure can precede the App constructor and its log worker.
        // Flush just these logon checkpoints so a WER process ID can be matched.
        string? startupSource = null;
        if (args.Contains("--startup", StringComparer.OrdinalIgnoreCase))
        {
            // Only log source values emitted by DeskBox, never arbitrary launch arguments.
            string? sourceArgument = Array.Find(args, static arg => arg is
                "--startup-source=scheduled-task" or "--startup-source=run" or "--startup-source=restart");
            startupSource = sourceArgument?["--startup-source=".Length..] ?? "unspecified";
        }

        // Resolve an offline custom root before App snapshots the log and
        // activation paths, and before a waiting launch can own the mutex.
        if (startupSource is not null && DeskBoxDataPathService.Current.IsConfiguredCustomRootUnavailable)
        {
            bool ready = StartupRecovery.WaitForDataVolume(
                () => DeskBoxDataPathService.Current.IsConfiguredCustomRootUnavailable,
                Thread.Sleep, DeskBoxDataPathService.ResetCurrentInstance);
            App.Log($"[Startup] pid={Environment.ProcessId} dataVolumeRecovered={ready}");
        }

        void LogStartupPhase(string phase)
        {
            if (startupSource is null)
                return;
            DateTimeOffset now = DateTimeOffset.UtcNow;
            long age = Kernel32NativeMethods.TryGetProcessAgeMilliseconds(Environment.ProcessId, now, out long ms)
                ? ms : -1;
            App.Log($"[Startup] pid={Environment.ProcessId} source={startupSource} phase={phase} " +
                $"processAgeMs={age} sessionAgeEstimateMs={App.GetEffectiveCurrentSessionUptimeMilliseconds(now)}");
            App.DrainLogQueue();
        }

        LogStartupPhase("entry");
        if (TryEscapeUnexpectedSparsePackageIdentityBeforeXaml(args))
        {
            return 0;
        }

        if (App.TryForwardSameChannelSecondaryLaunchBeforeXaml(out int secondaryExitCode))
        {
            return secondaryExitCode;
        }

        if (startupSource is not null)
        {
            StartupHealth.Begin(startupSource switch
            {
                "scheduled-task" => StartupSource.ScheduledTask,
                "run" => StartupSource.Run,
                "restart" => StartupSource.Restart,
                _ => StartupSource.Unspecified
            });
            int waitMs = StartupRecovery.WaitForShell(StartupHealth.Recovering,
                () => Win32Helper.GetShellWindow() != IntPtr.Zero, Thread.Sleep);
            if (StartupHealth.Recovering)
                App.Log($"[Startup] Recovery launch shellWaitMs={waitMs}");
        }
        ComWrappersSupport.InitializeComWrappers();
        Application.Start(_params =>
        {
            if (startupSource is not null) StartupHealth.Advance(StartupStage.Xaml);
            LogStartupPhase("xaml-dispatcher");
            var context = new DispatcherQueueSynchronizationContext(
                DispatcherQueue.GetForCurrentThread());
            SynchronizationContext.SetSynchronizationContext(context);
            _ = new App();
        });

        return 0;
    }

    private static bool TryEscapeUnexpectedSparsePackageIdentityBeforeXaml(string[] args)
    {
        if (!AppDistributionService.Current.IsPackaged ||
            AppDistributionService.Current.IsStorePackageIdentity ||
            AppDistributionService.Current.IsMicrosoftStore)
        {
            return false;
        }

        foreach (string arg in args)
        {
            if (string.Equals(arg.Trim(), EscapedSparseIdentitySentinelArg, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        string? exePath = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath))
        {
            exePath = Path.Combine(AppContext.BaseDirectory, "DeskBox.exe");
        }

        if (!File.Exists(exePath))
        {
            return false;
        }

        var parts = new List<string>(args.Length + 1);
        foreach (string arg in args)
        {
            if (string.IsNullOrWhiteSpace(arg))
            {
                continue;
            }

            parts.Add(arg.Contains(' ', StringComparison.Ordinal) && !arg.StartsWith('\"')
                ? $"\"{arg}\""
                : arg);
        }

        parts.Add(EscapedSparseIdentitySentinelArg);
        string rebuiltArgs = string.Join(' ', parts);
        return PackagedUnelevatedRelaunch.TryShellExecuteViaExplorer(
            exePath,
            rebuiltArgs,
            Path.GetDirectoryName(exePath));
    }
}
