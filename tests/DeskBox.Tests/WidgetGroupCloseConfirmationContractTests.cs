namespace DeskBox.Tests;

public sealed class WidgetGroupCloseConfirmationContractTests
{
    [Fact]
    public void CloseConfirmation_TransfersInteractionAcrossBothParentMenuPaths()
    {
        string source = File.ReadAllText(TestPaths.FromRepository(
            "src/DeskBox/Views/ContentWidgetWindow.Commands.cs"));

        string appearance = File.ReadAllText(TestPaths.FromRepository(
            "src/DeskBox/Views/ContentWidgetWindow.AppearancePanel.cs"));
        Assert.Contains("QueueCloseWidgetFlyout(closeWidgetFlyoutHandoff);", source);
        Assert.Contains("QueueNext(() => ShowGridSizeEditor(menuLocalization))", source);
        Assert.Contains("pickerHandoff ??= AcquireCloseWidgetFlyoutHandoff();", source);
        Assert.Contains("QueueInteractionGuardedFlyout(pickerHandoff", source);
        Assert.Contains("lease ??= AcquireCloseWidgetFlyoutHandoff();", appearance);
        Assert.Contains("QueueInteractionGuardedFlyout(lease", appearance);
        Assert.Contains("BuildTitleStylePage(menuLocalization, panel)", appearance);
        Assert.Contains("e.OpenWidgetActions", source);
        Assert.Contains("QueueInteractionGuardedFlyout(handoff", source);
        // The recycle-bin confirmation is a third flyout hop after the
        // close-mode selection; it must hold the same interaction handoff
        // or a Smart capsule collapses before it becomes visible.
        Assert.Contains(
            "recycleConfirmationHandoff ??= AcquireCloseWidgetFlyoutHandoff();",
            source,
            StringComparison.Ordinal);
        Assert.Contains(
            "() => ShowDeleteManagedFolderConfirmationAsync(folder));",
            source,
            StringComparison.Ordinal);
    }

    [Fact]
    public void CloseConfirmation_HandoffProtectsCompactHostAndGroupedSession()
    {
        string source = File.ReadAllText(TestPaths.FromRepository(
            "src/DeskBox/Views/ContentWidgetWindow.Commands.cs"));
        string acquire = ExtractSection(
            source,
            "private IDisposable AcquireCloseWidgetFlyoutHandoff()",
            "private void QueueCloseWidgetFlyout(");
        string queue = ExtractSection(
            source,
            "private void QueueCloseWidgetFlyout(IDisposable? interactionHandoff)",
            "private MenuFlyout CreateFeatureWidgetCloseFlyout(");

        Assert.Contains("AcquireFlyoutHandoff(", acquire, StringComparison.Ordinal);
        string shared = File.ReadAllText(TestPaths.FromRepository(
            "src/DeskBox/Views/WidgetWindowBase.Interaction.cs"));
        Assert.Contains("BeginWidgetInteraction(", shared, StringComparison.Ordinal);
        Assert.Contains("ShowCloseWidgetFlyout(ContentWidgetShell)", queue, StringComparison.Ordinal);
        Assert.Contains("interactionHandoff?.Dispose();", queue, StringComparison.Ordinal);
        // The queued show is awaited so the confirmation acquires its own
        // interaction before the handoff is released.
        Assert.True(
            queue.IndexOf("await showAsync();", StringComparison.Ordinal) <
            queue.IndexOf("interactionHandoff?.Dispose();", StringComparison.Ordinal));
        Assert.Contains("owner.EndCompactInteraction();", shared, StringComparison.Ordinal);
        Assert.Contains("interaction?.Dispose();", shared, StringComparison.Ordinal);
    }

    private static string ExtractSection(
        string source,
        string startMarker,
        string endMarker)
    {
        int start = source.IndexOf(startMarker, StringComparison.Ordinal);
        int end = source.IndexOf(endMarker, start + startMarker.Length, StringComparison.Ordinal);
        Assert.True(start >= 0, $"Missing start marker: {startMarker}");
        Assert.True(end > start, $"Missing end marker: {endMarker}");
        return source[start..end];
    }

    private static int CountOccurrences(string source, string marker)
    {
        int count = 0;
        int index = 0;
        while ((index = source.IndexOf(marker, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += marker.Length;
        }

        return count;
    }
}
