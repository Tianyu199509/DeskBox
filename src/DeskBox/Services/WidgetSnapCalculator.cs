using Windows.Graphics;

namespace DeskBox.Services;

internal enum WidgetSnapEdge
{
    Left,
    Right,
    Top,
    Bottom
}

internal readonly record struct WidgetSnapTarget(
    RectInt32 Bounds,
    IntPtr WindowHandle);

internal readonly record struct WidgetSnapMatch(
    WidgetSnapEdge SourceEdge,
    WidgetSnapEdge TargetEdge,
    int Coordinate,
    int ResolvedOrigin,
    IntPtr TargetWindowHandle,
    bool UsesSpacing,
    int Delta);

internal readonly record struct WidgetMoveSnapResult(
    RectInt32 Bounds,
    WidgetSnapMatch? HorizontalMatch,
    WidgetSnapMatch? VerticalMatch);

/// <summary>
/// Pure physical-pixel snap solver shared by widget move and resize sessions.
/// The caller converts user-facing effective pixels to physical pixels once
/// per interaction, so every candidate in a session uses one coordinate space.
/// </summary>
internal static class WidgetSnapCalculator
{
    public static WidgetMoveSnapResult ResolveMove(
        RectInt32 proposedBounds,
        IReadOnlyList<WidgetSnapTarget> targets,
        RectInt32? workArea,
        int spacing,
        int engageThreshold,
        int releaseThreshold,
        WidgetSnapMatch? stickyHorizontal = null,
        WidgetSnapMatch? stickyVertical = null)
    {
        spacing = Math.Max(0, spacing);
        engageThreshold = Math.Max(0, engageThreshold);
        releaseThreshold = Math.Max(engageThreshold, releaseThreshold);

        WidgetSnapMatch? horizontal = ResolveMoveAxis(
            proposedBounds, targets, workArea, spacing, engageThreshold, releaseThreshold,
            stickyHorizontal, horizontal: true);
        WidgetSnapMatch? vertical = ResolveMoveAxis(
            proposedBounds, targets, workArea, spacing, engageThreshold, releaseThreshold,
            stickyVertical, horizontal: false);

        return new WidgetMoveSnapResult(
            new RectInt32(
                horizontal?.ResolvedOrigin ?? proposedBounds.X,
                vertical?.ResolvedOrigin ?? proposedBounds.Y,
                proposedBounds.Width,
                proposedBounds.Height),
            horizontal,
            vertical);
    }

    public static WidgetSnapMatch? ResolveResizeEdge(
        RectInt32 proposedBounds,
        WidgetSnapEdge sourceEdge,
        IReadOnlyList<WidgetSnapTarget> targets,
        RectInt32? workArea,
        int spacing,
        int threshold,
        int? minimumSize = null,
        int? maximumSize = null)
    {
        spacing = Math.Max(0, spacing);
        threshold = Math.Max(0, threshold);
        SnapCandidate? best = null;
        EvaluateEdgeCandidates(
            proposedBounds,
            targets,
            workArea,
            spacing,
            workAreaInset: spacing,
            sourceEdge,
            threshold,
            ref best);
        if (best is not { Match: var match })
        {
            return null;
        }

        // The opposite edge stays anchored. Only highlight a position the
        // actual window can reach without violating the resize limits.
        int size = sourceEdge switch
        {
            WidgetSnapEdge.Left => proposedBounds.X + proposedBounds.Width - match.Coordinate,
            WidgetSnapEdge.Right => match.Coordinate - proposedBounds.X,
            WidgetSnapEdge.Top => proposedBounds.Y + proposedBounds.Height - match.Coordinate,
            WidgetSnapEdge.Bottom => match.Coordinate - proposedBounds.Y,
            _ => 0
        };
        return size >= (minimumSize ?? 1) && size <= (maximumSize ?? int.MaxValue) ? match : null;
    }

    private static WidgetSnapMatch? ResolveMoveAxis(
        RectInt32 source,
        IReadOnlyList<WidgetSnapTarget> targets,
        RectInt32? workArea,
        int spacing,
        int engageThreshold,
        int releaseThreshold,
        WidgetSnapMatch? sticky,
        bool horizontal)
    {
        // Leave room on both sides when a widget nearly fills the work area.
        int inset = 0;
        if (workArea is { } area)
        {
            int slack = horizontal ? area.Width - source.Width : area.Height - source.Height;
            inset = Math.Clamp(slack / 2, 0, spacing);
        }

        if (ResolveStickyMoveMatch(source, workArea, inset, releaseThreshold, sticky, horizontal) is { } held)
        {
            return held;
        }

        SnapCandidate? best = null;
        EvaluateEdgeCandidates(source, targets, workArea, spacing, inset,
            horizontal ? WidgetSnapEdge.Left : WidgetSnapEdge.Top, engageThreshold, ref best);
        EvaluateEdgeCandidates(source, targets, workArea, spacing, inset,
            horizontal ? WidgetSnapEdge.Right : WidgetSnapEdge.Bottom, engageThreshold, ref best);
        return best?.Match;
    }

    private static WidgetSnapMatch? ResolveStickyMoveMatch(
        RectInt32 source,
        RectInt32? workArea,
        int workAreaInset,
        int releaseThreshold,
        WidgetSnapMatch? sticky,
        bool horizontal)
    {
        if (sticky is not { } match ||
            horizontal != (match.SourceEdge is WidgetSnapEdge.Left or WidgetSnapEdge.Right))
        {
            return null;
        }

        if (match.TargetWindowHandle == IntPtr.Zero)
        {
            if (workArea is not { } area)
            {
                return null;
            }

            var current = CreateWorkAreaCandidate(source, area, match.SourceEdge, workAreaInset).Match;
            return current.Coordinate == match.Coordinate && current.Delta <= releaseThreshold
                ? current : null;
        }

        int proposedOrigin = horizontal ? source.X : source.Y;
        int delta = Math.Abs(proposedOrigin - match.ResolvedOrigin);
        return delta <= releaseThreshold
            ? match with { Delta = delta }
            : null;
    }

    private static void EvaluateEdgeCandidates(
        RectInt32 source,
        IReadOnlyList<WidgetSnapTarget> targets,
        RectInt32? workArea,
        int spacing,
        int workAreaInset,
        WidgetSnapEdge sourceEdge,
        int threshold,
        ref SnapCandidate? best)
    {
        foreach (WidgetSnapTarget target in targets)
        {
            EvaluateWidgetCandidates(
                source,
                target,
                spacing,
                sourceEdge,
                threshold,
                ref best);
        }

        if (workArea is { } area)
        {
            ConsiderCandidate(
                CreateWorkAreaCandidate(source, area, sourceEdge, workAreaInset),
                threshold,
                ref best);
        }
    }

    private static void EvaluateWidgetCandidates(
        RectInt32 source,
        WidgetSnapTarget target,
        int spacing,
        WidgetSnapEdge sourceEdge,
        int threshold,
        ref SnapCandidate? best)
    {
        RectInt32 other = target.Bounds;
        int perpendicularGap = sourceEdge is WidgetSnapEdge.Left or WidgetSnapEdge.Right
            ? IntervalGap(source.Y, source.Y + source.Height, other.Y, other.Y + other.Height)
            : IntervalGap(source.X, source.X + source.Width, other.X, other.X + other.Width);
        int perpendicularCenterDistance = sourceEdge is WidgetSnapEdge.Left or WidgetSnapEdge.Right
            ? Math.Abs(
                source.Y + source.Height / 2 -
                (other.Y + other.Height / 2))
            : Math.Abs(
                source.X + source.Width / 2 -
                (other.X + other.Width / 2));

        switch (sourceEdge)
        {
            case WidgetSnapEdge.Left:
                ConsiderCandidate(CreateCandidate(
                    source,
                    sourceEdge,
                    WidgetSnapEdge.Left,
                    other.X,
                    target.WindowHandle,
                    usesSpacing: false,
                    priority: 2,
                    perpendicularGap,
                    perpendicularCenterDistance), threshold, ref best);
                ConsiderCandidate(CreateCandidate(
                    source,
                    sourceEdge,
                    WidgetSnapEdge.Right,
                    other.X + other.Width + spacing,
                    target.WindowHandle,
                    usesSpacing: true,
                    priority: 1,
                    perpendicularGap,
                    perpendicularCenterDistance), threshold, ref best);
                break;

            case WidgetSnapEdge.Right:
                ConsiderCandidate(CreateCandidate(
                    source,
                    sourceEdge,
                    WidgetSnapEdge.Right,
                    other.X + other.Width,
                    target.WindowHandle,
                    usesSpacing: false,
                    priority: 2,
                    perpendicularGap,
                    perpendicularCenterDistance), threshold, ref best);
                ConsiderCandidate(CreateCandidate(
                    source,
                    sourceEdge,
                    WidgetSnapEdge.Left,
                    other.X - spacing,
                    target.WindowHandle,
                    usesSpacing: true,
                    priority: 1,
                    perpendicularGap,
                    perpendicularCenterDistance), threshold, ref best);
                break;

            case WidgetSnapEdge.Top:
                ConsiderCandidate(CreateCandidate(
                    source,
                    sourceEdge,
                    WidgetSnapEdge.Top,
                    other.Y,
                    target.WindowHandle,
                    usesSpacing: false,
                    priority: 2,
                    perpendicularGap,
                    perpendicularCenterDistance), threshold, ref best);
                ConsiderCandidate(CreateCandidate(
                    source,
                    sourceEdge,
                    WidgetSnapEdge.Bottom,
                    other.Y + other.Height + spacing,
                    target.WindowHandle,
                    usesSpacing: true,
                    priority: 1,
                    perpendicularGap,
                    perpendicularCenterDistance), threshold, ref best);
                break;

            case WidgetSnapEdge.Bottom:
                ConsiderCandidate(CreateCandidate(
                    source,
                    sourceEdge,
                    WidgetSnapEdge.Bottom,
                    other.Y + other.Height,
                    target.WindowHandle,
                    usesSpacing: false,
                    priority: 2,
                    perpendicularGap,
                    perpendicularCenterDistance), threshold, ref best);
                ConsiderCandidate(CreateCandidate(
                    source,
                    sourceEdge,
                    WidgetSnapEdge.Top,
                    other.Y - spacing,
                    target.WindowHandle,
                    usesSpacing: true,
                    priority: 1,
                    perpendicularGap,
                    perpendicularCenterDistance), threshold, ref best);
                break;
        }
    }

    private static SnapCandidate CreateWorkAreaCandidate(
        RectInt32 source,
        RectInt32 workArea,
        WidgetSnapEdge sourceEdge,
        int inset)
    {
        int boundary = GetEdgeCoordinate(workArea, sourceEdge);
        int direction = sourceEdge is WidgetSnapEdge.Left or WidgetSnapEdge.Top ? 1 : -1;
        int coordinate = boundary + direction * inset;
        // The whole margin is a snap target. Dragging all the way to the physical
        // edge must not release the guide when the gap exceeds the snap threshold.
        int distanceInside = (GetEdgeCoordinate(source, sourceEdge) - boundary) * direction;
        int delta = Math.Max(-distanceInside, distanceInside - inset);
        return CreateCandidate(
            source,
            sourceEdge,
            sourceEdge,
            coordinate,
            IntPtr.Zero,
            usesSpacing: inset > 0,
            priority: 0,
            perpendicularGap: 0,
            perpendicularCenterDistance: 0,
            distanceToTarget: Math.Max(0, delta));
    }

    private static SnapCandidate CreateCandidate(
        RectInt32 source,
        WidgetSnapEdge sourceEdge,
        WidgetSnapEdge targetEdge,
        int coordinate,
        IntPtr targetWindowHandle,
        bool usesSpacing,
        int priority,
        int perpendicularGap,
        int perpendicularCenterDistance,
        int? distanceToTarget = null)
    {
        int resolvedOrigin = sourceEdge switch
        {
            WidgetSnapEdge.Left => coordinate,
            WidgetSnapEdge.Right => coordinate - source.Width,
            WidgetSnapEdge.Top => coordinate,
            WidgetSnapEdge.Bottom => coordinate - source.Height,
            _ => 0
        };
        int delta = distanceToTarget ?? Math.Abs(GetEdgeCoordinate(source, sourceEdge) - coordinate);
        return new SnapCandidate(
            new WidgetSnapMatch(
                sourceEdge,
                targetEdge,
                coordinate,
                resolvedOrigin,
                targetWindowHandle,
                usesSpacing,
                delta),
            priority,
            perpendicularGap,
            perpendicularCenterDistance);
    }

    private static void ConsiderCandidate(
        SnapCandidate candidate,
        int threshold,
        ref SnapCandidate? best)
    {
        if (candidate.Match.Delta > threshold ||
            best is { } current && !IsBetter(candidate, current))
        {
            return;
        }

        best = candidate;
    }

    private static bool IsBetter(SnapCandidate candidate, SnapCandidate current) =>
        candidate.Match.Delta < current.Match.Delta ||
        candidate.Match.Delta == current.Match.Delta &&
        (candidate.Priority < current.Priority ||
         candidate.Priority == current.Priority &&
         (candidate.PerpendicularGap < current.PerpendicularGap ||
          candidate.PerpendicularGap == current.PerpendicularGap &&
          candidate.PerpendicularCenterDistance < current.PerpendicularCenterDistance));

    private static int GetEdgeCoordinate(RectInt32 bounds, WidgetSnapEdge edge) =>
        edge switch
        {
            WidgetSnapEdge.Left => bounds.X,
            WidgetSnapEdge.Right => bounds.X + bounds.Width,
            WidgetSnapEdge.Top => bounds.Y,
            WidgetSnapEdge.Bottom => bounds.Y + bounds.Height,
            _ => 0
        };

    private static int IntervalGap(int firstStart, int firstEnd, int secondStart, int secondEnd)
    {
        if (firstEnd < secondStart)
        {
            return secondStart - firstEnd;
        }

        return secondEnd < firstStart
            ? firstStart - secondEnd
            : 0;
    }

    private readonly record struct SnapCandidate(
        WidgetSnapMatch Match,
        int Priority,
        int PerpendicularGap,
        int PerpendicularCenterDistance);
}
