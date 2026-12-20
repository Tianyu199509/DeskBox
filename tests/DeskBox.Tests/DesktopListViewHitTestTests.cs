using DeskBox.Services;

namespace DeskBox.Tests;

public sealed class DesktopListViewHitTestTests
{
    private const int OutOfMemory = unchecked((int)0x8007000E);
    private const int AccessDenied = unchecked((int)0x80070005);

    [Theory]
    [InlineData(OutOfMemory, "accHitTest")]
    [InlineData(AccessDenied, "accHitTest")]
    [InlineData(OutOfMemory, "AccessibleObjectFromWindow")]
    [InlineData(AccessDenied, "AccessibleObjectFromWindow")]
    public void ProtectedDesktop_OnlyTwoVerifiedBlankClicksToggle(int error, string stage)
    {
        int probes = 0;
        int scans = 0;
        var logs = new List<string>();
        DesktopIconPoint icon = new(14, 2);
        var policy = new DesktopListViewHitTestPolicy(
            _ => 1,
            (_, _, _) =>
            {
                probes++;
                return new(error, false, stage);
            },
            (_, x, y, count, _) =>
            {
                scans++;
                return Scan(new(x, y), count, _ => icon);
            },
            logs.Add);
        var clicks = new DesktopDoubleClickStateMachine(500, 4, 4);
        bool Click(uint t) => clicks.Process(
            960, 540, t, policy.IsBlank(123, 960, 540, t), out _);

        Assert.False(Click(1000));
        Assert.True(Click(1120));

        // A move between clicks invalidates even the second click of a pair.
        Assert.False(Click(1800));
        icon = new(942, 521);
        Assert.False(Click(1900));
        icon = new(14, 2);
        Assert.False(Click(2000));
        Assert.True(Click(2100));
        Assert.Equal(1, probes);
        Assert.Equal(6, scans);
        string message = Assert.Single(logs);
        Assert.Contains(stage, message);
        Assert.Contains($"0x{error:X8}", message);
    }

    [Theory]
    [InlineData(0, 3, 0, true)]
    [InlineData(0, 3, 1, false)]
    [InlineData(0, 9, 0, false)]
    [InlineData(0, 0, 0, false)]
    [InlineData(1, 3, 0, false)]
    [InlineData(unchecked((int)0x80004005), 3, 0, false)]
    public void AuthoritativeResultOrOtherError_NeverFallsThrough(
        int hr, ushort variant, int child, bool expected)
    {
        var policy = new DesktopListViewHitTestPolicy(
            _ => 5,
            (_, _, _) => new(hr,
                DesktopListViewAccessibilityInterop.IsBlankHitTestResult(hr, variant, child),
                "accHitTest"),
            (_, _, _, _, _) => throw new InvalidOperationException("Unexpected Shell scan"),
            _ => { });
        Assert.Equal(expected, policy.IsBlank(1, 0, 0, 0));
    }

    [Fact]
    public void EmptyFastPath_RequiresVerifiedCountAndCurrentView()
    {
        int? count = null;
        bool? verified = true;
        int probes = 0;
        int confirmations = 0;
        var policy = new DesktopListViewHitTestPolicy(
            _ => count,
            (_, _, _) =>
            {
                probes++;
                return new(OutOfMemory, true, "accHitTest");
            },
            (_, _, _, n, _) =>
            {
                Assert.Equal(0, n);
                confirmations++;
                return verified;
            },
            _ => { });

        Assert.False(policy.IsBlank(1, 20, 10, 0));
        Assert.Equal(0, confirmations);
        count = 0;
        Assert.True(policy.IsBlank(1, 20, 10, 1500));
        verified = false; // Edit control present.
        Assert.False(policy.IsBlank(1, 20, 10, 1600));
        verified = null; // Count changed, view lost or query timed out.
        Assert.False(policy.IsBlank(1, 20, 10, 1700));
        Assert.Equal(3, confirmations);
        Assert.Equal(1, probes);
    }

    [Fact]
    public void Recovery_RetriesAfterCooldownAndImmediatelyForNewExplorerWindow()
    {
        int probes = 0;
        var logs = new List<string>();
        var policy = new DesktopListViewHitTestPolicy(
            _ => 3,
            (_, _, _) => ++probes <= 2
                ? new(AccessDenied, false, "accHitTest")
                : new(0, true, "accHitTest"),
            (_, _, _, _, _) => false,
            logs.Add);

        Assert.False(policy.IsBlank(1, 5, 5, 1));
        Assert.False(policy.IsBlank(1, 5, 5, 100));
        Assert.Equal(1, probes);
        Assert.False(policy.IsBlank(2, 5, 5, 150));
        Assert.Equal(2, probes);
        Assert.Single(logs);
        Assert.True(policy.IsBlank(2, 5, 5, 10151));
        Assert.Equal(3, probes);
    }

    [Fact]
    public void TimedOutDesktop_BacksOffWithoutBlockingTheReplacementShell()
    {
        var policy = new DesktopListViewHitTestPolicy(
            _ => 5, (_, _, _) => new(0, true, "accHitTest"),
            (_, _, _, _, _) => throw new InvalidOperationException(),
            _ => { });

        policy.BackOff(1, 100);
        Assert.False(policy.IsBlank(1, 20, 10, 600));
        Assert.True(policy.IsBlank(2, 20, 10, 600));
        Assert.True(policy.IsBlank(1, 20, 10, 1100));
    }

    [Theory]
    [InlineData(100)]
    [InlineData(125)]
    [InlineData(150)]
    [InlineData(200)]
    public void ClientCells_ProtectIconsLabelsAndFocusedWrappedNamesAtDifferentScales(int scale)
    {
        DesktopIconPoint Scale(int x, int y) => new(x * scale / 100, y * scale / 100);
        bool? Blank(int x, int y, bool focused = false) => DesktopIconPositionInterop.ScanIconCells(
            Scale(x, y), Scale(76, 100), 1, focused ? 0 : -1,
            Environment.TickCount64, _ => Scale(14, 2));

        Assert.False(Blank(34, 14));
        Assert.False(Blank(5, 58)); // Label to the left of the image's origin.
        Assert.False(Blank(68, 96));
        Assert.False(Blank(34, 130, focused: true));
        Assert.True(Blank(34, 130));
        Assert.True(Blank(600, 400));
    }

    [Fact]
    public void PartialOrExpiredScan_CannotApproveBlank()
    {
        DesktopIconPoint point = new(640, 360);
        Assert.Null(Scan(point, 3, i => i == 1 ? null : new(14, 2)));
        Assert.False(Scan(point, 3, i => i == 2 ? new(620, 320) : new(14, 2)));
        Assert.True(Scan(point, 3, i => new(14, 2 + 100 * i)));
        Assert.Null(DesktopIconPositionInterop.ScanIconCells(
            point, new(0, 100), 1, -1, Environment.TickCount64, _ => new(14, 2)));
        Assert.Null(DesktopIconPositionInterop.ScanIconCells(
            point, new(76, 100), 1, 1, Environment.TickCount64, _ => new(14, 2)));
        Assert.Null(DesktopIconPositionInterop.ScanIconCells(
            point, new(76, 100), 1, -1, Environment.TickCount64 - 1000,
            _ => throw new InvalidOperationException("Expired scan must not enter Explorer")));
    }

    private static bool? Scan(DesktopIconPoint point, int count, Func<int, DesktopIconPoint?> read) =>
        DesktopIconPositionInterop.ScanIconCells(
            point, new(76, 100), count, -1, Environment.TickCount64, read);
}
