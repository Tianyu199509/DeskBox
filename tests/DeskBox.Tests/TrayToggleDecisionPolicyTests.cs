using DeskBox.Services;

namespace DeskBox.Tests;

public sealed class TrayToggleDecisionPolicyTests
{
    [Theory]
    [InlineData(1, 2, false, false, true)]
    [InlineData(1, 1, false, false, false)]
    [InlineData(1, 2, true, false, false)]
    [InlineData(1, 2, false, true, false)]
    [InlineData(0, 2, false, false, false)]
    [InlineData(1, 0, false, false, false)]
    public void ColdFrame_RespectsHandoffToNewApplication(int source, int current, bool fromTaskbar,
        bool localOrShell, bool changed)
    {
        var request = new TrayForegroundHandoff(source, fromTaskbar);
        Assert.Equal(changed, request.Observe(current, external: !localOrShell));
    }

    [Fact]
    public void TaskbarReturn_OnlyOneApplicationMayReceiveAutomaticFocus()
    {
        var request = new TrayForegroundHandoff(1, fromTaskbar: true);
        Assert.False(request.Observe(2, external: true));
        Assert.False(request.Observe(0, external: false));
        Assert.False(request.Observe(3, external: false)); // shell or owned overlay
        Assert.False(request.Observe(2, external: true));
        Assert.True(request.Observe(4, external: true)); // user chose another app during the commit
    }

    [Fact]
    public void TaskbarReturn_HeldDragAndTrayButtonReleaseAreNotAnotherPress()
    {
        var request = new TrayForegroundHandoff(1, fromTaskbar: true, mouseDown: true);
        Assert.False(request.Observe(2, true, buttonDown: true, pointerOnApplication: true));
        Assert.False(request.Observe(2, true, pointerOnApplication: true));
        Assert.False(request.Observe(2, true, buttonDown: true, pointerOnApplication: false));
        Assert.False(request.Observe(2, true));
        Assert.True(request.Observe(2, true, buttonDown: true, pointerOnApplication: true));
        Assert.True(request.Observe(2, true));
    }

    [Fact]
    public void TaskbarReturn_AltTabDuringCommitWinsEvenWhenKeysAreReleasedBeforeLanding()
    {
        var request = new TrayForegroundHandoff(1, fromTaskbar: true);
        Assert.False(request.Observe(3, external: false, taskSwitch: true));
        Assert.True(request.Observe(2, external: true));
        var held = new TrayForegroundHandoff(1, fromTaskbar: true, switching: true);
        Assert.False(held.Observe(2, external: true, taskSwitch: true));
        Assert.False(held.Observe(2, external: true));
        Assert.True(held.Observe(2, external: true, taskSwitch: true));
    }

    [Theory]
    [InlineData(true, false, false, true)]
    [InlineData(true, true, false, true)]
    [InlineData(false, false, false, false)]
    [InlineData(false, false, true, false)]
    [InlineData(false, true, true, true)]
    [InlineData(false, true, false, false)]
    public void ShouldHide_coversRaisedHiddenForegroundAndBehindStates(
        bool raised,
        bool visible,
        bool foregroundLocal,
        bool expected)
    {
        Assert.Equal(
            expected,
            TrayToggleDecisionPolicy.ShouldHide(
                new TrayToggleDecisionContext(
                    IsDesktopPinnedMode: false,
                    IsQuickRevealMode: false,
                    raised,
                    visible,
                    foregroundLocal)));
    }

    [Theory]
    [InlineData(true, false, false, true)]
    [InlineData(true, true, false, true)]
    [InlineData(false, false, false, false)]
    [InlineData(false, true, false, false)]
    public void ShouldHide_inDesktopPinnedMode_dependsOnlyOnActualVisibility(
        bool visible,
        bool raised,
        bool foregroundLocal,
        bool expected)
    {
        Assert.Equal(
            expected,
            TrayToggleDecisionPolicy.ShouldHide(
                new TrayToggleDecisionContext(
                    IsDesktopPinnedMode: true,
                    IsQuickRevealMode: false,
                    raised,
                    visible,
                    foregroundLocal)));
    }

    [Theory]
    [InlineData(true, false, false, true)]
    [InlineData(true, true, true, true)]
    [InlineData(false, false, false, false)]
    [InlineData(false, true, true, false)]
    public void ShouldHide_inQuickRevealMode_dependsOnlyOnActualVisibility(
        bool visible,
        bool raised,
        bool foregroundLocal,
        bool expected)
    {
        Assert.Equal(
            expected,
            TrayToggleDecisionPolicy.ShouldHide(
                new TrayToggleDecisionContext(
                    IsDesktopPinnedMode: false,
                    IsQuickRevealMode: true,
                    raised,
                    visible,
                    foregroundLocal)));
    }
}
