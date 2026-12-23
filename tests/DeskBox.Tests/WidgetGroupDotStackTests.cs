using System.Text.Json;
using DeskBox.Contracts;
using DeskBox.Core.Persistence;
using DeskBox.Features.GroupNavigation;
using DeskBox.Models;
using DeskBox.Services;

namespace DeskBox.Tests;

public sealed class WidgetGroupDotStackTests
{
    [Theory]
    [InlineData("Stack", "Stack")]
    [InlineData("Auto", "Stack")]
    [InlineData("Tabs", "Tabs")]
    [InlineData("EqualTabs", "EqualTabs")]
    [InlineData("DotStack", "DotStack")]
    [InlineData("FollowDefault", "DotStack")]
    [InlineData("Unknown", "Tabs")]
    public void PreservesLegacyLayoutAndRestoresSavedChrome(string value, string expected)
    {
        var group = new WidgetGroupConfig { NavigationStyle = value, ChromeMode = "Compact" };
        Assert.Equal(expected, WidgetGroupNavigationStyles.Resolve(value, "DotStack"));
        Assert.Equal(expected == "DotStack" ? WidgetChromeMode.Hidden : WidgetChromeMode.Compact,
            WidgetGroupChromePolicy.ResolvePresentationMode(group, "DotStack"));
        Assert.Equal("Compact", group.ChromeMode);
        group.NavigationStyle = "FollowDefault";
        Assert.Equal(WidgetChromeMode.Compact, WidgetGroupChromePolicy.ResolvePresentationMode(group, "Tabs"));
    }

    [Fact]
    public void OptionsRoundTripThroughDeviceLayoutAndInheritIndependently()
    {
        var layout = new WidgetLayoutSettingsSlice
        {
            WidgetGroupDefaultNavigationStyle = "DotStack",
            WidgetGroupStackOptions = new(true, false, true),
            WidgetGroups = [new() { StackOptions = new(false, true, null) }]
        };
        var metadata = WidgetLayoutJsonContext.Default.WidgetLayoutDocument;
        string json = JsonSerializer.Serialize(new WidgetLayoutDocument { Layout = layout }, metadata);
        var copy = JsonSerializer.Deserialize(json, metadata)!.Layout;
        Assert.Equal("DotStack", copy.WidgetGroupDefaultNavigationStyle);
        var options = Assert.Single(copy.WidgetGroups).StackOptions;
        Assert.Equal(layout.WidgetGroups[0].StackOptions, options);
        Assert.Equal(new WidgetStackOptions(false, true, true, false), options.Resolve(copy.WidgetGroupStackOptions));
        Assert.Equal(new WidgetStackOptions(false, false, false, false), new WidgetStackOptions().Resolve(default));
    }

    [Fact]
    public async Task SettingsHostForwardsStackPreferencesAndKeepsOtherLayoutsIntact()
    {
        var path = Path.Combine(Path.GetTempPath(), "DeskBox.Tests", Guid.NewGuid().ToString("N"));
        var service = new SettingsService(path);
        var sent = new List<GroupNavigationDefaultsChange>();
        var coordinator = new GroupNavigationSettingsCoordinator(service, change =>
        {
            sent.Add(change);
            return Task.CompletedTask;
        });
        var editor = new GroupNavigationSettingsViewModel(coordinator, key => key);
        Assert.Empty(sent);
        editor.DefaultNavigationStyle = WidgetGroupNavigationStyles.DotStack;
        Assert.False(editor.HasTitle);
        Assert.False(editor.IsDefaultHoverSwitchApplicable);
        Assert.Equal("Right", editor.StackSide);
        editor.StackSide = "Left";
        Assert.Equal("Left", editor.StackSide);
        editor.StackOutside = true;
        editor.StackAutoHide = true;
        editor.StackSmartWheel = true;
        Assert.Equal(new WidgetStackOptions(true, true, true, true), sent.Last().StackOptions);
        editor.DefaultNavigationStyle = WidgetGroupNavigationStyles.EqualTabs;
        Assert.True(editor.HasTitle);
        Assert.True(editor.IsDefaultHoverSwitchApplicable);
        Assert.Equal(new WidgetStackOptions(true, true, true, true), coordinator.ReadAll().StackOptions);
        coordinator.Stop();
        await service.FlushPendingSaveAsync();
        if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
    }

    [Theory]
    [InlineData(150, 96, 8)]
    [InlineData(320, 240, 3)]
    [InlineData(1000, 600, 2)]
    public void HoverDoesNotMoveContentOrReachTheResizeAndDragHandles(double width, double height, int count)
    {
        var range = WidgetStackLayout.VisibleRange(height, count, count - 1);
        Assert.Equal(count, range.First + range.Count);
        count = range.Count;
        var rail = WidgetStackLayout.Measure(width, height, count, false, false);
        Assert.True(rail.Height <= height - 20);
        Assert.True(rail.Pitch * count <= rail.Height);
        Assert.False(rail.ContainsWheel(7, 0, false, true));
        Assert.False(rail.ContainsWheel(rail.Center + 15, 0, false, false));
        Assert.True(rail.ContainsWheel(rail.Center + 15, 0, false, true));
        var scroll = WidgetStackLayout.Measure(width, height, count, false, true);
        Assert.False(scroll.ContainsWheel(15, 0, false, true));
        Assert.True(scroll.Center - WidgetStackLayout.ButtonWidth / 2 >= scroll.Clearance);
        Assert.Equal(rail.Pitch, scroll.Pitch);
    }

    [Theory]
    [InlineData(WidgetKind.File, true, 20)]
    [InlineData(WidgetKind.File, false, 12)]
    [InlineData(WidgetKind.Todo, false, 20)]
    [InlineData(WidgetKind.Weather, true, 20)]
    [InlineData(WidgetKind.SystemMonitor, true, 12)]
    public void MixedStackKeepsOneWheelTargetAcrossMembers(WidgetKind other, bool fileScroll, int center)
    {
        WidgetKind[] kinds = [WidgetKind.Glance, other, WidgetKind.Search];
        for (int index = 0; index < kinds.Length; index++)
        {
            var ordered = kinds.Skip(index).Concat(kinds.Take(index));
            bool clearance = WidgetStackLayout.NeedsScrollBarClearance(ordered, fileScroll);
            var rail = WidgetStackLayout.Measure(319, 280, kinds.Length, false, clearance);
            Assert.Equal(center, rail.Center);
            Assert.True(rail.ContainsWheel(center, 0, false, false));
            Assert.Equal(10, WidgetStackLayout.Measure(339, 280, kinds.Length, true, clearance).Center);
        }
    }

    [Fact]
    public void TightFourColumnLayoutKeepsDotsBetweenFileLabelAndScrollIndicator()
    {
        // At 319 DIPs the fourth label occupies [243,295), the scrollbar
        // and right resize edge occupy the outer 16 DIPs.
        var rail = WidgetStackLayout.Measure(319, 280, 3, false, true);
        double x = 319 - rail.Center;
        Assert.True(x - WidgetStackLayout.ButtonWidth / 2 >= 295);
        Assert.True(x + WidgetStackLayout.ButtonWidth / 2 <= 303);
        Assert.True(WidgetStackLayout.DotDiameter >= 6);
        Assert.Equal(WidgetStackLayout.ScrimWidth, 2 * WidgetStackLayout.ScrimRadius);
        Assert.Equal(14, rail.Pitch);
        Assert.Equal(54, rail.Height);
    }

    [Theory]
    [InlineData(false, 1.0, 20)]
    [InlineData(true, 1.25, -25)]
    [InlineData(false, 1.5, 30)]
    [InlineData(true, 2.0, -40)]
    public void OutsideExtendsOnlyTheRequestedEdgeAndNeverPersistsItsWidth(bool left, double scale, int expected)
    {
        var card = new Windows.Graphics.RectInt32(-900, 20, 335, 280);
        var host = WidgetStackHost.ForCard(card, -1200, 0, scale, left);
        Assert.Equal(expected, host.Extension);
        for (int i = 0; i < 100; i++)
        {
            var expanded = host.Expand(card);
            Assert.Equal(left ? -900 + expected : -900, expanded.X);
            Assert.Equal(335 + Math.Abs(expected), expanded.Width);
            card = host.Card(expanded);
        }
        Assert.Equal(-900, card.X);
        Assert.Equal(335, card.Width);
        Assert.True(host.OverlapsSide(card, new(left ? -920 : -565, 20, 20, 100)));
        Assert.False(host.OverlapsSide(card, new(-920, 300, 355, 60)));
        Assert.Equal(0, WidgetStackHost.ForCard(card, -910, -555, scale, left).Width);
    }

    [Theory]
    [InlineData(48, 8, 0, 0, 3)]
    [InlineData(96, 8, 4, 3, 3)]
    [InlineData(96, 8, 7, 5, 3)]
    [InlineData(260, 8, 4, 0, 8)]
    public void SmallWindowKeepsTheActiveMemberReachable(int height, int count, int active, int start, int shown)
    {
        Assert.Equal((start, shown), WidgetStackLayout.VisibleRange(height, count, active));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void WheelBurstCannotTransferAcrossRailBoundary(bool startsOnRail)
    {
        var gesture = new WidgetStackWheel();
        Assert.True(gesture.Observe(0, startsOnRail, "a"));
        Assert.Equal(0, gesture.Consume(90));
        Assert.False(gesture.Observe(15, !startsOnRail, "a"));
        Assert.Equal(0, gesture.Consume(120));
        Assert.False(gesture.Observe(40, startsOnRail, "a"));
        Assert.True(gesture.Observe(260, true, "a"));
        Assert.Equal(1, gesture.Consume(-120));
        gesture.Observe(290, false, "b");
        Assert.True(gesture.OwnsRemainder);
        Assert.Equal(0, gesture.Consume(-120));
    }

    [Fact]
    public void WheelAccumulatesPrecisionInputAndBlocksDuringDrag()
    {
        var gesture = new WidgetStackWheel();
        gesture.Observe(0, true, "a");
        Assert.Equal(0, gesture.Consume(-60));
        gesture.Observe(5, true, "a");
        Assert.Equal(1, gesture.Consume(-60));
        Assert.Equal(0, gesture.Consume(-120));
        gesture.Observe(500, true, "a");
        gesture.Block();
        Assert.Equal(0, gesture.Consume(120));
        gesture.Observe(800, true, "a");
        Assert.Equal(-1, gesture.Consume(120));
    }

    [Fact]
    public void ContentWheelIsOptInForReadOnlySurfaces()
    {
        foreach (WidgetKind kind in Enum.GetValues<WidgetKind>())
        {
            Assert.Equal(kind is WidgetKind.Weather or WidgetKind.Glance or WidgetKind.SystemMonitor,
                WidgetStackWheel.SupportsSmartWheel(kind));
        }
    }

    [Fact]
    public void AutoUsesOneViewportOfTravelButRespectsExplicitAndReducedMotion()
    {
        Assert.Equal(WidgetGroupSwitchAnimationEffect.Vertical,
            WidgetGroupSwitchAnimationPolicy.ResolveEffect("Auto", "DotStack", WidgetKind.File));
        Assert.Equal(WidgetGroupSwitchAnimationEffect.Horizontal,
            WidgetGroupSwitchAnimationPolicy.ResolveEffect("Horizontal", "DotStack", WidgetKind.Todo));
        var effect = WidgetGroupSwitchAnimationPolicy.ResolveEffect("Auto", "DotStack", WidgetKind.Weather);
        var profile = WidgetContentTransitionProfile.Create(true, true, effect, 320);
        Assert.Equal(WidgetGroupSwitchAnimationEffect.StackPage, effect);
        Assert.Equal(320, profile.TranslationDistance);
        Assert.Equal(profile.IncomingDurationMilliseconds, profile.OutgoingDurationMilliseconds);
        Assert.Equal(0, WidgetContentTransitionProfile.Create(false, true, effect, 320).DurationMilliseconds);
        Assert.Equal(WidgetGroupSwitchAnimationEffect.Suppress,
            WidgetGroupSwitchAnimationPolicy.ResolveEffect("None", "DotStack"));
        Assert.Equal(WidgetGroupSwitchAnimationEffect.Horizontal,
            WidgetGroupSwitchAnimationPolicy.ResolveEffect("Horizontal", "DotStack"));
    }
}
