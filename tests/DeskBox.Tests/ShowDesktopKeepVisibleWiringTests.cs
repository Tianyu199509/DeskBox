namespace DeskBox.Tests;

/// <summary>
/// With "keep widgets visible on Show Desktop" on, a Win+D still hid every
/// widget but one. The dump could only show that all eight windows were owned
/// by the desktop icon layer afterwards, so these contracts pin the three gaps
/// found in code: the committed switch value reached the manager without any
/// window being re-layered (the settings page's own refresh request does not
/// carry the value), a re-attach during Show Desktop set the owner but left the
/// window under the topmost desktop host, and the bundle did not record native
/// layer facts.
/// </summary>
public sealed class ShowDesktopKeepVisibleWiringTests
{
    [Fact]
    public void ShowDesktopReattach_DefersPlacementUntilAfterTheNativeCallback()
    {
        string layer = ReadSource("src/DeskBox/Services/WidgetLayerService.cs");
        string reattach = Section(layer, "internal static bool TryReattachForShowDesktop(",
            "private static readonly HashSet<IntPtr> s_showDesktopLiftedWindows");
        AssertBefore(reattach, "preserveTopMost: true", "UiDispatch.PostAfterCallback(");
    }

    [Fact]
    public void OwnedWidgetsAreCheckedIndependentlyOfDetachedOwnerRepair()
    {
        string handler = Section(ReadSource("src/DeskBox/Views/WidgetWindowBase.Bounds.cs"),
            "if (message == Win32Helper.WM_WINDOWPOSCHANGING &&", "if (WidgetLayerService.ShouldSuppressUnsolicitedZOrderChange(");
        AssertBefore(handler, "manager?.QueueShowDesktopLayerObservation();", "if (!isOwnedByDesktopShell");
        string app = ReadSource("src/DeskBox/App.CompositorAndCleanup.cs");
        Assert.Contains("DesktopLayerEventsSettled += OnDesktopWindowEventsSettled;", app, StringComparison.Ordinal);
        Assert.Contains("WidgetManager?.ObserveShowDesktopLayer(\"shell-settled\");", app, StringComparison.Ordinal);
    }

    [Fact]
    public void RaisedGroupsStayDetachedFromTheDesktopOwner()
    {
        // Activating a DefView-owned window promotes its whole owner band
        // (#454/#574), and the Dynamic raise band has to stay activatable. A
        // lease that is still held is therefore left detached and covered by
        // the Show Desktop re-attach instead.
        string layer = ReadSource("src/DeskBox/Services/WidgetLayerService.cs");
        string raise = Section(
            layer,
            "public static bool BringGroupToNormalBandWithoutActivation(",
            "private static bool RestoreGroupToDesktopBottomAtomically(");
        Assert.Contains("DetachFromDesktopIconLayerIfNeeded(handle);", raise, StringComparison.Ordinal);
        Assert.DoesNotContain("TryAttachToDesktopIconLayer(", raise, StringComparison.Ordinal);

        string zOrder = ReadSource("src/DeskBox/Services/WidgetManager.ZOrder.cs");
        Assert.DoesNotContain("ReattachHeldLeaseHandlesForShowDesktop", zOrder, StringComparison.Ordinal);
    }

    [Fact]
    public void DemotionTakesBackExactlyTheShowDesktopLifts()
    {
        string bounds = ReadSource("src/DeskBox/Views/WidgetWindowBase.Bounds.cs");
        string handler = Section(
            bounds,
            "private IntPtr DesktopPinnedActivationSubclassProc(",
            "// ── Bounds management");

        Assert.Contains(
            "(IsAtDesktopLayer || WidgetLayerService.WasLiftedForShowDesktop(hWnd))",
            handler,
            StringComparison.Ordinal);
        AssertBefore(
            handler,
            "WidgetLayerService.ClearShowDesktopLift(hWnd);",
            "if (atDesktopLayer && !Win32Helper.IsWindowTopMost(hWnd))");
    }

    [Fact]
    public void DiagnosticsReportTheNativeLayerFacts()
    {
        string bundle = ReadSource("src/DeskBox/Services/DeskBoxDiagnosticsBundleService.cs");
        string hostRecord = Section(
            bundle,
            "public sealed record DeskBoxWidgetHostDiagnostic(",
            "public sealed record DeskBoxTrayQueueDiagnostic(");
        Assert.Contains("bool NativeVisible = true", hostRecord, StringComparison.Ordinal);
        Assert.Contains("bool DesktopOwned = false", hostRecord, StringComparison.Ordinal);
        Assert.Contains("bool TopMost = false", hostRecord, StringComparison.Ordinal);
        Assert.Contains("bool Cloaked = false", hostRecord, StringComparison.Ordinal);

        string diagnostics = ReadSource("src/DeskBox/Services/WidgetManager.Diagnostics.cs");
        Assert.Contains(
            "DesktopOwned: nativeWindow && WidgetLayerService.IsWindowOwnedByDesktopIconLayer(handle)",
            diagnostics,
            StringComparison.Ordinal);
        Assert.Contains(
            "DesktopHostTopMost: WidgetLayerService.IsDesktopHostTopMost()",
            diagnostics,
            StringComparison.Ordinal);

        // A log tail without verbose traces is only readable as a blank when
        // the bundle says whether verbose logging was on.
        string bundleHost = ReadSource("src/DeskBox/App.DiagnosticsBundle.cs");
        Assert.Contains("VerboseLogEnabled: IsVerboseLoggingEnabled", bundleHost, StringComparison.Ordinal);
    }

    [Fact]
    public void UnhandledExceptionsCarryTheHResultAndTheInteractionTrail()
    {
        string app = ReadSource("src/DeskBox/App.xaml.cs");
        Assert.Contains("hr=0x{unhandled.HResult:X8}", app, StringComparison.Ordinal);
        Assert.Contains("InteractionBreadcrumbRecorder.Snapshot()", app, StringComparison.Ordinal);

        string interaction = ReadSource("src/DeskBox/Views/WidgetWindowBase.Interaction.cs");
        string pressed = Section(
            interaction,
            "protected void ResizeBorder_PointerPressedCore(",
            "protected void ResizeBorder_PointerMovedCore(");
        Assert.Contains("\"resize-start\"", pressed, StringComparison.Ordinal);
        Assert.Contains(
            "\"resize-end\"",
            Section(interaction, "private void CompleteWidgetResizeGesture()", "protected void ResizeBorder_PointerCaptureLostCore("),
            StringComparison.Ordinal);
        Assert.Contains(
            "\"drag-start\"",
            Section(interaction, "protected void BeginWindowDragCore(", "protected void ContinueWindowDragCore("),
            StringComparison.Ordinal);
        Assert.Contains(
            "\"drag-end\"",
            Section(interaction, "protected void EndWindowDragCore(", "private static void TryReleasePointerCapture("),
            StringComparison.Ordinal);
    }

    private static string ReadSource(string relativePath) =>
        File.ReadAllText(TestPaths.FromRepository(relativePath));

    private static string Section(string source, string startMarker, string endMarker)
    {
        int start = source.IndexOf(startMarker, StringComparison.Ordinal);
        Assert.True(start >= 0, $"Missing start: {startMarker}");
        int end = source.IndexOf(endMarker, start + startMarker.Length, StringComparison.Ordinal);
        Assert.True(end > start, $"Missing end: {endMarker}");
        return source[start..end];
    }

    private static void AssertBefore(string source, string before, string after)
    {
        int first = source.IndexOf(before, StringComparison.Ordinal);
        int second = source.IndexOf(after, StringComparison.Ordinal);
        Assert.True(first >= 0, $"Missing preceding operation: {before}");
        Assert.True(second > first, $"Expected {after} after {before}");
    }
}
