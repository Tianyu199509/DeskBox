namespace DeskBox.Models;

/// <summary>
/// Pure motion math for the group tab strip's frame-driven reorder animation.
/// The strip advances neighbor slides, the lifted tab and the connected arch in
/// the same rendering frame, so every value here is evaluated per frame rather
/// than handed to an independent Storyboard.
/// </summary>
internal static class WidgetGroupTabMotion
{
    /// <summary>
    /// Fluent "fast out, slow in" decelerate curve, <c>cubic-bezier(0, 0, 0, 1)</c>.
    /// With both x control points at zero, x(s) = s^3 and y(s) = 3s^2 - 2s^3, so
    /// the curve has the closed form y = 3t^(2/3) - 2t.
    /// </summary>
    public static double Decelerate(double t)
    {
        if (double.IsNaN(t) || t <= 0)
        {
            return 0;
        }

        if (t >= 1)
        {
            return 1;
        }

        double s = Math.Cbrt(t);
        return (3 * s * s) - (2 * t);
    }

    /// <summary>
    /// Evaluates an eased transition from <paramref name="from"/> to
    /// <paramref name="to"/>. Retargeting simply starts a new transition from
    /// the last evaluated value, so direction changes never jump.
    /// </summary>
    public static double Interpolate(
        double from,
        double to,
        double elapsedMilliseconds,
        double durationMilliseconds,
        out bool completed)
    {
        if (durationMilliseconds <= 0 || elapsedMilliseconds >= durationMilliseconds)
        {
            completed = true;
            return to;
        }

        completed = false;
        double t = Math.Max(0, elapsedMilliseconds) / durationMilliseconds;
        return from + ((to - from) * Decelerate(t));
    }

    /// <summary>
    /// Frame-rate independent exponential approach used by the lifted tab while
    /// it is pulled out of (or docked back into) the strip. A non-positive time
    /// constant snaps straight to the target.
    /// </summary>
    public static double Follow(
        double current,
        double target,
        double deltaMilliseconds,
        double timeConstantMilliseconds)
    {
        if (timeConstantMilliseconds <= 0)
        {
            return target;
        }

        if (deltaMilliseconds <= 0)
        {
            return current;
        }

        double alpha = 1 - Math.Exp(-deltaMilliseconds / timeConstantMilliseconds);
        double next = current + ((target - current) * alpha);
        return Math.Abs(target - next) < 0.25 ? target : next;
    }

    /// <summary>
    /// Linearly interpolates between <paramref name="from"/> and <paramref name="to"/>
    /// with <paramref name="t"/> clamped to <c>[0, 1]</c>.
    /// </summary>
    public static double Lerp(double from, double to, double t)
    {
        if (double.IsNaN(t) || t <= 0)
        {
            return from;
        }

        if (t >= 1)
        {
            return to;
        }

        return from + ((to - from) * t);
    }

    /// <summary>
    /// Resolves whether a live tab-strip pointer drag should be in detached
    /// (expanded-preview) mode or docked tab-reorder mode. Crossing any of the
    /// four window edges triggers detach immediately; returning inside by a
    /// small hysteresis inset smoothly docks back to the tab strip.
    /// </summary>
    public static bool ResolveWindowDetachState(
        bool currentlyDetached,
        double pointerX,
        double pointerY,
        double windowWidth,
        double windowHeight,
        double enterMargin = 2.0,
        double returnInset = 4.0)
    {
        if (windowWidth <= 0 || windowHeight <= 0)
        {
            return false;
        }

        if (!currentlyDetached)
        {
            return pointerX < -enterMargin ||
                   pointerY < -enterMargin ||
                   pointerX > windowWidth + enterMargin ||
                   pointerY > windowHeight + enterMargin;
        }

        double inset = Math.Min(
            Math.Max(0, returnInset),
            Math.Max(0, Math.Min(windowWidth, windowHeight) * 0.15));
        bool insideReturnRegion =
            pointerX >= inset &&
            pointerY >= inset &&
            pointerX <= windowWidth - inset &&
            pointerY <= windowHeight - inset;
        return !insideReturnRegion;
    }

    /// <summary>
    /// Whether a point expressed in the tab strip's scroll-viewport space is
    /// inside that viewport. Tabs scrolled out of the strip keep their layout
    /// rect (it slides under the neighbouring title-bar controls), so a purely
    /// geometric hit against the tab's bounds would target a tab the user
    /// cannot see. An empty or unlaid-out viewport never contains a point.
    /// </summary>
    public static bool IsPointInsideStripViewport(
        double x,
        double y,
        double viewportWidth,
        double viewportHeight)
    {
        if (!(viewportWidth > 0) ||
            !(viewportHeight > 0) ||
            !double.IsFinite(x) ||
            !double.IsFinite(y))
        {
            return false;
        }

        return x >= 0 &&
               y >= 0 &&
               x <= viewportWidth &&
               y <= viewportHeight;
    }
}
