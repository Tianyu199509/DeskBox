using DeskBox.Models;
using DeskBox.Services;
namespace DeskBox.Tests;

public sealed class FeatureWidgetEntryFactoryTests
{
    [Theory]
    [InlineData(WidgetKind.QuickCapture, "Settings.QuickCapture.ResetWidget.Description")]
    [InlineData(WidgetKind.Todo, "Settings.Todo.ResetWidget.Description")]
    public void PersonalContentResetsUseOnlyPreferences(WidgetKind kind, string expectedDescription)
    {
        var plan = DeskBox.ViewModels.SettingsViewModel.GetFeatureResetPlan(kind);
        Assert.True(plan.PreferencesOnly);
        Assert.Equal(expectedDescription, plan.DescriptionKey);
        Assert.Contains("保留", TestServices.CreateLocalizationService("zh-CN").T(plan.DescriptionKey));
        Assert.False(DeskBox.ViewModels.SettingsViewModel.GetFeatureResetPlan(WidgetKind.Clipboard).PreferencesOnly);
    }

    [Fact]
    public void CreateEntries_OnlyIncludesAvailableImplementedKinds()
    {
        var settingsService = new SettingsService();
        var localizationService = TestServices.CreateLocalizationService();
        var factory = new FeatureWidgetEntryFactory(
            localizationService,
            TestServices.CreateWidgetContentFactory(),
            WidgetRegistry.Default,
            kind => FeatureWidgetSettings.IsEnabled(settingsService.Settings, kind));

        var entries = factory.CreateEntries();

        Assert.Equal(
        [
            WidgetKind.QuickCapture,
            WidgetKind.Todo,
            WidgetKind.Music,
            WidgetKind.Weather,
            WidgetKind.Glance,
            WidgetKind.Clipboard
        ], entries.Select(entry => entry.Kind));
        Assert.All(entries, entry =>
        {
            Assert.True(entry.ShowToggle);
            Assert.True(entry.CanToggle);
            Assert.True(entry.IsAvailable);
        });
        Assert.DoesNotContain(entries, entry =>
            entry.Kind is WidgetKind.Tags or WidgetKind.SystemMonitor);
    }
}
