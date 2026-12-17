using System.Text.Json;
using DeskBox.Contracts;
using DeskBox.Features.Appearance;
using DeskBox.Features.Capsule;
using DeskBox.Features.Interaction;
using DeskBox.Models;
using DeskBox.Services;
using Windows.Graphics;

namespace DeskBox.Tests;

public sealed class WidgetLayoutTests
{
    [Fact]
    public void OldSettingsKeepAutomaticSizingAndFreeResize()
    {
        var settings = JsonSerializer.Deserialize("{}", SettingsJsonContext.Default.AppSettings)!;
        var style = WidgetTitleStyle.Resolve(settings.WidgetShell, new WidgetConfig());
        Assert.Equal("Color", style.IconMode);
        Assert.Equal(new TitleTextSettings("Left", 0, 1), style.Text);
        Assert.False(settings.WidgetShell.FileGridSnapEnabled);
        Assert.Equal(0, settings.WidgetShell.WidgetCompactHeight);
        Assert.Equal(42, WidgetCompactBoundsCalculator.ResolveLogicalHeight("Summary", WidgetKind.File));
        Assert.Equal(52, WidgetCompactBoundsCalculator.ResolveLogicalHeight("Smart", WidgetKind.File));
    }

    [Fact]
    public void StyleResolutionHandlesBothDirectionsAndNonFiniteData()
    {
        var shell = new WidgetShellSettingsSlice
        {
            WidgetTitleIconMode = "Hidden", WidgetTitleAlignment = "Right",
            WidgetTitleOpacity = double.NaN, WidgetCompactHeight = 1000, WidgetTitleFontSize = 1
        };
        var config = new WidgetConfig
        {
            TitleIconVisibleOverride = true, TitleAlignmentOverride = "Center",
            TitleFontSizeOverride = double.PositiveInfinity, TitleOpacityOverride = -1
        };
        Assert.True(WidgetTitleStyle.Normalize(shell));
        Assert.True(WidgetTitleStyle.Normalize(config));
        Assert.False(WidgetTitleStyle.Normalize(config));
        Assert.False(WidgetTitleStyle.Normalize(shell));
        Assert.Equal(80, shell.WidgetCompactHeight);
        var visible = WidgetTitleStyle.Resolve(shell, config);
        Assert.Equal("Color", visible.IconMode);
        Assert.Equal(new TitleTextSettings("Center", 14, 0), visible.Text);
        config.TitleIconVisibleOverride = null;
        Assert.Equal("Hidden", WidgetTitleStyle.Resolve(shell, config).IconMode);
        shell.WidgetTitleIconMode = "LineMono";
        config.TitleIconVisibleOverride = false;
        Assert.Equal("Hidden", WidgetTitleStyle.Resolve(shell, config).IconMode);
        Assert.Equal("LineMono", WidgetTitleStyle.Resolve(shell, new WidgetConfig()).IconMode);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(1.25)]
    [InlineData(1.5)]
    [InlineData(2)]
    [InlineData(106d / 96)]
    public void CapsuleHeightPreservesCornerAndGridResizeRoundsOutOnlyOnce(double scale)
    {
        var window = new RectInt32(-1200, 30, 960, 680);
        var compact = WidgetCompactBoundsCalculator.Calculate(window,
            WidgetPositionAnchors.RightBottom, scale, "Smart", compactHeight: 53);
        Assert.Equal((int)Math.Round(53 * scale), compact.Height);
        Assert.Equal(710, compact.Y + compact.Height);
        Assert.Equal(-240, compact.X + compact.Width);
        var grid = FileGridResize.Capture(window, 960 / scale - 20, 680 / scale - 52, 77, 102, scale)!.Value;
        var guess = new RectInt32(-800, 30, (int)(scale * 245), (int)(scale * 267));
        FileGridLatch latch = default;
        var result = grid.Snap(guess, "TopLeft", 120, 120, false, false, null, ref latch);
        Assert.Equal((int)Math.Ceiling(251 * scale), result.Width);
        Assert.Equal((int)Math.Ceiling(256 * scale), result.Height);
        Assert.Equal(guess.X + guess.Width, result.X + result.Width);
        Assert.Equal(guess.Y + guess.Height, result.Y + result.Height);
        Assert.Equal((3d, 2d), grid.Measure(result));
        Assert.Equal(result, grid.Snap(result, "TopLeft", 120, 120, false, false, null, ref latch));
    }

    [Fact]
    public void GridHonorsEdgesMinimumAndIntermediateFreeDrag()
    {
        var grid = new FileGridResize(80, 100, 16, 40, 1);
        FileGridLatch latch = default;
        var proposed = new RectInt32(50, 50, 226, 305);
        Assert.Equal(proposed, grid.Snap(proposed, "BottomRight", 100, 80, false, false, null, ref latch));
        var snapped = grid.Snap(new RectInt32(50, 50, 226, 335), "BottomRight", 100, 80, true, false, null, ref latch);
        Assert.Equal(226, snapped.Width);
        Assert.Equal(340, snapped.Height);
        Assert.Equal(260, grid.Snap(proposed, "Left", 260, 80, false, false, null, ref latch).Width);
        Assert.Equal(305, grid.Snap(proposed, "Left", 260, 80, false, false, null, ref latch).Height);
        Assert.Null(FileGridResize.Capture(proposed, 400, 12, 80, 100, 1));
        Assert.Null(FileGridResize.Capture(proposed, 100, 200, double.NaN, 100, 1));
    }

    [Theory]
    [InlineData(LayoutDensityKinds.DesktopSmall, 32)]
    [InlineData(LayoutDensityKinds.DesktopMedium, 48)]
    [InlineData(LayoutDensityKinds.DesktopLarge, 96)]
    public void DesktopPresetsUpdateAllMetricsAndUndoRestoresHiddenNames(string preset, int size)
    {
        var service = new SettingsService(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")));
        var editor = new AppearanceSettingsViewModel(new AppearanceSettingsCoordinator(service), key => key);
        editor.FileNameLineCount = 0;
        editor.TextSize = 15;
        editor.LayoutDensityScale = .8;
        editor.FilePreset = preset;
        var layout = FileWidgetIconLayout.Calculate(service.Settings);
        Assert.Equal(size, layout.ImageSize);
        Assert.Equal(12, layout.LabelFontSize);
        Assert.Equal(2, editor.FileLines);
        Assert.Equal(0, editor.FileNameLineCount);
        Assert.Equal(15, service.Settings.TextSize);
        Assert.Equal(.8, service.Settings.LayoutDensityScale);
        Assert.True(layout.ShowLabel);
        Assert.Equal(preset, editor.FilePreset);
        Assert.Equal(35, FileWidgetIconLayout.Calculate(service.Settings, 35).ImageSize);
        if (size == 48)
        {
            Assert.Equal(77, layout.CellWidth);
            Assert.Equal(102, layout.CellHeight);
        }
        editor.UndoFileIcons();
        Assert.Equal(LayoutDensityKinds.Follow, editor.FilePreset);
        Assert.Equal(0, editor.FileNameLineCount);
        Assert.Equal(0, service.Settings.FileNameLineCount);
    }

    [Fact]
    public void ResizeNeverJumpsAtReleaseOrPastTheTopOfTheWorkArea()
    {
        var grid = new FileGridResize(115, 150, 18, 58, 1);
        var area = new RectInt32(0, 0, 1920, 1040);
        FileGridLatch latch = default;
        foreach (int y in new[] { 15, 20, 30, 57, 58, 59, 100, 120, 125, 130, 150, 151 })
        {
            var bounds = new RectInt32(100, y, 480, 640 - y);
            var live = grid.Snap(bounds, "Top", 120, 120, false, false, area, ref latch);
            Assert.True(live.Y >= 0);
            Assert.Equal(640, live.Y + live.Height);
            Assert.InRange(Math.Abs(y - live.Y), 0, 18);
            if (y == 57 || y == 58) Assert.Equal(y, live.Y);
            Assert.Equal(live, grid.Snap(bounds, "Top", 120, 120, false, false, area, ref latch));
        }
    }

    [Fact]
    public void CaptureHasSeparateEngageAndReleaseBandsAndRecomputesMetricsAcrossDisplays()
    {
        var grid = new FileGridResize(80, 100, 16, 40, 1);
        var area = new RectInt32(-1280, 0, 1280, 720);
        FileGridLatch latch = default;
        int Drag(int width) => grid.Snap(new RectInt32(-600, 10, width, 310),
            "Right", 120, 120, false, false, area, ref latch).Width;
        Assert.Equal(240, Drag(240));
        Assert.Equal(256, Drag(245));
        Assert.Equal(256, Drag(240));
        Assert.Equal(237, Drag(237));
        Assert.Equal(600, Drag(620));
        var scaled = grid.AtScale(1.5);
        Assert.Equal(120, scaled.CellWidth);
        Assert.Equal(24, scaled.FrameWidth);
        Assert.Equal(grid, scaled.AtScale(1));
        var (columns, rows) = scaled.Limits(200, 150, 620, 720);
        Assert.Equal(2, columns.First);
        Assert.Equal(4, columns.Last);
        Assert.Equal(504, columns.Pixels(4));
        Assert.Equal(660, rows.Pixels(4));
    }

    [Theory]
    [InlineData(1, 36)]
    [InlineData(1.25, 43)]
    [InlineData(2, 64)]
    [InlineData(2.25, 71)]
    public void EnlargedTextRaisesOnlyEffectiveCapsuleHeight(double scale, double expected)
    {
        Assert.Equal(expected, WidgetCompactBoundsCalculator.AccessibleHeight("Smart", 36, scale));
        Assert.Equal(80, WidgetCompactBoundsCalculator.AccessibleHeight("Smart", 80, scale));
        Assert.Equal(36, WidgetCompactBoundsCalculator.AccessibleHeight("Smart", 36, 1));
    }

    [Theory]
    [InlineData(36)]
    [InlineData(52)]
    [InlineData(64)]
    [InlineData(71)]
    public async Task HeightModeSurvivesRestartAndAutoKeepsCustomValue(int height)
    {
        string root = Path.Combine(Path.GetTempPath(), "DeskBox.Tests", Guid.NewGuid().ToString("N"));
        static CapsuleSettingsViewModel Open(SettingsService owner) =>
            new(new CapsuleSettingsCoordinator(owner), key => key, (key, _) => key);
        try
        {
            var service = new SettingsService(root);
            var editor = Open(service);
            editor.HeightMode = "Custom";
            editor.HeightValue = height;
            await service.SaveAsync();
            var restored = new SettingsService(root);
            await restored.LoadAsync();
            var other = Open(restored);
            Assert.Equal("Custom", other.HeightMode);
            Assert.Equal(height, other.HeightValue);
            other.HeightMode = "Auto";
            await restored.SaveAsync();
            var last = new SettingsService(root);
            await last.LoadAsync();
            var after = Open(last);
            Assert.Equal("Auto", after.HeightMode);
            after.HeightMode = "Custom";
            Assert.Equal(height, after.HeightValue);
            await last.FlushPendingSaveAsync();
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public async Task FileProfileIsIsolatedAcrossGlobalEditsRestartAndReset()
    {
        string root = Path.Combine(Path.GetTempPath(), "DeskBox.Tests", Guid.NewGuid().ToString("N"));
        try
        {
            var svc = new SettingsService(root);
            await svc.LoadAsync();
            var editor = new AppearanceSettingsViewModel(new AppearanceSettingsCoordinator(svc), key => key);
            editor.FilePreset = LayoutDensityKinds.DesktopLarge;
            editor.FilePreset = LayoutDensityKinds.Custom;
            Assert.Equal(LayoutDensityKinds.Custom, editor.FilePreset);
            Assert.Equal(96, editor.FileImage);
            editor.FileFont = 18;
            editor.FileLines = 1;
            editor.LayoutDensity = LayoutDensityKinds.Compact;
            Assert.Equal(96, editor.FileImage);
            Assert.Equal(26, editor.IconSize);
            await svc.SaveAsync();
            var restored = new SettingsService(root);
            await restored.LoadAsync();
            var after = new AppearanceSettingsViewModel(new AppearanceSettingsCoordinator(restored), key => key);
            Assert.Equal(LayoutDensityKinds.Custom, after.FilePreset);
            var geometry = FileWidgetIconLayout.Calculate(restored.Settings);
            Assert.Equal(18, geometry.LabelFontSize);
            Assert.Equal(1, geometry.LabelMaxLines);
            Assert.Equal(96, geometry.ImageSize);
            after.FilePreset = LayoutDensityKinds.Follow;
            Assert.Null(restored.Settings.FileWidget.FileIconProfile);
            Assert.Equal(26, FileWidgetIconLayout.Calculate(restored.Settings).ImageSize);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public async Task HostPreviewAndCommitKeepNewerPerWidgetOverrides()
    {
        string root = Path.Combine(Path.GetTempPath(), "DeskBox.Tests", Guid.NewGuid().ToString("N"));
        try
        {
            var owner = new SettingsService(root);
            await owner.LoadAsync();
            var config = new WidgetConfig { Id = "test-layout-746", WidgetKind = WidgetKind.Todo };
            owner.Settings.Widgets.Add(config);
            var external = JsonSerializer.Deserialize(owner.SerializeCurrentSettings(),
                SettingsJsonContext.Default.AppSettings)!;
            external.WidgetShell.WidgetTitleFontSize = 18;
            external.WidgetShell.WidgetTitleOpacity = .42;
            external.WidgetShell.WidgetCompactHeight = 64;
            external.WidgetShell.FileGridSnapEnabled = true;
            config.TitleAlignmentOverride = "Right";
            config.TitleIconVisibleOverride = false;
            string json = JsonSerializer.Serialize(external, SettingsJsonContext.Default.AppSettings);
            Assert.True(owner.ApplyExternalAppearancePreview(json));
            Assert.Equal(.42, owner.Settings.WidgetShell.WidgetTitleOpacity);
            Assert.True(await owner.ApplyExternalSnapshotAsync(json));
            Assert.Equal(SettingsChangeKind.General, owner.LastNotifiedChangeKind);
            var current = owner.Settings.Widgets.Single(w => w.Id == config.Id);
            Assert.Equal("Right", current.TitleAlignmentOverride);
            Assert.False(current.TitleIconVisibleOverride);
            Assert.Equal(64, owner.Settings.WidgetShell.WidgetCompactHeight);
            Assert.True(owner.Settings.WidgetShell.FileGridSnapEnabled);
            Assert.Equal(18, owner.Settings.WidgetShell.WidgetTitleFontSize);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task EditsRoundTripAndStyleBackupExcludesLocalGeometry()
    {
        string root = Path.Combine(Path.GetTempPath(), "DeskBox.Tests", Guid.NewGuid().ToString("N"));
        try
        {
            var svc = new SettingsService(root);
            var title = new AppearanceSettingsViewModel(new AppearanceSettingsCoordinator(svc), key => key);
            var capsule = new CapsuleSettingsViewModel(new CapsuleSettingsCoordinator(svc), key => key, (key, _) => key);
            var interaction = new InteractionSettingsViewModel(new InteractionSettingsCoordinator(svc), key => key);
            title.TitleAlignment = "Center";
            title.TitleFont = 19;
            title.TitleAlpha = 45;
            capsule.HeightMode = "Custom";
            capsule.HeightValue = 47;
            interaction.GridSnap = true;
            var config = new WidgetConfig { Name = "Layout", TitleIconVisibleOverride = false, TitleFontSizeOverride = 14 };
            svc.Settings.Widgets.Add(config);
            await svc.SaveAsync();
            var next = new SettingsService(root);
            await next.LoadAsync();
            var shell = next.Settings.WidgetShell;
            Assert.Equal(47, shell.WidgetCompactHeight);
            Assert.True(shell.FileGridSnapEnabled);
            Assert.Equal(new TitleTextSettings("Center", 19, .45), WidgetTitleStyle.Read(shell));
            var item = next.Settings.Widgets.Single(w => w.Id == config.Id);
            var effective = WidgetTitleStyle.Resolve(shell, item);
            Assert.Equal("Hidden", effective.IconMode);
            Assert.Equal(14, effective.Text.FontSize);
            string backup = System.Text.Encoding.UTF8.GetString(WidgetStyleBackupProjection.Serialize(next.Settings));
            Assert.Contains("titleIconVisibleOverride", backup);
            Assert.Contains("widgetTitleAlignment", backup);
            Assert.DoesNotContain("widgetCompactHeight", backup);
            Assert.DoesNotContain("fileGridSnapEnabled", backup);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }
}
