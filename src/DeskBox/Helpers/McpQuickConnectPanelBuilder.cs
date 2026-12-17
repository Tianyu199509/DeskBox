using DeskBox.Controls;
using DeskBox.Models;
using DeskBox.Services;
using Microsoft.UI;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Windows.ApplicationModel.DataTransfer;
using Windows.UI;

namespace DeskBox.Helpers;

/// <summary>Shared client picker for Settings and the workshop. Configuration stays under client control.</summary>
internal static class McpQuickConnectPanelBuilder
{
    private static readonly (McpConfigFormat Format, string LabelKey)[] Formats =
    [
        (McpConfigFormat.StandardJson, "CustomWidget.AgentHub.Format.StandardJson"),
        (McpConfigFormat.VsCodeJson, "CustomWidget.AgentHub.Format.VsCodeJson"),
        (McpConfigFormat.CodexToml, "CustomWidget.AgentHub.Format.CodexToml"),
        (McpConfigFormat.OpenCodeJson, "CustomWidget.AgentHub.Format.OpenCodeJson"),
        (McpConfigFormat.DeepSeekHarnessYaml, "CustomWidget.AgentHub.Format.DeepSeekHarnessYaml"),
        (McpConfigFormat.CliRegistration, "CustomWidget.AgentHub.Format.CliRegistration")
    ];

    internal static async Task<bool> CopyTextToClipboardAsync(string text)
    {
        try
        {
            var package = new DataPackage();
            package.SetText(text);
            if (!await Platform.ClipboardAccess.TryWriteAsync(package)) return false;
            DeskBoxClipboardWriteScope.MarkText(text);
            return true;
        }
        catch (Exception ex)
        {
            App.Log($"[McpQuickConnect] Clipboard copy failed hr=0x{ex.HResult:X8}");
            return false;
        }
    }

    internal static async Task FlashCopiedButtonAsync(Button button, object originalContent, string copiedLabel)
    {
        button.Content = "✓ " + copiedLabel;
        await Task.Delay(1600);
        if (button.IsLoaded)
        {
            button.Content = originalContent;
        }
    }

    internal static void PopulatePanel(
        StackPanel container,
        ElementTheme theme,
        Func<string, string> translate,
        Func<string, object[], string> format,
        string cultureName,
        string? initialClient,
        Action<string> clientChanged,
        Action<bool, string>? onSelfTestBanner,
        CancellationToken cancellationToken)
    {
        var monoFont = new FontFamily("Cascadia Code, Consolas");

        string T(string key) => translate("CustomWidget.Connect." + key);
        string? recent = DeskBoxAgentBridgeServer.LastMcpClient?.ClientName;
        var clients = McpClientCatalog.Order(recent, McpClientCatalog.Detect());
        var picker = new ComboBox { Header = T("Client"), HorizontalAlignment = HorizontalAlignment.Stretch };
        foreach (var app in clients)
            picker.Items.Add(new ComboBoxItem { Content = app.Id == "other" ? translate("Search.Tab.Other") : app.Name, Tag = app });
        var next = new TextBlock { TextWrapping = TextWrapping.Wrap };
        var status = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap, FontSize = 12,
            Foreground = ResolveBrush(theme, "TextFillColorSecondaryBrush", Colors.Gray)
        };
        var actions = new WrapFlowPanel { HorizontalSpacing = 8, VerticalSpacing = 6 };
        var primary = new Button { Style = LookupStyle("AccentButtonStyle") };
        var guide = new Button { Content = translate("CustomWidget.AgentHub.OpenSetupDocsButton") };
        var check = new Button { Content = T("Check") };
        actions.Children.Add(primary);
        actions.Children.Add(guide);
        actions.Children.Add(check);
#if DESKBOX_STORE
        container.Children.Add(new TextBlock
        {
            Text = translate("Store.Mcp.Privacy"), TextWrapping = TextWrapping.Wrap, FontSize = 12
        });
#endif
        container.Children.Add(picker);
        container.Children.Add(next);
        container.Children.Add(actions);
        container.Children.Add(status);

        var advanced = new StackPanel { Spacing = 10, Padding = new Thickness(0, 4, 0, 0) };
        var manual = new Expander
        {
            Header = T("Manual"), HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch, Content = advanced
        };
        container.Children.Add(manual);
        var copyAuto = new Button { Content = translate("CustomWidget.AgentHub.Playbook.CopyCreate") };
        copyAuto.Click += async (_, _) =>
        {
            if (!await CopyTextToClipboardAsync(CustomWidgetAgentConnectorService.BuildMcpSetupPrompt(cultureName)))
            {
                onSelfTestBanner?.Invoke(false, translate("Widget.Error.ClipboardWrite"));
                return;
            }
            onSelfTestBanner?.Invoke(true, translate("CustomWidget.Workshop.AgentMcp.AutoPromptCopiedHint"));
        };
        advanced.Children.Add(copyAuto);

        string cmdLine = CustomWidgetAgentConnectorService.FormatMcpCommandLine();
        TextBox cmdBox = CreateMonospaceReadOnlyBox(cmdLine, monoFont, minHeight: 36, maxHeight: 56);
        string copyCfgText = translate("CustomWidget.AgentHub.CopyMcpConfig");
        var copyCmdBtn = new Button
        {
            CornerRadius = new CornerRadius(6),
            VerticalAlignment = VerticalAlignment.Center,
            Content = T("Command")
        };
        copyCmdBtn.Click += async (_, _) =>
        {
            if (!await CopyTextToClipboardAsync(cmdLine))
            {
                onSelfTestBanner?.Invoke(false, translate("Widget.Error.ClipboardWrite"));
                return;
            }
            await FlashCopiedButtonAsync(copyCmdBtn, T("Command"), translate("CustomWidget.Native.Dialog.CopiedButton"));
        };
        advanced.Children.Add(CreateInlineHeaderWithAction(cmdBox, copyCmdBtn));

        var formatCombo = new ComboBox
        {
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        foreach (var (formatId, key) in Formats)
            formatCombo.Items.Add(new ComboBoxItem { Content = translate(key), Tag = formatId });
        TextBox snippetBox = CreateMonospaceReadOnlyBox("", monoFont, minHeight: 88, maxHeight: 164);
        McpClientOption Selected() => (McpClientOption)((ComboBoxItem)picker.SelectedItem).Tag;
        void RefreshSnippet()
        {
            if (formatCombo.SelectedItem is not ComboBoxItem { Tag: McpConfigFormat type }) return;
            snippetBox.Text = type == Selected().Format ? McpClientCatalog.Snippet(Selected())
                : CustomWidgetAgentConnectorService.BuildMcpSnippet(type);
        }
        formatCombo.SelectionChanged += (_, _) => RefreshSnippet();
        var copySnippetBtn = new Button
        {
            CornerRadius = new CornerRadius(6),
            Content = copyCfgText
        };
        copySnippetBtn.Click += async (_, _) =>
        {
            if (!await CopyTextToClipboardAsync(snippetBox.Text))
            {
                onSelfTestBanner?.Invoke(false, translate("Widget.Error.ClipboardWrite"));
                return;
            }
            onSelfTestBanner?.Invoke(true, translate("CustomWidget.AgentHub.CopyMcpSuccessHint"));
            await FlashCopiedButtonAsync(copySnippetBtn, copyCfgText, translate("CustomWidget.Native.Dialog.CopiedButton"));
        };

        advanced.Children.Add(CreateInlineHeaderWithAction(formatCombo, copySnippetBtn));
        advanced.Children.Add(snippetBox);
        var diagToolbar = new WrapFlowPanel { HorizontalSpacing = 8, VerticalSpacing = 6 };
        var diagStatusText = new TextBlock
        {
            FontSize = 12, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center
        };
        string StatusText() => McpClientCatalog.Matches(Selected(), recent)
            ? format("CustomWidget.Workshop.Composer.McpLastClientFormat", [recent!])
            : T("Waiting");

        picker.SelectionChanged += (_, _) =>
        {
            if (picker.SelectedItem is null) return;
            var client = Selected();
            clientChanged(client.Id);
            manual.IsExpanded = false;
            bool guideOnly = client.Action == McpSetupAction.Guide;
            guide.Visibility = manual.Visibility = check.Visibility = status.Visibility =
                guideOnly ? Visibility.Collapsed : Visibility.Visible;
            primary.Content = client.Action switch
            {
                McpSetupAction.Import => T("Install"),
                McpSetupAction.CopyCommand => T("Command"),
                McpSetupAction.Guide => translate("CustomWidget.AgentHub.OpenSetupDocsButton"),
                _ => translate("CustomWidget.AgentHub.CopyMcpConfig")
            };
            next.Text = T(client.Id switch
            {
                "chatgpt" => "ChatGPT",
                "workbuddy" => "WorkBuddy",
                "claude" => "Claude",
                "codex" => "Codex",
                _ when client.Action == McpSetupAction.Import => "ImportHint",
                _ when client.Action == McpSetupAction.CopyCommand => "CliHint",
                _ => "CopyHint"
            });
            formatCombo.SelectedIndex = Array.FindIndex(Formats, f => f.Format == client.Format);
            RefreshSnippet();
            status.Text = StatusText();
        };
        picker.SelectedItem = picker.Items.OfType<ComboBoxItem>()
            .FirstOrDefault(item => ((McpClientOption)item.Tag).Id == initialClient) ?? picker.Items[0];

        async Task OpenGuideAsync()
        {
            try
            {
                if (await Windows.System.Launcher.LaunchUriAsync(
                    new Uri(Selected().Guide ?? CustomWidgetAgentConnectorService.PublicGuideUrl))) return;
            }
            catch (Exception ex) { App.Log($"[MCP] Guide launch failed ({ex.GetType().Name})."); }
            onSelfTestBanner?.Invoke(false, T("OpenFailed"));
        }
        guide.Click += async (_, _) => await OpenGuideAsync();
        primary.Click += async (_, _) =>
        {
            var app = Selected();
            if (app.Action == McpSetupAction.Guide) { await OpenGuideAsync(); return; }
            bool install = app.Action == McpSetupAction.Import;
            bool success = install
                ? await CustomWidgetAgentConnectorService.TryLaunchMcpInstallDeepLinkAsync(app.Id)
                : await CopyTextToClipboardAsync(McpClientCatalog.Snippet(app));
            if (cancellationToken.IsCancellationRequested || Selected() != app) return;
            if (!success)
            {
                manual.IsExpanded = true;
                status.Text = install ? T("OpenFailed") : translate("Widget.Error.ClipboardWrite");
                return;
            }
            status.Text = install ? T("Confirm") : translate("CustomWidget.AgentHub.CopyMcpSuccessHint");
        };
        check.Click += async (_, _) =>
        {
            check.IsEnabled = false;
            try
            {
                var res = await CustomWidgetAgentConnectorService.RunBridgeSelfTestAsync(cancellationToken: cancellationToken);
                if (cancellationToken.IsCancellationRequested) return;
                recent = res.LastMcpClientName ?? DeskBoxAgentBridgeServer.LastMcpClient?.ClientName;
                bool healthy = res.McpProtocolOk && res.PipeOnline;
                status.Text = !healthy ? translate("CustomWidget.AgentHub.BridgeSubtitleOffline")
                    : McpClientCatalog.Matches(Selected(), recent) ? StatusText() : T("Ready");
                diagStatusText.Text = healthy ? format("CustomWidget.AgentHub.BridgeReady", [res.McpToolCount])
                    : res.ErrorMessage ?? string.Empty;
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                App.Log($"[MCP] Self-test failed ({ex.GetType().Name}).");
                status.Text = translate("CustomWidget.AgentHub.BridgeSubtitleOffline");
            }
            finally { check.IsEnabled = true; }
        };

        IReadOnlyList<DeskBoxAgentCliEntry.McpToolSummary> tools = DeskBoxAgentCliEntry.GetMcpToolSummaries();
        diagToolbar.Children.Add(new Button
        {
            CornerRadius = new CornerRadius(6),
            Content = format("CustomWidget.AgentHub.McpToolsExpanderHeader", [tools.Count]),
            Flyout = BuildMcpToolsFlyout(tools, theme, translate, monoFont)
        });
        diagToolbar.Children.Add(diagStatusText);
        advanced.Children.Add(diagToolbar);
    }

    private static Flyout BuildMcpToolsFlyout(
        IReadOnlyList<DeskBoxAgentCliEntry.McpToolSummary> tools,
        ElementTheme theme,
        Func<string, string> translate,
        FontFamily monoFont)
    {
        var flyout = new Flyout { Placement = FlyoutPlacementMode.BottomEdgeAlignedRight };
        flyout.Opening += (_, _) =>
        {
            if (flyout.Content is not null)
            {
                return;
            }

            Brush secondaryFg = ResolveBrush(theme, "TextFillColorSecondaryBrush", Colors.Gray);
            var stack = new StackPanel { Spacing = 8, MaxWidth = 380, RequestedTheme = theme };
            foreach (DeskBoxAgentCliEntry.McpToolSummary tool in tools)
            {
                var itemStack = new StackPanel { Spacing = 2 };
                itemStack.Children.Add(new TextBlock
                {
                    Text = tool.Name,
                    FontFamily = monoFont,
                    FontSize = 12,
                    FontWeight = FontWeights.SemiBold,
                    IsTextSelectionEnabled = true
                });
                itemStack.Children.Add(new TextBlock
                {
                    Text = translate(tool.DescriptionKey),
                    FontSize = 11.5,
                    Foreground = secondaryFg,
                    TextWrapping = TextWrapping.Wrap
                });
                stack.Children.Add(itemStack);
            }

            flyout.Content = new ScrollViewer
            {
                MaxHeight = 340,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                Content = stack
            };
        };
        return flyout;
    }

    private static TextBox CreateMonospaceReadOnlyBox(string text, FontFamily monoFont, double minHeight, double maxHeight)
    {
        var box = new TextBox
        {
            AcceptsReturn = true,
            IsReadOnly = true,
            TextWrapping = TextWrapping.NoWrap,
            FontFamily = monoFont,
            FlowDirection = FlowDirection.LeftToRight,
            FontSize = 11.5,
            MinHeight = minHeight,
            MaxHeight = maxHeight,
            CornerRadius = new CornerRadius(6)
        };
        ScrollViewer.SetVerticalScrollBarVisibility(box, ScrollBarVisibility.Auto);
        ScrollViewer.SetHorizontalScrollBarVisibility(box, ScrollBarVisibility.Auto);
        box.Text = text;
        return box;
    }

    private static Grid CreateInlineHeaderWithAction(FrameworkElement leftControl, FrameworkElement rightControl)
    {
        var grid = new Grid { ColumnSpacing = 12 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(leftControl, 0);
        grid.Children.Add(leftControl);
        Grid.SetColumn(rightControl, 1);
        grid.Children.Add(rightControl);
        return grid;
    }

    private static Style? LookupStyle(string key) =>
        Application.Current?.Resources is { } res && res.TryGetValue(key, out object? val) && val is Style style
            ? style
            : null;

    private static Brush ResolveBrush(ElementTheme theme, string key, Color fallback) =>
        NeutralInteractionBrush.ResolveThemedResource(key, theme) ?? new SolidColorBrush(fallback);
}
