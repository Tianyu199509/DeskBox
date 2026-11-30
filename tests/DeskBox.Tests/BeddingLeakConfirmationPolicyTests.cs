using DeskBox.Services;

namespace DeskBox.Tests;

public sealed class BeddingLeakConfirmationPolicyTests
{
    private static readonly IntPtr WitnessA = new(0x1001);
    private static readonly IntPtr WitnessB = new(0x2002);

    [Fact]
    public void Observe_FirstObservationOfAWitnessIsNeverConfirmed()
    {
        var (tracking, confirmed) = BeddingLeakConfirmationPolicy.Observe(
            BeddingLeakConfirmationPolicy.LeakTracking.Empty,
            WitnessA,
            requiredConfirmations: 2);

        Assert.False(confirmed);
        Assert.Equal(WitnessA, tracking.LastWitness);
        Assert.Equal(1, tracking.Confirmations);
    }

    [Fact]
    public void Observe_SameWitnessTwiceConfirms()
    {
        var (first, _) = BeddingLeakConfirmationPolicy.Observe(
            BeddingLeakConfirmationPolicy.LeakTracking.Empty,
            WitnessA,
            requiredConfirmations: 2);
        var (second, confirmed) = BeddingLeakConfirmationPolicy.Observe(
            first,
            WitnessA,
            requiredConfirmations: 2);

        Assert.True(confirmed);
        Assert.Equal(2, second.Confirmations);
    }

    [Fact]
    public void Observe_DifferentWitnessRestartsTheCount()
    {
        var (first, _) = BeddingLeakConfirmationPolicy.Observe(
            BeddingLeakConfirmationPolicy.LeakTracking.Empty,
            WitnessA,
            requiredConfirmations: 2);
        var (second, confirmed) = BeddingLeakConfirmationPolicy.Observe(
            first,
            WitnessB,
            requiredConfirmations: 2);

        // A different foreign window below the group is a different pattern;
        // the conservatism count starts over instead of borrowing evidence
        // from the previous witness.
        Assert.False(confirmed);
        Assert.Equal(WitnessB, second.LastWitness);
        Assert.Equal(1, second.Confirmations);
    }

    [Fact]
    public void Observe_ThreeConfirmationsRequiredNeedsThreeConsecutive()
    {
        var tracking = BeddingLeakConfirmationPolicy.LeakTracking.Empty;
        bool confirmed = false;
        for (int observation = 1; observation <= 3; observation++)
        {
            (tracking, confirmed) = BeddingLeakConfirmationPolicy.Observe(
                tracking,
                WitnessA,
                requiredConfirmations: 3);
            Assert.Equal(observation == 3, confirmed);
        }
    }

    [Fact]
    public void Observe_SingleConfirmationRequirementActsImmediately()
    {
        // Event-driven rechecks at known leak points (file-open dispatch,
        // display-topology restore) act on the first verified observation.
        var (_, confirmed) = BeddingLeakConfirmationPolicy.Observe(
            BeddingLeakConfirmationPolicy.LeakTracking.Empty,
            WitnessA,
            requiredConfirmations: 1);

        Assert.True(confirmed);
    }

    [Fact]
    public void IsVisuallyInsignificantWindow_IgnoresZeroSizedAndClickThroughLayeredOverlays()
    {
        const int transparentBit = 0x00000020;
        const int layeredBit = 0x00080000;

        Assert.True(BeddingLeakConfirmationPolicy.IsVisuallyInsignificantWindow(
            0, 0, 0, transparentBit, layeredBit));
        Assert.True(BeddingLeakConfirmationPolicy.IsVisuallyInsignificantWindow(
            1920, 0, 0, transparentBit, layeredBit));
        Assert.True(BeddingLeakConfirmationPolicy.IsVisuallyInsignificantWindow(
            1920, 1080, transparentBit | layeredBit, transparentBit, layeredBit));

        // Normal layered or transparent-only windows with real bounds still count.
        Assert.False(BeddingLeakConfirmationPolicy.IsVisuallyInsignificantWindow(
            1920, 1080, layeredBit, transparentBit, layeredBit));
        Assert.False(BeddingLeakConfirmationPolicy.IsVisuallyInsignificantWindow(
            800, 600, 0, transparentBit, layeredBit));
    }

    [Fact]
    public void RecordRepairAttempt_ThrottlesRepeatedRepairsForSameWitnessWithBackoff()
    {
        long now = 10_000;
        var tracking = BeddingLeakConfirmationPolicy.RecordRepairAttempt(
            BeddingLeakConfirmationPolicy.LeakTracking.Empty,
            WitnessA,
            now);

        Assert.False(BeddingLeakConfirmationPolicy.IsRepairThrottled(tracking, WitnessA, now + 1));

        tracking = BeddingLeakConfirmationPolicy.RecordRepairAttempt(tracking, WitnessA, now + 5_000);
        Assert.True(BeddingLeakConfirmationPolicy.IsRepairThrottled(tracking, WitnessA, now + 20_000));
        Assert.False(BeddingLeakConfirmationPolicy.IsRepairThrottled(tracking, WitnessA, now + 40_000));
        Assert.False(BeddingLeakConfirmationPolicy.IsRepairThrottled(tracking, WitnessB, now + 20_000));
    }

    [Fact]
    public void ClearPendingObservation_PreservesRepairBackoff_AndUnrebeddableWitnessAppliesLongCooldown()
    {
        long now = 50_000;
        var tracking = BeddingLeakConfirmationPolicy.RecordRepairAttempt(
            BeddingLeakConfirmationPolicy.LeakTracking.Empty,
            WitnessA,
            now);
        tracking = BeddingLeakConfirmationPolicy.RecordRepairAttempt(tracking, WitnessA, now + 1_000);
        var (observed, _) = BeddingLeakConfirmationPolicy.Observe(tracking, WitnessA, requiredConfirmations: 2);

        var cleared = BeddingLeakConfirmationPolicy.ClearPendingObservation(observed);
        Assert.Equal(IntPtr.Zero, cleared.LastWitness);
        Assert.Equal(0, cleared.Confirmations);
        Assert.True(BeddingLeakConfirmationPolicy.IsRepairThrottled(cleared, WitnessA, now + 15_000));

        var unrebeddable = BeddingLeakConfirmationPolicy.RecordUnrebeddableWitness(cleared, WitnessA, now + 2_000);
        Assert.True(BeddingLeakConfirmationPolicy.IsRepairThrottled(unrebeddable, WitnessA, now + 2_000 + 5 * 60_000));
        Assert.False(BeddingLeakConfirmationPolicy.IsRepairThrottled(
            unrebeddable,
            WitnessA,
            now + 2_000 + BeddingLeakConfirmationPolicy.UnrebeddableWitnessCooldownMs));
    }
}
