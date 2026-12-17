using DeskBox.Platform;
using DeskBox.Services;

namespace DeskBox;

public partial class App
{
    private void StartCrashRecovery()
    {
        if (IsShuttingDown || !IsStartupLifelineEstablished || _startupSessionLedger is null ||
            DeskBoxDataPathService.Current.IsDevelopmentRoot ||
            IsAutomatedProbeOrSmokeLaunch(Environment.GetCommandLineArgs()) ||
            System.Diagnostics.Debugger.IsAttached)
            return;

        string app = Path.Combine(AppContext.BaseDirectory, "DeskBox.exe");
        if (!string.Equals(Environment.ProcessPath, app, StringComparison.OrdinalIgnoreCase)) return;
        var distribution = AppDistributionService.Current;
        string observer = distribution.IsMicrosoftStore || distribution.IsStorePackageIdentity
            ? app
            : Path.Combine(AppContext.BaseDirectory, AppExecutablePath.UpdaterCompanionFileName);
        if (!File.Exists(observer)) return;

        CrashRecovery.Arm(observer, Environment.GetCommandLineArgs(), Log);
        _ = CheckRecoveryObserverAsync();
        AppDomain.CurrentDomain.UnhandledException += static (_, args) =>
        {
            if (args.IsTerminating && args.ExceptionObject is Exception error)
                CrashRecovery.Record(ClipboardStep.FatalException, error.HResult);
        };
    }

    private static async Task CheckRecoveryObserverAsync()
    {
        await Task.Delay(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        if (!IsShuttingDown)
            Log($"[Recovery] Crash observer ready={CrashRecovery.Ready} pid={Environment.ProcessId}");
    }
}
