using DeskBox.Contracts;
using DeskBox.Models;
using DeskBox.Platform;
using DeskBox.Services;

namespace DeskBox.Tests;

public sealed class RelativeLayerRestorePolicyTests
{
    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, true, true)]
    [InlineData(true, false, true)]
    [InlineData(true, true, true)]
    public void DesktopAttachment_RespectsDynamicPreferenceButAlwaysPinsPinnedMode(
        bool usesDesktopPinnedMode,
        bool keepVisibleOnShowDesktop,
        bool expected)
    {
        Assert.Equal(
            expected,
            RelativeLayerRestorePolicy.ShouldAttachToDesktop(
                usesDesktopPinnedMode,
                keepVisibleOnShowDesktop));
    }

    [Fact]
    public void RegularForegroundPage_PlacesWidgetDirectlyBehindIt()
    {
        RelativeLayerRestoreDisposition disposition = RelativeLayerRestorePolicy.Decide(
            hasForeground: true,
            foregroundIsDesktopShell: false,
            foregroundIsSelf: false,
            foregroundIsDeskBox: false);

        Assert.Equal(RelativeLayerRestoreDisposition.BehindForeground, disposition);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public void MissingOrDesktopForeground_ReturnsWidgetToDesktopBottom(
        bool hasForeground,
        bool foregroundIsDesktopShell)
    {
        RelativeLayerRestoreDisposition disposition = RelativeLayerRestorePolicy.Decide(
            hasForeground,
            foregroundIsDesktopShell,
            foregroundIsSelf: false,
            foregroundIsDeskBox: false);

        Assert.Equal(RelativeLayerRestoreDisposition.DesktopBottom, disposition);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void DeskBoxForeground_PreservesPeerOrder(
        bool foregroundIsSelf,
        bool foregroundIsDeskBox)
    {
        RelativeLayerRestoreDisposition disposition = RelativeLayerRestorePolicy.Decide(
            hasForeground: true,
            foregroundIsDesktopShell: false,
            foregroundIsSelf,
            foregroundIsDeskBox);

        Assert.Equal(RelativeLayerRestoreDisposition.PreservePeerOrder, disposition);
    }

    [Theory]
    [InlineData(DynamicClickRaiseScopes.Single, false, true)]
    [InlineData(DynamicClickRaiseScopes.CurrentDisplay, true, true)]
    [InlineData(DynamicClickRaiseScopes.AllDisplays, true, false)]
    [InlineData(DynamicClickRaiseScopes.Group, true, false)]
    public void ClickRaiseScope_DistinguishesPeerRaiseAndPerMonitorFiltering(
        string scope,
        bool expectedPeerRaise,
        bool expectedScopeToMonitor)
    {
        Assert.Equal(expectedPeerRaise, RelativeLayerRestorePolicy.UsesPeerClickRaise(scope));
        Assert.Equal(expectedScopeToMonitor, RelativeLayerRestorePolicy.ShouldScopeRaiseToMonitor(scope));
    }

    [Fact]
    public void PartitionByMonitor_SeparatesSameDisplayBehindForegroundFromOtherDisplays()
    {
        IntPtr display1 = new(0x1001);
        IntPtr display2 = new(0x1002);
        var widgets = new (string Id, IntPtr Monitor)[]
        {
            ("w-display1-a", display1),
            ("w-display2-active", display2),
            ("w-unknown", IntPtr.Zero),
            ("w-display1-b", display1),
        };

        (var sameMonitor, var otherMonitors) = RelativeLayerRestorePolicy.PartitionByMonitor(
            widgets,
            targetMonitor: display2,
            static item => item.Monitor);

        Assert.Equal(["w-display2-active", "w-unknown"], sameMonitor.Select(static x => x.Id).ToArray());
        Assert.Equal(["w-display1-a", "w-display1-b"], otherMonitors.Select(static x => x.Id).ToArray());

        List<(string Id, IntPtr Monitor)> blankDesktopFiltered = RelativeLayerRestorePolicy.FilterToMonitor(
            widgets,
            targetMonitor: display1,
            static item => item.Monitor);
        Assert.Equal(["w-display1-a", "w-display1-b"], blankDesktopFiltered.Select(static x => x.Id).ToArray());
    }

    [Theory]
    [InlineData("Shell_TrayWnd", false, true)]
    [InlineData("Shell_SecondaryTrayWnd", true, true)]
    [InlineData("NotifyIconOverflowWindow", true, true)]
    [InlineData("XamlExplorerHostIslandWindow", true, true)]
    [InlineData("MultitaskingViewFrame", true, true)]
    [InlineData("Windows.UI.Core.CoreWindow", true, true)]
    [InlineData("Windows.UI.Core.CoreWindow", false, false)]
    [InlineData("ApplicationFrameWindow", true, false)]
    [InlineData("ETMAIN", false, false)]
    public void IsShellOrSystemOverlayWindowClass_IdentifiesTaskbarAndShellOverlaysOnly(
        string className,
        bool isTopMost,
        bool expected)
    {
        Assert.Equal(
            expected,
            RelativeLayerRestorePolicy.IsShellOrSystemOverlayWindowClass(className, isTopMost));
    }

    [Fact]
    public void IsTaskbarShowDesktopCornerHit_AllowsShowDesktopSliverWhileRejectingAppIconsAndStartButton()
    {
        var horizontalTaskbar = new Win32Helper.RECT
        {
            Left = 0,
            Top = 1392,
            Right = 2560,
            Bottom = 1440,
        };

        // Rightmost Show Desktop sliver on LTR horizontal taskbar -> allowed.
        Assert.True(RelativeLayerRestorePolicy.IsTaskbarShowDesktopCornerHit(
            "ReBarWindow32",
            horizontalTaskbar,
            new Win32Helper.POINT { X = 2554, Y = 1416 },
            isRightToLeftLayout: false));

        // Classic / StartAllBack dedicated Show Desktop button class -> allowed.
        Assert.True(RelativeLayerRestorePolicy.IsTaskbarShowDesktopCornerHit(
            "TrayShowDesktopButtonWClass",
            horizontalTaskbar,
            new Win32Helper.POINT { X = 2520, Y = 1416 },
            isRightToLeftLayout: false));

        // Clicking Start button or a pinned taskbar app icon -> rejected so StartAllBack
        // app-switching never lets an unsolicited DefView owner-band lift slip through.
        Assert.False(RelativeLayerRestorePolicy.IsTaskbarShowDesktopCornerHit(
            "Start",
            horizontalTaskbar,
            new Win32Helper.POINT { X = 18, Y = 1416 },
            isRightToLeftLayout: false));
        Assert.False(RelativeLayerRestorePolicy.IsTaskbarShowDesktopCornerHit(
            "MSTaskListWClass",
            horizontalTaskbar,
            new Win32Helper.POINT { X = 520, Y = 1416 },
            isRightToLeftLayout: false));

        // RTL horizontal taskbar puts Show Desktop at the left edge.
        Assert.True(RelativeLayerRestorePolicy.IsTaskbarShowDesktopCornerHit(
            "Windows.UI.Composition.DesktopWindowContentBridge",
            horizontalTaskbar,
            new Win32Helper.POINT { X = 8, Y = 1416 },
            isRightToLeftLayout: true));
    }

    [Fact]
    public void Migration19To20_UpgradesLegacyGroupDefaultToCurrentDisplay_PreservingSingleAndExplicitAllDisplays()
    {
        var legacyGroup = new AppSettings { SchemaVersion = 19 };
        legacyGroup.WidgetShell.DynamicClickRaiseScope = DynamicClickRaiseScopes.Group;
        (AppSettings migratedGroup, bool appliedGroup) =
            new SettingsMigrationPipeline().RunMigrationsOnCopy(legacyGroup);
        Assert.True(appliedGroup);
        Assert.Equal(SettingsMigrationPipeline.CurrentSchemaVersion, migratedGroup.SchemaVersion);
        Assert.Equal(DynamicClickRaiseScopes.CurrentDisplay, migratedGroup.WidgetShell.DynamicClickRaiseScope);

        var explicitSingle = new AppSettings { SchemaVersion = 19 };
        explicitSingle.WidgetShell.DynamicClickRaiseScope = DynamicClickRaiseScopes.Single;
        (AppSettings migratedSingle, bool appliedSingle) =
            new SettingsMigrationPipeline().RunMigrationsOnCopy(explicitSingle);
        Assert.True(appliedSingle);
        Assert.Equal(SettingsMigrationPipeline.CurrentSchemaVersion, migratedSingle.SchemaVersion);
        Assert.Equal(DynamicClickRaiseScopes.Single, migratedSingle.WidgetShell.DynamicClickRaiseScope);

        var explicitAllDisplays = new AppSettings { SchemaVersion = 19 };
        explicitAllDisplays.WidgetShell.DynamicClickRaiseScope = DynamicClickRaiseScopes.AllDisplays;
        (AppSettings migratedAll, bool appliedAll) =
            new SettingsMigrationPipeline().RunMigrationsOnCopy(explicitAllDisplays);
        Assert.True(appliedAll);
        Assert.Equal(SettingsMigrationPipeline.CurrentSchemaVersion, migratedAll.SchemaVersion);
        Assert.Equal(DynamicClickRaiseScopes.AllDisplays, migratedAll.WidgetShell.DynamicClickRaiseScope);
    }

    [Fact]
    public void MultiMonitorBehindForeground_NeverMapsTopMostForegroundToHwndTopAndSinksOtherMonitors()
    {
        string layerSource = File.ReadAllText(
            TestPaths.FromRepository("src/DeskBox/Services/WidgetLayerService.cs"));
        string zOrderSource = File.ReadAllText(
            TestPaths.FromRepository("src/DeskBox/Services/WidgetManager.ZOrder.cs"));

        int groupBehindStart = layerSource.IndexOf(
            "case RelativeLayerRestoreDisposition.BehindForeground:",
            layerSource.IndexOf("internal static bool RestoreGroupPreservingForeground(", StringComparison.Ordinal),
            StringComparison.Ordinal);
        int groupBehindEnd = layerSource.IndexOf("default:", groupBehindStart, StringComparison.Ordinal);
        string groupBehind = layerSource[groupBehindStart..groupBehindEnd];

        Assert.DoesNotContain("Win32Helper.HWND_TOP", groupBehind, StringComparison.Ordinal);
        Assert.Contains("RelativeLayerRestorePolicy.PartitionByMonitor(", groupBehind, StringComparison.Ordinal);
        Assert.Contains("RestoreGroupToDesktopBottomAtomically(", groupBehind, StringComparison.Ordinal);
        Assert.Contains("ResolveSameMonitorBehindForegroundAnchor(", groupBehind, StringComparison.Ordinal);

        Assert.Contains("UsesDynamicAllDisplaysClickRaiseMode()", zOrderSource, StringComparison.Ordinal);
        Assert.Contains("RelativeLayerRestorePolicy.FilterToMonitor(", zOrderSource, StringComparison.Ordinal);
    }

    [Fact]
    public void ShowDesktopMinimizeSuppression_ProtectsFocusedWidgetsUnlessQuickReveal()
    {
        Assert.True(RelativeLayerRestorePolicy.ShouldSuppressSystemMinimize(
            keepVisibleOnShowDesktop: true,
            isQuickRevealMode: false));
        Assert.False(RelativeLayerRestorePolicy.ShouldSuppressSystemMinimize(
            keepVisibleOnShowDesktop: true,
            isQuickRevealMode: true));
        Assert.False(RelativeLayerRestorePolicy.ShouldSuppressSystemMinimize(
            keepVisibleOnShowDesktop: false,
            isQuickRevealMode: false));

        Assert.True(RelativeLayerRestorePolicy.ShouldReattachDetachedWidgetForShowDesktop(
            keepVisibleOnShowDesktop: true,
            isQuickRevealMode: false,
            isDesktopHostTopMost: true,
            isOwnedByDesktopShell: false));
        Assert.False(RelativeLayerRestorePolicy.ShouldReattachDetachedWidgetForShowDesktop(
            keepVisibleOnShowDesktop: true,
            isQuickRevealMode: false,
            isDesktopHostTopMost: true,
            isOwnedByDesktopShell: true));
        Assert.False(RelativeLayerRestorePolicy.ShouldReattachDetachedWidgetForShowDesktop(
            keepVisibleOnShowDesktop: true,
            isQuickRevealMode: false,
            isDesktopHostTopMost: false,
            isOwnedByDesktopShell: false));
    }
}
