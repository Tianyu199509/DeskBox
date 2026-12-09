using System;
using System.IO;
using System.Text.RegularExpressions;
using DeskBox.Controls;
using DeskBox.Platform;

namespace DeskBox.Tests;

/// <summary>
/// Regression pins for elevated pointer-drag session teardown and outbound
/// hover feedback in <c>FileSurfaceContent</c>.
/// </summary>
/// <remarks>
/// The methods under test are private instance members of a XAML control and
/// cannot run without WinUI, so the teardown wiring is pinned as source text
/// (structural ordering of the release calls). The pure session state that the
/// wiring must preserve is covered behaviorally through <see cref="FileDragSessionState"/>
/// and <see cref="SourceOriginSnapshot"/>.
/// </remarks>
public sealed class ElevatedPointerDragSessionTeardownTests
{
    [Fact]
    public void Cancel_DetachesSessionThenReleasesResourcesInFinally()
    {
        string engine = Normalize(Source(
            "Controls/WidgetContents/FileSurfaceContent.ElevatedPointerDrag.cs"));
        string cancel = Section(
            engine,
            "private void CancelElevatedPointerDrag()",
            "private static void ReleasePhysicalPointerDragLock(");

        // The session field is cleared before any cleanup so a re-entrant cancel
        // (capture lost raised by a leave callback) is a no-op.
        AssertBefore(cancel, "_elevatedDragSession = null;", "\n        try\n");

        Assert.Contains(
            "        try\n        {\n            ClearHoveredOtherStackPopover(session);\n" +
            "            ClearHoveredOtherWindow(session);",
            cancel,
            StringComparison.Ordinal);

        // Every hover/leave call sits between the try and the finally, and the
        // resource release sits in the finally.
        AssertBefore(cancel, "ClearHoveredOtherWindow(session);", "finally");
        AssertBefore(cancel, "ClearSameSurfaceHoverVisuals(keepStackPopoverIndicator: false);", "finally");
        AssertBefore(cancel, "CompleteStackPopoverDrag();", "finally");
        AssertBefore(cancel, "finally", "ReleaseElevatedSessionResources(session, releasePointer: null);");
        Assert.Equal(
            1,
            CountOf(cancel, "ReleaseElevatedSessionResources(session, releasePointer: null);"));
    }

    [Fact]
    public void AsyncDropCommit_ClearsPopoverAndWindowHoverBeforeEveryResourceRelease()
    {
        string engine = Normalize(Source(
            "Controls/WidgetContents/FileSurfaceContent.ElevatedPointerDrag.cs"));
        string commit = Section(
            engine,
            "private void QueueElevatedAsyncDropCommit(",
            "private async Task ExecuteElevatedAsyncDropCommitAsync(");

        const string release = "ReleaseElevatedSessionResources(session, releasePointer: null);";
        int releaseCount = CountOf(commit, release);
        Assert.Equal(2, releaseCount);

        // The queued path (finally) and the enqueue-failure path must both clear
        // a cross-widget stack popover hover as well as the window hover.
        var guardedRelease = new Regex(
            @"ClearHoveredOtherStackPopover\(session\);\s*ClearHoveredOtherWindow\(session\);\s*" +
            @"ReleaseElevatedSessionResources\(session, releasePointer: null\);",
            RegexOptions.CultureInvariant);
        Assert.Equal(releaseCount, guardedRelease.Matches(commit).Count);

        // A failed enqueue must still release exactly once outside the queued lambda.
        string failureBranch = commit[commit.IndexOf("if (!TryEnqueueTracked(", StringComparison.Ordinal)..];
        Assert.True(
            CountOf(Section(failureBranch, "}))\n        {", "\n    }"), release) == 1);
    }

    [Fact]
    public void DragStarting_ExceptionCancel_CompletesSourceSessionBeforeReturning()
    {
        string surface = Normalize(Source(
            "Controls/WidgetContents/FileSurfaceContent.xaml.cs"));
        string starting = Section(
            surface,
            "private void PrepareSelectedFileDrag(",
            "private bool IsManagedShortcutDrag(");

        int failed = starting.IndexOf("stage=PackageSetupFailed", StringComparison.Ordinal);
        Assert.True(failed >= 0);
        string handler = starting[failed..];

        AssertBefore(
            handler,
            "ActiveDeskBoxDragRegistry.End(_activeDragSessionId);",
            "_sourceDragSession.Complete(_activeDragSessionId);");
        AssertBefore(
            handler,
            "_sourceDragSession.Complete(_activeDragSessionId);",
            "_activeDragSessionId = null;");
        AssertBefore(handler, "_activeDragSessionId = null;", "cancelDrag(\"package-setup-exception\");");
    }

    [Fact]
    public void StackDragStarting_ExceptionCancel_CompletesSourceSessionBeforeReturning()
    {
        // Same shape as the main-surface DragStarting catch, on the collapsed
        // stack tile path: the drag is cancelled here too, so the source
        // session begun a few lines above must be completed in the catch.
        string shellDrag = Normalize(Source(
            "Controls/WidgetContents/FileSurfaceContent.Win10ShellDrag.cs"));
        int prepare = shellDrag.IndexOf(
            "private void PrepareCollapsedStackXamlDrag(",
            StringComparison.Ordinal);
        Assert.True(prepare >= 0);
        int failed = shellDrag.IndexOf("stage=StackPackageSetupFailed", prepare, StringComparison.Ordinal);
        Assert.True(failed > prepare);
        const string cancel = "e.Cancel = true;";
        int cancelled = shellDrag.IndexOf(cancel, failed, StringComparison.Ordinal);
        Assert.True(cancelled > failed);
        string handler = shellDrag[failed..(cancelled + cancel.Length)];

        AssertBefore(
            handler,
            "ActiveDeskBoxDragRegistry.End(_activeDragSessionId);",
            "_sourceDragSession.Complete(_activeDragSessionId);");
        AssertBefore(
            handler,
            "_sourceDragSession.Complete(_activeDragSessionId);",
            "_activeDragSessionId = null;");
        AssertBefore(handler, "_activeDragSessionId = null;", cancel);
    }

    [Fact]
    public void FileDragSessionState_SourceCompletionClearsInFlightState()
    {
        // Behavioral half of the DragStarting pin: completing the cancelled
        // session id must leave no "system drag in progress" behind.
        var session = new FileDragSessionState();
        session.Begin("cancelled-at-start");
        Assert.True(session.IsSystemDragInProgress);

        session.Complete("cancelled-at-start");

        Assert.False(session.IsSystemDragInProgress);
        Assert.False(session.DeferReleaseRecovery());
    }

    [Fact]
    public void OutboundRecycleBinHover_MirrorsReleaseRefusals()
    {
        string engine = Normalize(Source(
            "Controls/WidgetContents/FileSurfaceContent.ElevatedPointerDrag.cs"));

        string observe = Section(
            engine,
            "private string ObserveElevatedOutboundTarget(",
            "private const long OutboundPositiveCacheTtlMs");
        string binHover = Section(
            observe,
            "case ElevatedOutboundTargetKind.RecycleBin:",
            "case ElevatedOutboundTargetKind.UnsupportedShellNamespace:");

        // Both refusals that ExecuteElevatedRecycleBinDropAsync applies at
        // release must already be reflected while hovering.
        AssertBefore(binHover, "session.StackReorderKey", "canDrop = true;");
        AssertBefore(binHover, "IsMoveProtectedSystemOrSharedSource", "canDrop = true;");
        Assert.Equal(1, CountOf(binHover, "canDrop = true;"));

        string release = Section(
            engine,
            "private async Task<bool> ExecuteElevatedRecycleBinDropAsync(",
            "private async Task<bool> ExecuteElevatedShellFolderDropAsync(");
        AssertBefore(release, "session.StackReorderKey", "DeleteDroppedFilesForBinAsync(");
        AssertBefore(release, "IsMoveProtectedSystemOrSharedSource", "DeleteDroppedFilesForBinAsync(");
    }

    // The protection kind is an internal enum, so it travels into the theory
    // as its numeric value (None = 0, SystemOrSharedProtected = 2).
    [Theory]
    [InlineData(0, false, false, false)]
    [InlineData(2, false, false, true)]
    [InlineData(0, true, false, true)]
    [InlineData(0, false, true, true)]
    public void SourceOriginSnapshot_MoveProtectedFlagCoversSharedRootsAndAppExecutionAliases(
        int protectionKind,
        bool hasMoveProtectedRoot,
        bool hasAppExecutionAlias,
        bool expectedMoveProtected)
    {
        // Behavioral half of the RecycleBin hover pin: the single snapshot flag
        // the hover now reads is a superset of the old AppExecutionAlias-only check.
        var origin = new SourceOriginSnapshot(
            (InboundSourceProtectionKind)protectionKind,
            hasMoveProtectedRoot,
            HasUnhydratedCloudPlaceholder: false,
            HasApplicationCacheSource: false,
            HasTransientTempOrMsixCacheSource: false,
            HasAppExecutionAliasSource: hasAppExecutionAlias);

        Assert.Equal(expectedMoveProtected, origin.IsMoveProtectedSystemOrSharedSource);
        Assert.Equal(
            origin.HasAppExecutionAliasSource,
            origin.IsMoveProtectedSystemOrSharedSource && hasAppExecutionAlias);
    }

    private static string Normalize(string source) =>
        source.ReplaceLineEndings("\n");

    private static string Source(string relative) =>
        File.ReadAllText(TestPaths.FromRepository("src/DeskBox/" + relative));

    private static string Section(string source, string start, string end)
    {
        int first = source.IndexOf(start, StringComparison.Ordinal);
        Assert.True(first >= 0, $"Missing start marker '{start}'.");
        int last = source.IndexOf(end, first + start.Length, StringComparison.Ordinal);
        Assert.True(last > first, $"Missing end marker '{end}' after '{start}'.");
        return source[first..last];
    }

    private static int CountOf(string source, string value)
    {
        int count = 0;
        int index = 0;
        while ((index = source.IndexOf(value, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += value.Length;
        }

        return count;
    }

    private static void AssertBefore(string source, string first, string later)
    {
        int firstIndex = source.IndexOf(first, StringComparison.Ordinal);
        int laterIndex = source.IndexOf(later, firstIndex < 0 ? 0 : firstIndex + first.Length, StringComparison.Ordinal);
        Assert.True(
            firstIndex >= 0 && laterIndex > firstIndex,
            $"Expected '{first}' before '{later}'.");
    }
}
