using System.Globalization;
using System.IO;
using System.Runtime.InteropServices.WindowsRuntime;
using DeskBox.Controls.WidgetContents;
using DeskBox.Helpers;
using DeskBox.Models;
using DeskBox.Platform;
using DeskBox.Services;
using DeskBox.Services.Studio;
using DeskBox.Views;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using Windows.Storage.Streams;

namespace DeskBox.Controls.Studio;

internal enum NonVisionSendDecision
{
    Cancel = 0,
    Proceed = 1,
    OpenAiSettings = 2,
    StructureOnly = 3
}

internal readonly record struct StudioVisionGuidanceEvaluation(
    bool ShouldShowBanner,
    bool ShouldGateSendOnDirectChannel,
    string ActiveProviderId,
    string ActiveModel,
    IReadOnlyList<AiVisionCapableModelOption> VisionOptions);

/// <summary>
/// Builds and coordinates Custom Widget Studio reference-image UI surfaces:
/// composer attachment strip (52×52 unlocked thumbnails), drag-and-drop / Ctrl+V paste / native file picker ingestion,
/// lightweight inline guidance for non-vision models, 44×44 user chat-bubble thumbnails, and full-size lightbox preview.
/// </summary>
internal static class StudioReferenceImageStripBuilder
{
    internal static readonly IReadOnlyList<string> SupportedPickerFileExtensions =
        [".png", ".jpg", ".jpeg", ".webp", ".bmp", ".gif"];

    internal static StudioVisionGuidanceEvaluation EvaluateVisionGuidance(
        StudioAiChannelKind channel,
        string? activeDirectProviderId,
        int attachedImageCount,
        CustomWidgetAiGeneratorService? aiService = null)
    {
        if (attachedImageCount <= 0 ||
            channel != StudioAiChannelKind.DirectApi ||
            string.IsNullOrWhiteSpace(activeDirectProviderId))
        {
            return new StudioVisionGuidanceEvaluation(
                ShouldShowBanner: false,
                ShouldGateSendOnDirectChannel: false,
                ActiveProviderId: string.Empty,
                ActiveModel: string.Empty,
                VisionOptions: []);
        }

        CustomWidgetAiGeneratorService svc = aiService ?? CustomWidgetAiGeneratorService.Shared;
        ResolvedAiInvocation resolved = svc.ResolveEffectiveStudioInvocation(activeDirectProviderId);
        AiVisionCapabilityResolution cap = svc.ResolveVisionCapability(resolved.Preset.Id, resolved.Model);
        if (cap.SupportsVision)
        {
            return new StudioVisionGuidanceEvaluation(
                ShouldShowBanner: false,
                ShouldGateSendOnDirectChannel: false,
                ActiveProviderId: resolved.Preset.Id,
                ActiveModel: resolved.Model,
                VisionOptions: []);
        }

        IReadOnlyList<AiVisionCapableModelOption> options = svc.GetConfiguredVisionCapableOptions();
        return new StudioVisionGuidanceEvaluation(
            ShouldShowBanner: true,
            ShouldGateSendOnDirectChannel: true,
            ActiveProviderId: resolved.Preset.Id,
            ActiveModel: resolved.Model,
            VisionOptions: options);
    }

    internal static string FormatImageToolbarButtonLabel(
        LocalizationService loc,
        bool compactToolbar,
        int attachedCount)
    {
        ArgumentNullException.ThrowIfNull(loc);
        if (attachedCount > 0)
        {
            return $"{loc.T("CustomWidget.Workshop.Image.ButtonShort")} · {attachedCount.ToString(CultureInfo.InvariantCulture)}";
        }

        return loc.T(compactToolbar
            ? "CustomWidget.Workshop.Image.ButtonShort"
            : "CustomWidget.Workshop.Image.Button");
    }

    internal static string FormatByteSize(int byteLength)
    {
        int safe = Math.Max(0, byteLength);
        if (safe < 1024)
        {
            return $"{safe.ToString(CultureInfo.InvariantCulture)} B";
        }

        if (safe < 1024 * 1024)
        {
            return $"{(safe / 1024.0).ToString("0.#", CultureInfo.InvariantCulture)} KB";
        }

        return $"{(safe / (1024.0 * 1024.0)).ToString("0.##", CultureInfo.InvariantCulture)} MB";
    }

    internal static string FormatAttachmentMetaLine(
        LocalizationService loc,
        StudioReferenceImageAttachment attachment)
    {
        ArgumentNullException.ThrowIfNull(loc);
        ArgumentNullException.ThrowIfNull(attachment);

        string sizeLabel = FormatByteSize(attachment.ByteLength);
        if (attachment.Width > 0 && attachment.Height > 0)
        {
            return loc.Format(
                "CustomWidget.Workshop.Image.PreviewMetaFormat",
                attachment.Width,
                attachment.Height,
                sizeLabel);
        }

        return sizeLabel;
    }

    internal static string FormatAttachmentDisplayTitle(
        LocalizationService loc,
        StudioReferenceImageAttachment attachment)
    {
        ArgumentNullException.ThrowIfNull(loc);
        ArgumentNullException.ThrowIfNull(attachment);

        if (!string.IsNullOrWhiteSpace(attachment.DisplayName))
        {
            return attachment.DisplayName.Trim();
        }

        if (!string.IsNullOrWhiteSpace(attachment.FileName))
        {
            return Path.GetFileName(attachment.FileName.Trim());
        }

        return loc.T("CustomWidget.Workshop.Image.PreviewTitle");
    }

    internal static string ResolvePromptForSubmission(
        LocalizationService loc,
        string? rawText,
        int attachedImageCount,
        bool isPreviewPage)
    {
        ArgumentNullException.ThrowIfNull(loc);
        string trimmed = rawText?.Trim() ?? string.Empty;
        if (trimmed.Length > 0)
        {
            return trimmed;
        }

        if (attachedImageCount > 0)
        {
            return loc.T(isPreviewPage
                ? "CustomWidget.Workshop.Image.DefaultRefinePrompt"
                : "CustomWidget.Workshop.Image.DefaultCreatePrompt");
        }

        return string.Empty;
    }

    internal static AiProviderCredentialEntry BuildVisionModeUpdatedEntry(
        string providerId,
        AiProviderCredentialEntry? existing,
        AiVisionSupportMode mode,
        string? cultureName = null)
    {
        CustomWidgetAiProviderPreset preset = DeskBoxAiService.FindProviderPreset(providerId);
        string wire = CustomWidgetAiGeneratorService.ToVisionSupportWireValue(mode);
        if (existing is not null)
        {
            return existing with { VisionSupportMode = wire };
        }

        string defaultRegion = DeskBoxAiService.IsSimplifiedChineseRegion(cultureName) ? "cn" : "global";
        return new AiProviderCredentialEntry(
            ProviderId: preset.Id,
            ApiKey: string.Empty,
            Region: defaultRegion,
            PlanTier: "pro",
            Enabled: !preset.RequiresApiKey,
            CustomEndpoint: string.Empty,
            CustomModel: string.Empty,
            ThinkingMode: "auto",
            FetchedModels: null,
            ContextWindowMode: "auto",
            VisionSupportMode: wire,
            DiscoveredVisionModels: null,
            UserEnabledVisionModels: null);
    }

    internal static void ApplyVisionCapableModelSwitch(
        AiVisionCapableModelOption option,
        CustomWidgetStudioPreferencesStore prefs,
        CustomWidgetAiCredentialStore credStore)
    {
        ArgumentNullException.ThrowIfNull(option);
        ArgumentNullException.ThrowIfNull(prefs);
        ArgumentNullException.ThrowIfNull(credStore);

        prefs.SetPreferredStudioChannel(CustomWidgetStudioPreferencesStore.ChannelDirect);
        prefs.SetPreferredAiProviderId(option.ProviderId);
        credStore.UpdateStudioSettings(option.ProviderId, customModel: option.Model);
        DeskBoxAiService.Shared.ClearRouteFallbacks();
    }

    internal static void MergeRestoredDraftImages(
        List<StudioReferenceImageAttachment> targetDraftList,
        IReadOnlyList<StudioReferenceImageAttachment> restoredFromTurn)
    {
        ArgumentNullException.ThrowIfNull(targetDraftList);
        if (restoredFromTurn is null || restoredFromTurn.Count == 0)
        {
            return;
        }

        List<StudioReferenceImageAttachment> addedMeanwhile = [.. targetDraftList];
        int remainingForRestored = Math.Max(
            0,
            StudioReferenceImageAttachment.MaxAttachmentsPerTurn - addedMeanwhile.Count);

        var merged = new List<StudioReferenceImageAttachment>(StudioReferenceImageAttachment.MaxAttachmentsPerTurn);
        foreach (StudioReferenceImageAttachment candidate in restoredFromTurn)
        {
            if (merged.Count >= remainingForRestored)
            {
                break;
            }

            if (candidate is null || ContainsMatchingAttachment(addedMeanwhile, candidate) || ContainsMatchingAttachment(merged, candidate))
            {
                continue;
            }

            merged.Add(candidate);
        }

        foreach (StudioReferenceImageAttachment current in addedMeanwhile)
        {
            if (merged.Count >= StudioReferenceImageAttachment.MaxAttachmentsPerTurn)
            {
                break;
            }

            if (!ContainsMatchingAttachment(merged, current))
            {
                merged.Add(current);
            }
        }

        targetDraftList.Clear();
        targetDraftList.AddRange(merged);
    }

    private static bool ContainsMatchingAttachment(
        IReadOnlyList<StudioReferenceImageAttachment> list,
        StudioReferenceImageAttachment candidate)
    {
        for (int i = 0; i < list.Count; i++)
        {
            StudioReferenceImageAttachment existing = list[i];
            if (string.Equals(existing.Id, candidate.Id, StringComparison.OrdinalIgnoreCase) ||
                (!string.IsNullOrWhiteSpace(existing.FileName) &&
                 string.Equals(existing.FileName, candidate.FileName, StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }
        }

        return false;
    }

    internal static string? ResolveAttachmentFilePath(
        StudioReferenceImageAttachment? attachment,
        string? targetWidgetId,
        CustomWidgetStudioSessionStore sessionStore)
    {
        ArgumentNullException.ThrowIfNull(sessionStore);
        if (attachment is null)
        {
            return null;
        }

        string safeFileName = string.IsNullOrWhiteSpace(attachment.FileName)
            ? string.Empty
            : Path.GetFileName(attachment.FileName.Trim());

        if (!string.IsNullOrWhiteSpace(targetWidgetId) && !string.IsNullOrWhiteSpace(safeFileName))
        {
            string widgetCandidate = Path.Combine(
                sessionStore.GetWidgetDirectory(targetWidgetId),
                StudioReferenceImageAttachment.SubdirectoryName,
                safeFileName);
            if (File.Exists(widgetCandidate))
            {
                return widgetCandidate;
            }
        }

        if (!string.IsNullOrWhiteSpace(attachment.FullFilePath) && File.Exists(attachment.FullFilePath))
        {
            return attachment.FullFilePath;
        }

        if (!string.IsNullOrWhiteSpace(safeFileName))
        {
            string draftCandidate = Path.Combine(
                sessionStore.GetCreateDraftDirectory(),
                StudioReferenceImageAttachment.SubdirectoryName,
                safeFileName);
            if (File.Exists(draftCandidate))
            {
                return draftCandidate;
            }
        }

        return attachment.FullFilePath;
    }

    internal static void MigrateAndRebaseDraftAttachmentsToWidget(
        StudioSessionController session,
        CustomWidgetStudioSessionStore sessionStore,
        string newWidgetId)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(sessionStore);
        if (string.IsNullOrWhiteSpace(newWidgetId))
        {
            return;
        }

        string sourceAttachmentsDir = Path.Combine(
            sessionStore.GetCreateDraftDirectory(),
            StudioReferenceImageAttachment.SubdirectoryName);
        string destAttachmentsDir = Path.Combine(
            sessionStore.GetWidgetDirectory(newWidgetId),
            StudioReferenceImageAttachment.SubdirectoryName);

        if (session.StartDraftImages.Count > 0)
        {
            List<StudioReferenceImageAttachment> migratedStart = StudioImageAttachmentProcessor.MigrateStagingAttachments(
                sourceAttachmentsDir,
                destAttachmentsDir,
                session.StartDraftImages);
            session.StartDraftImages.Clear();
            session.StartDraftImages.AddRange(migratedStart);
        }

        if (session.RefineDraftImages.Count > 0)
        {
            List<StudioReferenceImageAttachment> migratedRefine = StudioImageAttachmentProcessor.MigrateStagingAttachments(
                sourceAttachmentsDir,
                destAttachmentsDir,
                session.RefineDraftImages);
            session.RefineDraftImages.Clear();
            session.RefineDraftImages.AddRange(migratedRefine);
        }

        for (int i = 0; i < session.ChatMessages.Count; i++)
        {
            StudioChatMessage msg = session.ChatMessages[i];
            if (msg.ReferenceImages.Count == 0)
            {
                continue;
            }

            List<StudioReferenceImageAttachment> rebased = StudioImageAttachmentProcessor.MigrateStagingAttachments(
                sourceAttachmentsDir,
                destAttachmentsDir,
                msg.ReferenceImages);
            session.ChatMessages[i] = msg with { ReferenceImages = rebased };
        }
    }

    internal static string BuildChatUserMessageStateKey(
        StudioChatMessage msg,
        string? targetWidgetId,
        string themeCultureSalt)
    {
        ArgumentNullException.ThrowIfNull(msg);
        string imgKey = msg.ReferenceImages.Count == 0
            ? string.Empty
            : string.Join(',', msg.ReferenceImages.Select(static a => $"{a.Id}:{a.FileName}"));
        return $"{msg.Text}|{msg.TargetNodeLabel}|{msg.TargetNodePath}|{msg.IsSuperseded}|{imgKey}|{targetWidgetId}|{themeCultureSalt}";
    }

    internal static byte[]? TryReadImageBytesUnlocked(string? filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            return null;
        }

        try
        {
            using var fs = new FileStream(
                filePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            if (fs.Length <= 0 || fs.Length > 32L * 1024L * 1024L)
            {
                return null;
            }

            byte[] buffer = new byte[(int)fs.Length];
            int offset = 0;
            while (offset < buffer.Length)
            {
                int read = fs.Read(buffer, offset, buffer.Length - offset);
                if (read <= 0)
                {
                    break;
                }
                offset += read;
            }

            return offset == buffer.Length ? buffer : buffer[..offset];
        }
        catch
        {
            return null;
        }
    }

    internal static async Task<BitmapImage?> TryLoadBitmapUnlockedAsync(
        string? filePath,
        int decodePixelWidth = 0)
    {
        byte[]? bytes = await Task.Run(() => TryReadImageBytesUnlocked(filePath)).ConfigureAwait(true);
        if (bytes is null || bytes.Length == 0)
        {
            return null;
        }

        try
        {
            using var stream = new InMemoryRandomAccessStream();
            await stream.WriteAsync(bytes.AsBuffer());
            stream.Seek(0);

            var bitmap = new BitmapImage();
            if (decodePixelWidth > 0)
            {
                bitmap.DecodePixelWidth = decodePixelWidth;
                bitmap.DecodePixelType = DecodePixelType.Logical;
            }

            await bitmap.SetSourceAsync(stream);
            return bitmap;
        }
        catch
        {
            return null;
        }
    }

    internal static Border CreateComposerAttachmentSection(
        CustomWidgetStudioWindow shell,
        bool isPreviewPage,
        Action onAttachmentsMutated,
        out Action refreshSection,
        out Action pulseGuidanceBar)
    {
        LocalizationService loc = shell.Localization;
        StudioSessionController session = shell.Session;

        var stripPanel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8
        };
        var stripScroller = new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            HorizontalScrollMode = ScrollMode.Enabled,
            VerticalScrollMode = ScrollMode.Disabled,
            Visibility = Visibility.Collapsed,
            Content = stripPanel
        };

        var guidanceBannerHost = new Border
        {
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(10, 7, 10, 7),
            BorderThickness = new Thickness(1),
            BorderBrush = StudioUiPrimitives.ThemeBrush(shell, "DividerStrokeColorDefaultBrush"),
            Background = StudioUiPrimitives.ThemeBrush(shell, "SystemFillColorCautionBackgroundBrush"),
            Visibility = Visibility.Collapsed
        };

        var sectionStack = new StackPanel { Spacing = 8 };
        sectionStack.Children.Add(stripScroller);
        sectionStack.Children.Add(guidanceBannerHost);

        var hostBorder = new Border
        {
            Padding = new Thickness(12, 10, 12, 2),
            Visibility = Visibility.Collapsed,
            Child = sectionStack
        };

        Button? primaryGuidanceButton = null;
        string renderedThumbSignature = string.Empty;

        void RefreshInternal()
        {
            List<StudioReferenceImageAttachment> activeList = isPreviewPage
                ? session.RefineDraftImages
                : session.StartDraftImages;

            if (activeList.Count == 0)
            {
                renderedThumbSignature = string.Empty;
                stripPanel.Children.Clear();
                stripScroller.Visibility = Visibility.Collapsed;
                guidanceBannerHost.Child = null;
                guidanceBannerHost.Visibility = Visibility.Collapsed;
                hostBorder.Visibility = Visibility.Collapsed;
                primaryGuidanceButton = null;
                return;
            }

            hostBorder.Visibility = Visibility.Visible;
            stripScroller.Visibility = Visibility.Visible;

            string nextSignature =
                $"{string.Join('|', activeList.Select(static a => $"{a.Id}:{a.FileName}"))}|{session.TargetWidgetId}|{loc.CurrentCultureName}|{StudioUiPrimitives.GetStudioExplicitTheme(shell)}";
            if (!string.Equals(renderedThumbSignature, nextSignature, StringComparison.Ordinal))
            {
                renderedThumbSignature = nextSignature;
                stripPanel.Children.Clear();
                foreach (StudioReferenceImageAttachment attachment in activeList.ToList())
                {
                    stripPanel.Children.Add(CreateComposerThumbnailCard(
                        shell,
                        attachment,
                        onRemove: () =>
                        {
                            if (session.RemoveComposerImage(attachment.Id, isPreviewPage))
                            {
                                onAttachmentsMutated();
                            }
                        }));
                }
            }

            StudioAiChannelKind channel = session.ResolveEffectiveStudioChannel(out string? directProviderId);
            StudioVisionGuidanceEvaluation eval = EvaluateVisionGuidance(
                channel,
                directProviderId,
                activeList.Count,
                CustomWidgetAiGeneratorService.Shared);
            if (!eval.ShouldShowBanner)
            {
                guidanceBannerHost.Child = null;
                guidanceBannerHost.Visibility = Visibility.Collapsed;
                primaryGuidanceButton = null;
                return;
            }

            guidanceBannerHost.BorderBrush = StudioUiPrimitives.ThemeBrush(shell, "DividerStrokeColorDefaultBrush");
            guidanceBannerHost.Background = StudioUiPrimitives.ThemeBrush(shell, "SystemFillColorCautionBackgroundBrush");
            guidanceBannerHost.Child = BuildNonVisionGuidanceContent(shell, eval, RefreshInternal, out primaryGuidanceButton);
            guidanceBannerHost.Visibility = Visibility.Visible;
        }

        void PulseInternal()
        {
            RefreshInternal();
            if (guidanceBannerHost.Visibility != Visibility.Visible)
            {
                return;
            }

            guidanceBannerHost.BorderBrush = StudioUiPrimitives.ThemeBrush(shell, "SystemFillColorCautionBrush");
            guidanceBannerHost.StartBringIntoView();
            primaryGuidanceButton?.Focus(FocusState.Programmatic);
        }

        refreshSection = RefreshInternal;
        pulseGuidanceBar = PulseInternal;
        return hostBorder;
    }

    private static UIElement BuildNonVisionGuidanceContent(
        CustomWidgetStudioWindow shell,
        StudioVisionGuidanceEvaluation eval,
        Action refreshComposerSection,
        out Button? primaryActionBtn)
    {
        LocalizationService loc = shell.Localization;
        primaryActionBtn = null;

        var outerStack = new StackPanel { Spacing = 6 };
        var messageRow = new Grid { ColumnSpacing = 8 };
        messageRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        messageRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        messageRow.Children.Add(new FontIcon
        {
            Glyph = "\uE7BA",
            FontSize = 13,
            Foreground = StudioUiPrimitives.ThemeBrush(shell, "SystemFillColorCautionBrush"),
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 2, 0, 0)
        });

        var msgText = new TextBlock
        {
            Text = loc.Format("CustomWidget.Workshop.Image.NonVisionBanner", eval.ActiveModel),
            FontSize = 12,
            LineHeight = 17,
            TextWrapping = TextWrapping.Wrap,
            Foreground = StudioUiPrimitives.ThemeBrush(shell, "TextFillColorPrimaryBrush")
        };
        Grid.SetColumn(msgText, 1);
        messageRow.Children.Add(msgText);
        outerStack.Children.Add(messageRow);

        var actionsWrap = new CustomWidgetWrapPanel
        {
            HorizontalSpacing = 6,
            VerticalSpacing = 6,
            Margin = new Thickness(21, 0, 0, 0)
        };

        if (eval.VisionOptions.Count > 0)
        {
            var switchBtn = new Button
            {
                Height = 26,
                Padding = new Thickness(10, 0, 10, 0),
                CornerRadius = new CornerRadius(5),
                FontSize = 11.5,
                Style = StudioUiPrimitives.AccentButtonStyle(),
                Content = StudioUiPrimitives.CreateSmallIconLabel(
                    "\uE8B9",
                    loc.T("CustomWidget.Workshop.Image.SwitchVisionModel"))
            };
            AutomationProperties.SetName(switchBtn, loc.T("CustomWidget.Workshop.Image.SwitchVisionModel"));

            if (eval.VisionOptions.Count == 1)
            {
                AiVisionCapableModelOption singleOpt = eval.VisionOptions[0];
                ToolTipService.SetToolTip(switchBtn, $"{singleOpt.ProviderDisplayName} · {singleOpt.Model}");
                switchBtn.Click += (_, _) =>
                {
                    ApplyVisionCapableModelSwitch(singleOpt, shell.Preferences, CustomWidgetAiCredentialStore.Shared);
                    shell.ChannelOnboarding.NotifyChannelSelectorsRefresh();
                    refreshComposerSection();
                };
            }
            else
            {
                var flyout = new MenuFlyout { Placement = FlyoutPlacementMode.BottomEdgeAlignedLeft };
                foreach (AiVisionCapableModelOption opt in eval.VisionOptions)
                {
                    AiVisionCapableModelOption captured = opt;
                    var item = new MenuFlyoutItem
                    {
                        Text = $"{captured.ProviderDisplayName} · {captured.Model}",
                        Icon = new FontIcon { Glyph = "\uE8B9" }
                    };
                    item.Click += (_, _) =>
                    {
                        ApplyVisionCapableModelSwitch(captured, shell.Preferences, CustomWidgetAiCredentialStore.Shared);
                        shell.ChannelOnboarding.NotifyChannelSelectorsRefresh();
                        refreshComposerSection();
                    };
                    flyout.Items.Add(item);
                }
                switchBtn.Flyout = flyout;
            }

            primaryActionBtn = switchBtn;
            actionsWrap.Children.Add(switchBtn);
        }

        var enableCurrentBtn = new Button
        {
            Height = 26,
            Padding = new Thickness(10, 0, 10, 0),
            CornerRadius = new CornerRadius(5),
            FontSize = 11.5,
            Style = primaryActionBtn is null ? StudioUiPrimitives.AccentButtonStyle() : null,
            Content = loc.T("CustomWidget.Workshop.Image.EnableVisionForCurrent")
        };
        AutomationProperties.SetName(enableCurrentBtn, loc.T("CustomWidget.Workshop.Image.EnableVisionForCurrent"));
        ToolTipService.SetToolTip(enableCurrentBtn, loc.T("CustomWidget.AiConfig.VisionSupportDesc"));
        enableCurrentBtn.Click += (_, _) =>
        {
            CustomWidgetAiGeneratorService.Shared.SetModelVisionSupportOverride(
                eval.ActiveProviderId,
                eval.ActiveModel,
                supported: true);
            shell.ChannelOnboarding.NotifyChannelSelectorsRefresh();
            refreshComposerSection();
        };
        primaryActionBtn ??= enableCurrentBtn;
        actionsWrap.Children.Add(enableCurrentBtn);

        var openSettingsBtn = new Button
        {
            Height = 26,
            Padding = new Thickness(9, 0, 9, 0),
            CornerRadius = new CornerRadius(5),
            FontSize = 11.5,
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            BorderThickness = new Thickness(1),
            BorderBrush = StudioUiPrimitives.ThemeBrush(shell, "DividerStrokeColorDefaultBrush"),
            Content = StudioUiPrimitives.CreateSmallIconLabel("\uE713", loc.T("CustomWidget.Workshop.Image.OpenAiSettings"))
        };
        AutomationProperties.SetName(openSettingsBtn, loc.T("CustomWidget.Workshop.Image.OpenAiSettings"));
        openSettingsBtn.Click += (_, _) => _ = StudioUiPrimitives.SafeInvokeAsync(
            shell,
            "NonVisionBannerOpenSettings",
            () => shell.ChannelOnboarding.ShowAiConfigDialogInStudioAsync(
                eval.ActiveProviderId,
                () =>
                {
                    shell.ChannelOnboarding.NotifyChannelSelectorsRefresh();
                    refreshComposerSection();
                }));
        actionsWrap.Children.Add(openSettingsBtn);

        outerStack.Children.Add(actionsWrap);
        return outerStack;
    }

    private static UIElement CreateComposerThumbnailCard(
        CustomWidgetStudioWindow shell,
        StudioReferenceImageAttachment attachment,
        Action onRemove)
    {
        LocalizationService loc = shell.Localization;
        string title = FormatAttachmentDisplayTitle(loc, attachment);
        string meta = FormatAttachmentMetaLine(loc, attachment);
        string tipText = $"{title}\n{meta}";

        var thumbImage = new Image
        {
            Width = 52,
            Height = 52,
            Stretch = Stretch.UniformToFill,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        var placeholderIcon = new FontIcon
        {
            Glyph = "\uEB9F",
            FontSize = 16,
            Foreground = StudioUiPrimitives.ThemeBrush(shell, "TextFillColorTertiaryBrush"),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };

        var imageGrid = new Grid { Width = 52, Height = 52 };
        imageGrid.Children.Add(placeholderIcon);
        imageGrid.Children.Add(thumbImage);

        var previewBtn = new Button
        {
            Width = 52,
            Height = 52,
            MinWidth = 0,
            MinHeight = 0,
            Padding = new Thickness(0),
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1),
            BorderBrush = StudioUiPrimitives.ThemeBrush(shell, "CardStrokeColorDefaultBrush"),
            Background = StudioUiPrimitives.ThemeBrush(shell, "SubtleFillColorSecondaryBrush"),
            Content = new Border
            {
                Width = 50,
                Height = 50,
                CornerRadius = new CornerRadius(7),
                Child = imageGrid
            }
        };
        ToolTipService.SetToolTip(previewBtn, tipText);
        AutomationProperties.SetName(previewBtn, title);
        previewBtn.PointerEntered += (_, _) =>
            previewBtn.BorderBrush = StudioUiPrimitives.ThemeBrush(shell, "AccentFillColorDefaultBrush");
        previewBtn.PointerExited += (_, _) =>
            previewBtn.BorderBrush = StudioUiPrimitives.ThemeBrush(shell, "CardStrokeColorDefaultBrush");
        previewBtn.Click += (_, _) => _ = StudioUiPrimitives.SafeInvokeAsync(
            shell,
            "PreviewComposerAttachment",
            () => ShowImagePreviewDialogAsync(shell, attachment));

        var removeBtn = new Button
        {
            Width = 18,
            Height = 18,
            MinWidth = 0,
            MinHeight = 0,
            Padding = new Thickness(0),
            CornerRadius = new CornerRadius(9),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, -4, -4, 0),
            Background = new SolidColorBrush(Windows.UI.Color.FromArgb(208, 28, 28, 30)),
            BorderThickness = new Thickness(1),
            BorderBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(90, 255, 255, 255)),
            Content = new FontIcon
            {
                Glyph = "\uE711",
                FontSize = 8.5,
                Foreground = new SolidColorBrush(Microsoft.UI.Colors.White)
            }
        };
        string removeTip = loc.T("CustomWidget.Workshop.Image.RemoveTooltip");
        ToolTipService.SetToolTip(removeBtn, removeTip);
        AutomationProperties.SetName(removeBtn, removeTip);
        removeBtn.Click += (_, _) => onRemove();

        var wrapper = new Grid
        {
            Width = 56,
            Height = 56,
            Padding = new Thickness(0, 4, 4, 0)
        };
        wrapper.Children.Add(previewBtn);
        wrapper.Children.Add(removeBtn);

        _ = HydrateThumbnailImageAsync(shell, attachment, thumbImage, placeholderIcon, decodeWidth: 104);
        return wrapper;
    }

    internal static UIElement CreateChatBubbleThumbnailsRow(
        CustomWidgetStudioWindow shell,
        IReadOnlyList<StudioReferenceImageAttachment> attachments)
    {
        var wrap = new CustomWidgetWrapPanel
        {
            HorizontalSpacing = 6,
            VerticalSpacing = 6,
            Margin = new Thickness(0, 1, 0, 2)
        };
        LocalizationService loc = shell.Localization;

        foreach (StudioReferenceImageAttachment attachment in attachments)
        {
            StudioReferenceImageAttachment captured = attachment;
            string title = FormatAttachmentDisplayTitle(loc, captured);
            string meta = FormatAttachmentMetaLine(loc, captured);

            var img = new Image
            {
                Width = 44,
                Height = 44,
                Stretch = Stretch.UniformToFill,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            var fallbackIcon = new FontIcon
            {
                Glyph = "\uEB9F",
                FontSize = 14,
                Foreground = StudioUiPrimitives.ThemeBrush(shell, "TextFillColorTertiaryBrush"),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };

            var cell = new Grid { Width = 44, Height = 44 };
            cell.Children.Add(fallbackIcon);
            cell.Children.Add(img);

            var btn = new Button
            {
                Width = 44,
                Height = 44,
                MinWidth = 0,
                MinHeight = 0,
                Padding = new Thickness(0),
                CornerRadius = new CornerRadius(6),
                BorderThickness = new Thickness(1),
                BorderBrush = StudioUiPrimitives.ThemeBrush(shell, "DividerStrokeColorDefaultBrush"),
                Background = StudioUiPrimitives.ThemeBrush(shell, "SubtleFillColorSecondaryBrush"),
                Content = new Border
                {
                    Width = 42,
                    Height = 42,
                    CornerRadius = new CornerRadius(5),
                    Child = cell
                }
            };
            ToolTipService.SetToolTip(btn, $"{title}\n{meta}");
            AutomationProperties.SetName(btn, title);
            btn.Click += (_, _) => _ = StudioUiPrimitives.SafeInvokeAsync(
                shell,
                "PreviewChatBubbleAttachment",
                () => ShowImagePreviewDialogAsync(shell, captured));

            _ = HydrateThumbnailImageAsync(shell, captured, img, fallbackIcon, decodeWidth: 88);
            wrap.Children.Add(btn);
        }

        return wrap;
    }

    private static async Task HydrateThumbnailImageAsync(
        CustomWidgetStudioWindow shell,
        StudioReferenceImageAttachment attachment,
        Image targetImage,
        UIElement fallbackPlaceholder,
        int decodeWidth)
    {
        string? resolvedPath = ResolveAttachmentFilePath(
            attachment,
            shell.Session.TargetWidgetId,
            shell.SessionStore);
        BitmapImage? bmp = await TryLoadBitmapUnlockedAsync(resolvedPath, decodeWidth);
        if (bmp is not null && !shell.IsClosed)
        {
            targetImage.Source = bmp;
            fallbackPlaceholder.Visibility = Visibility.Collapsed;
        }
    }

    internal static async Task ShowImagePreviewDialogAsync(
        CustomWidgetStudioWindow shell,
        StudioReferenceImageAttachment attachment)
    {
        if (shell.IsDialogOpen || shell.IsClosed || shell.ShellRootGrid.XamlRoot is null)
        {
            return;
        }

        shell.IsDialogOpen = true;
        try
        {
            LocalizationService loc = shell.Localization;
            ElementTheme theme = StudioUiPrimitives.GetStudioExplicitTheme(shell);
            string? resolvedPath = ResolveAttachmentFilePath(
                attachment,
                shell.Session.TargetWidgetId,
                shell.SessionStore);
            BitmapImage? fullBitmap = await TryLoadBitmapUnlockedAsync(resolvedPath, decodePixelWidth: 0);

            var rootStack = new StackPanel
            {
                Spacing = 10,
                MinWidth = 360,
                MaxWidth = 760
            };

            var imageWell = new Border
            {
                CornerRadius = new CornerRadius(8),
                BorderThickness = new Thickness(1),
                BorderBrush = StudioUiPrimitives.ThemeBrush(shell, "CardStrokeColorDefaultBrush"),
                Background = StudioUiPrimitives.ThemeBrush(shell, "SubtleFillColorSecondaryBrush"),
                Padding = new Thickness(8),
                MaxHeight = 520,
                HorizontalAlignment = HorizontalAlignment.Stretch
            };

            if (fullBitmap is not null)
            {
                imageWell.Child = new Image
                {
                    Source = fullBitmap,
                    Stretch = Stretch.Uniform,
                    MaxHeight = 500,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                };
            }
            else
            {
                imageWell.Child = new FontIcon
                {
                    Glyph = "\uEB9F",
                    FontSize = 36,
                    Margin = new Thickness(0, 48, 0, 48),
                    Foreground = StudioUiPrimitives.ThemeBrush(shell, "TextFillColorTertiaryBrush"),
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                };
            }

            rootStack.Children.Add(imageWell);

            string metaText = FormatAttachmentMetaLine(loc, attachment);
            if (!string.IsNullOrWhiteSpace(attachment.MimeType))
            {
                metaText = $"{metaText} · {attachment.MimeType}";
            }

            rootStack.Children.Add(new TextBlock
            {
                Text = metaText,
                FontSize = 12,
                Foreground = StudioUiPrimitives.ThemeBrush(shell, "TextFillColorSecondaryBrush"),
                HorizontalAlignment = HorizontalAlignment.Center
            });

            var dialog = new ContentDialog
            {
                XamlRoot = shell.ShellRootGrid.XamlRoot,
                RequestedTheme = theme,
                FlowDirection = CustomWidgetLocaleCatalog.IsRightToLeftCulture(loc.CurrentCultureName)
                    ? FlowDirection.RightToLeft
                    : FlowDirection.LeftToRight,
                Title = FormatAttachmentDisplayTitle(loc, attachment),
                Content = rootStack,
                CloseButtonText = loc.T("Common.Close"),
                DefaultButton = ContentDialogButton.Close
            };
            if (Application.Current?.Resources is { } res &&
                res.TryGetValue("DefaultContentDialogStyle", out object? dStyle) &&
                dStyle is Style dialogStyle)
            {
                dialog.Style = dialogStyle;
            }

            await dialog.ShowAsync();
        }
        finally
        {
            shell.IsDialogOpen = false;
        }
    }

    internal static async Task<NonVisionSendDecision> PromptNonVisionSendDecisionAsync(
        CustomWidgetStudioWindow shell,
        StudioVisionGuidanceEvaluation eval)
    {
        if (shell.IsDialogOpen || shell.IsClosed || shell.ShellRootGrid.XamlRoot is null)
        {
            return NonVisionSendDecision.Cancel;
        }

        shell.IsDialogOpen = true;
        try
        {
            LocalizationService loc = shell.Localization;
            ElementTheme theme = StudioUiPrimitives.GetStudioExplicitTheme(shell);
            bool hasVisionOption = eval.VisionOptions.Count > 0;
            AiVisionCapableModelOption? primaryVisionOpt = hasVisionOption ? eval.VisionOptions[0] : null;

            var bodyText = new TextBlock
            {
                Text = loc.Format("CustomWidget.Workshop.Image.NonVisionDialogBody", eval.ActiveModel),
                TextWrapping = TextWrapping.Wrap,
                MaxWidth = 440,
                FontSize = 13,
                LineHeight = 20
            };

            var dialog = new ContentDialog
            {
                XamlRoot = shell.ShellRootGrid.XamlRoot,
                RequestedTheme = theme,
                FlowDirection = CustomWidgetLocaleCatalog.IsRightToLeftCulture(loc.CurrentCultureName)
                    ? FlowDirection.RightToLeft
                    : FlowDirection.LeftToRight,
                Title = loc.T("CustomWidget.Workshop.Image.NonVisionDialogTitle"),
                Content = bodyText,
                PrimaryButtonText = primaryVisionOpt is not null
                    ? loc.Format(
                        "CustomWidget.Workshop.Image.SwitchToModelAction",
                        $"{primaryVisionOpt.ProviderDisplayName} · {primaryVisionOpt.Model}")
                    : loc.T("CustomWidget.Workshop.Image.EnableVisionForCurrent"),
                SecondaryButtonText = primaryVisionOpt is not null
                    ? loc.T("CustomWidget.Workshop.Image.EnableVisionForCurrent")
                    : loc.T("CustomWidget.Workshop.Image.OpenAiSettings"),
                CloseButtonText = loc.T("Common.Cancel"),
                DefaultButton = ContentDialogButton.Primary
            };
            if (Application.Current?.Resources is { } res &&
                res.TryGetValue("DefaultContentDialogStyle", out object? dStyle) &&
                dStyle is Style dialogStyle)
            {
                dialog.Style = dialogStyle;
            }

            var structure = new CheckBox
            {
                Content = new TextBlock { Text = loc.T("CustomWidget.Workshop.Image.StructureOnly"),
                    TextWrapping = TextWrapping.Wrap, MaxWidth = 400 }
            };
            dialog.Content = new StackPanel { Spacing = 10, Children = { bodyText, structure } };
            string primary = dialog.PrimaryButtonText;
            string secondary = dialog.SecondaryButtonText;
            structure.Click += (_,_) =>
            {
                dialog.PrimaryButtonText = structure.IsChecked == true ? loc.T("CustomWidget.Workshop.Image.SendStructure") : primary;
                dialog.SecondaryButtonText = structure.IsChecked == true ? string.Empty : secondary;
            };
            ContentDialogResult choice = await dialog.ShowAsync();
            if (choice == ContentDialogResult.Primary)
            {
                if (structure.IsChecked == true) return NonVisionSendDecision.StructureOnly;
                if (primaryVisionOpt is not null)
                {
                    ApplyVisionCapableModelSwitch(primaryVisionOpt, shell.Preferences, CustomWidgetAiCredentialStore.Shared);
                }
                else
                {
                    CustomWidgetAiGeneratorService.Shared.SetModelVisionSupportOverride(
                        eval.ActiveProviderId,
                        eval.ActiveModel,
                        supported: true);
                }

                shell.ChannelOnboarding.NotifyChannelSelectorsRefresh();
                shell.ComposerBuilder.RefreshActiveComposerImagesChrome();
                return NonVisionSendDecision.Proceed;
            }

            if (choice == ContentDialogResult.Secondary)
            {
                if (primaryVisionOpt is not null)
                {
                    CustomWidgetAiGeneratorService.Shared.SetModelVisionSupportOverride(
                        eval.ActiveProviderId,
                        eval.ActiveModel,
                        supported: true);
                    shell.ChannelOnboarding.NotifyChannelSelectorsRefresh();
                    shell.ComposerBuilder.RefreshActiveComposerImagesChrome();
                    return NonVisionSendDecision.Proceed;
                }

                return NonVisionSendDecision.OpenAiSettings;
            }

            return NonVisionSendDecision.Cancel;
        }
        finally
        {
            shell.IsDialogOpen = false;
        }
    }

    internal static async Task IngestFromClipboardToComposerAsync(
        CustomWidgetStudioWindow shell,
        bool isPreviewPage,
        Action onMutated)
    {
        StudioSessionController session = shell.Session;
        LocalizationService loc = shell.Localization;
        List<StudioReferenceImageAttachment> activeList = isPreviewPage
            ? session.RefineDraftImages
            : session.StartDraftImages;

        int remaining = StudioReferenceImageAttachment.MaxAttachmentsPerTurn - activeList.Count;
        if (remaining <= 0)
        {
            shell.ShowPageMessage(
                InfoBarSeverity.Informational,
                string.Empty,
                loc.Format("CustomWidget.Workshop.Image.LimitReached", StudioReferenceImageAttachment.MaxAttachmentsPerTurn),
                null);
            return;
        }

        string stagingDir = session.GetActiveAttachmentStagingDirectory();
        IReadOnlyList<StudioImageIngestResult> results =
            await StudioImageAttachmentProcessor.IngestFromClipboardAsync(stagingDir, remaining);
        ApplyIngestResults(shell, isPreviewPage, results, hitSlotLimit: false, onMutated);
    }

    internal static async Task PickAndIngestFilesAsync(
        CustomWidgetStudioWindow shell,
        bool isPreviewPage,
        Action onMutated)
    {
        if (shell.IsClosed || shell.IsDialogOpen || shell.WindowHandle == IntPtr.Zero)
        {
            return;
        }

        if (NativeFileOpenDialog.TryActivateActiveFileDialog())
        {
            return;
        }

        StudioSessionController session = shell.Session;
        LocalizationService loc = shell.Localization;
        List<StudioReferenceImageAttachment> activeList = isPreviewPage
            ? session.RefineDraftImages
            : session.StartDraftImages;

        int remaining = StudioReferenceImageAttachment.MaxAttachmentsPerTurn - activeList.Count;
        if (remaining <= 0)
        {
            shell.ShowPageMessage(
                InfoBarSeverity.Informational,
                string.Empty,
                loc.Format("CustomWidget.Workshop.Image.LimitReached", StudioReferenceImageAttachment.MaxAttachmentsPerTurn),
                null);
            return;
        }

        if (shell.IsDialogOpen || shell.WindowHandle == IntPtr.Zero)
        {
            return;
        }

        IReadOnlyList<string> pickedPaths;
        shell.IsDialogOpen = true;
        try
        {
            if (remaining > 1)
            {
                pickedPaths = await FileOpenPickerService.PickMultipleFilesAsync(
                    shell.WindowHandle,
                    SupportedPickerFileExtensions,
                    Microsoft.Windows.Storage.Pickers.PickerLocationId.PicturesLibrary);
            }
            else
            {
                string? single = await FileOpenPickerService.PickSingleFileAsync(
                    shell.WindowHandle,
                    SupportedPickerFileExtensions,
                    Microsoft.Windows.Storage.Pickers.PickerLocationId.PicturesLibrary);
                pickedPaths = !string.IsNullOrWhiteSpace(single) ? [single] : [];
            }
        }
        finally
        {
            shell.IsDialogOpen = false;
        }

        if (pickedPaths.Count == 0 || shell.IsClosed)
        {
            return;
        }

        await IngestFilePathsToComposerAsync(shell, isPreviewPage, pickedPaths, onMutated);
    }

    internal static async Task IngestFilePathsToComposerAsync(
        CustomWidgetStudioWindow shell,
        bool isPreviewPage,
        IReadOnlyList<string> filePaths,
        Action onMutated)
    {
        if (filePaths.Count == 0 || shell.IsClosed)
        {
            return;
        }

        StudioSessionController session = shell.Session;
        LocalizationService loc = shell.Localization;
        List<StudioReferenceImageAttachment> activeList = isPreviewPage
            ? session.RefineDraftImages
            : session.StartDraftImages;

        int remaining = StudioReferenceImageAttachment.MaxAttachmentsPerTurn - activeList.Count;
        if (remaining <= 0)
        {
            shell.ShowPageMessage(
                InfoBarSeverity.Informational,
                string.Empty,
                loc.Format("CustomWidget.Workshop.Image.LimitReached", StudioReferenceImageAttachment.MaxAttachmentsPerTurn),
                null);
            return;
        }

        string stagingDir = session.GetActiveAttachmentStagingDirectory();
        bool hitLimit = filePaths.Count > remaining;
        var results = new List<StudioImageIngestResult>(Math.Min(filePaths.Count, remaining));
        foreach (string path in filePaths)
        {
            if (!StudioImageAttachmentProcessor.IsSupportedImageFilePath(path))
            {
                continue;
            }

            if (results.Count >= remaining)
            {
                hitLimit = true;
                break;
            }

            results.Add(await StudioImageAttachmentProcessor.IngestFromFileAsync(path, stagingDir));
        }

        ApplyIngestResults(shell, isPreviewPage, results, hitLimit, onMutated);
    }

    private static void ApplyIngestResults(
        CustomWidgetStudioWindow shell,
        bool isPreviewPage,
        IReadOnlyList<StudioImageIngestResult> results,
        bool hitSlotLimit,
        Action onMutated)
    {
        if (shell.IsClosed)
        {
            return;
        }

        StudioSessionController session = shell.Session;
        LocalizationService loc = shell.Localization;
        bool addedAny = false;
        bool overflowed = hitSlotLimit;
        string? firstError = null;

        foreach (StudioImageIngestResult res in results)
        {
            if (res.Success && res.Attachment is not null)
            {
                if (session.TryAddComposerImage(res.Attachment, isPreviewPage, out _))
                {
                    addedAny = true;
                }
                else
                {
                    overflowed = true;
                }
            }
            else if (firstError is null && !string.IsNullOrWhiteSpace(res.ErrorMessage))
            {
                firstError = res.ErrorMessage;
            }
        }

        if (addedAny)
        {
            onMutated();
        }

        if (overflowed)
        {
            shell.ShowPageMessage(
                InfoBarSeverity.Informational,
                string.Empty,
                loc.Format("CustomWidget.Workshop.Image.LimitReached", StudioReferenceImageAttachment.MaxAttachmentsPerTurn),
                null);
        }
        else if (!addedAny && !string.IsNullOrWhiteSpace(firstError))
        {
            shell.ShowPageMessage(
                InfoBarSeverity.Warning,
                string.Empty,
                loc.Format("CustomWidget.Workshop.Image.IngestFailed", firstError),
                null);
        }
    }

    internal static void AttachComposerDragAndDrop(
        CustomWidgetStudioWindow shell,
        Border card,
        Func<bool> isBoxFocused,
        bool isPreviewPage,
        Action onMutated)
    {
        card.AllowDrop = true;
        bool isImageDragHighlighted = false;
        bool? cachedDragHasImage = null;

        void ApplyDragHighlight(bool active)
        {
            if (isImageDragHighlighted == active)
            {
                return;
            }

            isImageDragHighlighted = active;
            if (active)
            {
                card.BorderBrush = StudioUiPrimitives.ThemeBrush(shell, "AccentFillColorDefaultBrush");
            }
            else
            {
                card.BorderBrush = StudioUiPrimitives.ThemeBrush(
                    shell,
                    isBoxFocused() ? "AccentFillColorDefaultBrush" : "CardStrokeColorDefaultBrush");
            }
        }

        int dragEpoch = 0;
        Task<bool>? pendingImageProbeTask = null;

        card.DragEnter += (_, _) =>
        {
            dragEpoch++;
            pendingImageProbeTask = null;
            cachedDragHasImage = null;
        };
        card.DragLeave += (_, _) =>
        {
            dragEpoch++;
            pendingImageProbeTask = null;
            cachedDragHasImage = null;
            ApplyDragHighlight(false);
        };

        card.DragOver += async (_, e) =>
        {
            if (shell.IsDialogOpen || shell.IsClosed || shell.Session.IsI18nQueueRunning)
            {
                ApplyDragHighlight(false);
                return;
            }

            DataPackageView dataView = e.DataView;
            if (dataView is null)
            {
                ApplyDragHighlight(false);
                return;
            }

            bool knownSyncImage = dataView.Contains(StandardDataFormats.Bitmap) ||
                DeskBoxDragData.GetInternalDroppedFiles(dataView)
                    .Any(static f => StudioImageAttachmentProcessor.IsSupportedImageFilePath(f.Path));
            if (knownSyncImage || cachedDragHasImage == true)
            {
                AcceptImageDragOver(shell, e, ApplyDragHighlight);
                return;
            }

            if (cachedDragHasImage == false || !dataView.Contains(StandardDataFormats.StorageItems))
            {
                ApplyDragHighlight(false);
                return;
            }

            int capturedEpoch = dragEpoch;
            DragOperationDeferral deferral = e.GetDeferral();
            try
            {
                Task<bool> probeTask = pendingImageProbeTask ??= ProbeHasSupportedImageAsync(dataView);
                bool hasSupportedImage = await probeTask;
                if (capturedEpoch != dragEpoch || shell.IsClosed)
                {
                    return;
                }

                cachedDragHasImage = hasSupportedImage;
                if (hasSupportedImage)
                {
                    AcceptImageDragOver(shell, e, ApplyDragHighlight);
                }
                else
                {
                    ApplyDragHighlight(false);
                }
            }
            catch
            {
                if (capturedEpoch == dragEpoch)
                {
                    cachedDragHasImage = false;
                    ApplyDragHighlight(false);
                }
            }
            finally
            {
                if (capturedEpoch == dragEpoch)
                {
                    pendingImageProbeTask = null;
                }
                deferral.Complete();
            }
        };

        card.Drop += async (_, e) =>
        {
            dragEpoch++;
            pendingImageProbeTask = null;
            cachedDragHasImage = null;
            ApplyDragHighlight(false);
            if (shell.IsDialogOpen || shell.IsClosed || shell.Session.IsI18nQueueRunning || !DeskBoxDragData.HasDroppedFiles(e.DataView))
            {
                return;
            }

            bool knownNonImageInternal = DeskBoxDragData.IsInternalFileDrag(e.DataView) &&
                !DeskBoxDragData.GetInternalDroppedFiles(e.DataView)
                    .Any(static f => StudioImageAttachmentProcessor.IsSupportedImageFilePath(f.Path));
            if (knownNonImageInternal)
            {
                return;
            }

            e.Handled = true;
            DataPackageOperation allowedOps = e.AllowedOperations;
            DragOperationDeferral deferral = e.GetDeferral();
            try
            {
                using DroppedFileBatch batch = await DeskBoxDragData.TryGetDroppedFilesAsync(e.DataView);
                string[] imagePaths = batch.Files
                    .Select(static f => f.Path)
                    .Where(StudioImageAttachmentProcessor.IsSupportedImageFilePath)
                    .ToArray();
                if (imagePaths.Length == 0)
                {
                    e.AcceptedOperation = DataPackageOperation.None;
                    return;
                }

                e.AcceptedOperation = DeskBoxDragData.GetFileAssociationDropCompletionOperation(
                    e.DataView,
                    allowedOps,
                    "studio-composer-image");
                await IngestFilePathsToComposerAsync(shell, isPreviewPage, imagePaths, onMutated);
            }
            catch (Exception ex)
            {
                e.AcceptedOperation = DataPackageOperation.None;
                shell.HostBridge.Log($"[CustomWidgetStudio] Composer image drop failed: {ex.Message}");
            }
            finally
            {
                deferral.Complete();
            }
        };
    }

    private static async Task<bool> ProbeHasSupportedImageAsync(DataPackageView dataView)
    {
        IReadOnlyList<IStorageItem> items = await dataView.GetStorageItemsAsync();
        return items.Any(static item =>
            StudioImageAttachmentProcessor.IsSupportedImageFilePath(item.Name) ||
            (!string.IsNullOrWhiteSpace(item.Path) && StudioImageAttachmentProcessor.IsSupportedImageFilePath(item.Path)));
    }

    private static void AcceptImageDragOver(
        CustomWidgetStudioWindow shell,
        DragEventArgs e,
        Action<bool> applyDragHighlight)
    {
        e.Handled = true;
        e.AcceptedOperation = DataPackageOperation.Copy;
        if (e.DragUIOverride is not null)
        {
            e.DragUIOverride.IsCaptionVisible = true;
            e.DragUIOverride.Caption = shell.Localization.T("CustomWidget.Workshop.Image.DragDropCaption");
        }
        applyDragHighlight(true);
    }
}
