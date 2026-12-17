namespace DeskBox.Tests;

public sealed class WidgetForegroundColorPickerHandoffContractTests
{
    [Fact]
    public void AppearancePicker_ContentChainHoldsInteractionAcrossMenuTransition()
    {
        string source = File.ReadAllText(TestPaths.FromRepository(
            "src/DeskBox/Views/ContentWidgetWindow.Commands.cs"));

        // Color editing stays in the same flyout. System image selection
        // still transfers the interaction across dismissal and re-entry.
        Assert.Contains(
            "pickerHandoff ??= AcquireCloseWidgetFlyoutHandoff();",
            source,
            StringComparison.Ordinal);

        string closedHandler = File.ReadAllText(TestPaths.FromRepository(
            "src/DeskBox/Views/ContentWidgetWindow.AppearancePanel.cs"));
        Assert.Contains("lease ??= AcquireCloseWidgetFlyoutHandoff();", closedHandler);
        Assert.Contains("flyout.Closed +=", closedHandler);
        Assert.Contains("PickImage(RunTitleIconImagePickAsync", closedHandler);
        Assert.Contains("PickImage(RunWidgetBackgroundImagePickAsync", closedHandler);
        Assert.Contains("IsCurrentWindowInteraction(generation)", closedHandler);
        Assert.Contains(
            "QueueInteractionGuardedFlyout(",
            closedHandler,
            StringComparison.Ordinal);
        Assert.Contains(
            "BuildWidgetForegroundColorPicker(panel)",
            closedHandler,
            StringComparison.Ordinal);
        Assert.Contains(
            "QueueInteractionGuardedFlyout(lease,",
            closedHandler,
            StringComparison.Ordinal);
    }

    [Fact]
    public void ForegroundColorPicker_SharedHandoffReleasesOnlyAfterSuccessorAcquiresLease()
    {
        string source = File.ReadAllText(TestPaths.FromRepository(
            "src/DeskBox/Views/WidgetWindowBase.Interaction.cs"));

        string acquire = ExtractSection(
            source,
            "protected IDisposable AcquireFlyoutHandoff(string reason)",
            "protected void QueueInteractionGuardedShow(");
        Assert.Contains("BeginCompactInteraction();", acquire, StringComparison.Ordinal);
        Assert.Contains("BeginWidgetInteraction(", acquire, StringComparison.Ordinal);

        string queue = ExtractSection(
            source,
            "protected void QueueInteractionGuardedShow(",
            "private sealed class FlyoutInteractionHandoff");
        Assert.Contains("catch (Exception ex)", queue, StringComparison.Ordinal);
        // The queued show is awaited so the successor flyout acquires its own
        // interaction before the handoff is released.
        Assert.True(
            queue.IndexOf("await showAsync();", StringComparison.Ordinal) <
            queue.IndexOf("interactionHandoff?.Dispose();", StringComparison.Ordinal));

        string lease = ExtractSection(
            source,
            "private sealed class FlyoutInteractionHandoff",
            "// ── Tray animation helpers");
        Assert.Contains("owner.EndCompactInteraction();", lease, StringComparison.Ordinal);
        Assert.Contains("widgetManager?.EndWidgetInteraction(", lease, StringComparison.Ordinal);
    }

    [Fact]
    public void ForegroundColorPicker_FlyoutShowFailureRollsBackInteractionLease()
    {
        string source = File.ReadAllText(TestPaths.FromRepository(
            "src/DeskBox/Views/ContentWidgetWindow.Commands.cs"));

        string show = ExtractSection(
            source,
            "private void ShowFlyoutWithInteraction(FlyoutBase flyout",
            "private sealed class CloseWidgetFlyoutHandoff");
        Assert.Contains("flyout.ShowAt(", show, StringComparison.Ordinal);
        Assert.Contains("catch (Exception ex)", show, StringComparison.Ordinal);
        // ShowAt runs before the catch, and a failed show never raises
        // Closed, so the catch must roll back both interaction ends itself.
        Assert.True(
            show.IndexOf("flyout.ShowAt(", StringComparison.Ordinal) <
            show.IndexOf("catch (Exception ex)", StringComparison.Ordinal));

        string rollback = show[show.IndexOf(
            "catch (Exception ex)",
            StringComparison.Ordinal)..];
        Assert.Contains("EndCompactInteraction();", rollback, StringComparison.Ordinal);
        Assert.Contains("EndWidgetInteraction(", rollback, StringComparison.Ordinal);
    }

    [Fact]
    public void ForegroundColorPicker_ContentChainReleasesHandoffWhenAnotherActionWinsDismissal()
    {
        string source = File.ReadAllText(TestPaths.FromRepository(
            "src/DeskBox/Views/ContentWidgetWindow.Commands.cs"));

        string closedHandler = ExtractSection(
            source,
            "IDisposable? pickerHandoff = null;",
            "flyout.Items.Add(rename);");

        // The appearance panel now owns the picker. The root menu still
        // transfers its lease through QueueNext. Every branch must run inside a
        // finally that disposes whichever handoff it did not queue, or the
        // compact lease leaks and a Smart capsule stays expanded forever.
        Assert.Contains(
            "pickerHandoff?.Dispose();",
            closedHandler,
            StringComparison.Ordinal);
        Assert.Contains(
            "closeWidgetFlyoutHandoff?.Dispose();",
            closedHandler,
            StringComparison.Ordinal);
        Assert.True(
            closedHandler.IndexOf("QueueInteractionGuardedFlyout(", StringComparison.Ordinal) <
            closedHandler.IndexOf("finally", StringComparison.Ordinal));
        // A consumed handoff is nulled by its own branch before the finally,
        // so the guard only ever releases the unconsumed one.
        Assert.True(
            closedHandler.IndexOf("pickerHandoff = null;", StringComparison.Ordinal) <
            closedHandler.IndexOf("pickerHandoff?.Dispose();", StringComparison.Ordinal));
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
}
