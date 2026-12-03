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

        if (TryEscapeUnexpectedSparsePackageIdentityBeforeXaml(args))
        {
            return 0;
        }

        if (App.TryForwardSameChannelSecondaryLaunchBeforeXaml(out int secondaryExitCode))
        {
            return secondaryExitCode;
        }

        ComWrappersSupport.InitializeComWrappers();
        Application.Start(_params =>
        {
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
