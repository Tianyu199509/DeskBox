namespace DeskBox.Tests;

/// <summary>
/// Regression for PR-3 finding P3-01 (tray icon never coming back).
/// Startup owns a bounded retry pass for the early-logon race, but every
/// post-startup re-registration used to be a single shell call: the
/// TaskbarCreated handler in NativeTrayIconHost and the unhide path in
/// UpdateTrayIconAppearance. When that one call landed before the new
/// taskbar accepted icons, the icon stayed missing until the process
/// restarted, because the finished startup pass was cached forever
/// (<c>_trayIconCreationTask ??=</c>) and never ran again.
/// </summary>
public sealed class TrayIconRecreationRetryTests
{
    // Rows: finished pass that left the icon missing (window expired / user
    // hid the tray) is not reusable; a running pass is reused whether or not
    // the icon is registered right now (Explorer restarted mid-pass); a
    // finished pass is reusable only while its icon is still registered.
    [Theory]
    [InlineData(true, false, false)]
    [InlineData(false, false, true)]
    [InlineData(false, true, true)]
    [InlineData(true, true, true)]
    public void TrayCreationPass_IsReusedOnlyWhileRunningOrWhileIconIsStillRegistered(
        bool passCompleted,
        bool iconIsCreated,
        bool expected)
    {
        Assert.Equal(
            expected,
            App.TrayCreationPassStillReusable(passCompleted, iconIsCreated));
    }

    [Fact]
    public void StartTrayIconCreationWithRetry_NoLongerCachesAFinishedPassUnconditionally()
    {
        string tray = Read("src/DeskBox/App.Tray.cs");
        string start = Slice(
            tray,
            "private Task<bool> StartTrayIconCreationWithRetry()",
            "private async Task<bool> CreateTrayIconSurfaceWithRetryAsync()");

        // The old form cached the first pass forever, so a pass that ended
        // without an icon (or before a later taskbar restart) never re-ran.
        Assert.DoesNotContain("_trayIconCreationTask ??=", start, StringComparison.Ordinal);
        Assert.Contains("if (existing is null ||", start, StringComparison.Ordinal);
        Assert.Contains("!TrayCreationPassStillReusable(", start, StringComparison.Ordinal);
        Assert.Contains("passCompleted: existing.IsCompleted,", start, StringComparison.Ordinal);
        Assert.Contains("iconIsCreated: _trayHost is { IsCreated: true }", start, StringComparison.Ordinal);
        Assert.Contains("_trayIconCreationTask = existing;", start, StringComparison.Ordinal);
    }

    [Fact]
    public void TaskbarRestart_ReRegistersThroughTheBoundedRetryPass()
    {
        string tray = Read("src/DeskBox/App.Tray.cs");
        string host = Read("src/DeskBox/Platform/NativeTrayIconHost.cs");

        // The host delegates the post-restart re-registration to its owner
        // and only falls back to one bare attempt when no owner is wired.
        string onTaskbarCreated = Slice(
            host,
            "private void OnTaskbarCreated()",
            "private void OnDpiChanged(uint newDpi)");
        Assert.Contains(
            "TaskbarRestartRecovery is { } recover ? recover() : TryCreateIcon()",
            onTaskbarCreated,
            StringComparison.Ordinal);
        Assert.Contains(
            "if (_disposed || !_desiredVisible || _isCreated)",
            onTaskbarCreated,
            StringComparison.Ordinal);

        // The owner routes that request into the same bounded retry pass
        // that covers the early-logon window.
        string createTrayIcon = Slice(
            tray,
            "private void CreateTrayIcon()",
            "private void OnTrayLeftClickRequested()");
        Assert.Contains("TaskbarRestartRecovery = () =>", createTrayIcon, StringComparison.Ordinal);
        Assert.Contains("_ = StartTrayIconCreationWithRetry();", createTrayIcon, StringComparison.Ordinal);
        Assert.Contains("return trayHost.IsCreated;", createTrayIcon, StringComparison.Ordinal);
    }

    [Fact]
    public void LeavingHiddenStyle_UsesTheBoundedRetryPassInsteadOfOneAttempt()
    {
        string tray = Read("src/DeskBox/App.Tray.cs");
        string appearance = Slice(
            tray,
            "private void UpdateTrayIconAppearance()",
            "private Microsoft.UI.Dispatching.DispatcherQueueTimer? _trayMenuPrewarmTimer");

        Assert.Contains("_ = StartTrayIconCreationWithRetry();", appearance, StringComparison.Ordinal);
        Assert.DoesNotContain("_trayHost.TryCreateIcon()", appearance, StringComparison.Ordinal);

        // The hidden branch must keep removing the icon rather than
        // starting a pass behind the user's back.
        string hiddenBranch = Slice(
            appearance,
            "if (style == TrayIconStyleHidden)",
            "_trayHost.DesiredVisible = true;");
        Assert.Contains("_trayHost.DesiredVisible = false;", hiddenBranch, StringComparison.Ordinal);
        Assert.Contains("_trayHost.TryRemoveIcon()", hiddenBranch, StringComparison.Ordinal);
        Assert.DoesNotContain("StartTrayIconCreationWithRetry", hiddenBranch, StringComparison.Ordinal);
    }

    private static string Read(string path) =>
        File.ReadAllText(TestPaths.FromRepository(path));

    private static string Slice(string source, string startMarker, string endMarker)
    {
        int start = source.IndexOf(startMarker, StringComparison.Ordinal);
        Assert.True(start >= 0, $"Start marker not found: {startMarker}");
        int end = source.IndexOf(endMarker, start + startMarker.Length, StringComparison.Ordinal);
        Assert.True(end > start, $"End marker not found: {endMarker}");
        return source[start..end];
    }
}
