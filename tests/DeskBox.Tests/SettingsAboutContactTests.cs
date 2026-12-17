namespace DeskBox.Tests;

public sealed class SettingsAboutContactTests
{
    [Fact]
    public void AboutSection_UsesInAppFeedbackAndExposesNoEmailOrRepositoryButton()
    {
        string root = FindRepositoryRoot();
        string xaml = File.ReadAllText(Path.Combine(
            root,
            "src/DeskBox/Views/SettingsWindow.xaml"));
        string viewModel = File.ReadAllText(Path.Combine(
            root,
            "src/DeskBox/ViewModels/SettingsViewModel.cs"));
        string aboutViewModel = File.ReadAllText(Path.Combine(
            root,
            "src/DeskBox/ViewModels/SettingsViewModel.AboutAndUpdates.cs"));
        string responsiveLayout = File.ReadAllText(Path.Combine(
            root,
            "src/DeskBox/Views/SettingsWindow.xaml.cs"));
        string dialogCode = File.ReadAllText(Path.Combine(
            root,
            "src/DeskBox/Views/SettingsWindow.DataTools.cs"));
        string storeActions = File.ReadAllText(Path.Combine(
            root,
            "src/DeskBox/Views/SettingsWindow.StorageAndUpdates.cs"));
        string feedbackView = File.ReadAllText(Path.Combine(
            root,
            "src/DeskBox/Views/SettingsWindow.Feedback.cs"));
        string project = File.ReadAllText(Path.Combine(
            root,
            "src/DeskBox/DeskBox.csproj"));
        string zhCn = File.ReadAllText(Path.Combine(
            root,
            "src/DeskBox/Strings/zh-CN.json"));
        var xamlDocument = System.Xml.Linq.XDocument.Parse(xaml);
        var versionText = Assert.Single(xamlDocument
            .Descendants()
            .Where(element =>
                element.Name.LocalName == "TextBlock" &&
                string.Equals(
                    element.Attribute("Text")?.Value,
                    "{Binding AppVersion}",
                    StringComparison.Ordinal)));
        var supportDialogContent = Assert.Single(xamlDocument
            .Descendants()
            .Where(element =>
                element.Name.LocalName == "StackPanel" &&
                string.Equals(
                    element.Attributes().FirstOrDefault(attribute => attribute.Name.LocalName == "Name")?.Value,
                    "SupportDialogContent",
                    StringComparison.Ordinal)));
        Assert.Contains("Settings.About.FeedbackTitle", xaml, StringComparison.Ordinal);
        Assert.Contains("ShowFeedbackDialogButton_Click", xaml, StringComparison.Ordinal);
        Assert.Contains("Settings.About.FeedbackSendButton", xaml, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"AboutRightPanel\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Spacing=\"6\"", xaml, StringComparison.Ordinal);
        // In-app feedback replaced the email channel entirely: no address, no mailto.
        Assert.DoesNotContain("FeedbackEmailButton", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("1047078635@qq.com", viewModel, StringComparison.Ordinal);
        Assert.DoesNotContain("FeedbackEmail", viewModel, StringComparison.Ordinal);
        Assert.DoesNotContain("FeedbackEmail", aboutViewModel, StringComparison.Ordinal);
        Assert.DoesNotContain("FeedbackEmail", responsiveLayout, StringComparison.Ordinal);
        Assert.DoesNotContain("FeedbackEmail", storeActions, StringComparison.Ordinal);
        Assert.DoesNotContain("mailto", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("EmailFallback", feedbackView, StringComparison.Ordinal);
        Assert.DoesNotContain("mailto", feedbackView, StringComparison.Ordinal);
        Assert.DoesNotContain("EmailFallback", File.ReadAllText(Path.Combine(
            root,
            "src/DeskBox/Strings/en-US.json")), StringComparison.Ordinal);
        Assert.Empty(ProductionSourcesContaining(root, "FeedbackEmail"));
        Assert.Empty(ProductionSourcesContaining(root, "1047078635"));
        // mailto stays legal inside the markdown renderer (Uri.UriSchemeMailto), but no
        // UI surface may offer an email entry point.
        Assert.Empty(ProductionSourcesContaining(root, "mailto", "Views", "ViewModels"));
        Assert.Contains("Grid.SetRow(AboutRightPanel", responsiveLayout, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"AboutMeDialog\"", xaml, StringComparison.Ordinal);
        Assert.Contains("ShowAboutMeButton_Click", xaml, StringComparison.Ordinal);
        Assert.Contains("Settings.Dialog.AboutMeP1", xaml, StringComparison.Ordinal);
        Assert.Contains("Text=\"{Binding AppVersion}\"", xaml, StringComparison.Ordinal);
        Assert.Null(versionText.Attribute("Foreground"));
        Assert.DoesNotContain("ms-appx:///Assets/wechat-qrcode.jpg", xaml, StringComparison.Ordinal);
        Assert.Equal(1, CountOccurrences(dialogCode, "ms-appx:///Assets/wechat-qrcode.jpg"));
        Assert.Contains("StoreSupportCardVisibility", xaml, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"SupportDeskBoxDialog\"", xaml, StringComparison.Ordinal);
        Assert.Null(supportDialogContent.Attribute("Width"));
        Assert.Equal("Stretch", supportDialogContent.Attribute("HorizontalAlignment")?.Value);
        Assert.Equal("480", supportDialogContent.Attribute("MaxWidth")?.Value);
        var entry = Assert.Single(xamlDocument.Descendants().Where(element =>
            element.Name.LocalName == "SettingsCard" && element.Attribute("Click")?.Value == "ShowStoreSupportDialogButton_Click"));
        var name = System.Xml.Linq.XName.Get("Name", "http://schemas.microsoft.com/winfx/2006/xaml");
        Assert.Contains(entry.Ancestors(), element => element.Attribute(name)?.Value == "GeneralSection");
        Assert.Empty(entry.ElementsAfterSelf());
        Assert.Equal("True", entry.Attribute("IsClickEnabled")?.Value);
        Assert.Null(entry.Attribute("Margin"));
        Assert.DoesNotContain(entry.Elements(), child => child.Name.LocalName == "SettingsCard.Background");
        var cta = Assert.Single(entry.Elements().Where(element => element.Name.LocalName == "Button"));
        Assert.Equal("{ThemeResource AccentButtonStyle}", cta.Attribute("Style")?.Value);
        Assert.Equal("Normal", cta.Attribute("FontWeight")?.Value);
        var qrFlyout = Assert.Single(supportDialogContent.Descendants().Where(element => element.Name.LocalName == "Flyout"));
        Assert.Equal("Right", qrFlyout.Attribute("Placement")?.Value);
        Assert.Contains(qrFlyout.Descendants(), element => element.Attribute("Click")?.Value == "CloseSupportQr_Click");
        var qr = Assert.Single(qrFlyout.Descendants().Where(element => element.Name.LocalName == "Image"));
        Assert.Null(qr.Attribute("Source"));
        Assert.Equal("192", qr.Parent?.Attribute("Width")?.Value);
        Assert.Equal("192", qr.Parent?.Attribute("Height")?.Value);
        var paymentButtons = supportDialogContent.Descendants()
            .Where(element => element.Attribute("Click")?.Value == "ShowSupportQr_Click").ToArray();
        Assert.Equal(new[] { "WechatSupportOption", "AlipaySupportOption" },
            paymentButtons.Select(element => element.Attribute(name)?.Value));
        foreach (var button in paymentButtons)
        {
            var icon = Assert.Single(button.Elements());
            string kind = button.Attribute(name)!.Value == "WechatSupportOption" ? "Wechat" : "Alipay";
            Assert.Equal("{x:Bind Support" + kind + "Icon}", icon.Attribute("Source")!.Value);
            Assert.Contains($"Support{kind}Icon => SupportIcon(\"{kind.ToLowerInvariant()}\")", storeActions);
            Assert.True(File.Exists(Path.Combine(root, "src/DeskBox/Assets/SupportIcons", kind.ToLowerInvariant() + ".svg")));
        }
        var storeCard = Assert.Single(supportDialogContent.Descendants().Where(element =>
            element.Attribute("Click")?.Value == "OpenMicrosoftStoreButton_Click"));
        Assert.Equal("SettingsCard", storeCard.Name.LocalName);
        Assert.Null(storeCard.Attribute("Visibility"));
        Assert.DoesNotContain(qrFlyout, storeCard.Ancestors());
        Assert.True(System.Xml.Linq.XNode.DocumentOrderComparer.Compare(storeCard, paymentButtons[0]) < 0);
        Assert.Contains(storeCard.Descendants(), element => element.Attribute(name)?.Value == "SupportStoreBadge");
        foreach (string locale in Directory.GetFiles(Path.Combine(root, "src/DeskBox/Strings"), "*.json"))
        {
            string badge = $"store-badge-{Path.GetFileNameWithoutExtension(locale)}.png";
            Assert.True(File.Exists(Path.Combine(root, "src/DeskBox/Assets/Support", badge)), badge);
        }
        Assert.Contains("CloseSupportDialog_Click", xaml, StringComparison.Ordinal);
        Assert.Contains("ShowStoreSupportDialogButton_Click", xaml, StringComparison.Ordinal);
        Assert.Contains("OpenMicrosoftStoreButton_Click", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("ms-appx:///Assets/Support/support-wechat.png", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("ms-appx:///Assets/Support/support-alipay.png", xaml, StringComparison.Ordinal);
        Assert.Equal(1, CountOccurrences(storeActions, "ms-appx:///Assets/Support/support-wechat.png"));
        Assert.Equal(1, CountOccurrences(storeActions, "ms-appx:///Assets/Support/support-alipay.png"));
        Assert.Contains("https://apps.microsoft.com/detail/", viewModel, StringComparison.Ordinal);
        Assert.Contains("9PBZSNB4D69H", viewModel, StringComparison.Ordinal);
        Assert.Equal(("ms-windows-store://pdp/?ProductId=9PBZSNB4D69H&cid=deskbox_support_badge",
            "https://apps.microsoft.com/detail/9PBZSNB4D69H?cid=deskbox_support_badge"),
            DeskBox.ViewModels.SettingsViewModel.SupportBadgeStoreLinks);
        Assert.Equal(("ms-windows-store://pdp/?ProductId=9PBZSNB4D69H&cid=deskbox_update_policy",
            "https://apps.microsoft.com/detail/9PBZSNB4D69H?cid=deskbox_update_policy"),
            DeskBox.ViewModels.SettingsViewModel.UpdatePolicyStoreLinks);
        Assert.Contains("IsDirectInstallerUpdateDelivery ? Visibility.Visible : Visibility.Collapsed", aboutViewModel, StringComparison.Ordinal);
        Assert.Contains("AboutMeDialog.ShowAsync", dialogCode, StringComparison.Ordinal);
        Assert.Contains("SupportDeskBoxDialog.ShowAsync", storeActions, StringComparison.Ordinal);
        Assert.Contains("ViewModel.StoreSupportCardVisibility != Visibility.Visible", storeActions, StringComparison.Ordinal);
        Assert.Contains("Launcher.LaunchUriAsync(new Uri(links.App))", storeActions, StringComparison.Ordinal);
        Assert.Contains("ShellLaunchService.FireAndForgetOpenPath(links.Web)", storeActions, StringComparison.Ordinal);
        Assert.Contains("支持作者", zhCn, StringComparison.Ordinal);
        Assert.DoesNotContain("如果 DeskBox 已经成了你每天都会用的小工具", zhCn, StringComparison.Ordinal);
        Assert.Contains("能有人用得顺手，又愿意为它付一份小心意，对我来说是很实在的鼓励。", zhCn, StringComparison.Ordinal);
        Assert.DoesNotContain("不会解锁额外功能", zhCn, StringComparison.Ordinal);
        Assert.DoesNotContain("暂时不支持", zhCn, StringComparison.Ordinal);
        Assert.Contains("Assets\\Support\\*.png", project, StringComparison.Ordinal);
        Assert.True(File.Exists(Path.Combine(root, "src", "DeskBox", "Assets", "Support", "support-wechat.png")));
        Assert.True(File.Exists(Path.Combine(root, "src", "DeskBox", "Assets", "Support", "support-alipay.png")));
        Assert.DoesNotContain("AboutRepositoryButton", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("AboutRepositoryButton", responsiveLayout, StringComparison.Ordinal);
        Assert.DoesNotContain("OpenRepositoryButton_Click", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("ShowProductReasonButton_Click", dialogCode, StringComparison.Ordinal);
        Assert.DoesNotContain("AboutMeDialog.Title", dialogCode, StringComparison.Ordinal);
        Assert.DoesNotContain("AboutVersionTextBlock", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("AboutDeveloperText", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("Settings.Dialog.AboutMeP3", xaml, StringComparison.Ordinal);
    }

    private static string[] ProductionSourcesContaining(
        string root,
        string needle,
        params string[] relativeDirectories)
    {
        string projectDirectory = Path.Combine(root, "src", "DeskBox");
        IEnumerable<string> searchRoots = relativeDirectories.Length == 0
            ? [projectDirectory]
            : relativeDirectories.Select(directory => Path.Combine(projectDirectory, directory));

        return searchRoots
            .SelectMany(directory => Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
            .Where(path =>
            {
                string relative = Path.GetRelativePath(projectDirectory, path)
                    .Replace(Path.DirectorySeparatorChar, '/');
                return !relative.StartsWith("bin/", StringComparison.OrdinalIgnoreCase) &&
                       !relative.StartsWith("obj/", StringComparison.OrdinalIgnoreCase) &&
                       !relative.StartsWith("AppPackages/", StringComparison.OrdinalIgnoreCase) &&
                       !relative.StartsWith("artifacts/", StringComparison.OrdinalIgnoreCase);
            })
            .Where(path => File.ReadAllText(path).Contains(needle, StringComparison.OrdinalIgnoreCase))
            .Select(path => Path.GetRelativePath(root, path))
            .Order()
            .ToArray();
    }

    private static int CountOccurrences(string source, string value)
    {
        int count = 0;
        int offset = 0;

        while ((offset = source.IndexOf(value, offset, StringComparison.Ordinal)) >= 0)
        {
            count++;
            offset += value.Length;
        }

        return count;
    }

    private static string FindRepositoryRoot()
    {
        DirectoryInfo? current = new(AppContext.BaseDirectory);
        while (current is not null)
        {
            if (File.Exists(Path.Combine(
                    current.FullName,
                    "src",
                    "DeskBox",
                    "DeskBox.csproj")))
            {
                return current.FullName;
            }

            current = current.Parent;
        }

        throw new DirectoryNotFoundException(
            "DeskBox repository root was not found.");
    }
}
