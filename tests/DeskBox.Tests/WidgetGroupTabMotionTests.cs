using DeskBox.Models;

namespace DeskBox.Tests;

public sealed class WidgetGroupTabMotionTests
{
    [Fact]
    public void Decelerate_IsClampedMonotonicAndFrontLoaded()
    {
        Assert.Equal(0, WidgetGroupTabMotion.Decelerate(-1));
        Assert.Equal(0, WidgetGroupTabMotion.Decelerate(0));
        Assert.Equal(1, WidgetGroupTabMotion.Decelerate(1));
        Assert.Equal(1, WidgetGroupTabMotion.Decelerate(2));

        double previous = 0;
        for (int i = 1; i <= 100; i++)
        {
            double value = WidgetGroupTabMotion.Decelerate(i / 100.0);
            Assert.True(value >= previous, $"Curve must be monotonic at t={i / 100.0}");
            previous = value;
        }

        // A decelerate curve covers most of the distance early on.
        Assert.True(WidgetGroupTabMotion.Decelerate(0.5) > 0.85);
    }

    [Fact]
    public void Interpolate_CompletesExactlyAtTarget()
    {
        double mid = WidgetGroupTabMotion.Interpolate(0, 100, 100, 200, out bool midDone);
        Assert.False(midDone);
        Assert.InRange(mid, 50, 100);

        double end = WidgetGroupTabMotion.Interpolate(0, 100, 250, 200, out bool endDone);
        Assert.True(endDone);
        Assert.Equal(100, end);

        double instant = WidgetGroupTabMotion.Interpolate(10, -40, 0, 0, out bool instantDone);
        Assert.True(instantDone);
        Assert.Equal(-40, instant);
    }

    [Fact]
    public void Follow_ConvergesWithoutOvershootAndSnapsWhenUnsmoothed()
    {
        Assert.Equal(80, WidgetGroupTabMotion.Follow(0, 80, 16, 0));
        Assert.Equal(12, WidgetGroupTabMotion.Follow(12, 80, 0, 55));

        double value = 0;
        for (int frame = 0; frame < 120; frame++)
        {
            double next = WidgetGroupTabMotion.Follow(value, 80, 16, 55);
            Assert.True(next >= value && next <= 80);
            value = next;
        }

        Assert.Equal(80, value);
    }

    [Fact]
    public void Lerp_ClampsOutsideUnitRange()
    {
        Assert.Equal(10, WidgetGroupTabMotion.Lerp(10, 50, -0.5));
        Assert.Equal(10, WidgetGroupTabMotion.Lerp(10, 50, 0));
        Assert.Equal(30, WidgetGroupTabMotion.Lerp(10, 50, 0.5));
        Assert.Equal(50, WidgetGroupTabMotion.Lerp(10, 50, 1));
        Assert.Equal(50, WidgetGroupTabMotion.Lerp(10, 50, 2));
    }

    [Fact]
    public void ResolveWindowDetachState_TriggersAcrossAllFourEdgesAndUsesReturnHysteresis()
    {
        const double width = 320;
        const double height = 420;

        // Inside the window stays docked to the tab strip.
        Assert.False(WidgetGroupTabMotion.ResolveWindowDetachState(false, 160, 20, width, height));
        Assert.False(WidgetGroupTabMotion.ResolveWindowDetachState(false, 160, 380, width, height));
        Assert.False(WidgetGroupTabMotion.ResolveWindowDetachState(false, 2, 200, width, height));

        // Crossing any of the 4 edges immediately enters detached mode.
        Assert.True(WidgetGroupTabMotion.ResolveWindowDetachState(false, -3, 20, width, height));
        Assert.True(WidgetGroupTabMotion.ResolveWindowDetachState(false, width + 3, 20, width, height));
        Assert.True(WidgetGroupTabMotion.ResolveWindowDetachState(false, 160, -3, width, height));
        Assert.True(WidgetGroupTabMotion.ResolveWindowDetachState(false, 160, height + 3, width, height));

        // Hysteresis band right at the border keeps detached state until clearly back inside.
        Assert.True(WidgetGroupTabMotion.ResolveWindowDetachState(true, 1, 100, width, height));
        Assert.True(WidgetGroupTabMotion.ResolveWindowDetachState(true, 100, 1, width, height));

        // Returning inside by >= 4 DIP smoothly returns to capsule reorder.
        Assert.False(WidgetGroupTabMotion.ResolveWindowDetachState(true, 6, 6, width, height));
        Assert.False(WidgetGroupTabMotion.ResolveWindowDetachState(true, width - 6, height - 6, width, height));
    }
}
