using System.Xml.Linq;
using DeskBox.Contracts;
using DeskBox.Models;
using DeskBox.Services;

namespace DeskBox.Tests;

public sealed class SettingsPersonalizationTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "DeskBox.Tests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public void TransparentTheme_RemovesOnlyTheGlobalBackdrop()
    {
        var data = new AppSettings();
        var shell = data.WidgetShell;
        shell.WidgetBackgroundMode = WidgetBackgroundModeKinds.UnifiedImage;
        shell.WidgetBackgroundUnifiedImage = "background.png";
        shell.WidgetBackgroundUnifiedFit = WidgetBackgroundKinds.FitContain;
        shell.WidgetBackgroundDim = 24;
        shell.WidgetLayerMode = "QuickReveal";
        shell.WidgetCollapseBehavior = "Click";
        data.Core.GlobalHotkeyKey = 119;
        data.Core.DesktopDoubleClickEnabled = true;
        var before = VisualTheme.Capture(data);
        var clear = VisualTheme.BuiltIn.Single(t => t.Id == "Clear").Style;
        clear.Apply(data);
        Assert.Equal(WidgetMaterialKinds.Solid, shell.WidgetMaterialType);
        Assert.Equal(0, shell.WidgetOpacity);
        Assert.Equal(WidgetBorderKinds.ColorNone, shell.WidgetBorderColorMode);
        Assert.True(shell.WidgetTextShadowEnabled);
        Assert.Equal(WidgetBackgroundModeKinds.Material, WidgetBackgroundModeKinds.Normalize(shell.WidgetBackgroundMode));
        Assert.Equal("background.png", shell.WidgetBackgroundUnifiedImage);
        Assert.Equal("QuickReveal", shell.WidgetLayerMode);
        Assert.Equal("Click", shell.WidgetCollapseBehavior);
        Assert.Equal(119, data.Core.GlobalHotkeyKey);
        Assert.True(data.Core.DesktopDoubleClickEnabled);

        data.Core.GlobalHotkeyKey = 120;
        shell.WidgetBackgroundUnifiedFit = null;
        shell.WidgetBackgroundDim = 11;
        before.Apply(data);
        Assert.Equal(before, VisualTheme.Capture(data));
        Assert.Equal(120, data.Core.GlobalHotkeyKey);
    }

    [Fact]
    public async Task EveryTheme_SurvivesPersistenceAndNormalization()
    {
        Assert.Equal(6, VisualTheme.BuiltIn.Select(o => o.Style).Distinct().Count());
        foreach (var item in VisualTheme.BuiltIn)
        {
            var folder = Path.Combine(_root, item.Id);
            var service = new SettingsService(folder);
            await service.LoadAsync();
            item.Style.Apply(service.Settings);
            Assert.True(await service.SaveCheckedAsync());
            var reopened = new SettingsService(folder);
            await reopened.LoadAsync();
            Assert.Equal(item.Style, VisualTheme.Capture(reopened.Settings));
        }
    }

    [Fact]
    public void WindowPreferences_RoundTripPersonalThemeAndKeepAdvancedIndependent()
    {
        string path = Path.Combine(_root, "prefs.json");
        var store = new SettingsWindowPreferencesStore(path);
        Assert.False(store.Read().Advanced);
        foreach (var item in VisualTheme.BuiltIn)
        {
            var prefs = new SettingsWindowPreferences(true, "我的桌面", item.Style);
            Assert.True(store.TryWrite(prefs));
            Assert.Equal(prefs, store.Read());
            Assert.True(store.TryWrite(prefs with { Advanced = false }));
            Assert.Equal(prefs with { Advanced = false }, store.Read());
        }
        var bad = VisualTheme.BuiltIn[0].Style with { Opacity = 20 };
        Assert.True(store.TryWrite(new(true, "broken", bad)));
        Assert.Equal(new SettingsWindowPreferences(true), store.Read());
        File.WriteAllText(path, "{");
        Assert.Equal(new SettingsWindowPreferences(), store.Read());
    }

    [Fact]
    public void GeneralHasTheOnlyGlobalToggle_AndSupportIsNeverAdvanced()
    {
        var document = XDocument.Load(TestPaths.FromRepository("src/DeskBox/Views/SettingsWindow.xaml"));
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        XNamespace svc = "using:DeskBox.Services";
        var toggle = Assert.Single(document.Descendants().Where(n => (string?)n.Attribute(x + "Name") == "AdvancedSettingsToggle"));
        Assert.Contains(toggle.Ancestors(), n => (string?)n.Attribute(x + "Name") == "GeneralSection");
        var support = Assert.Single(document.Descendants().Where(n =>
            (string?)n.Attribute(svc + "Localized.HeaderKey") == "Settings.About.StoreSupportTitle"));
        Assert.Contains(support.Ancestors(), n => (string?)n.Attribute(x + "Name") == "GeneralSection");
        foreach (var row in support.AncestorsAndSelf().Concat(toggle.AncestorsAndSelf()))
            Assert.False(SettingsDetailPolicy.IsAdvanced((string?)row.Attribute(svc + "Localized.HeaderKey") ?? ""));
        Assert.True(SettingsDetailPolicy.IsAdvanced("Settings.Performance.Title"));
        Assert.True(SettingsDetailPolicy.IsAdvanced("Settings.Animation.Easing.Title"));
        Assert.False(SettingsDetailPolicy.IsAdvanced("Settings.Opacity.Title"));
    }
}
