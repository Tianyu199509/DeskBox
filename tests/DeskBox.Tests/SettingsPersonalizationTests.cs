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
    public void TransparentStyle_KeepsUserBackgroundAndBehavior()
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
        var clear = VisualTheme.BuiltIn.Single(t => t.NameKey == "Settings.Personalize.Clear").Style;
        clear.Apply(data);
        Assert.Equal(WidgetMaterialKinds.Solid, shell.WidgetMaterialType);
        Assert.Equal(0, shell.WidgetOpacity);
        Assert.Equal(WidgetBorderKinds.ColorNone, shell.WidgetBorderColorMode);
        Assert.True(shell.WidgetTextShadowEnabled);
        Assert.Equal(WidgetBackgroundModeKinds.UnifiedImage, shell.WidgetBackgroundMode);
        Assert.Equal("background.png", shell.WidgetBackgroundUnifiedImage);
        Assert.Equal(WidgetBackgroundKinds.FitContain, shell.WidgetBackgroundUnifiedFit);
        Assert.Equal(24, shell.WidgetBackgroundDim);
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
        Assert.Null(shell.WidgetBackgroundUnifiedFit);
        Assert.Equal(11, shell.WidgetBackgroundDim);
    }

    [Fact]
    public void SwitchingMatchingAndUndo_PreserveIndependentPreferences()
    {
        var data = new AppSettings();
        var w = data.WidgetShell;
        data.Core.Theme = "System";
        data.Core.AccentColorMode = "Custom";
        data.Core.CustomAccentColor = "#32B090";
        w.WidgetTitleIconMode = WidgetTitleIconKinds.Hidden;
        w.LayoutDensity = LayoutDensityKinds.Custom;
        w.IconSize = 46;
        w.TextSize = 14.5;
        w.LayoutDensityScale = .76;
        w.VerticalSpacingScale = .92;
        w.HorizontalSpacingScale = .58;
        data.FileWidget.FileNameWidthScale = .72;
        w.WidgetAnimationEffect = WidgetAnimationKinds.EffectSlideFade;
        w.WidgetAnimationSpeed = WidgetAnimationKinds.SpeedFast;
        w.WidgetAnimationSlideDirection = WidgetAnimationKinds.DirectionLeft;
        w.WidgetAnimationStaggerEnabled = true;
        object IndependentPreferences() => new
        {
            data.Core.Theme, data.Core.AccentColorMode, data.Core.CustomAccentColor,
            w.WidgetTitleIconMode, w.LayoutDensity, w.IconSize, w.TextSize, w.LayoutDensityScale,
            w.VerticalSpacingScale, w.HorizontalSpacingScale, data.FileWidget.FileNameWidthScale,
            w.WidgetAnimationEffect, w.WidgetAnimationSpeed, w.WidgetAnimationSlideDirection,
            w.WidgetAnimationStaggerEnabled, w.WidgetAnimationEasingIntensity
        };
        foreach (var item in VisualTheme.BuiltIn)
        {
            var before = VisualTheme.Capture(data);
            var expected = IndependentPreferences();
            item.Style.Apply(data);
            Assert.Equal(expected, IndependentPreferences());
            w.IconSize -= 2;
            w.WidgetAnimationStaggerEnabled = !w.WidgetAnimationStaggerEnabled;
            Assert.True(item.Style.Matches(VisualTheme.Capture(data)));
            var after = IndependentPreferences();
            before.Apply(data);
            Assert.Equal(after, IndependentPreferences());
        }
    }

    [Fact]
    public void LegacyPersonalTheme_UsesOnlyMaterialProperties()
    {
        Directory.CreateDirectory(_root);
        string path = Path.Combine(_root, "prefs.json");
        File.WriteAllText(path, """
            {"Advanced":true,"ThemeName":"Old","SavedTheme":{"Mode":"Dark","Accent":"#123456",
             "Spacing":{"IconSize":40},"Effect":"Fade","Material":"Solid","Opacity":0,"Shadow":true}}
            """);
        var prefs = new SettingsWindowPreferencesStore(path).Read();
        var data = new AppSettings();
        data.Core.Theme = "Light";
        data.WidgetShell.IconSize = 32;
        Assert.True(prefs.Advanced);
        Assert.NotNull(prefs.SavedTheme);
        prefs.SavedTheme.Apply(data);
        Assert.Equal("Light", data.Core.Theme);
        Assert.Equal(32, data.WidgetShell.IconSize);
        Assert.Equal(WidgetAnimationKinds.EffectScreenEdgeSlide, data.WidgetShell.WidgetAnimationEffect);
        Assert.Equal(0, data.WidgetShell.WidgetOpacity);
        Assert.True(data.WidgetShell.WidgetTextShadowEnabled);
    }

    [Fact]
    public void MatchingIgnoresInactiveFieldsButNotChangesToVisibleMaterial()
    {
        var clear = VisualTheme.BuiltIn.Single(t => t.NameKey == "Settings.Personalize.Clear").Style;
        Assert.True(clear.Matches(clear with { Intensity = .02, Weight = WidgetBorderKinds.StyleMedium }));
        Assert.False(clear.Matches(clear with { Opacity = .20 }));
        Assert.False(clear.Matches(clear with { Shadow = false }));
        var mica = VisualTheme.BuiltIn.Single(t => t.Style.Material == WidgetMaterialKinds.Mica).Style;
        Assert.True(mica.Matches(mica with { Opacity = .14, ForegroundColor = "#125725" }));
        Assert.False(mica.Matches(mica with { Intensity = .14 }));
    }

    [Fact]
    public async Task EveryTheme_SurvivesPersistenceAndNormalization()
    {
        Assert.Equal(4, VisualTheme.BuiltIn.Select(o => o.Style).Distinct().Count());
        foreach (var item in VisualTheme.BuiltIn)
        {
            var folder = Path.Combine(_root, item.NameKey);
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

    [Fact]
    public void BasicGeneral_KeepsOneStartupGroupAndNoDuplicateShortcuts()
    {
        var doc = XDocument.Load(TestPaths.FromRepository("src/DeskBox/Views/SettingsWindow.xaml"));
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        XName key = XName.Get("Localized.HeaderKey", "using:DeskBox.Services");
        var general = doc.Descendants().Single(e => (string?)e.Attribute(x + "Name") == "GeneralSection");
        var rows = general.Elements().SelectMany(e => e.Elements()).Where(e => e.Attribute(key) != null).ToList();
        string[] basic = ["Settings.Language.Title", "Settings.AutoStart.Title", "Settings.Advanced.Title",
            "Settings.Onboarding.Title", "Settings.About.StoreSupportTitle"];
        Assert.Equal(basic, rows.Select(e => e.Attribute(key)!.Value).Where(k => !SettingsDetailPolicy.IsAdvanced(k)));
        Assert.DoesNotContain(doc.Descendants(), e => (string?)e.Attribute(x + "Name") == "PageDetailsButton");

        var startup = rows.Single(e => (string?)e.Attribute(key) == "Settings.AutoStart.Title");
        Assert.Equal("SettingsExpander", startup.Name.LocalName);
        foreach (string setting in new[] { "Settings.AutoStart.Mode.Title", "Settings.AutoStart.Health", "Settings.SilentStartup.Title" })
        {
            Assert.Contains(startup.Descendants(), e => (string?)e.Attribute(key) == setting);
            Assert.False(SettingsDetailPolicy.IsAdvanced(setting));
        }
        foreach (string setting in new[] { "Settings.GlobalHotkey.Title", "Settings.CollapseBehavior.Title", "Settings.DesktopDoubleClick.Title" })
        {
            var entry = Assert.Single(SettingsSearchCatalog.Entries, e => e.HeaderKey == setting);
            Assert.Equal("Interaction", entry.SectionTag);
        }
    }

    [Fact]
    public void BasicPersonalization_KeepsFourCollapsedGroupsAndApplicableMaterialControls()
    {
        var doc = XDocument.Load(TestPaths.FromRepository("src/DeskBox/Views/SettingsSections/AppearanceSettingsSection.xaml"));
        XName key = XName.Get("Localized.HeaderKey", "using:DeskBox.Services");
        XName condition = XName.Get("SettingsDetailVisibility.Applicable", "using:DeskBox.Controls");
        var groups = doc.Descendants().Where(e => e.Name.LocalName == "SettingsExpander").ToList();
        string[] basic = ["Settings.Theme.Title", "Settings.Material.Title", "Settings.Density.Title", "Settings.Group.Animation.Title"];
        Assert.Equal(basic, groups.Select(g => g.Attribute(key)!.Value).Where(k => !SettingsDetailPolicy.IsAdvanced(k)));
        Assert.All(groups, g => Assert.Equal("False", (string?)g.Attribute("IsExpanded")));
        var material = groups.Single(g => (string?)g.Attribute(key) == "Settings.Material.Title");
        var opacity = material.Descendants().Single(e => (string?)e.Attribute(key) == "Settings.Opacity.Title");
        Assert.Contains("ShowOpacitySlider", opacity.Attribute("Visibility")!.Value);
        foreach (string name in new[] { "Settings.MaterialIntensity.Title", "Settings.WidgetBackground.Fit.Title",
            "Settings.WidgetBackground.Dim.Title", "Settings.WidgetBackground.PerWidget.Title" })
        {
            var item = material.Descendants().Single(e => (string?)e.Attribute(key) == name);
            Assert.NotNull(item.Attribute(condition));
            Assert.True(SettingsDetailPolicy.IsAdvanced(name));
        }
    }

    [Fact]
    public void BasicInteraction_RetainsRelatedOptionsInsideExistingExpanders()
    {
        foreach (string setting in new[] { "Settings.ClickRaiseScope.Title", "Settings.ShowDesktopBehavior.Title",
            "Settings.DesktopDoubleClick.Title", "Settings.FileWidget.OpenAndMenu.Title", "Settings.OpenMethod.Title" })
            Assert.False(SettingsDetailPolicy.IsAdvanced(setting));
        foreach (string setting in new[] { "Settings.Section.WidgetGroups", "Settings.Displays.Title",
            "Settings.FileMenu.Title", "Settings.About.Diagnostics.Title" })
            Assert.True(SettingsDetailPolicy.IsAdvanced(setting));
    }
}
