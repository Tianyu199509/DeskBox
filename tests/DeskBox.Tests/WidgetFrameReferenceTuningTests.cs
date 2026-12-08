using DeskBox.Models;
using DeskBox.Services;
using DeskBox.Services.Display;

namespace DeskBox.Tests;

/// <summary>
/// Win10 field report: switching 1920×1080 → 1440×900, hand-tuning a widget
/// there, then switching back changed the 1920×1080 size (the edit had been
/// inverted into the single authored reference). Hand edits at a
/// non-reference resolution are now kept per resolution.
/// </summary>
public sealed class WidgetFrameReferenceTuningTests
{
    private static WidgetTopologyMonitorProfile Monitor(int width, int height) => new()
    {
        StableId = "panel",
        DeviceName = @"\\.\DISPLAY1",
        IsPrimary = true,
        MonitorX = 0,
        MonitorY = 0,
        MonitorWidth = width,
        MonitorHeight = height + 40,
        WorkAreaX = 0,
        WorkAreaY = 0,
        WorkAreaWidth = width,
        WorkAreaHeight = height,
        DpiScale = 1
    };

    private static WidgetConfig Widget(string id, double marginX) => new()
    {
        Id = id,
        Width = 600,
        Height = 500,
        BoundsCoordinateVersion = WidgetConfig.CurrentBoundsCoordinateVersion,
        PositionAnchor = WidgetPositionAnchors.LeftTop,
        PositionMarginX = marginX,
        PositionMarginY = 40,
        PositionMonitorStableId = "panel",
        PositionMonitorDeviceName = @"\\.\DISPLAY1",
        PositionMonitorWasPrimary = true
    };

    /// <summary>Mirrors WidgetManager.CommitUserPlacement + MarkSurfaceEntryAuthoritative.</summary>
    private static void CommitUserEdit(
        WidgetTopologyLayoutService service,
        AppSettings settings,
        WidgetConfig widget,
        WidgetDisplayTopologySnapshot topology,
        DateTimeOffset at)
    {
        widget.LastUserPlacementUtc = at;
        widget.LastUserPlacementTopologyKey = topology.Key;
        Assert.True(service.CaptureSurface(settings, widget, topology));
        WidgetSurfaceLayoutProfile entry = settings.WidgetTopologyLayouts[topology.Key].Surfaces[widget.Id];
        entry.IsAuthoritative = true;
        entry.AuthoredAtUtc = at;
    }

    [Theory]
    [InlineData(SettingsService.WidgetDisplayScalingFixedSize)]
    [InlineData(SettingsService.WidgetDisplayScalingElasticScale)]
    public void TuningAtTemporaryResolution_DoesNotChangeOriginalResolutionLayout(string scalingMode)
    {
        WidgetConfig widget = Widget("grid", 24);
        var settings = new AppSettings { Widgets = [widget] };
        settings.WidgetLayout.WidgetDisplayScalingMode = scalingMode;
        var service = new WidgetTopologyLayoutService();
        WidgetDisplayTopologySnapshot fhd = WidgetTopologyLayoutService.CreateSnapshotForTest(Monitor(1920, 1040));
        WidgetDisplayTopologySnapshot small = WidgetTopologyLayoutService.CreateSnapshotForTest(Monitor(1440, 860));
        Assert.Equal(fhd.Key, small.Key);

        service.Activate(settings, fhd);
        service.Activate(settings, small);

        // User hand-tunes the widget for 1440×900.
        widget.Width = 420;
        widget.Height = 380;
        widget.PositionMarginX = 30;
        widget.PositionMarginY = 28;
        CommitUserEdit(service, settings, widget, small, DateTimeOffset.UtcNow.AddMinutes(1));

        // Back to 1920×1080: exactly the original layout.
        service.Activate(settings, fhd);
        Assert.Equal(600, widget.Width, 6);
        Assert.Equal(500, widget.Height, 6);
        Assert.Equal(24, widget.PositionMarginX, 6);
        Assert.Equal(40, widget.PositionMarginY, 6);

        // Back to 1440×900: the hand-tuned layout is recalled.
        service.Activate(settings, small);
        Assert.Equal(420, widget.Width, 6);
        Assert.Equal(380, widget.Height, 6);
        Assert.Equal(30, widget.PositionMarginX, 6);
        Assert.Equal(28, widget.PositionMarginY, 6);

        // Repeated flips stay stable (no drift).
        service.Activate(settings, fhd);
        service.Activate(settings, small);
        service.Activate(settings, fhd);
        Assert.Equal(600, widget.Width, 6);
        Assert.Equal(500, widget.Height, 6);
    }

    [Fact]
    public void EditAtOriginalResolution_StillUpdatesAuthoredLayout_AndKeepsOtherTuning()
    {
        WidgetConfig widget = Widget("grid", 24);
        var settings = new AppSettings { Widgets = [widget] };
        var service = new WidgetTopologyLayoutService();
        WidgetDisplayTopologySnapshot fhd = WidgetTopologyLayoutService.CreateSnapshotForTest(Monitor(1920, 1040));
        WidgetDisplayTopologySnapshot small = WidgetTopologyLayoutService.CreateSnapshotForTest(Monitor(1440, 860));

        service.Activate(settings, fhd);
        service.Activate(settings, small);
        widget.Width = 420;
        widget.Height = 380;
        CommitUserEdit(service, settings, widget, small, DateTimeOffset.UtcNow.AddMinutes(1));

        service.Activate(settings, fhd);
        widget.Width = 700;
        widget.Height = 560;
        CommitUserEdit(service, settings, widget, fhd, DateTimeOffset.UtcNow.AddMinutes(2));

        WidgetSurfaceLayoutProfile entry = settings.WidgetTopologyLayouts[fhd.Key].Surfaces[widget.Id];
        Assert.Equal(700, entry.Reference!.Width, 6);
        Assert.Equal(560, entry.Reference.Height, 6);

        service.Activate(settings, small);
        Assert.Equal(420, widget.Width, 6);
        Assert.Equal(380, widget.Height, 6);

        service.Activate(settings, fhd);
        Assert.Equal(700, widget.Width, 6);
        Assert.Equal(560, widget.Height, 6);
    }

    [Fact]
    public void UntunedResolution_StillUsesElasticProjectionOfAuthoredLayout()
    {
        WidgetConfig tuned = Widget("tuned", 24);
        WidgetConfig untouched = Widget("untouched", 700);
        var settings = new AppSettings { Widgets = [tuned, untouched] };
        settings.WidgetLayout.WidgetDisplayScalingMode = SettingsService.WidgetDisplayScalingElasticScale;
        var service = new WidgetTopologyLayoutService();
        WidgetDisplayTopologySnapshot fhd = WidgetTopologyLayoutService.CreateSnapshotForTest(Monitor(1920, 1040));
        WidgetDisplayTopologySnapshot small = WidgetTopologyLayoutService.CreateSnapshotForTest(Monitor(1440, 860));
        WidgetDisplayTopologySnapshot qhd = WidgetTopologyLayoutService.CreateSnapshotForTest(Monitor(2560, 1400));

        service.Activate(settings, fhd);
        service.Activate(settings, small);
        tuned.Width = 420;
        CommitUserEdit(service, settings, tuned, small, DateTimeOffset.UtcNow.AddMinutes(1));

        // A resolution never tuned: both widgets follow the authored layout's
        // elastic projection exactly as before (the 1440 tuning is not used).
        service.Activate(settings, qhd);
        Assert.Equal(untouched.Width, tuned.Width, 6);
        Assert.True(tuned.Width >= 600);
    }

    [Fact]
    public void SystemCaptureAtStretchedFrame_KeepsLegacyReferenceInversion()
    {
        // Non-user (activation-time) captures keep the existing contract:
        // PlacementOnStretchedDisplay_IsStoredInTheReferenceFrame.
        WidgetConfig widget = Widget("solo", 24);
        var settings = new AppSettings { Widgets = [widget] };
        settings.WidgetLayout.WidgetDisplayScalingMode = SettingsService.WidgetDisplayScalingElasticScale;
        var service = new WidgetTopologyLayoutService();
        WidgetDisplayTopologySnapshot fhd = WidgetTopologyLayoutService.CreateSnapshotForTest(Monitor(1920, 1040));
        WidgetDisplayTopologySnapshot uhd = WidgetTopologyLayoutService.CreateSnapshotForTest(Monitor(3840, 2080));

        service.Activate(settings, fhd);
        service.Activate(settings, uhd);
        widget.Width = 1000;
        service.Activate(settings, uhd);

        Assert.Null(settings.WidgetTopologyLayouts[fhd.Key].Surfaces[widget.Id].FrameReferences);
    }

    // ── Pure helpers ──

    [Fact]
    public void Resolve_IgnoresTuningAtTheAuthoredFrame()
    {
        var entry = new WidgetSurfaceLayoutProfile
        {
            Reference = Ref(1920, 1040, 600),
            FrameReferences = new(StringComparer.Ordinal)
            {
                ["1440x860"] = Ref(1440, 860, 420),
                ["1920x1040"] = Ref(1920, 1040, 999)
            }
        };

        Assert.Equal(420, WidgetFrameReferences.Resolve(entry, 1440, 860)!.Width);
        Assert.Null(WidgetFrameReferences.Resolve(entry, 1920, 1040));
        Assert.Null(WidgetFrameReferences.Resolve(entry, 2560, 1400));
        Assert.Equal(420, WidgetFrameReferences.Resolve(entry, 1440.4, 859.6)!.Width);
    }

    [Fact]
    public void Resolve_RejectsUnusableTuning()
    {
        var entry = new WidgetSurfaceLayoutProfile
        {
            Reference = Ref(1920, 1040, 600),
            FrameReferences = new(StringComparer.Ordinal) { ["1440x860"] = Ref(1440, 860, double.NaN) }
        };

        Assert.Null(WidgetFrameReferences.Resolve(entry, 1440, 860));
    }

    [Fact]
    public void Trim_KeepsMostRecentlyTunedEntries()
    {
        var now = DateTimeOffset.Parse("2026-12-03T10:00:00Z");
        var map = new Dictionary<string, WidgetSurfaceLayoutReference>(StringComparer.Ordinal);
        for (int i = 0; i < 9; i++)
        {
            WidgetSurfaceLayoutReference r = Ref(1000 + i, 800, 300);
            r.AuthoredAtUtc = now.AddMinutes(i);
            map[WidgetFrameReferences.FrameKey(1000 + i, 800)] = r;
        }

        WidgetFrameReferences.Trim(map);

        Assert.Equal(WidgetFrameReferences.MaxEntriesPerSurface, map.Count);
        Assert.DoesNotContain("1000x800", map.Keys);
        Assert.Contains("1008x800", map.Keys);
    }

    [Fact]
    public void Clone_IsDeepAndNullForEmpty()
    {
        Assert.Null(WidgetFrameReferences.Clone(null));
        Assert.Null(WidgetFrameReferences.Clone(new Dictionary<string, WidgetSurfaceLayoutReference>()));

        var source = new Dictionary<string, WidgetSurfaceLayoutReference> { ["1440x860"] = Ref(1440, 860, 420) };
        Dictionary<string, WidgetSurfaceLayoutReference> clone = WidgetFrameReferences.Clone(source)!;
        clone["1440x860"].Width = 1;
        Assert.Equal(420, source["1440x860"].Width);
    }

    private static WidgetSurfaceLayoutReference Ref(double frameWidth, double frameHeight, double width) => new()
    {
        FrameWidth = frameWidth,
        FrameHeight = frameHeight,
        PositionAnchor = WidgetPositionAnchors.LeftTop,
        PositionMarginX = 24,
        PositionMarginY = 40,
        Width = width,
        Height = 400
    };
}
