using DeskBox.Controls;
using DeskBox.Services;
using System.Text.RegularExpressions;

namespace DeskBox.Tests;

public sealed class WidgetQuickSettingsTests
{
    [Fact]
    public async Task SelectsPersistedValueNotLabelAndRestoresInherit()
    {
        bool? setting = null;
        int writes = 0;
        var choice = new WidgetQuickChoice<bool?>([(null, "Off"), (true, "On"), (false, "Off")],
            () => setting, value =>
            {
                writes++;
                setting = value;
                return Task.CompletedTask;
            });

        Assert.Equal(0, choice.SelectedIndex);
        foreach (int index in new[] { -1, 0, 3 })
            await choice.SelectAsync(index);
        Assert.Equal(0, writes);
        await choice.SelectAsync(2);
        Assert.False(setting);
        Assert.Equal(2, choice.SelectedIndex);
        await choice.SelectAsync(1);
        Assert.True(setting);
        await choice.SelectAsync(0);
        Assert.Null(setting);
        Assert.Equal(3, writes);
    }

    [Fact]
    public async Task ReadsBackRelatedChangesAndRefusedUpdates()
    {
        bool? wheel = false;
        var switcher = new WidgetQuickChoice<bool?>([(null, "Default"), (true, "On"), (false, "Off")],
            () => wheel, _ => Task.FromResult(false));
        Assert.Equal(2, switcher.SelectedIndex);
        await switcher.SelectAsync(1);
        Assert.Equal(2, switcher.SelectedIndex);
        wheel = null;
        Assert.Equal(0, switcher.SelectedIndex);
    }

    [Fact]
    public void TitleBarFiltersModesForGroupsAndWidgetsThatNeedAVisibleHeader()
    {
        Assert.Equal([WidgetChromeMode.Standard, WidgetChromeMode.Compact],
            WidgetChromeMenuBuilder.SupportedModes(true, true, true));
        Assert.Equal([WidgetChromeMode.System, WidgetChromeMode.Standard, WidgetChromeMode.Compact],
            WidgetChromeMenuBuilder.SupportedModes(false, false, false));
        Assert.Equal([WidgetChromeMode.System, WidgetChromeMode.Standard, WidgetChromeMode.Compact,
            WidgetChromeMode.Hidden], WidgetChromeMenuBuilder.SupportedModes(false, true, false));
        Assert.Equal([WidgetChromeMode.System, WidgetChromeMode.Standard, WidgetChromeMode.Compact,
            WidgetChromeMode.Overlay], WidgetChromeMenuBuilder.SupportedModes(false, false, true));
    }

    [Fact]
    public void QuickSettingsDoNotDependOnStringsFilteredFromTheDesktopHost()
    {
        string[] files =
        [
            "Views/ContentWidgetWindow.AppearancePanel.cs",
            "Views/ContentWidgetWindow.TitleStyle.cs",
            "Controls/WidgetContents/FileSurfaceContent.StackSettings.cs",
            "Services/WidgetChromeMenuBuilder.cs",
            "Services/WidgetBorderMenuBuilder.cs",
            "Services/WidgetForegroundMenuBuilder.cs",
            "Services/WidgetGroupMenuBuilder.cs"
        ];
        foreach (string file in files)
        {
            string source = File.ReadAllText(TestPaths.FromRepository("src/DeskBox/" + file));
            foreach (Match match in Regex.Matches(source, "\"(Settings\\.[A-Za-z0-9.]+)\""))
            {
                string key = match.Groups[1].Value;
                Assert.False(LocalizationService.IsPureSettingsUiKey(key), $"{file} uses filtered key {key}");
            }
        }
    }

    [Fact]
    public void SwitchingMembersRetiresTheEditorBeforeReplacingItsTarget()
    {
        string Read(string name) => File.ReadAllText(TestPaths.FromRepository("src/DeskBox/Views/" + name + ".cs"));
        var contexts = Read("ContentWidgetWindow.ContentSwitching");
        int invalidate = contexts.IndexOf("InvalidateWindowInteractions();", StringComparison.Ordinal);
        int replace = contexts.IndexOf("_config = config;", StringComparison.Ordinal);
        Assert.True(invalidate >= 0 && invalidate < replace);

        var window = Read("WidgetWindowBase.Bounds");
        int retire = window.IndexOf("ActiveQuickSettings = null;", StringComparison.Ordinal);
        int hide = window.IndexOf("settings.Hide();", StringComparison.Ordinal);
        Assert.True(retire >= 0 && retire < hide);

        var host = Read("ContentWidgetWindow.Commands");
        Assert.Contains("WidgetQuickSettings.IsPanel(settings)", host);
        Assert.Contains("ActiveQuickSettings = settings;", host);
        Assert.Contains("ReferenceEquals(ActiveQuickSettings, flyout)", host);
        var appearance = Read("ContentWidgetWindow.AppearancePanel");
        Assert.Contains("ReferenceEquals(member, _config)", appearance);
        Assert.Contains("pending is not null && Current()", appearance);
        Assert.Contains("if (!Current()) return;", appearance);
    }

    [Fact]
    public void DetachedPagesCannotCommitSelectionOrColorChanges()
    {
        string Read(string name) => File.ReadAllText(TestPaths.FromRepository("src/DeskBox/" + name + ".cs"));
        var panel = Read("Controls/WidgetQuickSettings");
        Assert.Contains("Flyout.Closing +=", panel);
        Assert.Contains("!CanEditRoot || !field.IsLoaded", panel);
        Assert.Contains("!CanEditRoot || !toggle.IsLoaded", panel);
        Assert.Contains("owner.IsActive && panel.IsLoaded", Read("Views/ContentWidgetWindow.TitleStyle"));
        Assert.Contains("!owner.IsActive || !page.IsLoaded", Read("Views/WidgetWindowBase.Foreground"));
        Assert.Contains("!panel.IsActive || !item.IsLoaded",
            Read("Controls/WidgetContents/FileSurfaceContent.StackSettings"));
    }

    [Fact]
    public void GroupSettingsHaveFourBaseAndFourConditionalStackChoices()
    {
        string source = File.ReadAllText(TestPaths.FromRepository("src/DeskBox/Services/WidgetGroupMenuBuilder.cs"));
        string body = source[source.IndexOf("internal static Flyout CreateSettings(", StringComparison.Ordinal)..];
        Assert.Equal(8, body.Split("panel.AddChoice<", StringSplitOptions.None).Length - 1);
        Assert.Equal(4, body.Split("visible: IsStack", StringSplitOptions.None).Length - 1);
        Assert.DoesNotContain("ToggleMenuFlyoutItem", body);
        Assert.DoesNotContain("TabView", body);
        Assert.Contains("GetWidgetGroupPresentation(id)?.GroupId == groupId", body);
        Assert.Contains("SetWidgetGroupWheelSwitchEnabledAsync", body);
        Assert.Contains("SetWidgetGroupHoverSwitchEnabledAsync", body);
    }
}
