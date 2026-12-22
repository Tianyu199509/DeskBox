using System.Text.Json;
using System.Xml.Linq;

namespace DeskBox.Tests;

/// <summary>
/// Every ToggleSwitch in the settings domain and onboarding must carry an
/// accessible name. The toolkit SettingsCard template does not propagate its
/// Header to content controls (and marks the header presenter
/// AccessibilityView=Raw), and ToggleSwitch with empty OnContent/OffContent
/// announces only "toggle switch, on/off" to Narrator. The project convention
/// is the svc:Localized.AutomationNameKey attached property reusing the host
/// card's HeaderKey, so switches read like "Automatic organize, toggle
/// switch, off". Onboarding feature toggles reuse the feature title keys.
/// </summary>
public sealed class ToggleSwitchAccessibleNameContractTests
{
    // Historical minimums catch accidental removals. Additional controls must also have translated names.
    public static TheoryData<string, int> ToggleSwitchHostFiles => new()
    {
        { "src/DeskBox/Views/SettingsWindow.xaml", 37 },
        { "src/DeskBox/Views/SettingsSections/SearchSettingsSection.xaml", 13 },
        { "src/DeskBox/Views/SettingsSections/GlanceWidgetSettingsSection.xaml", 7 },
        { "src/DeskBox/Views/SettingsSections/AppearanceSettingsSection.xaml", 2 },
        { "src/DeskBox/Views/SettingsSections/ClipboardSettingsSection.xaml", 8 },
        { "src/DeskBox/Views/SettingsSections/FileWidgetSettingsSection.xaml", 11 },
        { "src/DeskBox/Views/SettingsSections/DesktopOrganizationSettingsSection.xaml", 3 },
        { "src/DeskBox/Views/SettingsSections/CapsuleModeSettingsSection.xaml", 1 },
        { "src/DeskBox/Views/SettingsSections/DisplaySettingsSection.xaml", 1 },
        { "src/DeskBox/Controls/WidgetContents/TodoWidgetContent.xaml", 1 },
        { "src/DeskBox/Views/OnboardingWindow.xaml", 9 },
    };

    [Theory]
    [MemberData(nameof(ToggleSwitchHostFiles))]
    public void EveryToggleSwitch_HasAccessibleNameKey(string path, int minimumCount)
    {
        string xaml = ReadRepositoryFile(path);
        XDocument document = XDocument.Parse(xaml);
        XElement[] switches = document
            .Descendants()
            .Where(static element => string.Equals(element.Name.LocalName, "ToggleSwitch", StringComparison.Ordinal))
            .ToArray();

        Assert.True(switches.Length >= minimumCount, $"{path}: found {switches.Length}, expected at least {minimumCount}.");
        var keys = switches.Select(e => (string?)e.Attribute(XNamespace.Get("using:DeskBox.Services") + "Localized.AutomationNameKey")).ToArray();
        Assert.All(keys, key => Assert.False(string.IsNullOrWhiteSpace(key), $"Unnamed switch in {path}"));
        if (path.EndsWith("/SettingsWindow.xaml", StringComparison.Ordinal))
            Assert.Contains("Settings.GridSnap.Title", keys);
        var files = Directory.GetFiles(TestPaths.FromRepository("src/DeskBox/Strings"), "*.json");
        Assert.NotEmpty(files);
        foreach (var file in files)
        {
            using var strings = JsonDocument.Parse(File.ReadAllText(file));
            foreach (var key in keys.Distinct())
                Assert.True(strings.RootElement.TryGetProperty(key!, out var value) &&
                    !string.IsNullOrWhiteSpace(value.GetString()), $"{Path.GetFileName(file)}: missing {key} in {path}");
        }
    }

    [Fact]
    public void NoToggleSwitchLivesOutsideTheWhitelistedFiles()
    {
        // The whitelist above is only useful while it covers every host: a
        // ToggleSwitch added to a new XAML file must extend it (and carry an
        // AutomationNameKey), otherwise the per-file assertions never see it.
        string srcRoot = TestPaths.FromRepository("src/DeskBox");
        var offenders = new List<string>();
        foreach (string file in Directory.EnumerateFiles(
                     srcRoot, "*.xaml", SearchOption.AllDirectories))
        {
            if (file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}") ||
                file.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}"))
            {
                continue;
            }

            string xaml = File.ReadAllText(file);
            if (xaml.Contains("<ToggleSwitch", StringComparison.Ordinal) &&
                !ToggleSwitchHostFiles.Any(t => Path.GetFullPath(TestPaths.FromRepository((string)t[0])) == Path.GetFullPath(file)))
            {
                offenders.Add(Path.GetRelativePath(srcRoot, file));
            }
        }

        Assert.True(offenders.Count == 0,
            "New ToggleSwitch host files must be added to ToggleSwitchHostFiles with naming: " +
            string.Join(", ", offenders));
    }

    private static string ReadRepositoryFile(string relativePath)
    {
        return File.ReadAllText(TestPaths.FromRepository(relativePath));
    }
}
