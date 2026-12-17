using System.Xml.Linq;

namespace DeskBox.Tests;

/// <summary>
/// Entry rows are native toolkit SettingsCards with IsClickEnabled: the
/// whole card is clickable and the chevron is the template's own ActionIcon,
/// which replaced the hand-built drill-down rows (Border+Grid+Button+manual
/// chevron) whose arrow position, glyph and hit area drifted between pages.
/// Inline ComboBox/ToggleSwitch content keeps its own click semantics; the
/// capsule rows gate navigation through an IsClickEnabled binding so the
/// inline combo stays operable, and keep their "arrow only when custom"
/// behavior through IsActionIconVisible.
/// </summary>
public sealed class SettingsEntryRowHitAreaContractTests
{
    [Theory]
    [InlineData("src/DeskBox/Views/SettingsWindow.xaml", 8)]
    [InlineData("src/DeskBox/Views/SettingsSections/AppearanceSettingsSection.xaml", 0)]
    [InlineData("src/DeskBox/Views/SettingsSections/CapsuleModeSettingsSection.xaml", 0)]
    [InlineData("src/DeskBox/Views/SettingsSections/FileWidgetSettingsSection.xaml", 3)]
    [InlineData("src/DeskBox/Views/SettingsSections/DesktopOrganizationSettingsSection.xaml", 1)]
    public void EntryRows_AreClickableNativeSettingsCards(string path, int expectedCount)
    {
        string xaml = ReadRepositoryFile(path);

        var entryRows = XDocument.Parse(xaml).Descendants()
            .Where(row => row.Attribute("IsClickEnabled") is not null).ToArray();
        Assert.All(entryRows, row =>
        {
            Assert.Equal("SettingsCard", row.Name.LocalName);
            Assert.False(string.IsNullOrWhiteSpace((string?)row.Attribute("Click")));
        });
        int count = entryRows.Length;
        Assert.Equal(expectedCount, count);

        // The manual drill-down scaffolding must not come back.
        Assert.DoesNotContain("DrillDownRowStyle", xaml, StringComparison.Ordinal);
    }

    [Fact]
    public void CapsuleRows_KeepTheirInlineCombosOperableUnderGating()
    {
        string xaml = ReadRepositoryFile(
            "src/DeskBox/Views/SettingsSections/CapsuleModeSettingsSection.xaml");

        Assert.Contains("IsEnabled=\"{Binding IsBarSpacingEnabled}\"", xaml, StringComparison.Ordinal);
        Assert.Contains("IsEnabled=\"{Binding IsBarEnabled}\"", xaml, StringComparison.Ordinal);
        Assert.Contains(
            "Visibility=\"{Binding ShowHoverResponseCustom, Converter={StaticResource SettingsBoolToVisibilityConverter}}\"",
            xaml,
            StringComparison.Ordinal);
        Assert.Contains(
            "Visibility=\"{Binding ShowAnimationCustom, Converter={StaticResource SettingsBoolToVisibilityConverter}}\"",
            xaml,
            StringComparison.Ordinal);
        Assert.DoesNotContain("IsEnabled=\"{Binding ShowHoverResponseCustom}\"", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("IsEnabled=\"{Binding ShowAnimationCustom}\"", xaml, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("src/DeskBox/Views/SettingsWindow.xaml")]
    [InlineData("src/DeskBox/Views/SettingsSections/AppearanceSettingsSection.xaml")]
    [InlineData("src/DeskBox/Views/SettingsSections/CapsuleModeSettingsSection.xaml")]
    [InlineData("src/DeskBox/Views/SettingsSections/FileWidgetSettingsSection.xaml")]
    [InlineData("src/DeskBox/Views/SettingsSections/CustomWidgetSettingsSection.xaml")]
    public void EntryRows_NeverEmbedManualChevronInsideClickableSettingsCard(string path)
    {
        XDocument document = XDocument.Parse(ReadRepositoryFile(path));
        XNamespace toolkit = "using:CommunityToolkit.WinUI.Controls";

        foreach (XElement card in document.Descendants(toolkit + "SettingsCard"))
        {
            if (card.Attribute("IsClickEnabled") is null)
            {
                continue;
            }

            bool hasManualChevron = card.Descendants()
                .Any(element =>
                    element.Name.LocalName == "FontIcon" &&
                    string.Equals((string?)element.Attribute("Glyph"), "\uE76C", StringComparison.Ordinal));
            Assert.False(
                hasManualChevron,
                $"{path}: clickable SettingsCard (Tag='{card.Attribute("Tag")?.Value}') must rely on SettingsCard's built-in ActionIcon instead of embedding a duplicate manual \\uE76C FontIcon.");
        }
    }

    [Fact]
    public void WidgetSettings_UseNativeRowsForBuiltInsAndKeepCustomCardsNavigable()
    {
        string builtIn = ReadRepositoryFile("src/DeskBox/Views/SettingsWindow.LocalizationAndWidgets.cs");
        string custom = ReadRepositoryFile("src/DeskBox/Views/SettingsSections/CustomWidgetSettingsSection.xaml.cs");
        string shell = ReadRepositoryFile("src/DeskBox/Views/SettingsSections/SettingsWidgetGalleryCard.cs");
        Assert.Contains("new SettingsCard", builtIn);
        Assert.Contains("FeatureWidgetList.Children.Add(row.Card)", builtIn);
        Assert.DoesNotContain("BuiltInWidgetPreview", builtIn);
        Assert.DoesNotContain("SettingsWidgetGalleryCard", builtIn);
        string gallery = ReadRepositoryFile("src/DeskBox/Views/SettingsSections/CustomWidgetSettingsSection.Gallery.cs");
        Assert.Contains("GalleryRows.ElementPrepared", gallery);
        Assert.Contains("new SettingsWidgetGalleryCard(", gallery);
        Assert.Contains("card.Open.Click +=", gallery);
        Assert.DoesNotContain("MyWidgetsListPanel.Children.Clear()", custom);
        foreach (string source in new[] { builtIn, shell })
        {
            Assert.Contains("WidgetVisibilitySwitch.Create(", source);
            Assert.Contains("WidgetVisibilitySwitch.SetLabel(", source);
            Assert.DoesNotContain("Glyph = \"\\uE76C\"", source, StringComparison.Ordinal);
        }
        Assert.Contains("Grid.SetRowSpan(Open, 2)", shell);
        Assert.Contains("Root.Children.Add(Open)", shell);
        Assert.Contains("footer.Children.Add(Toggle)", shell);
        Assert.Contains("footer.Children.Add(More)", shell);
        Assert.Contains("card.More.Flyout = menu;", gallery);
        Assert.Contains("card.Root.ContextFlyout = menu;", gallery);
        Assert.DoesNotContain("card.Open.BorderBrush", gallery);
        Assert.Contains("IsEnabled = isEnabled", custom);
        Assert.DoesNotContain("ToggleLabel", builtIn);
        Assert.Contains("AutomationProperties.SetName(Open, title)", shell, StringComparison.Ordinal);
        Assert.Contains("entry.HasSettingsPage && !string.IsNullOrWhiteSpace(entry.SettingsSectionTag)", builtIn);
        Assert.Contains("card.Click += FeatureWidgetSettingsButton_Click;", builtIn);
        Assert.Contains("OpenWidgetDetailAsync(widgetId)", custom);
        Assert.Contains("LocateCustomWidgetAsync(widgetId)", custom);
        Assert.Contains("PopulateCardMenu(menu, widgetId, item.Name", gallery);
        Assert.Contains("OpenWidgetStudioWindowAsync(widgetId, null)", custom);
    }

    [Fact]
    public void SettingsGallery_UsesIsolatedSnapshotsAndNeverBindsTheLiveWidget()
    {
        string preview = ReadRepositoryFile("src/DeskBox/Views/SettingsSections/SettingsWidgetThumbnail.cs");
        Assert.Contains("PreviewRuntime = new WidgetPreviewRuntime()", preview);
        Assert.Contains("IsUntrustedStagePreview = true", preview);
        Assert.Contains("AllowPreviewHostStandIns = false", preview);
        Assert.Contains("isPreviewOnly: true", preview);
        Assert.Contains("logicJs: null", preview);
        Assert.Contains("renderer.ReleaseResources()", preview);
        Assert.Contains("new RenderTargetBitmap()", preview);
        Assert.Contains("ResolveStaticThumbnailSurfaceColor", preview);
        Assert.Contains("StudioGalleryThumbnailCache.FrameSize(", preview);
        Assert.Contains("Unwatch(Target.Path, CachePublished)", preview);
        Assert.Contains("stage.Children.Add(box);", preview);
        Assert.DoesNotContain("well.Child = box", preview);
        Assert.Contains("ReferenceEquals(_card.Picture.Source, source)", preview);
        Assert.DoesNotContain("LayerFillColorDefaultBrush", preview);
        Assert.DoesNotContain("WriteCachedThumbnailPngAtomicallyAsync", preview);
        Assert.DoesNotContain("CustomWidgetDataStore.ForWidget", preview);
    }

    [Fact]
    public void WidgetVisibilitySwitch_CentersTheNativeTrackInsideItsTouchTarget()
    {
        string control = ReadRepositoryFile("src/DeskBox/Views/SettingsSections/WidgetVisibilitySwitch.cs");
        string card = ReadRepositoryFile("src/DeskBox/Views/SettingsSections/SettingsWidgetGalleryCard.cs");
        Assert.Contains("toggle.Resources[\"ToggleSwitchPreContentMargin\"] = 6d", control);
        Assert.Contains("toggle.Resources[\"ToggleSwitchPostContentMargin\"] = 6d", control);
        Assert.Contains("VerticalAlignment = VerticalAlignment.Center", control);
        Assert.DoesNotContain("toggle.MinHeight", card);
    }

    [Fact]
    public void CustomWidgetMenuDelete_UsesTheExistingConfirmationForTheSameInstance()
    {
        string code = ReadRepositoryFile("src/DeskBox/Views/SettingsSections/CustomWidgetSettingsSection.xaml.cs");
        Assert.DoesNotContain("deleteBtn.Click", code);
        Assert.Contains("WidgetDangerActionStyle.Apply(deleteItem);", code);
        Assert.Contains("deleteItem.Click += async (_, _) => await ConfirmAndDeleteWidgetAsync(widgetId, widgetName)", code);
        int confirmation = code.IndexOf("private async Task ConfirmAndDeleteWidgetAsync(", StringComparison.Ordinal);
        Assert.True(confirmation >= 0);
        string handler = code[confirmation..];
        Assert.Contains("defaultButton: ContentDialogButton.Close", handler);
        int primary = handler.IndexOf("await dialog.ShowAsync() == ContentDialogResult.Primary", StringComparison.Ordinal);
        Assert.True(primary >= 0 && handler.IndexOf("RemoveCustomWidgetAsync(widgetId)", StringComparison.Ordinal) > primary);
    }

    [Fact]
    public void DesktopOrganizationRuleRows_StayClickableWithoutAManualChevron()
    {
        string xaml = ReadRepositoryFile(
            "src/DeskBox/Views/SettingsSections/DesktopOrganizationSettingsSection.xaml");
        string code = ReadRepositoryFile(
            "src/DeskBox/Views/SettingsSections/DesktopOrganizationSettingsSection.xaml.cs");

        // Auto-organization opens directly into its 2nd-level rules page (zero 3rd-level hops)
        // via a native clickable SettingsCard, and rules use SelectorBar + ComboBox/ToggleButton pills
        // without manual chevron hacks.
        Assert.Contains("x:Name=\"AutoOrganizationEntryCard\"", xaml, StringComparison.Ordinal);
        Assert.Contains("IsClickEnabled=\"True\"", xaml, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"RulesViewSelectorBar\"", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("Glyph = \"\\uE76C\"", code, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("src/DeskBox/Views/SettingsWindow.xaml")]
    [InlineData("src/DeskBox/Views/SettingsSections/AppearanceSettingsSection.xaml")]
    [InlineData("src/DeskBox/Views/SettingsSections/CapsuleModeSettingsSection.xaml")]
    [InlineData("src/DeskBox/Views/SettingsSections/FileWidgetSettingsSection.xaml")]
    [InlineData("src/DeskBox/Views/SettingsSections/ClipboardSettingsSection.xaml")]
    [InlineData("src/DeskBox/Views/SettingsSections/DesktopOrganizationSettingsSection.xaml")]
    public void SettingsToggleSwitches_UseZeroMinWidthInsteadOfControlMinWidth(string path)
    {
        XDocument document = XDocument.Parse(ReadRepositoryFile(path));
        XNamespace winui = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";

        foreach (XElement toggle in document.Descendants(winui + "ToggleSwitch"))
        {
            string? minWidth = (string?)toggle.Attribute("MinWidth");
            Assert.False(
                string.Equals(minWidth, "{StaticResource SettingsControlMinWidth}", StringComparison.Ordinal),
                $"{path}: ToggleSwitch must use MinWidth=\"0\" so it stays right-aligned inside SettingsCard.");
        }
    }

    [Fact]
    public void DesktopOrganizationAndFileGridSiblingSwitcher_StayAlignedWithTopLevelPromotion()
    {
        string orgXaml = ReadRepositoryFile(
            "src/DeskBox/Views/SettingsSections/DesktopOrganizationSettingsSection.xaml");
        string fileWidgetXaml = ReadRepositoryFile(
            "src/DeskBox/Views/SettingsSections/FileWidgetSettingsSection.xaml");
        string windowXaml = ReadRepositoryFile("src/DeskBox/Views/SettingsWindow.xaml");
        string navigation = ReadRepositoryFile("src/DeskBox/Views/SettingsWindow.Navigation.cs");
        string deferred = ReadRepositoryFile("src/DeskBox/Views/SettingsWindow.DeferredSections.cs");

        Assert.Contains("Style=\"{StaticResource SettingsSubsectionTitleTextStyle}\"", orgXaml, StringComparison.Ordinal);
        Assert.Contains("svc:Localized.Key=\"DesktopOrganization.Settings.Title\"", orgXaml, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"OrganizeNowCard\"", orgXaml, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"AutoOrganizationEntryCard\"", orgXaml, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"AutoOrganizationSubPagePanel\"", orgXaml, StringComparison.Ordinal);
        Assert.Contains("Style=\"{StaticResource SectionTitleTextStyle}\"", fileWidgetXaml, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"DesktopOrganizationPart\"", fileWidgetXaml, StringComparison.Ordinal);
        Assert.DoesNotContain("FileGridSiblingSegmented", windowXaml, StringComparison.Ordinal);
        Assert.DoesNotContain("FileGridSiblingSegmented", deferred, StringComparison.Ordinal);
        Assert.DoesNotContain(
            "\"DesktopOrganizationSettings\", \"ManagedStorage\", \"FileDisplaySettings\", \"FileStackSettings\"",
            navigation,
            StringComparison.Ordinal);
        Assert.Contains(
            "\"FileStorageSettings\" or \"FileMenuSettings\" or \"FileDisplaySettings\" or \"ManagedStorage\" or \"DesktopOrganizationSettings\" => \"AppearanceDetail\"",
            navigation,
            StringComparison.Ordinal);
    }

    private static string ReadRepositoryFile(string relativePath)
    {
        return File.ReadAllText(TestPaths.FromRepository(relativePath));
    }
}
