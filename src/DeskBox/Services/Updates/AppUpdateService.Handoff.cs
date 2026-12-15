using System.Diagnostics;
using DeskBox.Models;

namespace DeskBox.Services;

public sealed partial class AppUpdateService
{
    // Owned by the primary app. The settings process can disappear as soon
    // as it asks to install, without leaving a second shutdown IPC pending.
    internal Func<Func<bool>, bool>? QueueInstallShutdown { get; set; }

    internal AppUpdateInstallResult StartAndMonitorInstaller(ProcessStartInfo startInfo)
    {
        string id = Guid.NewGuid().ToString("N");
        string prefix = @"Local\DeskBox.Install." + id;
        using var ready = new EventWaitHandle(false, EventResetMode.ManualReset, prefix + ".ready");
        var proceed = new EventWaitHandle(false, EventResetMode.ManualReset, prefix + ".proceed");
        Process? helper = null;
        bool watching = false;
        try
        {
            startInfo.ArgumentList.Add("--handoff");
            startInfo.ArgumentList.Add(id);
            helper = Process.Start(startInfo);
            if (helper is null) return AppUpdateInstallResult.Failed("DeskBox.Updater.exe did not start.");

            using var exited = new ManualResetEvent(false);
            void OnExit(object? sender, EventArgs e)
            {
                try { exited.Set(); } catch (ObjectDisposedException) { }
            }
            helper.Exited += OnExit;
            try
            {
                helper.EnableRaisingEvents = true;
                if (WaitHandle.WaitAny([ready, exited], TimeSpan.FromSeconds(6)) != 0 || helper.HasExited)
                    return AppUpdateInstallResult.Failed("Update helper did not acknowledge startup.");
            }
            finally { helper.Exited -= OnExit; }

            bool Commit()
            {
                try
                {
                    return !helper.HasExited && proceed.Set();
                }
                catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception)
                {
                    return false;
                }
            }

            var schedule = QueueInstallShutdown;
            if (!(schedule?.Invoke(Commit) ?? Commit()))
                return AppUpdateInstallResult.Failed("Update shutdown was not scheduled.");
            watching = true;
            _ = ObserveInstallerExitAsync(helper, proceed);
            return AppUpdateInstallResult.Started(shutdownScheduled: schedule is not null);
        }
        finally
        {
            if (!watching)
            {
                proceed.Dispose();
                helper?.Dispose();
            }
        }
    }

    private async Task ObserveInstallerExitAsync(Process helper, EventWaitHandle proceed)
    {
        try
        {
            await helper.WaitForExitAsync().ConfigureAwait(false);
            App.Log($"[Update] Installer helper exited before DeskBox, code={helper.ExitCode}.");
        }
        catch (Exception ex) { App.Log($"[Update] Installer wait failed hr=0x{ex.HResult:X8}"); }
        finally
        {
            proceed.Dispose();
            helper.Dispose();
            Interlocked.CompareExchange(ref _transferState, Idle, Installing);
        }
    }
}
