using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using DeskBox.Contracts;
using DeskBox.Controls.WidgetContents;
using DeskBox.FileSafety;
using DeskBox.Helpers;
using DeskBox.Models;
using DeskBox.Platform;
using DeskBox.Services;
using DeskBox.Services.Studio;
using DeskBox.ViewModels;
using DeskBox.Views;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Input;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage.Streams;
using Windows.System;
using Windows.UI.Core;
using ToolkitControls = CommunityToolkit.WinUI.Controls;

namespace DeskBox.Controls.Studio;

internal sealed class StudioComposerCardBuilder
{
    private readonly CustomWidgetStudioWindow _shell;
    private LocalizationService _loc => _shell.Localization;
    private IStudioHostBridge _hostBridge => _shell.HostBridge;
    private CustomWidgetStudioPreferencesStore _prefs => _shell.Preferences;
    private CustomWidgetStudioSessionStore _sessionStore => _shell.SessionStore;
    private StudioSessionController _session => _shell.Session;

    internal StudioComposerCardBuilder(CustomWidgetStudioWindow shell)
    {
        _shell = shell;
    }

    private readonly List<Action> _refreshActiveComposerImagesCallbacks = [];
    private readonly List<Action> _pulseActiveComposerVisionGuidanceCallbacks = [];
    private TextBox? _startIdeaTextBox;
    private Button? _activeImagePickerButton;
    private Button? _activeComposerSubmitButton;
    private readonly List<Action> _refreshComposerAsyncStatusCallbacks = [];
    private readonly List<Action> _refreshSendModeCallbacks = [];

    internal TextBox? StartIdeaTextBox { get => _startIdeaTextBox; set => _startIdeaTextBox = value; }
    internal Button? ActiveImagePickerButton { get => _activeImagePickerButton; set => _activeImagePickerButton = value; }
    internal Button? ActiveComposerSubmitButton { get => _activeComposerSubmitButton; set => _activeComposerSubmitButton = value; }

    private static void InvokeLifecycleCallbacks(List<Action> callbacks)
    {
        foreach (Action cb in callbacks.ToArray())
        {
            cb();
        }
    }

    internal void RefreshActiveComposerImagesChrome() =>
        InvokeLifecycleCallbacks(_refreshActiveComposerImagesCallbacks);

    internal void PulseActiveComposerVisionGuidance() =>
        InvokeLifecycleCallbacks(_pulseActiveComposerVisionGuidanceCallbacks);

    internal void RefreshComposerAsyncStatus() =>
        InvokeLifecycleCallbacks(_refreshComposerAsyncStatusCallbacks);

    internal void RefreshSendModeButtons() =>
        InvokeLifecycleCallbacks(_refreshSendModeCallbacks);

    internal void ClearPageLifecycleCallbacks()
    {
        _refreshActiveComposerImagesCallbacks.Clear();
        _pulseActiveComposerVisionGuidanceCallbacks.Clear();
        _refreshComposerAsyncStatusCallbacks.Clear();
        _refreshSendModeCallbacks.Clear();
    }

    private static void BindLifecycleCallback(FrameworkElement element, List<Action> list, Action callback)
    {
        if (!list.Contains(callback))
        {
            list.Add(callback);
        }
        element.Loaded += (_, _) =>
        {
            if (!list.Contains(callback))
            {
                list.Add(callback);
            }
        };
        element.Unloaded += (_, _) => list.Remove(callback);
    }

    internal Border CreateComposerCard(
        string initialText,
        string placeholderText,
        string automationName,
        double minTextHeight,
        double maxTextHeight,
        bool compactToolbar,
        Action<string>? onTextEdited,
        out TextBox textBox)
    {
        var card = new Border
        {
            CornerRadius = new CornerRadius(14),
            BorderThickness = new Thickness(1),
            BorderBrush = StudioUiPrimitives.ThemeBrush(_shell, "CardStrokeColorDefaultBrush"),
            Background = StudioUiPrimitives.ThemeBrush(_shell, "CardBackgroundFillColorDefaultBrush"),
            HorizontalAlignment = HorizontalAlignment.Stretch
        };

        bool isPreviewPage = compactToolbar;
        List<StudioReferenceImageAttachment> GetComposerImages() =>
            isPreviewPage ? _session.RefineDraftImages : _session.StartDraftImages;

        var root = new Grid();
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        Action? notifyComposerImagesMutated = null;
        Border attachmentSectionHost = StudioReferenceImageStripBuilder.CreateComposerAttachmentSection(
            _shell,
            isPreviewPage,
            onAttachmentsMutated: () => notifyComposerImagesMutated?.Invoke(),
            out Action refreshAttachmentSection,
            out Action pulseGuidanceBar);
        root.Children.Add(attachmentSectionHost);

        var box = new TextBox
        {
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            MinHeight = minTextHeight,
            MaxHeight = maxTextHeight,
            // 800 会把用户从别处粘来的详细需求静默截断（截断处没有提示、没有计数）。
            // 需求描述本身就是长文本，这里放宽到 4000，Shift+Enter 仍可换行。
            MaxLength = 4000,
            FontSize = 14,
            Padding = compactToolbar ? new Thickness(13, 10, 13, 5) : new Thickness(14, 12, 14, 6),
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            BorderThickness = new Thickness(0),
            PlaceholderText = placeholderText,
            Text = initialText
        };
        if (!string.IsNullOrEmpty(initialText))
        {
            box.SelectionStart = initialText.Length;
        }
        ScrollViewer.SetVerticalScrollBarVisibility(box, ScrollBarVisibility.Auto);
        StudioUiPrimitives.ApplyBorderlessTextBoxResources(box);
        AutomationProperties.SetName(box, automationName);

        // Follow the WinUI input convention. Keep a single neutral rounded outline and
        // place the accent inside the straight part of the bottom edge. The marker is
        // an overlay, so focus changes never move the text, buttons or caret.
        var focusLine = new Border
        {
            Background = StudioUiPrimitives.ThemeBrush(_shell, "AccentFillColorDefaultBrush"),
            Height = 2,
            CornerRadius = new CornerRadius(1),
            Margin = new Thickness(14, 0, 14, 0),
            VerticalAlignment = VerticalAlignment.Bottom,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            IsHitTestVisible = false,
            UseLayoutRounding = true,
            Visibility = Visibility.Collapsed
        };
        Grid.SetRow(focusLine, 2);
        Canvas.SetZIndex(focusLine, 1);
        root.Children.Add(focusLine);

        bool isBoxFocused = false;
        bool pointerInside = false;
        void RefreshFocus()
        {
            bool highContrast = WindowsCompatibilityService.IsHighContrast;
            card.BorderBrush = StudioUiPrimitives.ThemeBrush(_shell, highContrast && isBoxFocused
                ? "TextFillColorPrimaryBrush" : pointerInside && !isBoxFocused
                    ? "ControlElevationBorderBrush" : "CardStrokeColorDefaultBrush");
            focusLine.Background = StudioUiPrimitives.ThemeBrush(_shell,
                highContrast ? "TextFillColorPrimaryBrush" : "AccentFillColorDefaultBrush");
            focusLine.Visibility = isBoxFocused ? Visibility.Visible : Visibility.Collapsed;
        }
        card.ActualThemeChanged += (_, _) => RefreshFocus();
        box.GotFocus += (_, _) => { isBoxFocused = true; RefreshFocus(); };
        box.LostFocus += (_, _) => { isBoxFocused = false; RefreshFocus(); };
        card.PointerEntered += (_, _) => { pointerInside = true; RefreshFocus(); };
        card.PointerExited += (_, _) => { pointerInside = false; RefreshFocus(); };
        long lastStopClickTickMs = 0;
        bool submitting = false;
        bool HasPrompt() => !string.IsNullOrWhiteSpace(box.Text) || GetComposerImages().Count > 0;
        bool CanSend() => !_session.IsI18nQueueRunning && (_session.IsGenerationRunning || HasPrompt());

        void Submit(bool allowStop) => _ = StudioUiPrimitives.SafeInvokeAsync(_shell, "ComposerSubmit", async () =>
        {
            if (_session.IsGenerationRunning)
            {
                if (allowStop)
                {
                    lastStopClickTickMs = Environment.TickCount64;
                    _shell.CancelWaiting();
                    RefreshComposerAsyncStatus();
                }
                return;
            }
            if (submitting || !CanSend() || (allowStop && lastStopClickTickMs > 0 && Environment.TickCount64 - lastStopClickTickMs < 450)) return;
            submitting = true;
            try { await _shell.Generation.BeginGenerationAsync(box.Text); }
            finally { submitting = false; }
        });

        // Handle the chord before a multiline TextBox can consume Enter as a newline.
        // The native accelerator also covers focus on a button inside the same composer.
        bool CanUseKeyboard() => card.IsLoaded && !_shell.IsClosed && !_shell.IsDialogOpen &&
            !_session.IsAnyStudioJobRunning &&
            (_session.Page == StudioPage.Preview) == isPreviewPage;

        var enterKey = new StudioComposerShortcut(
            callback => CanUseKeyboard() && _shell.DispatcherQueue.TryEnqueue(() => callback()),
            () =>
            {
                // Read the prompt after a pending IME commit. Never treat a keyboard submit as Stop.
                if (CanUseKeyboard() && !ImeCompositionGuard.IsActivelyComposing(box)) Submit(allowStop: false);
            });

        static bool Down(VirtualKey key) =>
            (InputKeyboardSource.GetKeyStateForCurrentThread(key) & CoreVirtualKeyStates.Down) != 0;

        box.TextCompositionStarted += (_, _) => enterKey.CompositionStarted();
        box.TextCompositionEnded += (_, _) => enterKey.CompositionEnded(Down(VirtualKey.Enter));
        box.LostFocus += (_, _) => enterKey.Reset();
        void OnPreviewKeyDown(object sender, KeyRoutedEventArgs e)
        {
            if (e.Key != VirtualKey.Enter && e.OriginalKey != VirtualKey.Enter) return;
            bool ctrl = Down(VirtualKey.Control) || Down(VirtualKey.LeftControl) || Down(VirtualKey.RightControl);
            if (!ctrl && !isBoxFocused) return;
            bool imeKey = ImeCompositionGuard.IsVkProcessKey(e.Key, e.OriginalKey) ||
                ImeCompositionGuard.IsActivelyComposing(box);
            if (enterKey.Route(_prefs.SendOnEnter, ctrl, Down(VirtualKey.Shift), Down(VirtualKey.Menu),
                imeKey, e.KeyStatus.WasKeyDown))
                e.Handled = true;
        }

        card.AddHandler(UIElement.PreviewKeyDownEvent, new KeyEventHandler(OnPreviewKeyDown), handledEventsToo: true);
        card.AddHandler(UIElement.PreviewKeyUpEvent, new KeyEventHandler((_, e) =>
        {
            if (e.Key == VirtualKey.Enter || e.OriginalKey == VirtualKey.Enter) enterKey.Release();
        }), handledEventsToo: true);

        var sendAccelerator = new KeyboardAccelerator
        {
            Key = VirtualKey.Enter, Modifiers = VirtualKeyModifiers.Control, ScopeOwner = card
        };
        sendAccelerator.Invoked += (_, args) =>
        {
            args.Handled = enterKey.Accelerate(ImeCompositionGuard.IsActivelyComposing(box),
                Down(VirtualKey.Shift), Down(VirtualKey.Menu));
        };
        card.KeyboardAccelerators.Add(sendAccelerator);

        box.PreviewKeyDown += (_, e) =>
        {
            if (e.Key == VirtualKey.Escape && !ImeCompositionGuard.IsImeCompositionKeyEvent(e) &&
                _session.Page == StudioPage.Preview &&
                (_session.IsInspectorModeEnabled || _session.SelectedTargetNode is not null))
            {
                _shell.StageViewport.SetInspectorMode(false);
                e.Handled = true;
            }
        };
        box.Paste += (_, e) =>
        {
            if (_session.IsI18nQueueRunning || !StudioImageAttachmentProcessor.ClipboardHasImageOrImageFile())
            {
                return;
            }

            e.Handled = true;
            _ = StudioUiPrimitives.SafeInvokeAsync(
                _shell,
                "ComposerPasteImage",
                () => StudioReferenceImageStripBuilder.IngestFromClipboardToComposerAsync(
                    _shell,
                    isPreviewPage,
                    () => notifyComposerImagesMutated?.Invoke()));
        };

        Grid.SetRow(box, 1);
        root.Children.Add(box);

        const double toolbarButtonHeight = 32;

        var footer = new Grid
        {
            Padding = compactToolbar ? new Thickness(10, 3, 10, 8) : new Thickness(10, 4, 10, 9),
            ColumnSpacing = 8
        };
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var leftBar = new CustomWidgetWrapPanel { HorizontalSpacing = 6, VerticalSpacing = 5, VerticalAlignment=VerticalAlignment.Center };
        Action? refreshPasteVisibility = null;
        DropDownButton channelSelector = _shell.ChannelOnboarding.CreateAiChannelSelectorButton(() => refreshPasteVisibility?.Invoke());
        channelSelector.Height = toolbarButtonHeight;
        channelSelector.MaxWidth = 260;
        _shell.ChannelOnboarding.ActiveChannelSelectorButton = channelSelector;
        leftBar.Children.Add(channelSelector);

        var imagePickerBtn = new Button
        {
            Height = toolbarButtonHeight,
            Padding = new Thickness(10, 0, 10, 0),
            CornerRadius = new CornerRadius(6),
            FontSize = 12,
            Background = StudioUiPrimitives.ThemeBrush(_shell, "SubtleFillColorSecondaryBrush"),
            BorderThickness = new Thickness(1),
            BorderBrush = new SolidColorBrush(Microsoft.UI.Colors.Transparent)
        };
        ToolTipService.SetToolTip(imagePickerBtn, _loc.T(isPreviewPage ? "CustomWidget.Workshop.Simple.More" : "CustomWidget.Workshop.Image.Tooltip"));
        AutomationProperties.SetName(imagePickerBtn, _loc.T(isPreviewPage ? "Common.More" : "CustomWidget.Workshop.Image.Button"));
        var extras = new MenuFlyout { Placement=FlyoutPlacementMode.TopEdgeAlignedLeft };
        var reference = new MenuFlyoutItem { Text=_loc.T("CustomWidget.Workshop.Image.Button"), Icon=new FontIcon {Glyph="\uEB9F"} };
        extras.Items.Add(reference);
        if (isPreviewPage)
        {
            var combine = new MenuFlyoutItem
            {
                Text = _loc.T("CustomWidget.Workshop.UX.Reference"),
                Icon = new FontIcon { Glyph = "\uE8FD" }
            };
            combine.Click += (_, _) => _shell.DispatcherQueue.TryEnqueue(() =>
            {
                if (card.IsLoaded) _shell.StageViewport.OpenCreative("Combine");
            });
            extras.Opening += (_, _) => combine.IsEnabled = !_session.IsAnyStudioJobRunning &&
                !string.IsNullOrWhiteSpace(_session.CurrentManifestJson);
            extras.Items.Add(combine);
        }
        imagePickerBtn.Flyout=extras;
        reference.Click += (_, _) => _ = StudioUiPrimitives.SafeInvokeAsync(
            _shell,
            "ComposerPickImages",
            () => StudioReferenceImageStripBuilder.PickAndIngestFilesAsync(
                _shell,
                isPreviewPage,
                () => notifyComposerImagesMutated?.Invoke()));
        _activeImagePickerButton = imagePickerBtn;
        leftBar.Children.Insert(0,imagePickerBtn);

        double latestCardWidth = 760;
        if (compactToolbar)
        {
            var asyncStatusText = new TextBlock
            {
                FontSize = 11.5,
                Foreground = StudioUiPrimitives.ThemeBrush(_shell, "TextFillColorTertiaryBrush"),
                VerticalAlignment = VerticalAlignment.Center,
                MaxLines = 1,
                TextTrimming = TextTrimming.CharacterEllipsis,
                Margin = new Thickness(4, 0, 0, 0),
                Visibility = Visibility.Collapsed
            };
            leftBar.Children.Add(asyncStatusText);

            void RefreshAsyncComposerStatus()
            {
                if (_session.IsInPlaceGenerating && _session.WaitingKind == WaitingKind.AgentMcp)
                {
                    asyncStatusText.Text = DeskBoxAgentBridgeServer.LastMcpClient is { } mcpClient
                        ? _loc.Format("CustomWidget.Workshop.Composer.McpLastClientFormat", mcpClient.ClientName)
                        : _loc.T("CustomWidget.Workshop.Composer.McpBridgeReady");
                    asyncStatusText.Visibility = Visibility.Visible;
                }
                else if (_session.IsI18nQueueRunning && !_session.IsLocaleCenterOpen)
                {
                    asyncStatusText.Text = _loc.T("CustomWidget.Workshop.I18n.CenterTitle") + "…";
                    asyncStatusText.Visibility = Visibility.Visible;
                }
                else
                {
                    asyncStatusText.Visibility = Visibility.Collapsed;
                }
            }

            BindLifecycleCallback(card, _refreshComposerAsyncStatusCallbacks, RefreshAsyncComposerStatus);
            RefreshAsyncComposerStatus();
        }

        footer.Children.Add(leftBar);

        var rightBar = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            VerticalAlignment = VerticalAlignment.Center
        };

        // The primary command and its menu share the same preferences on both pages.
        var modeMenu = new MenuFlyout { Placement=FlyoutPlacementMode.TopEdgeAlignedRight };
        var enterItem=new RadioMenuFlyoutItem {Text=_loc.T("CustomWidget.Workshop.UX.EnterSend")};
        var ctrlItem=new RadioMenuFlyoutItem {Text=_loc.T("CustomWidget.Workshop.UX.CtrlSend")};
        modeMenu.Items.Add(enterItem);
        modeMenu.Items.Add(ctrlItem);
        // Keep the menu independent. Changing the shortcut must also work on an empty draft.
        string shortcutLabel = _loc.T("CustomWidget.Workshop.UX.SendTip");
        var shortcuts = StudioUiPrimitives.CreateIconButton("\uE70D", shortcutLabel);
        shortcuts.Width = 30;
        shortcuts.Height = 34;
        shortcuts.Flyout = modeMenu;
        rightBar.Children.Add(shortcuts);

        var sendGlyph = new FontIcon { FontSize = 15 };
        var sendText = new TextBlock
        {
            FontSize = 14, FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis,
            MaxLines = 1
        };
        var content = new Grid { ColumnSpacing = 7 };
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        content.ColumnDefinitions.Add(new ColumnDefinition());
        content.Children.Add(sendGlyph);
        Grid.SetColumn(sendText, 1);
        content.Children.Add(sendText);
        var submitButton = new Button
        {
            Height = 36, MinWidth = 92, MaxWidth = 208, Padding = new Thickness(15, 0, 15, 0),
            CornerRadius = new CornerRadius(8), VerticalAlignment = VerticalAlignment.Center,
            Content = content, Style = StudioUiPrimitives.AccentButtonStyle()
        };
        // Keep the Windows accent hue legible in the empty state as well. High contrast
        // follows the unmodified system resources.
        void UpdateDisabledColors()
        {
            if (WindowsCompatibilityService.IsHighContrast)
            {
                submitButton.Resources.Remove("AccentButtonBackgroundDisabled");
                submitButton.Resources.Remove("AccentButtonForegroundDisabled");
                return;
            }
            var color = StudioUiPrimitives.ResolveAccentColor(_shell);
            color.A = 48;
            submitButton.Resources["AccentButtonBackgroundDisabled"] = new SolidColorBrush(color);
            submitButton.Resources["AccentButtonForegroundDisabled"] = StudioUiPrimitives.ThemeBrush(_shell,"TextFillColorSecondaryBrush");
        }
        UpdateDisabledColors();
        submitButton.ActualThemeChanged += (_, _) => UpdateDisabledColors();
        _activeComposerSubmitButton = submitButton;
        rightBar.Children.Add(submitButton);
        var command = new CommunityToolkit.Mvvm.Input.RelayCommand(() => Submit(allowStop: true), CanSend);
        submitButton.Command = command;
        string lastFace = "";
        void RefreshSubmit()
        {
            bool busy = _session.IsGenerationRunning;
            bool external = _session.ResolveEffectiveStudioChannel(out _) == StudioAiChannelKind.AgentMcp;
            bool enter = _prefs.SendOnEnter;
            enterItem.IsChecked = enter;
            ctrlItem.IsChecked = !enter;
            string label = _loc.T(busy ? "CustomWidget.Workshop.UX.Stop" :
                external ? "CustomWidget.Workshop.Composer.SubmitAgentMcp" : "CustomWidget.Workshop.Start.Button");
            string shortcut = enter ? "Enter" : "Ctrl+Enter";
            string face = $"{label}|{busy}|{external}|{enter}|{CanSend()}";
            if (lastFace == face) return;
            lastFace = face;
            sendGlyph.Glyph = busy ? "\uE71A" : external ? "\uE8C8" : "\uE724";
            sendText.Text = label;
            ToolTipService.SetToolTip(submitButton, busy ? label : $"{label} ({shortcut})");
            AutomationProperties.SetName(submitButton, label);
            AutomationProperties.SetAcceleratorKey(submitButton, busy ? "" : shortcut);
            command.NotifyCanExecuteChanged();
        }
        void Choose(bool enter)
        {
            if(!_prefs.SetSendOnEnter(enter))
                _shell.ShowPageMessage(InfoBarSeverity.Warning,_loc.T("CustomWidget.Workshop.UX.NotSaved"),"",null);
            RefreshSendModeButtons();
            box.Focus(FocusState.Programmatic);
        }
        enterItem.Click+=(_,_)=>Choose(true);
        ctrlItem.Click+=(_,_)=>Choose(false);
        modeMenu.Opening+=(_,_)=>RefreshSubmit();
        BindLifecycleCallback(card,_refreshSendModeCallbacks,RefreshSubmit);
        BindLifecycleCallback(card,_refreshComposerAsyncStatusCallbacks,RefreshSubmit);
        void PreferencesChanged(object? _, EventArgs args) =>
            _shell.DispatcherQueue.TryEnqueue(()=>{ if(card.IsLoaded && !_shell.IsClosed) RefreshSubmit(); });
        card.Loaded+=(_,_)=>{_prefs.PreferencesChanged+=PreferencesChanged;RefreshSubmit();};
        card.Unloaded+=(_,_)=>_prefs.PreferencesChanged-=PreferencesChanged;

        void RefreshComposerImageChrome()
        {
            int imgCount = GetComposerImages().Count;
            string imgLabel = StudioReferenceImageStripBuilder.FormatImageToolbarButtonLabel(_loc, latestCardWidth < 600, imgCount);
            imagePickerBtn.Content = imgCount == 0
                ? new FontIcon { Glyph = "\uE710", FontSize = 15 }
                : StudioUiPrimitives.CreateSmallIconLabel("\uEB9F", imgLabel);
            imagePickerBtn.Padding = latestCardWidth < 600 && imgCount == 0
                ? new Thickness(8, 0, 8, 0)
                : new Thickness(10, 0, 10, 0);
            imagePickerBtn.BorderBrush = imgCount > 0
                ? StudioUiPrimitives.ThemeBrush(_shell, "AccentFillColorDefaultBrush")
                : new SolidColorBrush(Microsoft.UI.Colors.Transparent);

            refreshAttachmentSection();
            RefreshSubmit();
        }

        notifyComposerImagesMutated = () =>
        {
            RefreshComposerImageChrome();
            _session.PersistActiveDraftIfDirty();
        };
        BindLifecycleCallback(card, _refreshActiveComposerImagesCallbacks, RefreshComposerImageChrome);
        BindLifecycleCallback(card, _pulseActiveComposerVisionGuidanceCallbacks, pulseGuidanceBar);
        StudioReferenceImageStripBuilder.AttachComposerDragAndDrop(
            _shell,
            card,
            () => isBoxFocused,
            isPreviewPage,
            () => notifyComposerImagesMutated());

        refreshPasteVisibility = RefreshComposerImageChrome;
        RefreshComposerImageChrome();

        box.TextChanged += (_, _) =>
        {
            RefreshSubmit();
            onTextEdited?.Invoke(box.Text ?? string.Empty);
        };

        Grid.SetColumn(rightBar, 1);
        footer.Children.Add(rightBar);

        card.SizeChanged += (_, e) =>
        {
            latestCardWidth = e.NewSize.Width;
            submitButton.MaxWidth = Math.Clamp(latestCardWidth * .36, 100, 208);
            channelSelector.MaxWidth = Math.Clamp(latestCardWidth - submitButton.MaxWidth - 118, 96, 246);
            refreshPasteVisibility();
        };

        Grid.SetRow(footer, 2);
        root.Children.Add(footer);

        card.Child = root;
        textBox = box;
        return card;
    }

    internal void ShowStartIconPicker(FrameworkElement anchor)
    {
        var picker = EmojiPickerFlyoutHelper.BuildEmojiPickerFlyout(
            resolveTheme: () => StudioUiPrimitives.GetStudioExplicitTheme(_shell),
            translate: _loc.T,
            currentEmoji: _session.SelectedEmoji,
            allowAutoMode: true,
            onPickedAsync: picked =>
            {
                _session.SelectedEmoji = string.IsNullOrWhiteSpace(picked) || picked == "✨" ? null : picked;
                return Task.CompletedTask;
            },
            resolveLiveEmoji: () => _session.SelectedEmoji,
            placement: FlyoutPlacementMode.BottomEdgeAlignedRight);
        picker.ShowAt(anchor);
    }

    internal InfoBar CreatePreviewIncomingAgentStageBanner(
        Action<string> onDismissedStageId,
        out Action<AgentStageSummary, int> showAction,
        out Action hideAction)
    {
        var bar = new InfoBar
        {
            Severity = InfoBarSeverity.Informational,
            IsClosable = false,
            IsOpen = true,
            Visibility = Visibility.Collapsed,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };

        var loadBtn = new Button
        {
            Height = 28,
            Padding = new Thickness(12, 0, 12, 0),
            CornerRadius = new CornerRadius(6),
            FontSize = 12,
            Style = StudioUiPrimitives.AccentButtonStyle(),
            Content = _loc.T("CustomWidget.Workshop.AgentStage.ViewButton")
        };
        var dismissBtn = new Button
        {
            Height = 28,
            Padding = new Thickness(12, 0, 12, 0),
            CornerRadius = new CornerRadius(6),
            FontSize = 12,
            Content = _loc.T("CustomWidget.Workshop.AgentStage.DiscardButton")
        };

        AgentStageSummary? currentStage = null;
        loadBtn.Click += (_, _) =>
        {
            if (currentStage is { } stage)
            {
                bar.Visibility = Visibility.Collapsed;
                _shell.LoadAgentStageIntoPreview(stage, forceLoadOverUnsaved: true);
            }
        };
        dismissBtn.Click += (_, _) =>
        {
            if (currentStage is { } stage)
            {
                onDismissedStageId(stage.StageId);
            }
            bar.Visibility = Visibility.Collapsed;
        };

        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            Margin = new Thickness(0, 4, 0, 2)
        };
        actions.Children.Add(loadBtn);
        actions.Children.Add(dismissBtn);
        bar.Content = actions;

        showAction = (stage, pendingCount) =>
        {
            currentStage = stage;
            bar.Message = _loc.Format("CustomWidget.Workshop.AgentStage.Notice", Math.Max(1, pendingCount));
            bar.Visibility = Visibility.Visible;
        };
        hideAction = () =>
        {
            currentStage = null;
            bar.Visibility = Visibility.Collapsed;
        };
        return bar;
    }

    /// <summary>
    /// P2：首屏「来自外部工具的待确认更改」提示条。
    /// 批次来自 App.GetPendingAgentStages()；「查看预览」只读取暂存内容，
    /// 「忽略」直接丢弃批次，两者都不会改动桌面。
    /// </summary>
    internal InfoBar? CreateAgentStageBannerIfNeeded()
    {
        var bar = new InfoBar
        {
            Severity = InfoBarSeverity.Warning,
            IsClosable = false,
            IsOpen = true,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };

        var viewBtn = new Button
        {
            Height = 30,
            Padding = new Thickness(12, 0, 12, 0),
            CornerRadius = new CornerRadius(6),
            FontSize = 12.5,
            Content = _loc.T("CustomWidget.Workshop.AgentStage.ViewButton")
        };
        var dismissBtn = new Button
        {
            Height = 30,
            Padding = new Thickness(12, 0, 12, 0),
            CornerRadius = new CornerRadius(6),
            FontSize = 12.5,
            Content = _loc.T("CustomWidget.Workshop.AgentStage.DiscardButton")
        };

        string? currentStageId = null;

        void Refresh()
        {
            var pending = _hostBridge.GetPendingAgentStages();
            currentStageId = pending.Count > 0 ? pending[0].StageId : null;
            bar.Visibility = currentStageId is null ? Visibility.Collapsed : Visibility.Visible;
            if (currentStageId is not null)
            {
                bar.Message = _loc.Format("CustomWidget.Workshop.AgentStage.Notice", pending.Count);
            }

            viewBtn.IsEnabled = currentStageId is not null;
            dismissBtn.IsEnabled = currentStageId is not null;
        }

        viewBtn.Click += (_, _) =>
        {
            if (!string.IsNullOrWhiteSpace(currentStageId))
            {
                _shell.OpenAgentStagePreview(currentStageId);
            }
        };

        dismissBtn.Click += (_, _) => _ = StudioUiPrimitives.SafeInvokeAsync(_shell, "DiscardAgentStage", async () =>
        {
            string? id = currentStageId;
            if (string.IsNullOrWhiteSpace(id))
            {
                return;
            }

            dismissBtn.IsEnabled = false;
            try
            {
                await _hostBridge.DiscardAgentStageAsync(id);
            }
            finally
            {
                dismissBtn.IsEnabled = true;
                Refresh();
            }
        });

        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            Margin = new Thickness(0, 6, 0, 2)
        };
        actions.Children.Add(viewBtn);
        actions.Children.Add(dismissBtn);
        bar.Content = actions;

        _shell.StartGallery.RefreshAgentStageBanner = Refresh;
        Refresh();
        return bar;
    }

    internal InfoBar? CreateDraftRecoveryBannerIfNeeded()
    {
        if (_session.PendingRecoveryDraft is not { } draft)
        {
            return null;
        }

        var continueBtn = new Button
        {
            Content = _loc.T("CustomWidget.Workshop.CoCreate.DraftContinue"),
            CornerRadius = new CornerRadius(6)
        };
        continueBtn.Click += (_, _) => _shell.RestoreFromDraftSnapshot(draft);

        var bar = new InfoBar
        {
            Severity = InfoBarSeverity.Informational,
            IsClosable = true,
            IsOpen = true,
            Message = _loc.T("CustomWidget.Workshop.CoCreate.DraftRecoveryMessage"),
            ActionButton = continueBtn
        };
        bar.CloseButtonClick += (_, _) =>
        {
            _session.DismissPendingRecoveryDraft();
            bar.Visibility = Visibility.Collapsed;
        };
        return bar;
    }

    internal void ResetUiDelegates()
    {
        ClearPageLifecycleCallbacks();
        _startIdeaTextBox = null;
        _activeImagePickerButton = null;
        _activeComposerSubmitButton = null;
    }
}
