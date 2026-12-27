namespace DeskBox.Tests;

public sealed class ShellUiForegroundContractTests
{
    [Fact]
    public void BrokenShortcut_OnlyPromotesItsOwnedNativeDialog()
    {
        string shortcut = ReadSource("src/DeskBox/Helpers/ShortcutHelper.cs");
        string monitor = ReadSource("src/DeskBox/Helpers/ShellUiForegroundMonitor.cs");

        Assert.Contains(
            "using IDisposable foregroundMonitor = ShellUiForegroundMonitor.Start(ownerHwnd);",
            shortcut,
            StringComparison.Ordinal);
        Assert.Contains(
            "requiredOwnerHwnd: ownerHwnd",
            monitor,
            StringComparison.Ordinal);
        Assert.Contains("Win32Helper.BringWindowToFront(dialogHwnd);", monitor, StringComparison.Ordinal);
        Assert.DoesNotContain("Win32Helper.SetWindowTopMost(dialogHwnd)", monitor);
        Assert.Contains("CanAssist(cancellationToken.IsCancellationRequested", monitor);
        Assert.Contains("Win32Helper.SetForegroundWindow(dialogHwnd)", monitor, StringComparison.Ordinal);
        Assert.DoesNotContain("SetWindowTopMost(ownerHwnd)", monitor, StringComparison.Ordinal);
    }

    [Fact]
    public void DialogMonitor_IsBoundedAndDoesNotBlockTheUiThread()
    {
        string monitor = ReadSource("src/DeskBox/Helpers/ShellUiForegroundMonitor.cs");

        Assert.Contains("Task.Run(() => MonitorOwnedDialogAsync(", monitor, StringComparison.Ordinal);
        Assert.Contains("DiscoveryWindow = TimeSpan.FromSeconds(10)", monitor, StringComparison.Ordinal);
        Assert.Contains("Task.Delay(PollInterval, cancellationToken)", monitor, StringComparison.Ordinal);
        Assert.DoesNotContain(".Wait()", monitor, StringComparison.Ordinal);
        Assert.DoesNotContain(".Result", monitor, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false, true, 1, true)]
    [InlineData(false, true, 2, false)]
    [InlineData(false, true, 3, false)]
    [InlineData(false, true, 0, false)]
    [InlineData(true, true, 1, false)]
    [InlineData(false, false, 1, false)]
    public void DelayedPromptCannotStealFocus(bool canceled, bool owned, int foreground, bool allowed)
    {
        Assert.Equal(allowed, global::DeskBox.Helpers.ShellUiForegroundMonitor.CanAssist(canceled, owned, foreground, 1, 2));
    }

    private static string ReadSource(string path) =>
        File.ReadAllText(TestPaths.FromRepository(path));
}
