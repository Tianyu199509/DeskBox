using DeskBox.Models;

namespace DeskBox.Tests;

public sealed class FileWidgetCloseFlowTests
{
    [Fact]
    public void FileTitleClose_SkipsActivationAndDefersOnlyTheHide()
    {
        var bounds = File.ReadAllText(TestPaths.FromRepository("src/DeskBox/Views/WidgetWindowBase.Bounds.cs"));
        int root = bounds.IndexOf("private void RootElement_PointerPressedForDesktopPinnedLayer(", StringComparison.Ordinal);
        int skip = bounds.IndexOf("IsFileCloseButtonSource(args.OriginalSource)", root, StringComparison.Ordinal);
        int activate = bounds.IndexOf("TryAllowDesktopPinnedPointerActivation(HWnd)", root, StringComparison.Ordinal);
        Assert.InRange(skip, root, activate - 1);
        Assert.Contains("return;", bounds[skip..activate], StringComparison.Ordinal);

        var commands = File.ReadAllText(TestPaths.FromRepository("src/DeskBox/Views/ContentWidgetWindow.Commands.cs"));
        int start = commands.IndexOf("private void CloseButton_Click(", StringComparison.Ordinal);
        int hide = commands.IndexOf("HideWindow();", start, StringComparison.Ordinal);
        string beforeHide = commands[start..hide];
        Assert.Contains("FeatureWidgetSettings.IsFeatureWidget(_config.WidgetKind)", beforeHide, StringComparison.Ordinal);
        Assert.Contains("GetWidgetGroupPresentation(_config.Id) is null", beforeHide, StringComparison.Ordinal);
        Assert.Contains("UiDispatch.PostAfterCallback", beforeHide, StringComparison.Ordinal);
        Assert.Contains("IsCurrentWindowInteraction(generation)", beforeHide, StringComparison.Ordinal);
        Assert.DoesNotContain("RemoveWidgetAsync", beforeHide, StringComparison.Ordinal);
    }

    [Fact]
    public void Hiding_DoesNotReattachToExplorerOrRunTwoCompactVisibilityCallbacks()
    {
        var host = File.ReadAllText(TestPaths.FromRepository("src/DeskBox/Views/ContentWidgetWindow.xaml.cs"));
        int start = host.IndexOf("public void HideWindow()", StringComparison.Ordinal);
        int end = host.IndexOf("public void CloseWindow()", start, StringComparison.Ordinal);
        var hide = host[start..end];
        Assert.Contains("InvalidateWindowInteractions();", hide, StringComparison.Ordinal);
        Assert.DoesNotContain("WidgetLayerService.ClearTopMost(", hide, StringComparison.Ordinal);
        int suppress = hide.IndexOf("SuppressAppWindowCompactVisibilityNotification = true;", StringComparison.Ordinal);
        int nativeHide = hide.IndexOf("AppWindow.Hide();", StringComparison.Ordinal);
        int restore = hide.IndexOf("SuppressAppWindowCompactVisibilityNotification = wasSuppressed;", StringComparison.Ordinal);
        Assert.True(suppress >= 0 && suppress < nativeHide && nativeHide < restore);
        Assert.Contains("NotifyCompactHostVisibilityChanged(false);", hide[restore..], StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true, 0, true)]   // proven-empty managed folder: close directly
    [InlineData(true, 1, false)]  // folder has entries: keep the selection flyout
    [InlineData(true, null, false)] // count failed: fail closed, keep the flyout
    [InlineData(false, 0, false)] // not a managed folder: keep the flyout
    [InlineData(false, null, false)]
    public void ShouldCloseEmptyManagedFolderDirectly_OnlyForProvenEmptyManagedFolder(
        bool canCleanupManagedStorage,
        int? managedFolderEntryCount,
        bool expected)
    {
        Assert.Equal(
            expected,
            FileWidgetCloseFlowPolicy.ShouldCloseEmptyManagedFolderDirectly(
                canCleanupManagedStorage,
                managedFolderEntryCount));
    }
}
