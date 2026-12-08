using DeskBox.Services;

namespace DeskBox.Tests;

/// <summary>
/// A Smart group whose expanded size had collapsed to its capsule size
/// (575.2 x 52 for a 719 x 65 capsule) left nothing to click: every hover
/// expansion was a pure position move onto a capsule-sized strip. These tests
/// pin the guards that keep an expanded panel taller than its capsule and stop
/// capsule bounds from being captured as the expanded size.
/// </summary>
public sealed class CapsuleExpandedSizeIntegrityTests
{
    [Theory]
    [InlineData(WidgetCompactBoundsCalculator.SmartDetailHeight, 52, true)]
    [InlineData(WidgetCompactBoundsCalculator.SmartDetailHeight, 24.8, true)]
    [InlineData(WidgetCompactBoundsCalculator.SmartDetailHeight, 59.99, true)]
    [InlineData(WidgetCompactBoundsCalculator.SmartDetailHeight, 60, false)]
    [InlineData(WidgetCompactBoundsCalculator.SmartDetailHeight, 400, false)]
    [InlineData(WidgetCompactBoundsCalculator.Height, 42, true)]
    [InlineData(WidgetCompactBoundsCalculator.Height, 49.99, true)]
    [InlineData(WidgetCompactBoundsCalculator.Height, 50, false)]
    public void ExpandedHeight_IsDegenerateWhenItDoesNotClearTheCapsule(
        double capsuleLogicalHeight,
        double expandedLogicalHeight,
        bool expected)
    {
        Assert.Equal(
            expected,
            WidgetCompactBoundsCalculator.IsExpandedHeightDegenerate(
                expandedLogicalHeight,
                capsuleLogicalHeight));
    }

    [Theory]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(double.NegativeInfinity)]
    public void ExpandedHeight_NonFiniteValuesStayWithTheExistingDefaulting(double expandedLogicalHeight)
    {
        Assert.False(
            WidgetCompactBoundsCalculator.IsExpandedHeightDegenerate(
                expandedLogicalHeight,
                WidgetCompactBoundsCalculator.SmartDetailHeight));
    }

    [Fact]
    public void MinimumExpandedHeight_IsTheCapsulePlusTheMargin()
    {
        Assert.Equal(60, WidgetCompactBoundsCalculator.ResolveMinimumExpandedLogicalHeight(
            WidgetCompactBoundsCalculator.SmartDetailHeight));
        Assert.Equal(50, WidgetCompactBoundsCalculator.ResolveMinimumExpandedLogicalHeight(
            WidgetCompactBoundsCalculator.Height));
    }

    [Fact]
    public void CollapseGate_MatchesThePreviousRuleForEveryCombination()
    {
        foreach (bool allow in Booleans())
        foreach (bool boundsInteraction in Booleans())
        foreach (bool flyout in Booleans())
        foreach (int depth in new[] { 0, 1, 2 })
        {
            // The rule before the gate was shared: collapse is held back by an
            // interaction, a compact press or a blocking flyout unless waived.
            bool previouslyAllowed = allow || (!boundsInteraction && depth == 0 && !flyout);
            Assert.Equal(
                previouslyAllowed,
                WidgetCompactInteractionPolicy.CanChangeCollapsedState(
                    collapsed: true,
                    allowDuringInteraction: allow,
                    isBoundsInteractionActive: boundsInteraction,
                    interactionDepth: depth,
                    hasBlockingFlyoutOpen: flyout));
        }
    }

    [Fact]
    public void Expand_IsHeldBackWhileABoundsInteractionRunsUnlessWaived()
    {
        foreach (bool allow in Booleans())
        foreach (bool boundsInteraction in Booleans())
        foreach (bool flyout in Booleans())
        foreach (int depth in new[] { 0, 1 })
        {
            Assert.Equal(
                !boundsInteraction || allow,
                WidgetCompactInteractionPolicy.CanChangeCollapsedState(
                    collapsed: false,
                    allowDuringInteraction: allow,
                    isBoundsInteractionActive: boundsInteraction,
                    interactionDepth: depth,
                    hasBlockingFlyoutOpen: flyout));
        }
    }

    [Fact]
    public void ResizeGesture_KeepsTheStateItStartedIn()
    {
        string interaction = ReadSource("src/DeskBox/Views/WidgetWindowBase.Interaction.cs");
        string pressed = Section(
            interaction,
            "protected void ResizeBorder_PointerPressedCore(",
            "protected void ResizeBorder_PointerMovedCore(");
        AssertBefore(pressed, "CapturePointer(e.Pointer)", "BeginWidgetBoundsInteraction();");
        AssertBefore(pressed, "_resizeStartedInCompactBoundsState = IsCompactBoundsStateActive;", "ApplyExpandedCapsuleFloor(_interactiveResizeMinimumSize);");

        string resolve = Section(
            interaction,
            "private RectInt32 ResolveInteractiveResizeBounds(",
            "private void CommitInteractiveResizeBounds(");
        Assert.Contains("if (_resizeStartedInCompactBoundsState)", resolve, StringComparison.Ordinal);
        Assert.DoesNotContain("IsCompactBoundsStateActive", resolve, StringComparison.Ordinal);

        string collapse = ReadSource("src/DeskBox/Views/WidgetWindowBase.Collapse.cs");
        string persist = Section(
            collapse,
            "protected void PersistCompletedWidgetResize(",
            "protected RectInt32 AnchorExpandedResizeBounds(");
        Assert.Contains(
            "if (IsCompactBoundsStateActive || _resizeStartedInCompactBoundsState)",
            persist,
            StringComparison.Ordinal);
        AssertBefore(persist, "ClampExpandedBoundsAboveCapsuleFloor(bounds);", "UpdateConfigBoundsFromPhysical(");
    }

    [Fact]
    public void DragRelease_UsesSafePointerRelease()
    {
        string interaction = ReadSource("src/DeskBox/Views/WidgetWindowBase.Interaction.cs");

        string dragEnded = Section(
            interaction,
            "protected void EndWindowDragCore(",
            "private static void TryReleasePointerCapture(");
        Assert.Contains("TryReleasePointerCapture(dragCaptureElement, e, \"drag-ended\");", dragEnded, StringComparison.Ordinal);
        Assert.DoesNotContain(".ReleasePointerCapture(e.Pointer);", dragEnded, StringComparison.Ordinal);

        string safeRelease = Section(
            interaction,
            "private static void TryReleasePointerCapture(",
            "private void FinishTitleBarDragCore(");
        Assert.Contains("ex is ObjectDisposedException", safeRelease, StringComparison.Ordinal);
        Assert.Contains("captureElement.ReleasePointerCapture(e.Pointer);", safeRelease, StringComparison.Ordinal);
        Assert.Contains("hr=0x{ex.HResult:X8}", safeRelease, StringComparison.Ordinal);
    }

    [Fact]
    public void Expansion_CannotFlipTheCollapsedStateUnderABoundsInteraction()
    {
        string collapse = ReadSource("src/DeskBox/Views/WidgetWindowBase.Collapse.cs");
        string setState = Section(
            collapse,
            "private void SetCollapsedState(",
            "private RectInt32 ResolvePersistedExpandedHostBounds()");
        Assert.Contains("WidgetCompactInteractionPolicy.CanChangeCollapsedState(", setState, StringComparison.Ordinal);
        Assert.Contains("_isBoundsInteractionActive,", setState, StringComparison.Ordinal);
        AssertBefore(
            setState,
            "WidgetCompactInteractionPolicy.CanChangeCollapsedState(",
            "DropExpandRequestBlockedByBoundsInteraction(collapsed, allowDuringInteraction);");
    }

    [Fact]
    public void DegenerateExpandedHeight_IsHealedBeforeAnyBoundsAreDerived()
    {
        string healing = ReadSource("src/DeskBox/Views/WidgetWindowBase.CompactHealing.cs");
        string collapse = ReadSource("src/DeskBox/Views/WidgetWindowBase.Collapse.cs");

        string size = Section(
            healing,
            "private SizeInt32 ResolveExpandedPhysicalSize(",
            "private double ResolveCapsuleLogicalHeight()");
        AssertBefore(size, "EnsureHealthyExpandedHeight();", "Config.Width");

        string persisted = Section(
            collapse,
            "private RectInt32 ResolvePersistedExpandedHostBounds()",
            "private void ResetCompactGeometryForExpandedMode()");
        AssertBefore(persisted, "EnsureHealthyExpandedHeight();", "ResolveBoundsForCurrentTopology(Config)");

        string restored = Section(
            collapse,
            "protected RectInt32 ResolveWidgetBoundsForCurrentState(out bool placementFellBack)",
            "private RectInt32 GetCompactBounds(");
        AssertBefore(restored, "EnsureHealthyExpandedHeight();", "ResolveBoundsForCurrentTopology(");

        string heal = Section(
            healing,
            "private void EnsureHealthyExpandedHeight()",
            "protected SizeInt32 ApplyExpandedCapsuleFloor(");
        Assert.Contains("WidgetCompactBoundsCalculator.IsExpandedHeightDegenerate(", heal, StringComparison.Ordinal);
        Assert.Contains("Config.Height = SettingsService.DefaultWidgetHeight;", heal, StringComparison.Ordinal);
        AssertBefore(heal, "if (_isDisplayTopologyTransitionActive)", "SettingsService.UpdateWidget(Config, notifySubscribers: false);");
        AssertBefore(heal, "SettingsService.SaveDebounced(notifySubscribers: false);", "SynchronizeWidgetGroupLayout();");
    }

    [Fact]
    public void CapsuleSizedBounds_AreNeverCapturedAsTheExpandedSize()
    {
        string contentWindow = ReadSource("src/DeskBox/Views/ContentWidgetWindow.xaml.cs");
        string update = Section(
            contentWindow,
            "protected override void UpdateConfigBoundsFromPhysical(",
            "protected override Windows.UI.Color BuildNativeBackdropTintColor(");
        AssertBefore(
            update,
            "if (IsBelowExpandedCapsuleFloor(height))",
            "WidgetPositioningService.UpdateConfigFromPhysicalBounds(_config, bounds, workArea);");
        Assert.Contains("SettingsService.SaveDebounced(notifySubscribers: false);", update, StringComparison.Ordinal);
        Assert.DoesNotContain("SettingsService.SaveDebounced();", update, StringComparison.Ordinal);

        string bounds = ReadSource("src/DeskBox/Views/WidgetWindowBase.Bounds.cs");
        string apply = Section(
            bounds,
            "protected void ApplyWindowBounds(",
            "private void UpdateConfigPhysicalPositionOnly(");
        AssertBefore(apply, "ApplyExpandedCapsuleFloor(minSize);", "height = Math.Max(minSize.Height, height);");
        Assert.DoesNotContain("!UsesCompactExpansionGeometry()", apply, StringComparison.Ordinal);
    }

    [Fact]
    public void SameSizeTransitions_AreInstantAndTheStallWatchdogIsArmedFromTheFirstFrame()
    {
        string collapse = ReadSource("src/DeskBox/Views/WidgetWindowBase.Collapse.cs");
        string start = Section(
            collapse,
            "private void StartBoundsTransition(",
            "private void CompleteBoundsTransitionAfterTimeout()");
        const string sameSizeClause = "(from.Width == to.Width && from.Height == to.Height &&";
        int clause = start.IndexOf(sameSizeClause, StringComparison.Ordinal);
        Assert.True(clause >= 0, "Same-size transitions must be a clause of the instant rule.");
        // Win10's timer clock paces a pure move by itself; only the Win11
        // Rendering clock starves without a relayout, so only Win11 jumps.
        int osGate = start.IndexOf(
            "WindowsCompatibilityService.IsWindows11OrLater) ||",
            clause + sameSizeClause.Length,
            StringComparison.Ordinal);
        Assert.True(osGate > clause, "The same-size clause must be limited to Win11.");
        Assert.True(string.IsNullOrWhiteSpace(start[(clause + sameSizeClause.Length)..osGate]));
        AssertBefore(start, sameSizeClause, "if (isInstantTransition)");

        string coordinator = ReadSource("src/DeskBox/Services/WidgetCompactAnimationCoordinator.cs");
        string ensure = Section(
            coordinator,
            "private static void EnsureWin11StallWatchdogRunning()",
            "private static void StartFrameClock()");
        AssertBefore(
            ensure,
            "StartWin11StallWatchdog();",
            "s_lastWin11RenderingTickTimestamp = Stopwatch.GetTimestamp();");

        string tick = Section(
            coordinator,
            "private static void OnWin11StallWatchdogTick(",
            "private static void StopWindows10RefreshTimer()");
        Assert.Contains("!s_win11SawRealTickThisRun && BoundsTransitionRegistrations.Count == 0", tick, StringComparison.Ordinal);
    }

    private static bool[] Booleans() => [false, true];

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
