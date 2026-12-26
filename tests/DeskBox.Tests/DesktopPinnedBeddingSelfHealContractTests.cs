namespace DeskBox.Tests;

public sealed class DesktopPinnedBeddingSelfHealContractTests
{
    [Fact]
    public void Watchdog_RequiresConsecutiveConfirmationsBeforeRepairing()
    {
        string manager = File.ReadAllText(TestPaths.FromRepository(
            "src/DeskBox/Services/WidgetManager.ZOrder.cs"));
        string verify = SliceMethod(
            manager,
            "private void VerifyDesktopPinnedBedding",
            "private void RebedDesktopPinnedWidgetGroup");

        Assert.Contains(
            "BeddingLeakConfirmationPolicy.Observe",
            verify,
            StringComparison.Ordinal);
        Assert.Contains(
            "RequiredBeddingLeakConfirmations",
            verify,
            StringComparison.Ordinal);
    }

    [Fact]
    public void Watchdog_SkipsTransientSessionStates()
    {
        string manager = File.ReadAllText(TestPaths.FromRepository(
            "src/DeskBox/Services/WidgetManager.ZOrder.cs"));
        string verify = SliceMethod(
            manager,
            "private void VerifyDesktopPinnedBedding",
            "private void RebedDesktopPinnedWidgetGroup");

        // Raised sessions, layer toggles, interactions, and live expanded
        // leases own the Z-order at that moment; the watchdog must observe
        // and hold, not repair underneath them.
        Assert.Contains("_widgetsRaisedFromTray", verify, StringComparison.Ordinal);
        Assert.Contains("_isTogglingWidgetsDesktopLayer", verify, StringComparison.Ordinal);
        Assert.Contains("_sessionManager.IsInteractionActive", verify, StringComparison.Ordinal);
        Assert.Contains("HasActiveExpandedWidgetLayerLease()", verify, StringComparison.Ordinal);
    }

    [Fact]
    public void Repair_ReusesGroupRestorePrimitive_WithoutBlindBottomFlattening()
    {
        string manager = File.ReadAllText(TestPaths.FromRepository(
            "src/DeskBox/Services/WidgetManager.ZOrder.cs"));
        string rebed = SliceMethod(
            manager,
            "private void RebedDesktopPinnedWidgetGroup",
            "private void ResetBeddingLeakTracking");

        Assert.Contains(
            "RestoreGroupPreservingForeground",
            rebed,
            StringComparison.Ordinal);
        // The repair path must not issue raw bottom-flattening calls of its
        // own; the group restore checks the committed order before moving.
        Assert.DoesNotContain("SetWindowToBottom", rebed, StringComparison.Ordinal);
        Assert.DoesNotContain("MoveToDesktopBottom", rebed, StringComparison.Ordinal);
    }

    [Fact]
    public void FileOpenDispatch_QueuesABeddingRecheck()
    {
        string opening = File.ReadAllText(TestPaths.FromRepository(
            "src/DeskBox/Controls/WidgetContents/FileSurfaceContent.Opening.cs"));
        string dispatch = SliceMethod(
            opening,
            "private void ClearOpenedItemSelectionAfterDispatch",
            "private void ClearOpenedItemSelection(");

        Assert.Contains(
            "QueueDesktopPinnedBeddingRecheck",
            dispatch,
            StringComparison.Ordinal);
        Assert.Contains("file-open-dispatched", dispatch, StringComparison.Ordinal);
    }

    [Fact]
    public void DisplayTopologyRestore_QueuesABeddingRecheck()
    {
        string manager = File.ReadAllText(TestPaths.FromRepository(
            "src/DeskBox/Services/WidgetManager.cs"));
        string restore = SliceMethod(
            manager,
            "public async Task<bool> RestoreWidgetPositionsAsync",
            "private static bool HasUsableWorkArea");

        Assert.Contains(
            "QueueDesktopPinnedBeddingRecheck",
            restore,
            StringComparison.Ordinal);
        Assert.Contains("display-topology-restored", restore, StringComparison.Ordinal);
    }

    [Fact]
    public void ClickAndGroupRestoresShareHostPlacementBeforeAnyUnattachedFallback()
    {
        string layerService = File.ReadAllText(TestPaths.FromRepository(
            "src/DeskBox/Services/WidgetLayerService.cs"));
        string single = SliceMethod(
            layerService,
            "public static bool MoveToDesktopBottom(",
            "internal static IntPtr ClearTopMostPreservingForeground(");
        string group = SliceMethod(
            layerService,
            "private static bool RestoreGroupToDesktopBottomAtomically(",
            "private static IntPtr FindLowestForeignWindowAnchor(");
        foreach (string path in new[] { single, group })
        {
            Assert.Contains("GetRestingDesktopView()", path, StringComparison.Ordinal);
            Assert.Contains("return RestoreDesktopIconLayer(", path, StringComparison.Ordinal);
        }
        string attach = SliceMethod(layerService,
            "private static bool TryAttachToDesktopIconView(",
            "private static void DetachFromDesktopIconLayerIfNeeded");
        Assert.DoesNotContain("Win32Helper.HWND_BOTTOM", attach, StringComparison.Ordinal);
    }

    private static string SliceMethod(string source, string startMarker, string endMarker)
    {
        int start = source.IndexOf(startMarker, StringComparison.Ordinal);
        int end = source.IndexOf(endMarker, start, StringComparison.Ordinal);
        Assert.True(start >= 0 && end > start);
        return source[start..end];
    }
}
