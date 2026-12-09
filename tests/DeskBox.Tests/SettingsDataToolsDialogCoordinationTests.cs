namespace DeskBox.Tests;

/// <summary>
/// The Todo export flow in the settings window's data-tools partial is an
/// async-void handler that spans a store load and a save picker, so another
/// dialog (update prompt, failure notice) can hold the XamlRoot by the time
/// its own dialogs open. Both must go through the window's dialog
/// coordinator, which waits for a free root; a raw ShowAsync throws
/// "only a single ContentDialog can be open" past the handler and the user's
/// click silently does nothing — after the file was already exported.
/// </summary>
public sealed class SettingsDataToolsDialogCoordinationTests
{
    [Fact]
    public void TodoExportDialogs_RouteThroughTheDialogCoordinator()
    {
        string source = File.ReadAllText(
            TestPaths.FromRepository("src/DeskBox/Views/SettingsWindow.DataTools.cs"));

        Assert.Contains("ShowDialogWhenFreeAsync(() => configDialog)", source, StringComparison.Ordinal);
        Assert.Contains("ShowDialogWhenFreeAsync(() => doneDialog)", source, StringComparison.Ordinal);
        Assert.DoesNotContain("configDialog.ShowAsync()", source, StringComparison.Ordinal);
        Assert.DoesNotContain("doneDialog.ShowAsync()", source, StringComparison.Ordinal);
    }
}
