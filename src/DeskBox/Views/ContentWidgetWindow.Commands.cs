using DeskBox.Contracts;
using DeskBox.Controls;
using DeskBox.Controls.WidgetContents;
using DeskBox.Helpers;
using DeskBox.Models;
using DeskBox.Platform;
using DeskBox.Services;
using DeskBox.ViewModels;
using Microsoft.UI;
using Microsoft.UI.Composition;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Input;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Graphics;
using WinRT;
using WinRT.Interop;

namespace DeskBox.Views;

public sealed partial class ContentWidgetWindow
{
    private bool _isCloseWidgetPending;
    private CustomWidgetContentAdapter? _customChromeSource;
    private bool _isInMultiMemberWidgetGroup;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _customResizeDebounceTimer;
    private CustomWidgetWindowResizeRequest? _pendingCustomResizeRequest;
    private long _lastCustomImperativeResizeTick;

    private void OpenHostSettings(string sectionTag) => App.Current.ShowSettings(sectionTag);

    private void AttachCustomSurfaceChromeBridge(IWidgetContent content)
    {
        DetachCustomSurfaceChromeBridge();
        if (content is not CustomWidgetContentAdapter customAdapter)
        {
            return;
        }

        _customChromeSource = customAdapter;
        _customChromeSource.ChromePreferenceChanged += CustomChromeSource_ChromePreferenceChanged;
        _customChromeSource.SettingsNavigationRequested += CustomChromeSource_SettingsNavigationRequested;
        _customChromeSource.WindowResizeRequested += CustomChromeSource_WindowResizeRequested;
        if (customAdapter.ViewModel.Manifest.AutoSize.IsHeightAuto &&
            !customAdapter.ViewModel.IsAutoSizeHeightPaused)
        {
            ScheduleCustomWidgetWindowResize(new CustomWidgetWindowResizeRequest(
                FitHeightToContent: true,
                IsDeclarativeAutoSizePass: true));
        }
    }

    private void DetachCustomSurfaceChromeBridge()
    {
        _customResizeDebounceTimer?.Stop();
        _pendingCustomResizeRequest = null;
        if (_customChromeSource is null)
        {
            return;
        }

        _customChromeSource.ChromePreferenceChanged -= CustomChromeSource_ChromePreferenceChanged;
        _customChromeSource.SettingsNavigationRequested -= CustomChromeSource_SettingsNavigationRequested;
        _customChromeSource.WindowResizeRequested -= CustomChromeSource_WindowResizeRequested;
        _customChromeSource = null;
    }

    private void CustomChromeSource_WindowResizeRequested(CustomWidgetWindowResizeRequest request) =>
        ScheduleCustomWidgetWindowResize(request);

    internal void ScheduleCustomWidgetWindowResize(CustomWidgetWindowResizeRequest request)
    {
        if (IsClosing)
        {
            return;
        }

        if (_pendingCustomResizeRequest is { } prev)
        {
            request = new CustomWidgetWindowResizeRequest(
                WidthDip: request.WidthDip ?? prev.WidthDip,
                HeightDip: request.FitHeightToContent ? null : (request.HeightDip ?? prev.HeightDip),
                FitHeightToContent: request.FitHeightToContent || prev.FitHeightToContent,
                ClearAutoSizePause: request.ClearAutoSizePause || prev.ClearAutoSizePause,
                IsDeclarativeAutoSizePass: request.IsDeclarativeAutoSizePass && prev.IsDeclarativeAutoSizePass);
        }

        _pendingCustomResizeRequest = request;

        long nowTicks = Environment.TickCount64;
        long delayMs = 30;
        if (!request.IsDeclarativeAutoSizePass)
        {
            long elapsed = nowTicks - _lastCustomImperativeResizeTick;
            delayMs = elapsed >= 90 ? 12 : Math.Clamp(90 - elapsed, 16, 90);
        }

        if (_customResizeDebounceTimer is null)
        {
            _customResizeDebounceTimer = DispatcherQueue.CreateTimer();
            _customResizeDebounceTimer.IsRepeating = false;
            _customResizeDebounceTimer.Tick += (_, _) =>
            {
                CustomWidgetWindowResizeRequest? pending = _pendingCustomResizeRequest;
                _pendingCustomResizeRequest = null;
                if (pending is not null)
                {
                    ApplyCustomWidgetWindowResizeCore(pending);
                }
            };
        }

        _customResizeDebounceTimer.Stop();
        _customResizeDebounceTimer.Interval = TimeSpan.FromMilliseconds(delayMs);
        _customResizeDebounceTimer.Start();
    }

    private void ApplyCustomWidgetWindowResizeCore(CustomWidgetWindowResizeRequest request)
    {
        if (IsClosing ||
            !Visible ||
            IsResizing ||
            IsDragging ||
            IsApplyingBounds ||
            !CanPersistBoundsChange(true) ||
            IsCompactBoundsStateActive ||
            IsCompactTransitionActive ||
            _isInMultiMemberWidgetGroup ||
            CurrentContent is not CustomWidgetContentAdapter customAdapter)
        {
            return;
        }

        if (request.ClearAutoSizePause)
        {
            customAdapter.ViewModel.SetAutoSizeHeightPaused(false, persist: true);
        }
        else if (request.IsDeclarativeAutoSizePass && customAdapter.ViewModel.IsAutoSizeHeightPaused)
        {
            return;
        }

        if (!request.IsDeclarativeAutoSizePass)
        {
            _lastCustomImperativeResizeTick = Environment.TickCount64;
        }

        RectInt32 hostBounds = GetActualWindowBounds();
        RectInt32 contentBounds = CollapseHostBoundsToContent(hostBounds);
        double scale = Win32Helper.GetDpiScaleForWindow(HWnd, RootGrid.XamlRoot);
        if (!double.IsFinite(scale) || scale <= 0)
        {
            scale = 1.0;
        }

        var center = new PointInt32(
            contentBounds.X + Math.Max(1, contentBounds.Width) / 2,
            contentBounds.Y + Math.Max(1, contentBounds.Height) / 2);
        RectInt32 workArea = DisplayArea.GetFromPoint(center, DisplayAreaFallback.Nearest).WorkArea;

        double maxWorkWidthDip = Math.Max(SettingsService.MinWidgetWidth, (workArea.Width / scale) - 16.0);
        double maxWorkHeightDip = Math.Max(SettingsService.MinWidgetHeight, (workArea.Height / scale) - 16.0);

        double currentWidthDip = contentBounds.Width / scale;
        double currentHeightDip = contentBounds.Height / scale;
        double targetWidthDip = currentWidthDip;
        double targetHeightDip = currentHeightDip;

        if (request.WidthDip is double reqW && double.IsFinite(reqW) && reqW > 0)
        {
            targetWidthDip = Math.Clamp(reqW, SettingsService.MinWidgetWidth, maxWorkWidthDip);
        }

        if (request.FitHeightToContent)
        {
            (_, double naturalBodyHeightDip) = customAdapter.MeasureNaturalContentSize(targetWidthDip);
            if (naturalBodyHeightDip <= 1.0)
            {
                return;
            }

            double titleBarDip = Math.Max(0, ContentWidgetShell.ActualTitleBarHeight);
            double rawTotalDip = Math.Ceiling(titleBarDip + naturalBodyHeightDip + 2.0);
            CustomWidgetAutoSizeSpec autoSpec = customAdapter.ViewModel.Manifest.AutoSize;
            double minDip = Math.Max(SettingsService.MinWidgetHeight, autoSpec.MinHeight ?? 0);
            double maxDip = autoSpec.MaxHeight is int specMax && specMax > 0
                ? Math.Min(maxWorkHeightDip, Math.Max(minDip, specMax))
                : maxWorkHeightDip;
            targetHeightDip = Math.Clamp(rawTotalDip, minDip, maxDip);
        }
        else if (request.HeightDip is double reqH && double.IsFinite(reqH) && reqH > 0)
        {
            targetHeightDip = Math.Clamp(reqH, SettingsService.MinWidgetHeight, maxWorkHeightDip);
        }

        int nextPhysWidth = request.WidthDip.HasValue
            ? Math.Max(1, (int)Math.Round(targetWidthDip * scale))
            : contentBounds.Width;
        int nextPhysHeight = (request.FitHeightToContent || request.HeightDip.HasValue)
            ? Math.Max(1, (int)Math.Round(targetHeightDip * scale))
            : contentBounds.Height;

        if (Math.Abs(nextPhysWidth - contentBounds.Width) < 2 &&
            Math.Abs(nextPhysHeight - contentBounds.Height) < 2)
        {
            return;
        }

        int nextX = contentBounds.X;
        int nextY = contentBounds.Y;
        if (nextX + nextPhysWidth > workArea.X + workArea.Width - 4)
        {
            nextX = Math.Max(workArea.X + 4, workArea.X + workArea.Width - nextPhysWidth - 4);
        }
        if (nextY + nextPhysHeight > workArea.Y + workArea.Height - 4)
        {
            nextY = Math.Max(workArea.Y + 4, workArea.Y + workArea.Height - nextPhysHeight - 4);
        }

        RectInt32 nextHost = ExpandContentBoundsToHost(new RectInt32(nextX, nextY, nextPhysWidth, nextPhysHeight));
        ApplyWindowBounds(nextHost.X, nextHost.Y, nextHost.Width, nextHost.Height, persist: true, updateConfig: true);
    }

    private void CustomChromeSource_SettingsNavigationRequested(string sectionTag)
    {
        if (!IsClosing && !string.IsNullOrWhiteSpace(sectionTag))
        {
            OpenHostSettings(sectionTag);
        }
    }

    private void CustomChromeSource_ChromePreferenceChanged(object? sender, EventArgs e)
    {
        if (!IsClosing && ContentWidgetShell.ChromeMode != ResolveTitleBarChromeMode())
        {
            ApplyTitleBarLayout();
        }
    }

    private WidgetChromeMode ResolveTitleBarChromeMode()
    {
        WidgetChromeCategory? customCategory = CurrentContent is CustomWidgetContentAdapter customAdapter
            ? CustomWidgetChromeCategoryClassifier.Classify(customAdapter.ViewModel.Manifest)
            : null;
        return App.Current.WidgetManager?.ResolveWidgetChromeMode(_config, _descriptor) ??
               _chromeModeResolver.Resolve(_config, _descriptor, customCategory);
    }

    protected override void OnWidgetGroupPresentationChanged(WidgetGroupPresentation? presentation)
    {
        _isInMultiMemberWidgetGroup = presentation is { Members.Count: > 1 };
        if (!IsClosing && ContentWidgetShell.ChromeMode != ResolveTitleBarChromeMode())
        {
            ApplyTitleBarLayout();
        }
    }

    private void ApplyTitleBarLayout()
    {
        WidgetChromeMode chromeMode = ResolveTitleBarChromeMode();
        double titleTextSize = chromeMode == WidgetChromeMode.Compact
            ? SettingsService.NormalizeTextSize(SettingsService.Settings.TextSize)
            : _titleViewModel.TitleTextSize;
        var metrics = WidgetTitleBarMetricsCalculator.Create(
            _titleViewModel.TitleIconSize,
            titleTextSize,
            includeInnerPadding: false,
            chromeMode);

        ApplyTitleActionButtonConfiguration();
        ContentWidgetShell.ApplyTitleBarMetrics(metrics, chromeMode);
        ApplyLockActionIconState();
    }

    private void ApplyTitleActionButtonConfiguration()
    {
        var actions = SettingsService.ParseWidgetHoverButtonActions(SettingsService.Settings.WidgetHoverButtonActions);
        ContentWidgetShell.PositionLockActionButton.Visibility = actions.Contains(SettingsService.WidgetHoverActionLockPosition)
            ? Visibility.Visible
            : Visibility.Collapsed;
        ContentWidgetShell.SizeLockActionButton.Visibility = actions.Contains(SettingsService.WidgetHoverActionLockSize)
            ? Visibility.Visible
            : Visibility.Collapsed;
        ContentWidgetShell.ShowAddButton =
            actions.Contains(SettingsService.WidgetHoverActionAdd);
        ContentWidgetShell.ShowQuickSettingsButton =
            _config.WidgetKind == WidgetKind.Custom;
        ContentWidgetShell.MoreActionButton.Visibility = actions.Contains(SettingsService.WidgetHoverActionMore)
            ? Visibility.Visible
            : Visibility.Collapsed;
        ContentWidgetShell.CloseActionButton.Visibility = actions.Contains(SettingsService.WidgetHoverActionDelete)
            ? Visibility.Visible
            : Visibility.Collapsed;
        ContentWidgetShell.RefreshActionButtonVisibility();
    }

    private void ApplyLockActionIconState()
    {
        WidgetActionIconHelper.ApplyLockState(
            ContentWidgetShell.PositionLockActionIcon,
            ContentWidgetShell.PositionLockFilledActionIcon,
            _config.IsPositionLocked,
            ContentWidgetShell.SizeLockActionIcon,
            ContentWidgetShell.SizeLockFilledActionIcon,
            _config.IsSizeLocked);
        ContentWidgetShell.SetPositionLocked(_config.IsPositionLocked);
        UpdateResizeChromeForCurrentState();
        // The lock button accessible names flip between lock/unlock wording.
        ApplyTitleActionAccessibleNames();
    }

    // ── Button click handlers ──────────────────────────────────

    private void AddButton_Click(object sender, RoutedEventArgs e)
    {
        ShowWidgetCreateFlyout();
    }

    private void QuickSettingsButton_Click(object sender, RoutedEventArgs e)
    {
        if (_config.WidgetKind != WidgetKind.Custom)
        {
            return;
        }

        CustomWidgetViewModel? vm = CurrentContent is CustomWidgetContentAdapter customAdapter
            ? customAdapter.ViewModel
            : null;
        if (vm is null)
        {
            OpenHostSettings("CustomWidgetSettings:select:" + _config.Id);
            return;
        }

        IReadOnlyList<CustomWidgetSettingDefinition> localizedSettings =
            vm.Manifest.ResolveLocalizedSettings(vm.ActiveCultureName);
        bool needsGlobalAiBanner = CustomWidgetNativeRenderer.NeedsGlobalAiSetupBanner(vm);
        bool hasMissingSecrets = vm.GetUnconfiguredSecretSettings().Count > 0;
        if (localizedSettings.Count == 0 && !needsGlobalAiBanner && !hasMissingSecrets)
        {
            OpenHostSettings("CustomWidgetSettings:select:" + _config.Id);
            return;
        }

        FrameworkElement anchor = ContentWidgetShell.QuickSettingsActionButton;
        string logicalKey = $"custom-quick-settings:{_config.Id}";
        if (WidgetEditorPopoverWindow.TryConsumeToggleOrCloseExisting(HWnd, logicalKey, anchor))
        {
            return;
        }

        var loc = App.Current.LocalizationService;
        string title = vm.Manifest.ResolveLocalizedName(vm.ActiveCultureName);
        if (string.IsNullOrWhiteSpace(title))
        {
            title = _config.Name;
        }

        var popover = new WidgetEditorPopoverWindow(HWnd, title);
        var root = new StackPanel
        {
            Width = 316,
            Spacing = 10
        };

        var headerGrid = new Grid { ColumnSpacing = 8 };
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        headerGrid.Children.Add(new TextBlock
        {
            Text = title,
            FontSize = 13.5,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxLines = 1,
            VerticalAlignment = VerticalAlignment.Center
        });
        Button closeBtn = WidgetEditorPopoverWindow.CreateHeaderCloseButton(
            loc.T("Common.Close"),
            () => popover.ClosePopover(restoreOwnerForeground: true),
            anchor);
        Grid.SetColumn(closeBtn, 1);
        headerGrid.Children.Add(closeBtn);
        root.Children.Add(headerGrid);

        if (localizedSettings.Count > 0)
        {
            var fieldsStack = new StackPanel { Spacing = 10 };
            var formOptions = new CustomWidgetSettingsFormOptions
            {
                Localization = loc,
                CultureName = vm.ActiveCultureName,
                OwnerWindowHandle = popover.WindowHandle,
                ThemeScope = root,
                CommitSettingAsync = (key, value) => vm.SetSettingValueAsync(key, value),
                ReadSecret = key => vm.Secrets.TryGetValue(key, out string? secret) ? secret : string.Empty,
                CommitSecretAsync = (key, secret) => vm.SetSecretValueAsync(key, secret),
                SetModalPickerActive = active => popover.SetModalPickerActive(active)
            };

            foreach (CustomWidgetSettingDefinition def in localizedSettings)
            {
                string currentVal = vm.Settings.TryGetValue(def.Key, out string? liveVal)
                    ? liveVal
                    : def.DefaultValue;
                fieldsStack.Children.Add(
                    CustomWidgetSettingsFormBuilder.BuildCompactFlyoutEntry(def, currentVal, formOptions));
            }

            var fieldsScroll = new ScrollViewer
            {
                MaxHeight = 360,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                Content = fieldsStack
            };
            root.Children.Add(fieldsScroll);

            var divider = new Border
            {
                Height = 1,
                Opacity = 0.2,
                Background = new SolidColorBrush(Colors.Gray),
                Margin = new Thickness(0, 2, 0, 0)
            };
            root.Children.Add(divider);
        }

        var footerStack = new StackPanel { Spacing = 6 };
        if (needsGlobalAiBanner)
        {
            var aiSettingsBtn = new Button
            {
                Content = loc.T("Settings.AiSettings.EntryCard.Header") + " — " + loc.T("CustomWidget.Workshop.Composer.QuickSetupApi"),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Left,
                MinHeight = 30,
                Padding = new Thickness(10, 4, 10, 4),
                CornerRadius = new CornerRadius(6),
                FontSize = 12
            };
            aiSettingsBtn.Click += (_, _) =>
            {
                popover.ClosePopover(restoreOwnerForeground: false);
                OpenHostSettings("AiSettings");
            };
            footerStack.Children.Add(aiSettingsBtn);
        }

        if (hasMissingSecrets)
        {
            var secretsBtn = new Button
            {
                Content = loc.T("CustomWidget.Secret.DialogTitle"),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Left,
                MinHeight = 30,
                Padding = new Thickness(10, 4, 10, 4),
                CornerRadius = new CornerRadius(6),
                FontSize = 12
            };
            secretsBtn.Click += (_, _) =>
            {
                popover.ClosePopover(restoreOwnerForeground: false);
                CustomWidgetNativeRenderer.ShowSecretSettingsPopover(anchor, vm);
            };
            footerStack.Children.Add(secretsBtn);
        }

        var studioBtn = new Button
        {
            Content = loc.T("CustomWidget.QuickSettings.OpenInStudio"),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Left,
            MinHeight = 30,
            Padding = new Thickness(10, 4, 10, 4),
            CornerRadius = new CornerRadius(6),
            FontSize = 12
        };
        studioBtn.Click += (_, _) =>
        {
            popover.ClosePopover(restoreOwnerForeground: false);
            App.Current.ShowCustomWidgetStudio(_config.Id);
        };
        footerStack.Children.Add(studioBtn);

        var fullSettingsBtn = new Button
        {
            Content = loc.T("CustomWidget.QuickSettings.FullSettings"),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Left,
            MinHeight = 30,
            Padding = new Thickness(10, 4, 10, 4),
            CornerRadius = new CornerRadius(6),
            FontSize = 12
        };
        fullSettingsBtn.Click += (_, _) =>
        {
            popover.ClosePopover(restoreOwnerForeground: false);
            OpenHostSettings("CustomWidgetSettings:select:" + _config.Id);
        };
        footerStack.Children.Add(fullSettingsBtn);
        root.Children.Add(footerStack);

        popover.ShowAnchored(
            anchor,
            root,
            WidgetPopoverPlacement.Bottom,
            minWidthDip: 336,
            maxWidthDip: 352,
            initialFocusTarget: null,
            triggerElement: anchor,
            logScope: "CustomWidgetQuickSettings",
            logicalKey: logicalKey);
    }

    private void ShowWidgetCreateFlyout()
    {
        var localization = App.Current.LocalizationService;
        var flyout = new MenuFlyout();

        var createWidgetItem = new MenuFlyoutItem
        {
            Text = localization.T("Common.NewWidget"),
            Icon = new SymbolIcon(Symbol.Add)
        };
        createWidgetItem.Click += async (_, _) =>
        {
            if (App.Current.WidgetManager is { } widgetManager)
            {
                await widgetManager.CreateWidgetOfKindAsync(WidgetKind.File);
            }
        };
        flyout.Items.Add(createWidgetItem);

        bool mapFolderWhenClosed = false;
        var mapFolderItem = new MenuFlyoutItem
        {
            Text = localization.T("Common.NewFolderMapping"),
            Icon = new SymbolIcon(Symbol.OpenFile)
        };
        mapFolderItem.Click += (_, _) =>
        {
            mapFolderWhenClosed = true;
        };
        flyout.Items.Add(mapFolderItem);

        var addFeatureWidgetItem = new MenuFlyoutItem
        {
            Text = localization.T("Common.AddFeatureWidget"),
            Icon = new FontIcon { Glyph = "\uE710" }
        };
        addFeatureWidgetItem.Click += (_, _) =>
            App.Current.ShowSettings("FeatureWidgets");
        flyout.Items.Add(addFeatureWidgetItem);

        flyout.Closed += (_, _) =>
        {
            if (!mapFolderWhenClosed)
            {
                return;
            }

            mapFolderWhenClosed = false;
            IntPtr preferredOwner = HWnd;
            _ = DispatcherQueue.TryEnqueue(async () =>
                await App.Current.CreateFolderWidgetFromPickerAsync(preferredOwner));
        };

        ShowFlyoutWithInteraction(
            flyout,
            ContentWidgetShell.AddActionButton);
    }

    /// <summary>
    /// Programmatically opens the content-specific new-item editor.
    /// The title bar add button is reserved for the global widget creation menu.
    /// </summary>
    internal void TriggerAddAction()
    {
        DispatcherQueue.TryEnqueue(async () =>
        {
            if (_contentHost.CurrentContent is IWidgetAddActionContent addActionContent)
            {
                PrepareSurfaceForExternalInteraction();
                await addActionContent.AddFromTitleButtonAsync();
            }
        });
    }

    internal void PrepareSurfaceForExternalInteraction()
    {
        ExpandWidgetFromHost();

        EnsureCollapsedContentViewAttached();
    }

    internal Task RevealItemAsync(string? itemId)
    {
        PrepareSurfaceForExternalInteraction();
        return _contentHost.CurrentContent is QuickCaptureWidgetContentAdapter quickCapture
            ? quickCapture.RevealItemAsync(itemId)
            : Task.CompletedTask;
    }



    private void CloseButton_Click(object sender, RoutedEventArgs e)
    {
        if (!CanProcessWindowInput || _isCloseWidgetPending)
        {
            return;
        }

        // Only standalone feature widgets offer to disable the feature.
        // File widgets and shared group surfaces hide the current window.
        if (FeatureWidgetSettings.IsFeatureWidget(_config.WidgetKind) &&
            App.Current.WidgetManager is { } widgetManager &&
            widgetManager.GetWidgetGroupPresentation(_config.Id) is null)
        {
            ShowFlyoutWithInteraction(
                CreateFeatureWidgetCloseFlyout(widgetManager),
                ContentWidgetShell.CloseActionButton);
            return;
        }

        InvalidateWindowInteractions();
        long generation = WindowInteractionGeneration;
        InteractionBreadcrumbRecorder.Record("title-hide", $"queued hwnd=0x{HWnd.ToInt64():X} kind={_config.WidgetKind}");
        UiDispatch.PostAfterCallback(() =>
        {
            if (!IsCurrentWindowInteraction(generation) || !Win32Helper.IsWindowInCurrentProcess(HWnd))
            {
                return;
            }

            try
            {
                HideWindow();
            }
            catch (Exception ex)
            {
                App.Log($"[ContentWidget] Title hide failed: {ex}");
            }
        });
    }

    private void MoreButton_Click(object sender, WidgetMenuRequestedEventArgs e)
    {
        ShowFlyoutWithInteraction(
            CreateMoreFlyout(),
            e.Anchor,
            e.PointerPosition);
    }

    private void PositionLockButton_Click(object sender, RoutedEventArgs e)
    {
        SetPositionLocked(!_config.IsPositionLocked);
        ApplyLockActionIconState();
    }

    private void SizeLockButton_Click(object sender, RoutedEventArgs e)
    {
        SetSizeLocked(!_config.IsSizeLocked);
        ApplyLockActionIconState();
    }

    private void TitleBarGrid_RightTapped(object sender, RightTappedRoutedEventArgs e)
    {
        if (IsTrayHideInputSuppressed || IsHideAnimationRunning)
        {
            e.Handled = true;
            return;
        }

        if (ContentWidgetShell.IsCollapsed)
        {
            ShowFlyoutWithInteraction(
                CreateMoreFlyout(),
                ContentWidgetShell,
                e.GetPosition(ContentWidgetShell));
        }
        else
        {
            ShowFlyoutWithInteraction(
                CreateMoreFlyout(),
                ContentWidgetShell.TitleBar,
                e.GetPosition(ContentWidgetShell.TitleBar));
        }
        e.Handled = true;
    }

    private void ContentWidgetShell_RightTapped(object sender, RightTappedRoutedEventArgs e)
    {
        if (IsTrayHideInputSuppressed || IsHideAnimationRunning)
        {
            e.Handled = true;
            return;
        }

        // Item-level context menus mark the event handled before it reaches the shell.
        // Any remaining right click is therefore on the content background and should
        // expose the same widget actions as the title bar.
        ShowFlyoutWithInteraction(
            CreateMoreFlyout(),
            ContentWidgetShell,
            e.GetPosition(ContentWidgetShell));
        e.Handled = true;
    }

    private void ContentWidgetShell_TitleDoubleTapped(object? sender, DoubleTappedRoutedEventArgs e)
    {
        e.Handled = true;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (IsDragging || IsResizing || ContentWidgetShell.TitleEditorContent is not null)
            {
                return;
            }

            StartTitleRename();
        });
    }

    // ── Flyout ─────────────────────────────────────────────────

    private MenuFlyout CreateMoreFlyout()
    {
        var flyout = new MenuFlyout();
        bool startRenameWhenClosed = false;
        bool showCloseWhenClosed = false;
        IDisposable? closeWidgetFlyoutHandoff = null;
        bool showForegroundColorPickerWhenClosed = false;
        bool showTitleIconCustomizerWhenClosed = false;
        bool showBackgroundCustomizerWhenClosed = false;
        bool showTodoExportWhenClosed = false;
        TodoWidgetContentAdapter? pendingTodoExportAdapter = null;
        IDisposable? pickerHandoff = null;

        if (CurrentContent is ClipboardWidgetContentAdapter clipboardContent)
        {
            PopulateClipboardMoreMenuItems(flyout, clipboardContent);
        }
        else if (CurrentContent is TodoWidgetContentAdapter todoContent)
        {
            var exportTodoItem = new MenuFlyoutItem
            {
                Text = App.Current.LocalizationService.T("Todo.Export.MenuItem"),
                Icon = new FontIcon { Glyph = "\uEDE1" }
            };
            exportTodoItem.Click += (_, _) =>
            {
                showTodoExportWhenClosed = true;
                pendingTodoExportAdapter = todoContent;
                pickerHandoff ??= AcquireCloseWidgetFlyoutHandoff();
            };
            flyout.Items.Add(exportTodoItem);
            flyout.Items.Add(new MenuFlyoutSeparator());
        }
        else if (CurrentContent is MusicWidgetContentAdapter)
        {
            MusicWidgetContextMenuBuilder.Append(
                flyout,
                SettingsService,
                App.Current.LocalizationService);
        }
        else if (CurrentContent is WeatherWidgetContentAdapter weather)
        {
            var app = App.Current;
            Features.Weather.WeatherWidgetContextMenuBuilder.Append(
                flyout,
                weather.ViewModel.PreferredLayout,
                weather.ViewModel.SetPreferredLayout,
                weather.ViewModel.AutoLocate,
                weather.ViewModel.AllowIpLocation,
                weather.ViewModel.RequestRelocation,
                weather.ViewModel.SetIpLocationConsent,
                app.FeatureWidgetsSettings,
                app.LocalizationService.T,
                weather.ViewModel.PlaceOptions(),
                weather.ViewModel.SelectPlace);
        }
        else if (CurrentContent is GlanceWidgetContentAdapter glance)
        {
            GlanceWidgetContextMenuBuilder.Append(
                flyout,
                glance.ViewModel,
                App.Current.LocalizationService);
        }
        else if (CurrentContent is CustomWidgetContentAdapter customContent)
        {
            CustomWidgetContextMenuBuilder.PopulateMenuItems(
                flyout,
                customContent,
                App.Current.LocalizationService,
                OpenHostSettings,
                widgetId => App.Current.ShowCustomWidgetStudio(widgetId));
        }

        var rename = new MenuFlyoutItem
        {
            Text = App.Current.LocalizationService.T("Common.Rename"),
            Icon = new FontIcon { Glyph = "\uE8AC" }
        };
        rename.Click += (_, _) =>
        {
            startRenameWhenClosed = true;
            pickerHandoff ??= AcquireCloseWidgetFlyoutHandoff();
        };
        flyout.Closed += (_, _) =>
        {
            try
            {
                if (startRenameWhenClosed)
                {
                    QueueInteractionGuardedFlyout(
                        pickerHandoff,
                        () =>
                        {
                            StartTitleRename();
                            return Task.CompletedTask;
                        });
                    pickerHandoff = null;
                }
                else if (showCloseWhenClosed)
                {
                    QueueCloseWidgetFlyout(closeWidgetFlyoutHandoff);
                    closeWidgetFlyoutHandoff = null;
                }
                else if (showForegroundColorPickerWhenClosed)
                {
                    QueueInteractionGuardedFlyout(
                        pickerHandoff,
                        () =>
                        {
                            ShowFlyoutWithInteraction(
                                BuildWidgetForegroundColorPickerFlyout(),
                                ContentWidgetShell);
                            return Task.CompletedTask;
                        });
                    pickerHandoff = null;
                }
                else if (showTitleIconCustomizerWhenClosed)
                {
                    QueueInteractionGuardedFlyout(
                        pickerHandoff,
                        () =>
                        {
                            ShowTitleIconCustomizer();
                            return Task.CompletedTask;
                        });
                    pickerHandoff = null;
                }
                else if (showBackgroundCustomizerWhenClosed)
                {
                    QueueInteractionGuardedFlyout(
                        pickerHandoff,
                        () =>
                        {
                            ShowWidgetBackgroundCustomizer();
                            return Task.CompletedTask;
                        });
                    pickerHandoff = null;
                }
                else if (showTodoExportWhenClosed && pendingTodoExportAdapter is { } exportAdapter)
                {
                    QueueInteractionGuardedFlyout(
                        pickerHandoff,
                        () => ShowTodoExportFlyoutAsync(exportAdapter));
                    pickerHandoff = null;
                }
            }
            finally
            {
                // The color toggle keeps this menu open (#437), so rename,
                // disable, or settings can still win the dismissal after the
                // picker handoff was armed. A handoff its branch did not
                // queue must release here, or the compact lease leaks and a
                // Smart capsule stays expanded forever.
                pickerHandoff?.Dispose();
                closeWidgetFlyoutHandoff?.Dispose();
            }
        };
        flyout.Items.Add(rename);

        // All per-widget appearance entries live under one top-level submenu
        // (Windows 11 keeps primary context commands few and grouped).
        // WidgetCustomIconAndBackgroundLiveUnderStyleMenu: the icon and
        // background customizers and their flyout handoffs are children of
        // this submenu, not top-level items.
        var styleMenu = new MenuFlyoutSubItem
        {
            Text = App.Current.LocalizationService.T("Widget.StyleMenu.Label"),
            Icon = new FontIcon { Glyph = "\uE790" }
        };

        var customizeIcon = new MenuFlyoutItem
        {
            Text = App.Current.LocalizationService.T("Widget.CustomIcon.MenuLabel"),
            Icon = new FontIcon { Glyph = "\uE890" }
        };
        customizeIcon.Click += (_, _) =>
        {
            showTitleIconCustomizerWhenClosed = true;
            // Same transition gap as the color picker chain: hold the
            // interaction until the customizer flyout takes over.
            pickerHandoff ??= AcquireCloseWidgetFlyoutHandoff();
        };
        styleMenu.Items.Add(customizeIcon);

        var customizeBackground = new MenuFlyoutItem
        {
            Text = App.Current.LocalizationService.T("Widget.CustomBackground.MenuLabel"),
            Icon = new FontIcon { Glyph = "\uE91B" }
        };
        customizeBackground.Click += (_, _) =>
        {
            showBackgroundCustomizerWhenClosed = true;
            // Same handoff chain as the icon customizer above.
            pickerHandoff ??= AcquireCloseWidgetFlyoutHandoff();
        };
        styleMenu.Items.Add(customizeBackground);

        styleMenu.Items.Add(WidgetBorderMenuBuilder.Create(
            App.Current.LocalizationService,
            _config,
            SetWidgetBorderModeOverride));

        styleMenu.Items.Add(WidgetChromeMenuBuilder.Create(
            _config,
            _descriptor,
            App.Current.LocalizationService,
            App.Current.WidgetManager,
            SetChromeModeOverride));

        LocalizationService foregroundLocalization = App.Current.LocalizationService;
        string? foregroundOverrideNotice = null;
        string? resetForegroundOverrideText = null;
        Action? resetForegroundOverrideAction = null;
        if (_config.WidgetKind == WidgetKind.Glance &&
            CurrentContent is GlanceWidgetContentAdapter glanceAdapter)
        {
            bool glanceOverridesWidgetForeground =
                (glanceAdapter.ViewModel.TextColorMode == GlanceTextColorMode.Adaptive &&
                 !glanceAdapter.ViewModel.HasExplicitWidgetForeground &&
                 glanceAdapter.ViewModel.HasVisibleCurrentImage &&
                 !WidgetBackgroundCustomization.HasCustomBackground(_config)) ||
                glanceAdapter.ViewModel.TextColorMode is GlanceTextColorMode.Light or GlanceTextColorMode.Dark;
            if (glanceOverridesWidgetForeground)
            {
                foregroundOverrideNotice = foregroundLocalization.T("Widget.Foreground.GlanceAdaptiveActive");
                resetForegroundOverrideText = foregroundLocalization.T("Widget.Foreground.SwitchGlanceToFollowWidget");
                resetForegroundOverrideAction = () =>
                    _ = glanceAdapter.ViewModel.SetTextColorModeAsync(GlanceTextColorMode.FollowWidget);
            }
        }

        styleMenu.Items.Add(WidgetForegroundMenuBuilder.Create(
            _config,
            foregroundLocalization,
            SetWidgetForegroundModeOverride,
            () =>
            {
                showForegroundColorPickerWhenClosed = true;
                // Hold the interaction across the flyout transition like the
                // close confirmation chain: without the handoff a Smart
                // capsule collapses between the menu closing and the color
                // picker opening.
                pickerHandoff ??= AcquireCloseWidgetFlyoutHandoff();
            },
            foregroundOverrideNotice,
            resetForegroundOverrideText,
            resetForegroundOverrideAction));
        flyout.Items.Add(styleMenu);

        flyout.Items.Add(WidgetCollapseMenuBuilder.Create(
            _config,
            SettingsService.Settings.WidgetCollapseBehavior,
            SettingsService.Settings.WidgetCompactExpansionDirection,
            App.Current.LocalizationService,
            SetCollapseBehaviorOverride,
            SetCompactExpansionDirectionOverride,
            ResetCompactWidthOverride));
        flyout.Items.Add(WidgetLockMenuBuilder.Create(
            App.Current.LocalizationService,
            _config.IsPositionLocked,
            _config.IsSizeLocked,
            SetPositionLocked,
            SetSizeLocked));

        // Hidden entirely on single-monitor systems, matching how Windows
        // hides commands that cannot apply; null must not reach Items.Add.
        if (WidgetScreenMenuBuilder.TryCreate(
                App.Current.LocalizationService,
                _config,
                ApplyScreenBinding) is { } screenMenu)
        {
            flyout.Items.Add(screenMenu);
        }

        if (_config.WidgetKind is WidgetKind.File)
        {
            flyout.Items.Add(
                FileWidgetFolderOpenBehaviorMenuBuilder.Create(
                    _config,
                    App.Current.LocalizationService,
                    SetFileWidgetFolderOpenBehaviorOverride));
        }

        WidgetGroupMenuBuilder.Append(
            flyout,
            _config,
            App.Current.WidgetManager,
            App.Current.LocalizationService);

        if (_config.WidgetKind is not WidgetKind.Custom)
        {
            flyout.Items.Add(WidgetSettingsMenuHelper.CreateMenuItem(
                _config.WidgetKind,
                App.Current.LocalizationService,
                beforeClick: flyout.Hide,
                widgetId: _config.Id));
        }

        flyout.Items.Add(new MenuFlyoutSeparator());
        var disableWidget = new MenuFlyoutItem
        {
            Text = GetFeatureWidgetCloseMenuText(),
            Icon = new FontIcon { Glyph = GetFeatureWidgetCloseMenuGlyph() }
        };
        WidgetDangerActionStyle.Apply(disableWidget);
        disableWidget.Click += (_, _) =>
        {
            showCloseWhenClosed = true;
            closeWidgetFlyoutHandoff ??=
                AcquireCloseWidgetFlyoutHandoff();
        };
        flyout.Items.Add(disableWidget);

        return flyout;
    }

    private void SetFileWidgetFolderOpenBehaviorOverride(
        string? behavior)
    {
        FileWidgetFolderOpenBehaviorNames.SetOverride(
            _config,
            behavior);
        SettingsService.UpdateWidget(_config);
        if (CurrentContent is FileWidgetContentAdapter fileSurface)
        {
            _ = fileSurface.ApplyFolderOpenBehaviorChangeAsync();
        }
    }

    private void ProvideWidgetActionsForContentMenu(
        WidgetHostContextMenuOpeningEventArgs e)
    {
        e.TitleStyleItem = WidgetChromeMenuBuilder.Create(
            _config,
            _descriptor,
            App.Current.LocalizationService,
            App.Current.WidgetManager,
            SetChromeModeOverride);

        bool showCloseWhenClosed = false;
        IDisposable? closeWidgetFlyoutHandoff = null;
        var closeWidget = new MenuFlyoutItem
        {
            Text = GetFeatureWidgetCloseMenuText(),
            Icon = new FontIcon { Glyph = GetFeatureWidgetCloseMenuGlyph() }
        };
        WidgetDangerActionStyle.Apply(closeWidget);
        closeWidget.Click += (_, _) =>
        {
            showCloseWhenClosed = true;
            closeWidgetFlyoutHandoff ??=
                AcquireCloseWidgetFlyoutHandoff();
        };
        e.Menu.Closed += (_, _) =>
        {
            try
            {
                if (showCloseWhenClosed)
                {
                    QueueCloseWidgetFlyout(closeWidgetFlyoutHandoff);
                    closeWidgetFlyoutHandoff = null;
                }
            }
            finally
            {
                closeWidgetFlyoutHandoff?.Dispose();
            }
        };
        e.CloseWidgetItem = closeWidget;
    }

    private string GetFeatureWidgetCloseMenuGlyph() => "\uE7E8";

    private string GetFeatureWidgetCloseMenuText()
    {
        LocalizationService localization = App.Current.LocalizationService;
        return _config.WidgetKind switch
        {
            WidgetKind.Glance => localization.Format(
                "Widget.FeatureWidget.DisableConfirmTitle",
                _config.Name),
            _ => localization.T("Widget.FeatureWidget.Disable")
        };
    }

    private Task ShowCloseWidgetFlyout(FrameworkElement target)
    {
        if (_isCloseWidgetPending ||
            App.Current.WidgetManager is not { } widgetManager)
        {
            return Task.CompletedTask;
        }

        return _config.WidgetKind == WidgetKind.File
            ? ShowFileWidgetCloseFlowAsync(widgetManager, target)
            : ShowFeatureWidgetCloseFlow(widgetManager, target);
    }

    private Task ShowFeatureWidgetCloseFlow(
        WidgetManager widgetManager,
        FrameworkElement target)
    {
        ShowFlyoutWithInteraction(
            CreateFeatureWidgetCloseFlyout(widgetManager),
            target);
        return Task.CompletedTask;
    }

    private async Task ShowFileWidgetCloseFlowAsync(
        WidgetManager widgetManager,
        FrameworkElement target)
    {
        // Bind the close decision and all later confirmations to the same
        // directory. The empty-folder shortcut never authorizes a recycle.
        long generation = WindowInteractionGeneration;
        var folder = await widgetManager.InspectManagedFolderForCloseAsync(_config.Id);
        if (!IsCurrentWindowInteraction(generation) || _isCloseWidgetPending)
        {
            return;
        }

        if (FileWidgetCloseFlowPolicy.ShouldCloseEmptyManagedFolderDirectly(
                folder is not null, folder?.EntryCount))
        {
            await ExecuteFileWidgetCloseActionAsync(
                WidgetRemovalAction.DeleteEmptyManagedFolder, folder);
            return;
        }

        ShowFlyoutWithInteraction(
            CreateFileWidgetCloseFlyout(folder),
            target);
    }

    private IDisposable AcquireCloseWidgetFlyoutHandoff()
    {
        BeginCompactInteraction();
        WidgetManager? widgetManager = App.Current.WidgetManager;
        widgetManager?.BeginWidgetInteraction(
            "content-close-confirmation-handoff");
        return new CloseWidgetFlyoutHandoff(this, widgetManager);
    }

    private void QueueCloseWidgetFlyout(IDisposable? interactionHandoff)
    {
        QueueInteractionGuardedFlyout(
            interactionHandoff,
            () => ShowCloseWidgetFlyout(ContentWidgetShell));
    }

    private void QueueInteractionGuardedFlyout(
        IDisposable? interactionHandoff,
        Func<Task> showAsync)
    {
        long generation = WindowInteractionGeneration;
        if (DispatcherQueue.TryEnqueue(async () =>
        {
            try
            {
                if (!IsCurrentWindowInteraction(generation))
                {
                    return;
                }

                // The show delegate acquires its own interaction (see
                // ShowFlyoutWithInteraction) before this handoff is released,
                // so a grouped Smart capsule cannot collapse between the two
                // MenuFlyouts.
                await showAsync();
            }
            catch (Exception ex)
            {
                App.Log($"[ContentWidget] Queued confirmation flyout failed: {ex}");
            }
            finally
            {
                interactionHandoff?.Dispose();
            }
        }))
        {
            return;
        }

        interactionHandoff?.Dispose();
    }

    private MenuFlyout CreateFeatureWidgetCloseFlyout(
        WidgetManager widgetManager)
    {
        LocalizationService localization = App.Current.LocalizationService;
        string confirmTitle = localization.Format("Widget.FeatureWidget.DisableConfirmTitle", _config.Name);
        string confirmActionText = localization.T("Widget.FeatureWidget.Disable");
        string confirmNote = localization.T("Widget.FeatureWidget.DisableConfirmNote");

        return WidgetCompactConfirmationMenuBuilder.CreateDeleteConfirmation(
            new WidgetCompactConfirmationOptions(
                confirmTitle,
                confirmActionText,
                async () =>
                {
                    if (_isCloseWidgetPending)
                    {
                        return;
                    }

                    _isCloseWidgetPending = true;
                    try
                    {
                        await DisableCurrentFeatureWidgetAsync(widgetManager);
                    }
                    finally
                    {
                        _isCloseWidgetPending = false;
                    }
                })
            {
                Message = confirmNote,
                MessageGlyph = "\uE946",
                CancelText = localization.T("Common.Cancel")
            });
    }

    private Task DisableCurrentFeatureWidgetAsync(WidgetManager widgetManager)
    {
        return _config.WidgetKind switch
        {
            WidgetKind.Glance => widgetManager.SetGlanceWidgetInstanceEnabledAsync(_config.Id, enabled: false),
            WidgetKind.Custom => widgetManager.SetCustomWidgetInstanceEnabledAsync(_config.Id, enabled: false),
            _ => widgetManager.SetFeatureWidgetEnabledAsync(
                _config.WidgetKind,
                enabled: false,
                reveal: false)
        };
    }

    private MenuFlyout CreateFileWidgetCloseFlyout(ManagedFolderCloseTarget? folder)
    {
        LocalizationService localization = App.Current.LocalizationService;
        var flyout = new MenuFlyout
        {
            ShouldConstrainToRootBounds = false
        };
        flyout.Items.Add(new MenuFlyoutItem
        {
            Text = localization.Format(
                "Widget.DeleteWidgetTitle",
                _config.Name),
            Icon = new FontIcon { Glyph = "\uE74D" },
            IsEnabled = false
        });
        flyout.Items.Add(new MenuFlyoutSeparator());

        if (folder is null)
        {
            flyout.Items.Add(new MenuFlyoutItem
            {
                Text = localization.T("Widget.DeleteWidgetNote"),
                Icon = new FontIcon { Glyph = "\uE946" },
                IsEnabled = false
            });
            flyout.Items.Add(CreateFileWidgetCloseAction(
                localization.T("Widget.DeleteWidgetConfirm"),
                WidgetRemovalAction.RemoveWidgetOnly));
            flyout.Items.Add(CreateFileWidgetCloseCancel(flyout));
            return flyout;
        }

        flyout.Items.Add(new MenuFlyoutItem
        {
            Text = localization.T("Widget.DeleteManagedInfo"),
            Icon = new FontIcon { Glyph = "\uE897" },
            IsEnabled = false
        });
        flyout.Items.Add(CreateFileWidgetCloseAction(
            localization.T("Widget.KeepManagedFolder"),
            WidgetRemovalAction.RemoveWidgetOnly,
            "\uE8B7",
            isDanger: false));
        flyout.Items.Add(CreateFileWidgetCloseAction(
            localization.T("Widget.MoveBackThenDeleteFolder"),
            WidgetRemovalAction.MoveManagedFolderContentsToDesktop,
            "\uE8CA",
            isDanger: false,
            folder: folder));
        long generation = WindowInteractionGeneration;
        bool confirmFolderRecycleWhenClosed = false;
        IDisposable? recycleConfirmationHandoff = null;
        var recycleFolder = new MenuFlyoutItem
        {
            Text = localization.T("Widget.DeleteFolderToRecycleBin"),
            Icon = new FontIcon { Glyph = "\uE74D" }
        };
        WidgetDangerActionStyle.Apply(recycleFolder);
        recycleFolder.Click += (_, _) =>
        {
            confirmFolderRecycleWhenClosed = true;
            // Hold the interaction across the flyout transition: without the
            // handoff a Smart capsule collapses as soon as this flyout closes,
            // and the recycle confirmation below never becomes visible.
            recycleConfirmationHandoff ??= AcquireCloseWidgetFlyoutHandoff();
        };
        flyout.Items.Add(recycleFolder);
        flyout.Closed += (_, _) =>
        {
            try
            {
                if (confirmFolderRecycleWhenClosed && IsCurrentWindowInteraction(generation))
                {
                    QueueInteractionGuardedFlyout(
                        recycleConfirmationHandoff,
                        () => ShowDeleteManagedFolderConfirmationAsync(folder));
                    recycleConfirmationHandoff = null;
                }
            }
            finally
            {
                recycleConfirmationHandoff?.Dispose();
            }
        };
        flyout.Items.Add(new MenuFlyoutSeparator());
        flyout.Items.Add(CreateFileWidgetCloseCancel(flyout));
        return flyout;
    }

    private MenuFlyoutItem CreateFileWidgetCloseAction(
        string text,
        WidgetRemovalAction removalAction,
        string glyph = "\uE74D",
        bool isDanger = true,
        ManagedFolderCloseTarget? folder = null)
    {
        var icon = new FontIcon { Glyph = glyph };
        var item = new MenuFlyoutItem
        {
            Text = text,
            Icon = icon
        };
        if (isDanger)
        {
            WidgetDangerActionStyle.Apply(item);
        }
        long generation = WindowInteractionGeneration;
        item.Click += async (_, _) =>
        {
            if (IsCurrentWindowInteraction(generation))
            {
                await ExecuteFileWidgetCloseActionAsync(removalAction, folder);
            }
        };
        return item;
    }

    private async Task ShowDeleteManagedFolderConfirmationAsync(ManagedFolderCloseTarget folder)
    {
        if (_isCloseWidgetPending ||
            string.IsNullOrWhiteSpace(_config.MappedFolderPath) ||
            RootGrid.XamlRoot is null)
        {
            return;
        }

        string folderPath = folder.FolderPath;
        string folderName = Path.GetFileName(folderPath.TrimEnd(
            Path.DirectorySeparatorChar,
            Path.AltDirectorySeparatorChar));
        if (string.IsNullOrWhiteSpace(folderName))
        {
            folderName = _config.Name;
        }

        // The confirmation flyout cannot soft-wrap, so a full path tail-truncates
        // and hides the folder name; the message shows parent\name instead and
        // falls back to the bare name when even that exceeds the widest
        // single-line CJK budget.
        string parentName = Path.GetFileName(
            Path.GetDirectoryName(folderPath.TrimEnd('\\', '/')) ?? string.Empty);
        string displayPath = string.IsNullOrEmpty(parentName)
            ? folderName
            : $"{parentName}\\{folderName}";
        if (displayPath.Length > 48)
        {
            displayPath = folderName;
        }

        long generation = WindowInteractionGeneration;
        int? itemCount = await CountTopLevelFolderEntriesAsync(folderPath);
        if (!IsCurrentWindowInteraction(generation) || _isCloseWidgetPending)
        {
            return;
        }

        LocalizationService localization = App.Current.LocalizationService;
        string message = itemCount is int count
            ? localization.Format(
                "Widget.DeleteManagedFolderConfirmMessage",
                count,
                displayPath)
            : localization.Format(
                "Widget.DeleteManagedFolderConfirmMessageUnknownCount",
                displayPath);
        MenuFlyout confirmation =
            WidgetCompactConfirmationMenuBuilder.CreateDeleteConfirmation(
            new WidgetCompactConfirmationOptions(
                localization.Format(
                "Widget.DeleteManagedFolderConfirmTitle",
                folderName),
                localization.T("Widget.MoveToRecycleBin"),
                () => IsCurrentWindowInteraction(generation)
                    ? ExecuteFileWidgetCloseActionAsync(WidgetRemovalAction.DeleteManagedFolder, folder)
                    : Task.CompletedTask)
            {
                Message = message,
                MessageGlyph = "\uE946",
                CancelText = localization.T("Common.Cancel"),
                CancelFirst = true
            });
        ShowFlyoutWithInteraction(confirmation, ContentWidgetShell);
    }

    private static Task<int?> CountTopLevelFolderEntriesAsync(
        string folderPath)
    {
        return Task.Run<int?>(() =>
        {
            try
            {
                return Directory.Exists(folderPath)
                    ? Directory.EnumerateFileSystemEntries(folderPath).Count()
                    : null;
            }
            catch
            {
                return null;
            }
        });
    }

    private async Task ExecuteFileWidgetCloseActionAsync(
        WidgetRemovalAction removalAction,
        ManagedFolderCloseTarget? folder)
    {
        if (_isCloseWidgetPending ||
            App.Current.WidgetManager is not { } widgetManager)
        {
            return;
        }

        _isCloseWidgetPending = true;
        InvalidateWindowInteractions();
        long generation = WindowInteractionGeneration;
        string widgetId = _config.Id;
        try
        {
            // RemoveWidgetOnly can run all the way to HWND teardown synchronously
            // when animations are disabled. Leave the menu callback first.
            await Task.Yield();
            if (!IsCurrentWindowInteraction(generation) || _config.Id != widgetId)
            {
                return;
            }

            InteractionBreadcrumbRecorder.Record("file-remove", $"{removalAction} hwnd=0x{HWnd.ToInt64():X}");
            await widgetManager.RemoveWidgetCoreAsync(widgetId, removalAction, HWnd, folder);
        }
        catch (ManagedFolderNeedsConfirmationException) when (folder is not null)
        {
            // A writer arrived after the empty check. The manager has already
            // restored the watchers. Go straight to the choices, never retry
            // the automatic path or promote it to whole-folder deletion.
            if (IsCurrentWindowInteraction(generation) && _config.Id == widgetId)
            {
                ShowFlyoutWithInteraction(CreateFileWidgetCloseFlyout(folder), ContentWidgetShell);
            }
        }
        catch (Exception ex)
        {
            App.Log(
                $"[ContentWidget] Close widget failed id={widgetId}: {ex}");
            if (IsClosing || _config.Id != widgetId)
            {
                return;
            }

            // Same window-clipping problem as the title-rename failure: a
            // ContentDialog inside a small widget window gets cut off, so
            // surface the failure as in-widget feedback instead.
            ContentWidgetShell.ShowFeedback(new WidgetFeedbackRequest(
                App.Current.LocalizationService.Format(
                    "Widget.DeleteWidgetFailedWithReason",
                    ex.Message),
                WidgetFeedbackSeverity.Error,
                "widget-delete-error"));
        }
        finally
        {
            _isCloseWidgetPending = false;
        }
    }

    private MenuFlyoutItem CreateFileWidgetCloseCancel(MenuFlyout flyout)
    {
        var item = new MenuFlyoutItem
        {
            Text = App.Current.LocalizationService.T("Common.Cancel"),
            Icon = new FontIcon { Glyph = "\uE711" }
        };
        item.Click += (_, _) => flyout.Hide();
        return item;
    }

    private void SetChromeModeOverride(WidgetChromeMode mode)
    {
        if (App.Current.WidgetManager is { } manager &&
            manager.IsWidgetGrouped(_config.Id))
        {
            if (manager.SetWidgetGroupChromeMode(_config, mode))
            {
                ApplyAppearancePreview();
            }
            return;
        }

        WidgetChromeModeNames.SetOverrideMode(_config, mode);
        SettingsService.UpdateWidget(_config);
        ApplyAppearancePreview();
    }

    private void SetWidgetBorderModeOverride(string? mode)
    {
        WidgetBorderCustomization.SetModeOverride(_config, mode);
        SettingsService.UpdateWidget(_config);
        ApplyAppearancePreview();
    }

    private static ToggleMenuFlyoutItem CreateToggleMenuItem(string text, string glyph, bool isChecked, Action<bool> applyValue)
    {
        var item = new ToggleMenuFlyoutItem
        {
            Text = text,
            Icon = new FontIcon { Glyph = glyph },
            IsChecked = isChecked
        };
        item.Click += (_, _) => applyValue(item.IsChecked);
        return item;
    }

    private void SetPositionLocked(bool value)
    {
        if (_config.IsPositionLocked == value)
        {
            return;
        }

        _config.IsPositionLocked = value;
        SettingsService.UpdateWidget(_config);
        SynchronizeWidgetGroupLayout();
        ApplyLockActionIconState();
    }

    private void ApplyScreenBinding(WidgetScreenBindingMode mode, string? boundScreenId)
    {
        if (_config.ScreenBindingMode == mode &&
            string.Equals(_config.BoundScreenId, boundScreenId, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        // SafeFireAndForget keeps the observed-and-log failure semantics of a
        // discarded task without letting an unobserved fault crash the app.
        if (App.Current?.WidgetManager is { } widgetManager)
        {
            App.SafeFireAndForget(
                () => widgetManager.ApplyScreenBindingAsync(_config.Id, mode, boundScreenId));
        }
    }

    private void SetSizeLocked(bool value)
    {
        if (_config.IsSizeLocked == value)
        {
            return;
        }

        _config.IsSizeLocked = value;
        SettingsService.UpdateWidget(_config);
        SynchronizeWidgetGroupLayout();
        ApplyLockActionIconState();
    }

    // ── Title rename ───────────────────────────────────────────

    private void StartTitleRename()
    {
        if (!Visible ||
            IsClosing ||
            IsHideAnimationRunning ||
            IsTrayHideInputSuppressed ||
            IsDragging ||
            IsResizing ||
            ContentWidgetShell.TitleEditorContent is not null)
        {
            return;
        }

        if (IsWidgetCollapsed)
        {
            PrepareSurfaceForExternalInteraction();
        }

        _isCancellingTitleRename = false;
        _titleRenameOpenedAtTick = Environment.TickCount64;
        _titleRenameInitialText = _titleViewModel.DisplayName;
        BeginCompactInteraction();
        App.Current.WidgetManager?.BeginWidgetInteraction("content-title-rename-opened");
        var editor = CreateTitleRenameEditor();
        ContentWidgetShell.TitleEditorContent = editor;
        HoldTemporaryTopMost();
        ActivateForTitleRename();
        InlineEditorFocus.FocusWhenLoaded(
            editor,
            static focused => focused.SelectAll(),
            DispatcherQueue,
            "ContentTitleRename");
    }

    private void ActivateForTitleRename()
    {
        AppWindow.Show();
        ActivateForKeyboardInput("widget-title-rename", expectTextInput: true);
    }

    private TextBox CreateTitleRenameEditor()
    {
        var localization = App.Current.LocalizationService;
        double titleWidth = ContentWidgetShell.TitleTextElement.ActualWidth > 0
            ? ContentWidgetShell.TitleTextElement.ActualWidth + 36
            : (_titleViewModel.DisplayName.Length * 9.5) + 36;

        var editor = new TextBox
        {
            Text = _titleViewModel.DisplayName,
            PlaceholderText = localization.T("Widget.TitlePlaceholder"),
            Width = Math.Clamp(titleWidth, 120, 220),
            MaxWidth = 220,
            FontSize = Math.Max(ContentWidgetShell.TitleTextElement.FontSize - 1, 11),
            Style = GetTextBoxStyleResource("WidgetTitleRenameTextBoxStyle"),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center
        };

        DeskBox.Helpers.ImeCompositionGuard.AttachAncestors(editor);
        editor.KeyDown += TitleRenameEditor_KeyDown;
        editor.LostFocus += TitleRenameEditor_LostFocus;
        return editor;
    }

    private static Style? GetTextBoxStyleResource(string resourceKey)
    {
        return Application.Current.Resources.TryGetValue(resourceKey, out object? resource) && resource is Style style
            ? style
            : null;
    }

    private async void TitleRenameEditor_LostFocus(object sender, RoutedEventArgs e)
    {
        if (_isCancellingTitleRename)
        {
            _isCancellingTitleRename = false;
            return;
        }

        if (DeskBox.Helpers.TransientInputFocusGuard.ShouldDeferInlineEditorBlurCommit(
                sender as Control,
                _titleRenameOpenedAtTick,
                HWnd,
                () => ReferenceEquals(ContentWidgetShell.TitleEditorContent, sender),
                () => CommitTitleRenameAsync(initiatedByBlur: true)))
        {
            return;
        }

        await CommitTitleRenameAsync(initiatedByBlur: true);
    }

    private async void TitleRenameEditor_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (DeskBox.Helpers.ImeCompositionGuard.IsImeCompositionKeyEvent(e))
        {
            return;
        }

        if (e.Key == Windows.System.VirtualKey.Enter)
        {
            await CommitTitleRenameAsync(initiatedByBlur: false);
            e.Handled = true;
        }
        else if (e.Key == Windows.System.VirtualKey.Escape)
        {
            CancelTitleRename();
            e.Handled = true;
        }
    }

    private async Task CommitTitleRenameAsync(bool initiatedByBlur = false)
    {
        if (_isCommittingTitleRename ||
            ContentWidgetShell.TitleEditorContent is not TextBox editor)
        {
            return;
        }

        if (DeskBox.Helpers.WidgetTitleRenamePolicy.ShouldSkipCommitAsUnchanged(
                editor.Text,
                _titleRenameInitialText))
        {
            CompleteTitleRename("content-title-rename-unchanged");
            return;
        }

        string newName = editor.Text.Trim();
        _isCommittingTitleRename = true;
        try
        {
            await App.Current.WidgetManager!.RenameWidgetAsync(_config.Id, newName);
            _titleViewModel.RefreshDisplayName();
            CompleteTitleRename("content-title-rename-committed");
        }
        catch (Exception ex)
        {
            App.Log(
                $"[ContentWidget] Title rename failed id={_config.Id} blur={initiatedByBlur}: {ex.Message}");
            ContentWidgetShell.ShowFeedback(new WidgetFeedbackRequest(
                App.Current.LocalizationService.Format(
                    "Widget.RenameFailedWithReason",
                    ex.Message),
                WidgetFeedbackSeverity.Error,
                "widget-title-rename-error"));

            bool ownsForeground = HWnd != IntPtr.Zero &&
                                  Win32Helper.GetForegroundWindow() == HWnd;
            if (!DeskBox.Helpers.WidgetTitleRenamePolicy.ShouldKeepEditorOpenAfterFailure(
                    initiatedByBlur,
                    Visible,
                    IsClosing,
                    IsHideAnimationRunning || IsTrayHideInputSuppressed,
                    ownsForeground))
            {
                CompleteTitleRename("content-title-rename-blur-reverted");
                return;
            }

            _titleRenameOpenedAtTick = Environment.TickCount64;
            InlineEditorFocus.FocusWhenLoaded(
                editor,
                static focused => focused.SelectAll(),
                DispatcherQueue,
                "ContentTitleRename");
        }
        finally
        {
            _isCommittingTitleRename = false;
        }
    }

    private void CancelTitleRename()
    {
        _isCancellingTitleRename = true;
        CompleteTitleRename("content-title-rename-canceled");
    }

    private void CompleteTitleRename(string reason)
    {
        if (ContentWidgetShell.TitleEditorContent is TextBox editor)
        {
            editor.KeyDown -= TitleRenameEditor_KeyDown;
            editor.LostFocus -= TitleRenameEditor_LostFocus;
        }

        ContentWidgetShell.TitleEditorContent = null;
        EndCompactInteraction();
        App.Current.WidgetManager?.EndWidgetInteraction(reason);
        if (App.Current.WidgetManager is { WidgetsRaisedFromTray: true })
        {
            return;
        }

        RestoreDesktopLayerFromManager();
    }

    private void ShowTitleIconCustomizer()
    {
        ShowFlyoutWithInteraction(
            BuildTitleIconCustomizerFlyout(ShowTitleIconCustomizer),
            ContentWidgetShell);
    }

    private void ShowWidgetBackgroundCustomizer()
    {
        ShowFlyoutWithInteraction(
            BuildWidgetBackgroundCustomizerFlyout(ShowWidgetBackgroundCustomizer),
            ContentWidgetShell);
    }

    private void ShowFlyoutWithInteraction(FlyoutBase flyout, FrameworkElement target, Windows.Foundation.Point? position = null, FlyoutPlacementMode? placement = null)
    {
        BeginCompactInteraction();
        App.Current.WidgetManager?.BeginWidgetInteraction("content-flyout-opened");
        flyout.Closed += (_, _) =>
        {
            EndCompactInteraction();
            App.Current.WidgetManager?.EndWidgetInteraction("content-flyout-closed");
            if (App.Current.WidgetManager is { WidgetsRaisedFromTray: true })
            {
                return;
            }

            RestoreDesktopLayerFromManager();
        };

        try
        {
            if (position is Windows.Foundation.Point point && placement is FlyoutPlacementMode placedMode)
            {
                flyout.ShowAt(
                    target,
                    new FlyoutShowOptions { Position = point, Placement = placedMode });
            }
            else if (position is Windows.Foundation.Point posOnly)
            {
                flyout.ShowAt(
                    target,
                    new FlyoutShowOptions { Position = posOnly });
            }
            else if (placement is FlyoutPlacementMode modeOnly)
            {
                flyout.ShowAt(
                    target,
                    new FlyoutShowOptions { Placement = modeOnly });
            }
            else
            {
                flyout.ShowAt(target);
            }
        }
        catch (Exception ex)
        {
            // ShowAt can throw after the interaction pair above was taken
            // (e.g. a torn-down XamlRoot during window closing). Without this
            // rollback the compact lease leaks and a Smart capsule stays
            // expanded forever; a failed show never raises Closed.
            EndCompactInteraction();
            App.Current.WidgetManager?.EndWidgetInteraction("content-flyout-show-failed");
            App.Log($"[ContentWidget] Flyout show failed: {ex}");
        }
    }

    private sealed class CloseWidgetFlyoutHandoff : IDisposable
    {
        private ContentWidgetWindow? _owner;
        private WidgetManager? _widgetManager;

        public CloseWidgetFlyoutHandoff(
            ContentWidgetWindow owner,
            WidgetManager? widgetManager)
        {
            _owner = owner;
            _widgetManager = widgetManager;
        }

        public void Dispose()
        {
            ContentWidgetWindow? owner = Interlocked.Exchange(ref _owner, null);
            WidgetManager? widgetManager = Interlocked.Exchange(
                ref _widgetManager,
                null);
            if (owner is null)
            {
                return;
            }

            owner.EndCompactInteraction();
            widgetManager?.EndWidgetInteraction(
                "content-close-confirmation-handoff-completed");
        }
    }

    public void ShowFeedback(Models.WidgetFeedbackRequest request) =>
        ContentWidgetShell.ShowFeedback(request);

    private void PopulateClipboardMoreMenuItems(
        MenuFlyout flyout,
        ClipboardWidgetContentAdapter clipboardContent)
    {
        var localization = App.Current.LocalizationService;
        bool isPaused = clipboardContent.ViewModel.IsPaused;
        bool isCompactView = clipboardContent.ViewModel.IsCompactViewMode;

        var viewModeSubMenu = new MenuFlyoutSubItem
        {
            Text = localization.T("Clipboard.ViewMode.Title"),
            Icon = new FontIcon { Glyph = "\uE8FD" }
        };

        var standardModeItem = new RadioMenuFlyoutItem
        {
            Text = localization.T("Clipboard.ViewMode.Standard"),
            GroupName = "ClipboardViewMode",
            IsChecked = !isCompactView
        };
        standardModeItem.Click += (_, _) =>
        {
            flyout.Hide();
            clipboardContent.ViewModel.SetViewMode(ClipboardSettingsSlice.ViewModeStandard);
        };

        var compactModeItem = new RadioMenuFlyoutItem
        {
            Text = localization.T("Clipboard.ViewMode.Compact"),
            GroupName = "ClipboardViewMode",
            IsChecked = isCompactView
        };
        compactModeItem.Click += (_, _) =>
        {
            flyout.Hide();
            clipboardContent.ViewModel.SetViewMode(ClipboardSettingsSlice.ViewModeCompact);
        };

        viewModeSubMenu.Items.Add(standardModeItem);
        viewModeSubMenu.Items.Add(compactModeItem);
        flyout.Items.Add(viewModeSubMenu);

        string currentTabMode = clipboardContent.ViewModel.TabDisplayMode;
        var tabDisplaySubMenu = new MenuFlyoutSubItem
        {
            Text = localization.T("Clipboard.Settings.TabDisplayMode.Title"),
            Icon = new FontIcon { Glyph = "\uE8EF" }
        };

        void AddTabDisplayOption(string modeValue, string labelKey)
        {
            var optionItem = new RadioMenuFlyoutItem
            {
                Text = localization.T(labelKey),
                GroupName = "ClipboardTabDisplayMode",
                IsChecked = string.Equals(currentTabMode, modeValue, StringComparison.Ordinal)
            };
            optionItem.Click += (_, _) =>
            {
                flyout.Hide();
                clipboardContent.ViewModel.SetTabDisplayMode(modeValue);
            };
            tabDisplaySubMenu.Items.Add(optionItem);
        }

        AddTabDisplayOption(ClipboardSettingsSlice.TabDisplayIconAndText, "Clipboard.Settings.TabDisplayMode.IconAndText");
        AddTabDisplayOption(ClipboardSettingsSlice.TabDisplayIconOnly, "Clipboard.Settings.TabDisplayMode.IconOnly");
        AddTabDisplayOption(ClipboardSettingsSlice.TabDisplayTextOnly, "Clipboard.Settings.TabDisplayMode.TextOnly");
        flyout.Items.Add(tabDisplaySubMenu);

        bool isQueueActive = clipboardContent.ViewModel.IsPasteQueueActive;
        var pasteQueueItem = new MenuFlyoutItem
        {
            Text = localization.T(
                isQueueActive
                    ? "Clipboard.PasteQueue.StopTooltip"
                    : "Clipboard.PasteQueue.StartTooltip"),
            Icon = new FontIcon { Glyph = "\uE8B5" }
        };
        pasteQueueItem.Click += (_, _) =>
        {
            flyout.Hide();
            clipboardContent.ViewModel.ToggleLivePasteQueue();
        };
        flyout.Items.Add(pasteQueueItem);

        bool isMultiSelect = clipboardContent.ViewModel.IsMultiSelectMode;
        var multiSelectItem = new MenuFlyoutItem
        {
            Text = localization.T(
                isMultiSelect
                    ? "Clipboard.Action.ExitMultiSelect"
                    : "Clipboard.Action.EnterMultiSelect"),
            Icon = new FontIcon { Glyph = "\uE762" }
        };
        multiSelectItem.Click += (_, _) =>
        {
            flyout.Hide();
            if (isMultiSelect)
            {
                clipboardContent.ViewModel.ExitMultiSelectMode();
            }
            else
            {
                clipboardContent.ViewModel.EnterMultiSelectMode();
            }
        };
        flyout.Items.Add(multiSelectItem);

        string currentDoubleCopy = App.Current.SettingsService.Settings.Clipboard.ClipboardDoubleCopyAction;
        var doubleCopySubMenu = new MenuFlyoutSubItem
        {
            Text = localization.T("Settings.Clipboard.DoubleCopy.Title"),
            Icon = new FontIcon { Glyph = "\uE8C8" }
        };

        void AddDoubleCopyOption(string key, string value)
        {
            var radio = new RadioMenuFlyoutItem
            {
                Text = localization.T(key),
                GroupName = "ClipboardDoubleCopyAction",
                IsChecked = string.Equals(currentDoubleCopy, value, StringComparison.OrdinalIgnoreCase)
            };
            radio.Click += async (_, _) =>
            {
                flyout.Hide();
                App.Current.SettingsService.MutateGraphUnderLock(
                    () => App.Current.SettingsService.Settings.Clipboard.ClipboardDoubleCopyAction = value);
                await App.Current.SettingsService.SaveAsync();
            };
            doubleCopySubMenu.Items.Add(radio);
        }

        AddDoubleCopyOption("Settings.Clipboard.DoubleCopy.None", ClipboardSettingsSlice.DoubleCopyNone);
        AddDoubleCopyOption("Settings.Clipboard.DoubleCopy.Pin", ClipboardSettingsSlice.DoubleCopyPin);
        AddDoubleCopyOption("Settings.Clipboard.DoubleCopy.SaveToQuickCapture", ClipboardSettingsSlice.DoubleCopyQuickCapture);
        flyout.Items.Add(doubleCopySubMenu);

        var pauseItem = new MenuFlyoutItem
        {
            Text = localization.T(isPaused ? "Clipboard.Action.ResumeCapture" : "Clipboard.Action.PauseCapture"),
            Icon = new FontIcon { Glyph = isPaused ? "\uE768" : "\uE769" }
        };
        pauseItem.Click += (_, _) =>
        {
            flyout.Hide();
            clipboardContent.ViewModel.TogglePause();
        };
        flyout.Items.Add(pauseItem);

        var clearItem = new MenuFlyoutItem
        {
            Text = localization.T("Clipboard.Action.ClearUnpinned"),
            Icon = new FontIcon { Glyph = "\uE74D" },
            IsEnabled = clipboardContent.ViewModel.TotalItemCount > 0
        };
        clearItem.Click += async (_, _) =>
        {
            flyout.Hide();
            int removed = await clipboardContent.ViewModel.ClearUnpinnedAsync();
            if (removed > 0)
            {
                ContentWidgetShell.ShowFeedback(new WidgetFeedbackRequest(
                    localization.Format("Clipboard.Feedback.ClearedCount", removed),
                    WidgetFeedbackSeverity.Info,
                    "clipboard-cleared"));
            }
        };
        flyout.Items.Add(clearItem);
        flyout.Items.Add(new MenuFlyoutSeparator());
    }

    private async Task ShowTodoExportFlyoutAsync(TodoWidgetContentAdapter todoContent)
    {
        LocalizationService loc = App.Current.LocalizationService;
        IReadOnlyList<TodoItem> items;
        TodoExportStatusScope initialScope;
        try
        {
            (items, initialScope) = await todoContent.PrepareExportSnapshotAsync();
        }
        catch (Exception ex)
        {
            App.Log($"[TodoExport] Failed to snapshot Todo items: {ex}");
            ContentWidgetShell.ShowFeedback(new WidgetFeedbackRequest(
                loc.Format("Todo.Export.Status.Failed", ex.Message),
                WidgetFeedbackSeverity.Error,
                "todo-export-failed"));
            return;
        }

        if (items.Count == 0)
        {
            ContentWidgetShell.ShowFeedback(new WidgetFeedbackRequest(
                loc.T("Todo.Export.NoTasksInStore"),
                WidgetFeedbackSeverity.Info,
                "todo-export-empty"));
            return;
        }

        if (WidgetEditorPopoverWindow.TryConsumeToggleOrCloseExisting(
                HWnd,
                "todo-widget-export"))
        {
            return;
        }

        var panel = new DeskBox.Controls.Todo.TodoExportPanel(
            items,
            loc,
            initialScope,
            isSelectionSubset: false,
            showFlyoutChrome: true);

        var exportPopover = new WidgetEditorPopoverWindow(
            HWnd,
            loc.T("Todo.Export.DialogTitle"));

        bool exportStarted = false;
        panel.CancelRequested += (_, _) => exportPopover.ClosePopover(restoreOwnerForeground: true);
        panel.ExportRequested += async (_, _) =>
        {
            if (exportStarted || !panel.CanExport)
            {
                return;
            }

            exportStarted = true;
            TodoExportOptions chosenOptions = panel.CurrentOptions;
            TodoItem[] itemsToExport = panel.CurrentPreview.Items.ToArray();
            IDisposable pickerLease = AcquireCloseWidgetFlyoutHandoff();
            try
            {
                exportPopover.HandoffToExternalDialogAndClose();
                string? savedPath = await DeskBox.Controls.Todo.TodoExportWorkflow.PickAndExportAsync(
                    HWnd,
                    itemsToExport,
                    chosenOptions,
                    loc);

                if (!string.IsNullOrWhiteSpace(savedPath))
                {
                    ContentWidgetShell.ShowFeedback(new WidgetFeedbackRequest(
                        loc.Format("Todo.Export.Status.Exported", itemsToExport.Length),
                        WidgetFeedbackSeverity.Success,
                        "todo-export-succeeded",
                        loc.T("Todo.Export.Action.OpenFile"),
                        () =>
                        {
                            DeskBox.Controls.Todo.TodoExportWorkflow.OpenExportedFile(savedPath);
                            return Task.CompletedTask;
                        }));
                }
            }
            catch (Exception ex)
            {
                App.Log($"[TodoExport] Widget export failed: {ex}");
                ContentWidgetShell.ShowFeedback(new WidgetFeedbackRequest(
                    loc.Format("Todo.Export.Status.Failed", ex.Message),
                    WidgetFeedbackSeverity.Error,
                    "todo-export-failed"));
            }
            finally
            {
                exportPopover.ClosePopover(restoreOwnerForeground: false);
                pickerLease.Dispose();
            }
        };

        FrameworkElement targetAnchor = ContentWidgetShell.IsCollapsed
            ? ContentWidgetShell
            : (ContentWidgetShell.TitleBar is { IsLoaded: true, Visibility: Visibility.Visible, ActualHeight: > 0 } titleBar
                ? titleBar
                : ContentWidgetShell);

        exportPopover.ShowAnchored(
            targetAnchor,
            panel,
            WidgetPopoverPlacement.BottomRight,
            minWidthDip: 372,
            maxWidthDip: 392,
            logScope: "TodoWidgetExport",
            logicalKey: "todo-widget-export");
    }

    // ── Color helpers ──────────────────────────────────────────
}
