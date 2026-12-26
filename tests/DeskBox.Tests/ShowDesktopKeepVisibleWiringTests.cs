namespace DeskBox.Tests;

public sealed class ShowDesktopKeepVisibleWiringTests
{
    [Fact]
    public void ShellSignalsConvergeAfterTheNativeCallback()
    {
        string handler = Section(ReadSource("src/DeskBox/Views/WidgetWindowBase.Bounds.cs"),
            "private IntPtr DesktopPinnedActivationSubclassProc(", "// ── Bounds management");
        Assert.Contains("manager?.QueueShowDesktopLayerObservation();", handler, StringComparison.Ordinal);
        Assert.Contains("RelativeLayerRestorePolicy.KeepsWidgetsOnDesktop(", handler, StringComparison.Ordinal);
        Assert.DoesNotContain("WidgetLayerService.TryReattach", handler, StringComparison.Ordinal);
        Assert.DoesNotContain("WidgetLayerService.MoveToDesktopBottom(", handler, StringComparison.Ordinal);
        string manager = ReadSource("src/DeskBox/Features/Interaction/WidgetManager.ShowDesktop.cs");
        Assert.Contains("RelativeLayerRestorePolicy.KeepsWidgetsOnDesktop(", manager, StringComparison.Ordinal);
        AssertBefore(manager, "dispatcher.TryEnqueue(", "ObserveShowDesktopLayer(");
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
        // post-commit placement without changing ownership.
        string layer = ReadSource("src/DeskBox/Services/WidgetLayerService.cs");
        string raise = Section(
            layer,
            "public static bool BringGroupToNormalBandWithoutActivation(",
            "private static bool RestoreGroupToDesktopBottomAtomically(");
        Assert.Contains("DetachFromDesktopIconLayerIfNeeded(handle);", raise, StringComparison.Ordinal);
        Assert.DoesNotContain("TryAttachRestingWindowWithoutChangingLevel(", raise, StringComparison.Ordinal);
        Assert.DoesNotContain("RestoreDesktopIconLayer(", raise, StringComparison.Ordinal);

        string zOrder = ReadSource("src/DeskBox/Services/WidgetManager.ZOrder.cs");
        Assert.DoesNotContain("ReattachHeldLeaseHandlesForShowDesktop", zOrder, StringComparison.Ordinal);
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
