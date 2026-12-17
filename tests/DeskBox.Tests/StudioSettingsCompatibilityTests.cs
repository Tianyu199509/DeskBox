using DeskBox.Contracts;
using DeskBox.Features.Appearance;
using DeskBox.Features.Capsule;
using DeskBox.Models;
using DeskBox.Services;

namespace DeskBox.Tests;

public sealed class StudioSettingsCompatibilityTests
{
    [Fact]
    public async Task NativePickersExposeConcreteOptionsAndKeepTheStoredSelection()
    {
        var dir = Directory.CreateTempSubdirectory("DeskBox-OptionBindings-");
        try
        {
            var service = new SettingsService(dir.FullName);
            await service.LoadAsync();
            string culture = "a";
            string Translate(string key) => culture + key;
            var style = new AppearanceSettingsViewModel(new AppearanceSettingsCoordinator(service), Translate);
            var capsule = new CapsuleSettingsViewModel(new CapsuleSettingsCoordinator(service), Translate, (key,_)=>key);
            Assert.Equal(new[] { "Left","Center","Right" },
                Assert.IsType<SettingsOption[]>(style.TitleAlignments).Select(item=>item.Value.ToString()));
            var sizes = Assert.IsType<SettingsOption[]>(style.TitleFonts);
            Assert.Equal(0d, sizes[0].Value);
            Assert.Equal(WidgetLayoutOptions.MaximumFontSize - WidgetLayoutOptions.MinimumFontSize + 2, sizes.Length);
            Assert.Contains(Assert.IsType<SettingsOption[]>(capsule.HeightModes),option=>Equals(option.Value,capsule.HeightMode));
            Assert.Contains(Assert.IsType<SettingsOption[]>(style.FilePresets),option=>Equals(option.Value,style.FilePreset));
            style.TitleAlignment = "Center";
            style.TitleFont = 14;
            capsule.HeightMode = "Relaxed";
            culture = "b";
            Assert.StartsWith("b",style.TitleAlignments[0].DisplayName);
            Assert.StartsWith("b",capsule.HeightModes[0].DisplayName);
            await service.SaveAsync();
            var restored = new SettingsService(dir.FullName);
            await restored.LoadAsync();
            Assert.Equal("Center", restored.Settings.WidgetShell.WidgetTitleAlignment);
            Assert.Equal(14, restored.Settings.WidgetShell.WidgetTitleFontSize);
            Assert.Equal(64, restored.Settings.WidgetShell.WidgetCompactHeight);
        }
        finally { dir.Delete(true); }
    }
}
