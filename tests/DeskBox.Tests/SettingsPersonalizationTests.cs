using System.Xml.Linq;
using DeskBox.Controls;
using DeskBox.Services;
using DeskBox.Views.SettingsSections;

namespace DeskBox.Tests;

public sealed class SettingsPersonalizationTests
{
    private static readonly XName Name = XName.Get("Name", "http://schemas.microsoft.com/winfx/2006/xaml");
    private static readonly XName Header = XName.Get("Localized.HeaderKey", "using:DeskBox.Services");
    private static XElement Element(XContainer doc, string name) =>
        doc.Descendants().Single(e => (string?)e.Attribute(Name) == name);
    private static XElement Card(XContainer root, string key) =>
        root.Descendants().Single(e => (string?)e.Attribute(Header) == key);
    private static XDocument LoadSection(string file) =>
        XDocument.Load(TestPaths.FromRepository("src/DeskBox/Views/SettingsSections/" + file + ".xaml"));

    [Fact]
    public void OneSettingsTree_KeepsSupportAndSilentStartupDirectlyAccessible()
    {
        var doc = XDocument.Load(TestPaths.FromRepository("src/DeskBox/Views/SettingsWindow.xaml"));
        var general = Element(doc, "GeneralSection");
        var rows = general.Elements().SelectMany(e => e.Elements()).Where(e => e.Attribute(Header) != null).ToList();
        Assert.Equal(new[] { "Settings.Language.Title", "Settings.AutoStart.Title", "Settings.SilentStartup.Title",
            "Settings.Performance.Mode.Title", "Settings.Onboarding.Title", "Settings.About.StoreSupportTitle" },
            rows.Select(e => e.Attribute(Header)!.Value));
        Assert.DoesNotContain(doc.Descendants(), e => (string?)e.Attribute(Name) is "AdvancedSettingsToggle" or "PageDetailsButton");
        Assert.DoesNotContain(SettingsSearchCatalog.Entries, e => e.HeaderKey == "Settings.Advanced.Title");
        Assert.Equal("SettingsCard", Card(general, "Settings.Performance.Mode.Title").Name.LocalName);
        Assert.DoesNotContain(Element(doc, "FeatureWidgetsSection").Descendants(),
            e => (string?)e.Attribute(Header) == "Settings.Nav.AiSettings");
        Assert.Equal("AiSettingsSection", Element(doc, "AiSettingsSection").Name.LocalName);
        var startup = Card(general, "Settings.AutoStart.Title");
        Assert.NotNull(Card(startup, "Settings.AutoStart.Mode.Title"));
        Assert.NotNull(Card(startup, "Settings.AutoStart.Health"));

        var interaction = Element(doc, "InteractionOverviewPanel");
        var doubleClick = Card(interaction, "Settings.DesktopDoubleClick.Title");
        Assert.Same(Card(interaction, "Settings.GlobalHotkey.Title").Parent, doubleClick.Parent);
        Assert.NotNull(Card(interaction, "Settings.Displays.Title"));
        Assert.NotNull(Card(interaction, "Settings.Section.WidgetGroups"));
    }

    [Fact]
    public void TitleBarToggleAndManualBackupActions_ShareTheirParentRows()
    {
        var doc = XDocument.Load(TestPaths.FromRepository("src/DeskBox/Views/SettingsWindow.xaml"));
        var expander = Card(Element(doc, "InteractionOverviewPanel"), "Settings.Interaction.Hover.Title");
        Assert.DoesNotContain(expander.Elements(), e => e.Name.LocalName == "ToggleSwitch");
        var shortcuts = Card(Element(doc, "InteractionOverviewPanel"), "Settings.ShowHoverButtons.Title");
        var toggle = Assert.Single(shortcuts.Elements(),
            e => e.Name.LocalName == "ToggleSwitch");
        Assert.Equal("{x:Bind ShowHoverButtons, Mode=TwoWay}", (string?)toggle.Attribute("IsOn"));
        Assert.Equal("{x:Bind ShowHoverButtons, Mode=OneWay}",
            (string?)Card(shortcuts, "Settings.Interaction.Hover.ButtonsHeader").Attribute("IsEnabled"));
        Assert.Null(Card(expander, "Settings.WidgetTitleIcon.Title").Attribute("IsEnabled"));

        var manual = Card(Element(doc, "MaintenanceOverviewPanel"), "Settings.DataBackup.Manual.Title");
        var actions = manual.Descendants().Where(e => e.Name.LocalName == "Button").ToArray();
        Assert.Equal(new[] { "RestoreDataBackupButton", "ExportDataBackupButton" },
            actions.Select(e => (string?)e.Attribute(Name)));
        Assert.All(actions, e => Assert.Equal((string?)e.Attribute(Name) + "_Click", (string?)e.Attribute("Click")));
        Assert.DoesNotContain(doc.Descendants(), e => (string?)e.Attribute(Header) is
            "Settings.DataBackup.Restore");
    }

    [Fact]
    public void Appearance_HasFiveGroupsWithApplicableControlsAndBothAnimationOptions()
    {
        var panel = Element(LoadSection("AppearanceSettingsSection"), "AppearanceOverviewPanel");
        var groups = panel.Elements().Where(e => e.Name.LocalName == "SettingsExpander").ToList();
        Assert.Equal(new[] { "Settings.Material.Title", "Settings.Theme.Title", "Settings.CornerAndBorder.Title",
            "Settings.Density.Title", "Settings.FileIcons.Title", "Settings.Group.Animation.Title" }, groups.Select(g => g.Attribute(Header)!.Value));
        Assert.All(groups, g => Assert.Equal(
            (string?)g.Attribute(Header) == "Settings.Material.Title" ? "True" : "False",
            (string?)g.Attribute("IsExpanded")));

        foreach (var (key, gate) in new (string, string)[]
        {
            ("Settings.Opacity.Title", "ShowOpacitySlider"),
            ("Settings.MaterialIntensity.Title", "ShowMaterialIntensitySlider"),
            ("Settings.MicaSource.Title", "ShowMicaSource"),
            ("Settings.WidgetBackground.Fit.Title", "ShowUnifiedBackgroundOptions"),
            ("Settings.WidgetBackground.Dim.Title", "ShowImageBackgroundOptions"),
            ("Settings.WidgetBackground.PerWidget.Title", "HasPerWidgetBackgroundOverrides"),
            ("Settings.Animation.Direction.Title", "IsDirectionEnabled"),
            ("Settings.Animation.Speed.Title", "IsSpeedEnabled"),
            ("Settings.Animation.Easing.Title", "IsEasingEnabled"),
            ("Settings.Animation.Stagger.Title", "IsStaggerEnabled")
        })
        {
            Assert.Contains(gate, Card(panel, key).Attribute("Visibility")!.Value);
        }

        var sizes = Card(panel, "Settings.Density.Title");
        var icons = Card(panel, "Settings.FileIcons.Title");
        foreach (var key in new[] { "Settings.IconSize.Title", "Settings.TextSize.Title", "Settings.Density.Scale.Title",
            "Settings.HorizontalSpacing.Title", "Settings.VerticalSpacing.Title", "Settings.FileNameWidth.Title",
            "Settings.FileNameLines.Title", "Settings.FileIcons.Font", "Settings.FileIcons.Spacing" })
        {
            Assert.NotNull(Card(key is "Settings.TextSize.Title" or "Settings.Density.Scale.Title" ? sizes : icons, key));
            Assert.Equal("Appearance", Assert.Single(SettingsSearchCatalog.Entries, e => e.HeaderKey == key).SectionTag);
        }
        var editors = sizes.Descendants().Concat(icons.Descendants())
            .Where(item => item.Name.LocalName == "SettingsMetricEditor").ToArray();
        Assert.Equal(new[] { "LayoutDensityScale", "TextSize", "LayoutDensityScale", "FileFont", "IconSize",
            "HorizontalSpacingScale", "VerticalSpacingScale", "FileNameWidthScale" },
            editors.Select(item => (string?)item.Attribute("Metric")));
        Assert.Equal(new[] { "LayoutDensityScale", "TextSize", "FileSpacing", "FileFont", "FileImage",
            "FileHorizontal", "FileVertical", "FileLabelWidth" }.Select(name => "{Binding " + name + ", Mode=TwoWay}"),
            editors.Select(item => item.Attribute("Value")!.Value));
        Assert.DoesNotContain(sizes.Descendants(), item => item.Name.LocalName == "NumberBox");
        Assert.Contains("HasFileNames", Card(icons, "Settings.FileNameWidth.Title").Attribute("Visibility")!.Value);
        Assert.NotNull(Card(Card(panel, "Settings.Theme.Title"), "Settings.WidgetForeground.Title"));
    }

    [Theory]
    [InlineData(900, 6, 6)]
    [InlineData(552, 6, 6)]
    [InlineData(510, 6, 6)]
    [InlineData(486, 6, 6)]
    [InlineData(485, 6, 3)]
    [InlineData(320, 6, 3)]
    [InlineData(200, 6, 2)]
    [InlineData(100, 6, 1)]
    [InlineData(322, 4, 4)]
    [InlineData(321, 4, 2)]
    [InlineData(568, 7, 7)]
    [InlineData(567, 7, 4)]
    [InlineData(320, 7, 3)]
    public void MaterialPreviews_FitOneRowAndWrapIntoEvenRows(double width, int count, int columns)
    {
        Assert.Equal(columns, MaterialPreviewGallery.ColumnsFor(width, count));
    }

    [Theory]
    [InlineData(SettingsMetricKind.LayoutDensityScale, 56)]
    [InlineData(SettingsMetricKind.HorizontalSpacingScale, 40)]
    [InlineData(SettingsMetricKind.VerticalSpacingScale, 60)]
    [InlineData(SettingsMetricKind.FileNameWidthScale, 36)]
    public void PercentageEditors_KeepNormalizedValuesAndSeparateDefaults(SettingsMetricKind kind, int reset)
    {
        var spec = SettingsMetric.For(kind);
        Assert.True(spec.IsPercent);
        Assert.Equal(reset, spec.DisplayValue(spec.DefaultValue));
        Assert.Equal(0.42, spec.FromInput(41, 0.34));
        Assert.Equal(0.34, spec.FromInput(double.NaN, 0.34));
        for (int number = 0; number <= 100; number += 2)
            Assert.Equal(number, spec.DisplayValue(spec.FromInput(number, 0.34)));
    }

    [Theory]
    [InlineData(SettingsMetricKind.TextSize, 10, 16, 0.5, 11.5)]
    [InlineData(SettingsMetricKind.IconSize, 24, 96, 2, 30)]
    public void SizeSteppers_UseNativeUnitsAndClampAtBothEnds(
        SettingsMetricKind kind, double min, double max, double step, double reset)
    {
        var spec = SettingsMetric.For(kind);
        Assert.False(spec.IsPercent);
        Assert.Equal(reset, spec.DefaultValue);
        Assert.Equal(step, spec.Step);
        Assert.Equal(reset + step, spec.FromInput(reset + step, reset));
        Assert.Equal(min, spec.FromInput(min - step, reset));
        Assert.Equal(max, spec.FromInput(max + step, reset));
        Assert.Equal(reset, spec.FromInput(double.NaN, reset));
    }

    [Fact]
    public void ShortcutUpdateStaysBesideAutoOrganization_AndUnrelatedEffectsAreGone()
    {
        var org = LoadSection("DesktopOrganizationSettingsSection");
        var shortcut = Card(org, "DesktopOrganization.ShortcutAutoUpdate.Title");
        Assert.Equal("DesktopOrganization.Auto.Title", (string?)shortcut.ElementsBeforeSelf().Last().Attribute(Header));
        Assert.DoesNotContain(SettingsSearchCatalog.Entries, e => e.HeaderKey is "Settings.Search.IconAnimation.Title"
            or "Settings.Music.CoverHoverMotion.Title" or "Settings.Glance.Group.Advanced");
    }

    [Fact]
    public void SearchCatalog_MapsControlsToTheirSingleDestination()
    {
        var window = LoadSection("SearchSettingsSection");
        var recommendations = Card(window, "Settings.Search.Recommendations.Title");
        Assert.Equal("SettingsCard", recommendations.Name.LocalName);
        Assert.DoesNotContain(recommendations.Ancestors(), e => e.Name.LocalName == "SettingsExpander");
        Assert.DoesNotContain(SettingsSearchCatalog.Entries, e => e.HeaderKey == "Settings.Search.Home.Title");
        var desktop = Card(window, "Settings.Search.DesktopEntry.Title");
        Assert.NotNull(Card(desktop, "Settings.Search.DesktopEntry.ShowHistory.Title"));
        Assert.NotNull(Card(desktop, "Settings.Search.DesktopEntry.ShowRecentOpened.Title"));
        var scope = Card(window, "Settings.Search.LocalScope.Title");
        Assert.NotNull(Card(scope, "Settings.Search.DefaultTab.Title"));
        Assert.NotNull(Card(scope, "Settings.Search.ResultsView.Title"));
        Assert.DoesNotContain(SettingsSearchCatalog.Entries, item =>
            item.HeaderKey.StartsWith("Settings.Advanced.", StringComparison.Ordinal));
        Assert.DoesNotContain(SettingsSearchCatalog.Entries, entry => entry.HeaderKey is
            "Settings.Nav.AiSettings" or "Settings.DataBackup.Restore");
        Assert.Contains(SettingsSearchCatalog.Entries, entry =>
            entry.SectionTag == "Maintenance" && entry.HeaderKey == "Settings.DataBackup.Manual.Title");
        Assert.Equal("Interaction", Assert.Single(SettingsSearchCatalog.Entries,
            entry => entry.HeaderKey == "Settings.WidgetTitleIcon.Title").SectionTag);
    }
}
