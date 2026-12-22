using System.Globalization;
using DeskBox.Models;
using DeskBox.Services;
using DeskBox.Services.Display;
using Windows.Graphics;
using Xunit.Abstractions;
using Obstacle = DeskBox.Services.WidgetPlacementPlanner.Obstacle;

namespace DeskBox.Tests;

public sealed class WorkspaceLayoutTests(ITestOutputHelper output)
{
    // Anonymous geometry only. Each header is batch, work width, work height and count.
    // Items are id, authored xywh+frame, projected xywh, flags, minima, compact and
    // actual old HWND xywh. Direct restorations replay their recorded rectangles.
    private static IEnumerable<(int Batch, int W, int H, AdaptiveItem[] Items, RectInt32[] Old)> Frames()
    {
        using var reader = File.OpenText(TestPaths.FromRepository(
            "tests/DeskBox.Tests/Fixtures/WorkspaceLayout/restore-1712.txt"));
        while (reader.ReadLine() is { } header)
        {
            var parts = header.Split(' ').Select(int.Parse).ToArray();
            var items = new AdaptiveItem[parts[3]];
            var old = new RectInt32[items.Length];
            for (int i = 0; i < items.Length; i++)
            {
                var a = reader.ReadLine()!.Split(' ');
                double D(int k) => double.Parse(a[k], CultureInfo.InvariantCulture);
                int I(int k) => int.Parse(a[k], CultureInfo.InvariantCulture);
                RectInt32 R(int k) => new(I(k), I(k + 1), I(k + 2), I(k + 3));
                items[i] = new(a[0], new ElasticRect(D(1), D(2), D(1) + D(3), D(2) + D(4)), D(5), D(6),
                    R(7), I(11) != 0, I(12) != 0, I(13) != 0, I(14) != 0, 5, I(15), I(16), I(17), I(18) != 0);
                old[i] = R(19);
            }
            yield return (parts[0], parts[1], parts[2], items, old);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RecoverFortyFieldFramesWithoutOverwritingAnyAuthoredGeometry(bool withHistory)
    {
        int frames = 0, badOld = 0, rectangles = 0, chosen = 0;
        var learner = new LayoutLearning();
        foreach (var (batch, w, h, items, old) in Frames())
        {
            var source = items.ToArray();
            if (!WorkspaceLayout.Valid(old, w, h)) badOld++;
            var fit = AdaptiveDisplayPlan.Compute(items, w, h, 1, 5, false, out var plan);
            if (withHistory)
            {
                // Explicit collective moves, never the broken field observations.
                var ids = items.Select(t => t.Id).ToArray();
                var training = plan.Select(t => new RectInt32(t.X + 20, t.Y + 10, t.Width, t.Height)).ToArray();
                for (int k = 0; k < 2; k++) learner.ObserveFormation("desktop", "base", ids, training, w + 60, h + 40);
                var deterministic = plan;
                if (learner.Rank("desktop", "new", items, w, h, 1, 5, false, ref plan)) chosen++;
                for (int i = 0; i < items.Length; i++)
                {
                    Assert.Equal(deterministic[i].Width, plan[i].Width);
                    Assert.Equal(deterministic[i].Height, plan[i].Height);
                    if (items[i].Tuned) Assert.Equal(deterministic[i], plan[i]);
                }
            }
            output.WriteLine($"batch {batch} {w}x{h} {fit} " + string.Join(" ", plan.Select((r, i) => $"{items[i].Id}:{r.X},{r.Y},{r.Width},{r.Height}")));
            Assert.True(fit != AdaptiveFit.Conflict && WorkspaceLayout.Valid(plan, w, h), $"batch {batch}: {fit}");
            Assert.Equal(source, items);
            if (batch is 49 or 53 or 90)
            {
                var q = plan[Array.FindIndex(items, i => i.Id == "note")];
                var t = plan[Array.FindIndex(items, i => i.Id == "time")];
                Assert.Equal(q.X, t.X);
                Assert.Equal(q.Width, t.Width);
                Assert.InRange(t.Y - q.Y - q.Height, 4, 6);
            }
            if (batch is 108 or 118 or 122)
            {
                Assert.NotEqual(AdaptiveFit.Exact, fit);
                var a = plan[Array.FindIndex(items, i => i.Id == "newA")];
                var b = plan[Array.FindIndex(items, i => i.Id == "newB")];
                var c = plan[Array.FindIndex(items, i => i.Id == "newC")];
                Assert.Equal(a.X, b.X);
                Assert.Equal(b.X, c.X);
                Assert.Equal(5, b.Y - a.Y - a.Height);
                Assert.Equal(5, c.Y - b.Y - b.Height);
            }
            frames++;
            rectangles += items.Length;
        }
        output.WriteLine($"old intersections in {badOld}/{frames}; new=0; personal={chosen}");
        Assert.Equal(22, badOld);
        Assert.Equal(40, frames);
        Assert.Equal(267, rectangles);
        if (withHistory) Assert.True(chosen > 0);
    }

    [Theory]
    [InlineData(1, 0)]
    [InlineData(1.25, -1575)]
    [InlineData(1.5, 1920)]
    [InlineData(2, -2520)]
    public void OrganizationBatchKeepsAllExistingWindowsAndAdaptsHeight(double scale, int left)
    {
        int P(int v) => (int)Math.Round(scale * v);
        RectInt32 Box(int x, int y, int w, int h) => new(left + P(x), P(y), P(w), P(h));
        var area = Box(0, 0, 1260, 796);
        List<Obstacle> obs = [new(Box(972,16,280,113)),new(Box(972,283,280,504)),
            new(Box(695,15,280,52)),new(Box(695,73,272,130)),new(Box(972,134,280,144)),new(Box(695,208,272,579)),
            new(Box(679,19,272,304),true)];
        var original = obs.ToArray();
        var plan = new DesktopOrganizationPlan
        {
            Targets = Enumerable.Range(0, 3).Select(i =>
            new DesktopOrganizationTargetPlan { CreatesWidget = true, TargetWidgetId = i.ToString() }).ToList()
        };
        Assert.True(DesktopOrganizationPlacementPlanner.TryAssignPhysicalBounds(plan, area, obs,
            280 * scale, 400 * scale, 16 * scale, 5 * scale, P(32)));
        Assert.Equal(original, obs);
        var placed = new List<RectInt32>();
        foreach (var target in plan.Targets)
        {
            Assert.NotNull(target.PlannedBounds);
            var a = target.PlannedBounds.Value;
            var rect = new RectInt32((int)a.X, (int)a.Y, (int)a.Width, (int)a.Height);
            Assert.True(rect.X >= left && rect.X + rect.Width <= left + area.Width && rect.Y >= 0 &&
                rect.Y + rect.Height <= area.Height);
            Assert.DoesNotContain(obs, o => !o.ExpandedPreview && WorkspaceLayout.Intersects(rect, o.Bounds));
            Assert.DoesNotContain(placed, r => WorkspaceLayout.Intersects(rect, r));
            placed.Add(rect);
        }
        Assert.Contains(placed, r => r.Height < P(400));
        if (scale == 1)
        {
            Assert.Equal(new RectInt32(125, 420, 280, 376), placed[2]);
        }
        output.WriteLine($"scale={scale} " + string.Join(" ", placed.Select(r => $"{r.X},{r.Y},{r.Width},{r.Height}")));
    }

    [Fact]
    public void OffscreenDragStoresWhatFitsAndRoundTripsThroughTheRealAnchorCodec()
    {
        var area = new RectInt32(0, 0, 1580, 811);
        var scene = new WorkspaceLayout(area, [new(new(726, 16, 280, 400)), new(new(726, 421, 280, 174))], 5, 32);
        Assert.True(scene.TryCommit(new(726, 600, 280, 400), false, 140, 96, out var actual));
        Assert.Equal(new RectInt32(726, 600, 280, 211), actual);
        var config = new WidgetConfig { BoundsCoordinateVersion = WidgetConfig.CurrentBoundsCoordinateVersion };
        WidgetPositioningService.CaptureOnDisplay(config, actual, new WidgetScreenInfo(1, "panel", "display", area, area, true, 1));
        Assert.Equal(actual, WidgetPositioningService.ResolveOnWorkArea(config, area, 1, out _));
        Assert.True(scene.TryCommit(new(726, 600, 280, 400), true, 140, 96, out var locked));
        Assert.Equal(400, locked.Height);
        Assert.NotEqual(726, locked.X);
    }

    [Fact]
    public void WholeMoveRemainsRigidWhenOneMemberWouldHitStationaryWindow()
    {
        var area = new RectInt32(-1200, -90, 1200, 860);
        var scene = new WorkspaceLayout(area, [new(new(-450, 0, 200, 300))], 5, 32);
        RectInt32[] original = [new(-1100, 0, 200, 100), new(-895, 0, 200, 100)];
        Assert.Equal(new PointInt32(245, 0), scene.SettleFormation(original, new PointInt32(315, 0)));
        Assert.Equal(new PointInt32(50, 50), scene.SettleFormation(original, new PointInt32(50, 50)));
    }

    [Fact]
    public void FormationAndNewPlacementUseOnlyRepeatedCompatibleCorrections()
    {
        var learner = new LayoutLearning();
        string[] ids = ["file", "note"];
        RectInt32[] evidence = [new(60, 50, 200, 120), new(265, 50, 200, 120)];
        AdaptiveItem[] items = ids.Select((id, i) => new AdaptiveItem(id, new ElasticRect(400 + i * 205, 25, 600 + i * 205, 145),
            1100, 800, new RectInt32(400 + i * 205, 25, 200, 120), false, false, false, false, 5, 15, 140, 96)).ToArray();
        var start = items.Select(i => i.Preferred).ToArray();
        var result = start;
        learner.ObserveFormation("primary", "a", ids, evidence, 1000, 700);
        Assert.Equal(1, learner.Count);
        Assert.False(learner.Rank("primary", "b", items, 1000, 700, 1, 5, false, ref result));
        learner.ObserveFormation("primary", "a", ids, evidence, 1000, 700);
        Assert.True(learner.Rank("primary", "b", items, 1000, 700, 1, 5, false, ref result));
        Assert.Equal(evidence, result);
        result = start;
        Assert.False(learner.Rank("primary", "b", [items[0] with { Pinned = true }, items[1]], 1000, 700, 1, 5, false, ref result));
        var area = new RectInt32(-1000, 0, 1000, 700);
        var sample = LayoutLearning.Sample("primary", "one", false, evidence[0], 1000, 700) with { CreatedKind = (int)WidgetKind.File };
        for (int i = 0; i < 3; i++) learner.Observe(sample, "a", evidence[0]);
        Assert.Null(learner.CreationTarget("primary", "b", (int)WidgetKind.File, area, 200, 120));
        learner.Observe(sample with { Unit = LayoutLearning.Key("two") }, "a", evidence[0]);
        var hint = learner.CreationTarget("primary", "b", (int)WidgetKind.File, area, 200, 120);
        Assert.Equal(new RectInt32(-940, 50, 200, 120), hint);
        Assert.Null(learner.CreationTarget("primary", "b", (int)WidgetKind.Custom, area, 200, 120));
        var scene = new WorkspaceLayout(area, [], 5, 32);
        Assert.True(scene.TryCreate(2, new(-220, 16, 200, 120), out var created, hint));
        Assert.Equal(hint, created[0]);
        var crowded = new WorkspaceLayout(area, [new(hint!.Value)], 5, 32);
        Assert.True(crowded.TryCreate(2, new(-220, 16, 200, 120), out var safe, hint));
        Assert.DoesNotContain(safe, r => WorkspaceLayout.Intersects(r, hint.Value));
        learner.Reject("primary", "b");
        Assert.Null(learner.CreationTarget("primary", "b", (int)WidgetKind.File, area, 200, 120));
    }
}
