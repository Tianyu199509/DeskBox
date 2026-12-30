using Windows.ApplicationModel.DataTransfer;
using DeskBox.Controls;
using DeskBox.Services;

namespace DeskBox.Tests;

public sealed class InternalArrangementProtocolContractTests
{
    [Theory]
    [InlineData(SettingsService.ManagedDragOutActionFollowWindows, false, false)]
    [InlineData(SettingsService.ManagedDragOutActionFollowWindows, false, true)]
    [InlineData(SettingsService.ManagedDragOutActionFollowWindows, true, false)]
    [InlineData(SettingsService.ManagedDragOutActionFollowWindows, true, true)]
    [InlineData(SettingsService.ManagedDragOutActionMove, false, false)]
    [InlineData(SettingsService.ManagedDragOutActionMove, true, false)]
    [InlineData(SettingsService.ManagedDragOutActionCopy, false, false)]
    [InlineData(SettingsService.ManagedDragOutActionCopy, true, false)]
    public void ResolveDragOutAllowedOperations_NeverReturnsWinUiUnsetSentinelSeven(
        string action,
        bool isWindows11OrNewer,
        bool isProtectedCopyOnly)
    {
        const DataPackageOperation winUiUnsetSentinel =
            DataPackageOperation.Copy | DataPackageOperation.Move | DataPackageOperation.Link;

        DataPackageOperation allowed = FileItemDragPackage.ResolveDragOutAllowedOperations(
            action,
            isWindows11OrNewer,
            sourcePaths: null,
            isProtectedCopyOnly: isProtectedCopyOnly);
        DataPackageOperation preferred = FileItemDragPackage.ResolveDragOutPreferredOperation(
            action,
            sourcePaths: null,
            isProtectedCopyOnly: isProtectedCopyOnly,
            isWindows11OrLater: isWindows11OrNewer);

        if (!isWindows11OrNewer) Assert.Equal(allowed, preferred);
        Assert.NotEqual(winUiUnsetSentinel, allowed);
        Assert.NotEqual(DataPackageOperation.None, allowed);
        if (preferred != DataPackageOperation.None)
        {
            Assert.NotEqual(DataPackageOperation.None, allowed & preferred);
        }
    }

    [Theory]
    [InlineData("FollowWindows", false, false, false, false, DataPackageOperation.Copy)]
    [InlineData("unknown", false, false, false, false, DataPackageOperation.Copy)]
    [InlineData(null, false, false, false, false, DataPackageOperation.Copy)]
    [InlineData("Copy", false, false, false, false, DataPackageOperation.Copy)]
    [InlineData("Move", false, false, false, false, DataPackageOperation.Move)]
    [InlineData("Move", true, false, false, false, DataPackageOperation.Copy)]
    [InlineData("Move", false, true, false, false, DataPackageOperation.Copy)]
    [InlineData("Move", false, false, true, false, DataPackageOperation.Copy)]
    [InlineData("Move", false, false, false, true, DataPackageOperation.Link)]
    public void Win10WinUi_RequestsExactlyTheSingleAdvertisedOperation(
        string? action, bool ctrl, bool retry, bool external, bool alias, DataPackageOperation expected)
    {
        string[] files = [@"C:\samples\example.exe"];
        DataPackageOperation allowed = FileItemDragPackage.ResolveDragOutAllowedOperations(
            action, isWindows11OrLater: false, sourcePaths: files, isProtectedCopyOnly: false,
            appExecLinkProbe: _ => alias, controlPressed: ctrl, oneShotCopyFallback: retry,
            isDefaultCopySpecialMedia: external);
        DataPackageOperation requested = FileItemDragPackage.ResolveDragOutPreferredOperation(
            action, sourcePaths: files, isProtectedCopyOnly: false, appExecLinkProbe: _ => alias,
            controlPressed: ctrl, oneShotCopyFallback: retry, isDefaultCopySpecialMedia: external,
            isWindows11OrLater: false);

        Assert.Equal(expected, allowed);
        Assert.Equal(expected, requested);
    }

    [Fact]
    public void WholeStackHeaderDrag_DoesNotLeakFakeTextPathAndChildTilesGuardSurfacePathData()
    {
        string surfaceSource = File.ReadAllText(TestPaths.FromRepository(
            "src/DeskBox/Controls/WidgetContents/FileSurfaceContent.xaml.cs"));
        Assert.DoesNotContain(
            "e.Data.SetText(stack.Name)",
            surfaceSource,
            StringComparison.Ordinal);

        string itemVisualsSource = File.ReadAllText(TestPaths.FromRepository(
            "src/DeskBox/Controls/WidgetContents/FileSurfaceContent.ItemVisuals.cs"));
        Assert.Contains(
            "if (!payload.HasSurfacePathData)",
            itemVisualsSource,
            StringComparison.Ordinal);
    }

    [Fact]
    public void SingleOwnerHoverArbitration_SuppressesNativeShellVisualsDuringReorderAndLowersTipPriority()
    {
        string surfaceSource = File.ReadAllText(TestPaths.FromRepository(
            "src/DeskBox/Controls/WidgetContents/FileSurfaceContent.xaml.cs"));

        Assert.Contains(
            "if (_isSurfaceReorderDragActive || _stackPopoverDragActive)",
            surfaceSource,
            StringComparison.Ordinal);
        Assert.Contains(
            "DispatcherQueuePriority.Low",
            surfaceSource,
            StringComparison.Ordinal);
    }

    [Fact]
    public void FileDragSourceGuardDataObject_UsesZeroAllocationEnumFormatEtcPassthroughWhenNoPreferredDropEffect()
    {
        string source = File.ReadAllText(TestPaths.FromRepository(
            "src/DeskBox/Controls/FileDragSourceGuardDataObject.cs"));

        Assert.Contains(
            "if (direction != DataDirGet || !_hasPreferredDropEffect || s_preferredDropEffectFormat == 0)",
            source,
            StringComparison.Ordinal);
        Assert.Contains(
            "_inner, direction, enumerator);",
            source,
            StringComparison.Ordinal);
    }
}
