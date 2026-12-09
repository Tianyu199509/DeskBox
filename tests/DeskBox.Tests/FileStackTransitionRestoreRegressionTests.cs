namespace DeskBox.Tests;

/// <summary>
/// Regression for the file stack expand/collapse transition: the member exit
/// animation (opacity 1 → 0) must be restored whenever it played, not only
/// when the projection ends up changing. A directory refresh during the
/// 130 ms exit delay can already collapse the stack, which skips the
/// projection block; the tracking set was then cleared with the visuals still
/// at opacity zero, and WinUI could hand that container to an unrelated file.
/// <para>
/// This is a source-text contract pin, not a behavior test: the transition
/// drives XAML composition visuals that the test host cannot instantiate.
/// </para>
/// </summary>
public sealed class FileStackTransitionRestoreRegressionTests
{
    private const string SourcePath =
        "src/DeskBox/Controls/WidgetContents/FileSurfaceContent.StackAnimations.cs";

    [Fact]
    public void RunStackTransition_RestoresExitAnimationBeforeAndOutsideTheProjectionBlock()
    {
        string method = SliceMethod(
            ReadSource(),
            "private async Task RunStackTransitionAsync(",
            "private void StartStackMemberExitAnimations(");

        // The method opens with an unconditional restore (before any exit
        // animation starts), so slice from the exit guard instead of looking
        // for the first restore call in the whole method. Before the fix the
        // guard only existed inside the projection block, so this slice has
        // no end marker and the test fails.
        string betweenGuardAndProjection = SliceMethod(
            method,
            "if (playedExitAnimation)",
            "if (stack.IsExpanded != expanded ||");

        Assert.Contains(
            "StopAndRestoreStackAnimations();",
            betweenGuardAndProjection,
            StringComparison.Ordinal);

        string projectionBlock = SliceMethod(
            method,
            "if (stack.IsExpanded != expanded ||",
            "ApplyStackProjectionChange(() =>");
        Assert.DoesNotContain(
            "StopAndRestoreStackAnimations();",
            projectionBlock,
            StringComparison.Ordinal);
    }

    [Fact]
    public void RunStackTransition_StillRestoresBeforeApplyingTheProjectionChange()
    {
        string method = SliceMethod(
            ReadSource(),
            "private async Task RunStackTransitionAsync(",
            "private void StartStackMemberExitAnimations(");

        int restoreGuard = IndexOfRequired(method, "if (playedExitAnimation)");
        string betweenGuardAndProjection = SliceMethod(
            method,
            "if (playedExitAnimation)",
            "if (stack.IsExpanded != expanded ||");
        int restoreCall = restoreGuard +
            IndexOfRequired(betweenGuardAndProjection, "StopAndRestoreStackAnimations();");
        int projectionApply = IndexOfRequired(method, "ApplyStackProjectionChange(() =>");

        Assert.True(
            restoreCall < projectionApply,
            "Recycled elements must be restored before they leave the projection.");

        int clearTracked = IndexOfRequired(method, "_animatedStackElements.Clear();");
        Assert.True(
            restoreCall < clearTracked,
            "Tracked elements must be restored before the tracking set is cleared.");
    }

    private static string ReadSource() =>
        File.ReadAllText(TestPaths.FromRepository(SourcePath));

    private static string SliceMethod(string source, string startMarker, string endMarker)
    {
        int start = IndexOfRequired(source, startMarker);
        int end = source.IndexOf(endMarker, start, StringComparison.Ordinal);
        Assert.True(end > start, $"Missing end marker: {endMarker}");
        return source[start..end];
    }

    private static int IndexOfRequired(string source, string marker)
    {
        int index = source.IndexOf(marker, StringComparison.Ordinal);
        Assert.True(index >= 0, $"Missing source marker: {marker}");
        return index;
    }
}
