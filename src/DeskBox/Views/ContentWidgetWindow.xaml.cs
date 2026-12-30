using DeskBox.Contracts;
using DeskBox.Controls;
using DeskBox.Controls.WidgetContents;
using DeskBox.Helpers;
using DeskBox.Models;
using DeskBox.Platform;
using DeskBox.Services;
using DeskBox.ViewModels;
using System.ComponentModel;
using Microsoft.UI;
using Microsoft.UI.Composition;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Input;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Graphics;
using WinRT;
using WinRT.Interop;

namespace DeskBox.Views;

/// <summary>
/// Lightweight host window for future non-file widget content.
/// User-facing creation remains gated by WidgetRegistry.
/// </summary>
public sealed partial class ContentWidgetWindow : WidgetWindowBase, IDesktopWidgetWindow
{
    private WidgetConfig _config;
    private WidgetContentDescriptor _descriptor;
    private readonly WidgetChromeModeResolver _chromeModeResolver;
    private readonly WidgetShellContentHost _contentHost;
    private readonly ContentWidgetTitleViewModel _titleViewModel;
    private readonly Task _contentLoadTask;
    private const int RevealCompletedBackgroundDelayMs = 240;
    private readonly Dictionary<string, IWidgetContent> _cachedGroupContents =
        new(StringComparer.Ordinal);
    private readonly LinkedList<string> _cachedGroupContentOrder = [];

    private bool _isHidePrepared;
    private bool _hideInProgress;
    private bool _isCommittingTitleRename;
    private bool _isCancellingTitleRename;
    private long _titleRenameOpenedAtTick;
    private string _titleRenameInitialText = string.Empty;
    private bool _compactPresentationRefreshQueued;
    private INotifyPropertyChanged? _compactPresentationSource;
    private IWidgetFeedbackSource? _feedbackSource;
    private IWidgetHostContextMenuSource? _hostContextMenuSource;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _autoRestoreTimer;

    private bool _isVisibleOnDesktop;
    private int _contentVisibilityGeneration;
    private int _queuedContentRevealGeneration = -1;

    public ContentWidgetWindow(
        WidgetConfig config,
        IWidgetContent content,
        SettingsService settingsService,
        WidgetContentDescriptor descriptor)
    {
        _config = config;
        _descriptor = descriptor;
        _chromeModeResolver = new WidgetChromeModeResolver(settingsService);

        InitializeComponent();

        SettingsService = settingsService;
        HWnd = WindowNative.GetWindowHandle(this);
        var windowId = Win32Interop.GetWindowIdFromWindow(HWnd);
        AppWindow = AppWindow.GetFromWindowId(windowId);
        Diagnostics = new WidgetWindowDiagnostics("Content", _config, () => HWnd);
        TrayAnimation = new WidgetTrayAnimationController(
            AppWindow,
            RootGrid,
            DispatcherQueue,
            HWnd,
            GetCurrentAnimationBounds,
            LogTrayWindow);
        _contentHost = new WidgetShellContentHost(
            ContentWidgetShell,
            TryRetainGroupContent);

        _titleViewModel = new ContentWidgetTitleViewModel(_config, settingsService);
        ContentWidgetShell.DataContext = _titleViewModel;
        ApplyTitleIdentity(_config, descriptor, content);
        ContentWidgetShell.ShowHoverButtons = settingsService.Settings.ShowHoverButtons;
        ContentWidgetShell.IsTitleEditable = true;
        ApplyLocalizedTitleActionTooltips();

        ConfigureWindowCore();
        ApplyTitleBarLayout();
        SetupEventHandlers();
        
        // ✅ Set initial title
        this.Title = App.Current.LocalizationService.T("Window.ContentWidget.Title");
        
        _contentLoadTask = LoadContentAsync(content);

        App.Current.LocalizationService.LanguageChanged += OnLanguageChanged;
    }

    // ── Abstract member overrides ──────────────────────────────

    public override WidgetConfig Config => _config;
    protected override double WidgetOpacity => SettingsService.Settings.WidgetOpacity;
    protected override bool IsWidgetVisible => Visible && !_hideInProgress;
    protected override bool IsWindowVisibleForBackdrop => Visible || IsHideAnimationRunning;
    protected override FrameworkElement RootElement => RootGrid;
    protected override WidgetShell WidgetShellControl => ContentWidgetShell;
    protected override string LogPrefix => "Content";
    protected override bool IsSizeLocked => _config.IsSizeLocked;
    protected override bool IsPositionLocked => _config.IsPositionLocked;
    protected override bool IsCollapsedContentHibernated =>
        _contentHost.IsCurrentContentHibernated &&
        !HasMaterializedCachedGroupContentViews;
    protected override bool TryHibernateCollapsedContent() =>
        _contentHost.TryHibernateCurrentContentView() |
        HibernateCollapsedInactiveGroupContents() > 0;
    protected override bool EnsureCollapsedContentViewAttached() =>
        _contentHost.EnsureCurrentContentViewAttached();
    protected override bool IsCompactExpansionWarmupContentReady =>
        _contentHost.CurrentContent is not null;

    private bool DoesWindowOwnActiveInlineInput()
    {
        if (HWnd == IntPtr.Zero || IsClosing)
        {
            return false;
        }

        IntPtr fg = Win32Helper.GetForegroundWindow();
        if (fg == IntPtr.Zero)
        {
            return false;
        }

        return fg == HWnd ||
               WidgetEditorPopoverWindow.IsPopoverOwnedBy(fg, HWnd) ||
               TransientInputFocusGuard.IsWindowsTextInputExperienceWindow(fg) ||
               TransientInputFocusGuard.IsCurrentProcessPopupBridge(fg);
    }

    protected override bool HasBlockingFlyoutOpen() =>
        base.HasBlockingFlyoutOpen() ||
        CurrentContent is FileWidgetContentAdapter
        {
            IsStackPopoverBlockingSurfaceOpen: true
        } ||
        (CurrentContent is FileWidgetContentAdapter
        {
            HasActiveInlineRename: true
        } && DoesWindowOwnActiveInlineInput()) ||
        CurrentContent is FileWidgetContentAdapter
        {
            HasActiveSystemContextMenu: true
        } ||
        CurrentContent is FileWidgetContentAdapter
        {
            HasActiveInternalPointerInteraction: true
        } ||
        (CurrentContent is TodoWidgetContentAdapter
        {
            HasActiveInlineEdit: true
        } && DoesWindowOwnActiveInlineInput()) ||
        (CurrentContent is TodoWidgetContentAdapter
        {
            HasActiveInlineOverlay: true
        } && DoesWindowOwnActiveInlineInput()) ||
        CurrentContent is TodoWidgetContentAdapter
        {
            HasActiveReorderDrag: true
        } ||
        CurrentContent is TodoWidgetContentAdapter
        {
            HasActiveInternalPointerInteraction: true
        } ||
        CurrentContent is QuickCaptureWidgetContentAdapter
        {
            HasActiveReorderDrag: true
        } ||
        (CurrentContent is QuickCaptureWidgetContentAdapter
        {
            HasActiveInlineOverlay: true
        } && DoesWindowOwnActiveInlineInput()) ||
        CurrentContent is MusicWidgetContentAdapter
        {
            HasActiveInternalPointerInteraction: true
        } ||
        CurrentContent is CustomWidgetContentAdapter
        {
            HasOpenFlyout: true
        };

    protected override bool OwnsTransientForegroundWindow(IntPtr foregroundWindow) =>
        base.OwnsTransientForegroundWindow(foregroundWindow) ||
        (foregroundWindow != IntPtr.Zero &&
         CurrentContent is FileWidgetContentAdapter file &&
         file.ActiveStackPopoverWindowHandle == foregroundWindow);

    protected override bool HasBlockingInlineOverlayOpen() =>
        CurrentContent is FileWidgetContentAdapter
        {
            HasActiveInlineRename: true
        } ||
        CurrentContent is TodoWidgetContentAdapter
        {
            HasActiveInlineOverlay: true
        } ||
        CurrentContent is QuickCaptureWidgetContentAdapter
        {
            HasActiveInlineOverlay: true
        };

    private string _activeManualResizeDirection = string.Empty;

    protected override void OnCompactBoundsTransitionActiveChanged(bool isActive)
    {
        CurrentContent?.OnCompactBoundsTransitionActiveChanged(isActive);
        if (!isActive &&
            !IsCompactBoundsStateActive &&
            CurrentContent is CustomWidgetContentAdapter customAdapter &&
            customAdapter.ViewModel.Manifest.AutoSize.IsHeightAuto &&
            !customAdapter.ViewModel.IsAutoSizeHeightPaused)
        {
            ScheduleCustomWidgetWindowResize(new CustomWidgetWindowResizeRequest(
                FitHeightToContent: true,
                IsDeclarativeAutoSizePass: true));
        }
    }

    protected override SizeInt32 GetPhysicalMinimumWindowSize(int x, int y, int width, int height)
    {
        if (Config.WidgetKind == WidgetKind.Search)
        {
            return WidgetPositioningService.GetPhysicalMinimumSizeForBounds(
                new RectInt32(x, y, Math.Max(1, width), Math.Max(1, height)),
                120,
                48);
        }

        return base.GetPhysicalMinimumWindowSize(x, y, width, height);
    }

    protected override void OnResizeStart()
    {
        _activeManualResizeDirection = ResizeDirection ?? string.Empty;
        if (CurrentContent is IWidgetInteractiveResizeContent resizeContent)
        {
            double titleHeight = Math.Max(0, ContentWidgetShell.ActualTitleBarHeight);
            resizeContent.BeginInteractiveResize(
                Math.Max(1, RootGrid.ActualWidth - ContentWidgetShell.StackReservedWidth),
                Math.Max(1, RootGrid.ActualHeight - titleHeight));
        }
    }

    protected override WidgetCompactPresentation CreateCompactPresentation()
    {
        var localization = App.Current.LocalizationService;
        string contentMode = ResolveEffectiveCompactContentMode();
        return CurrentContent switch
        {
            FileWidgetContentAdapter file =>
                CreateFileCompactPresentation(file, contentMode),
            TodoWidgetContentAdapter todo => CreateTodoCompactPresentation(todo, contentMode, localization),
            GlanceWidgetContentAdapter glance =>
                CreateGlanceCompactPresentation(glance),
            MusicWidgetContentAdapter music =>
                CreateMusicCompactPresentation(music, contentMode),
            QuickCaptureWidgetContentAdapter quickCapture =>
                CreateQuickCaptureCompactPresentation(quickCapture, contentMode),
            WeatherWidgetContentAdapter weather => CreateWeatherCompactPresentation(weather, contentMode),
            CustomWidgetContentAdapter custom => CreateCustomCompactPresentation(custom, contentMode, localization),
            ClipboardWidgetContentAdapter clipboard => CreateClipboardCompactPresentation(clipboard, contentMode, localization),
            SearchWidgetContentAdapter search => CreateSearchCompactPresentation(search, contentMode, localization),
            _ => new WidgetCompactPresentation(
                _titleViewModel.DisplayName,
                string.Empty,
                _descriptor.DefaultGlyph,
                localization.T("Widget.Compact.DropHint"),
                EnableMarquee: true,
                LiveStateKey: _titleViewModel.DisplayName)
        };
    }

    private WidgetCompactPresentation CreateCustomCompactPresentation(
        CustomWidgetContentAdapter custom,
        string contentMode,
        LocalizationService localization)
    {
        CustomWidgetViewModel viewModel = custom.ViewModel;
        bool hideSensitive = SettingsService.Settings.WidgetShell.WidgetCompactHideSensitiveContent;
        string title = string.IsNullOrWhiteSpace(viewModel.CapsuleTitle)
            ? _titleViewModel.DisplayName
            : viewModel.CapsuleTitle;
        string summary = contentMode == SettingsService.WidgetCompactContentModeMinimal || hideSensitive
            ? string.Empty
            : viewModel.CapsuleSummary;
        string badgeText = contentMode == SettingsService.WidgetCompactContentModeMinimal || hideSensitive
            ? string.Empty
            : viewModel.CapsuleBadge;
        bool showPrimaryAction = contentMode != SettingsService.WidgetCompactContentModeMinimal &&
            !hideSensitive &&
            viewModel.CapsuleHasPrimaryAction;

        string glyph = string.IsNullOrWhiteSpace(viewModel.CapsuleGlyph)
            ? _descriptor.DefaultGlyph
            : viewModel.CapsuleGlyph;
        string dropHint = viewModel.AcceptsFileDrops
            ? localization.T(viewModel.EffectiveDropMode == "copy"
                ? "CustomWidget.DropHint.Copy"
                : "CustomWidget.DropHint.Link")
            : localization.T("Widget.Compact.DropHint");

        return new WidgetCompactPresentation(
            title,
            summary,
            glyph,
            dropHint,
            ShowPrimaryAction: showPrimaryAction,
            PrimaryActionGlyph: viewModel.CapsulePrimaryActionGlyph,
            PrimaryActionTooltip: viewModel.CapsulePrimaryActionTooltip,
            UseStackedText: !string.IsNullOrWhiteSpace(summary),
            EnableMarquee: true,
            Progress: viewModel.CapsuleProgress,
            IsAttention: viewModel.CapsuleBadgeIsWarning,
            LiveStateKey: viewModel.LiveStateKey,
            BadgeText: badgeText,
            BadgeIsWarning: viewModel.CapsuleBadgeIsWarning,
            EnableBounceOnUpdate: viewModel.CapsuleEnableBounce);
    }

    private WidgetCompactPresentation CreateClipboardCompactPresentation(
        ClipboardWidgetContentAdapter clipboard,
        string contentMode,
        LocalizationService localization)
    {
        bool hidesSensitiveContent =
            SettingsService.Settings.WidgetShell.WidgetCompactHideSensitiveContent;
        (string primaryText, string countText) =
            clipboard.ViewModel.BuildCapsuleSummary(hidesSensitiveContent);

        string summary = contentMode switch
        {
            DeskBox.Services.SettingsService.WidgetCompactContentModeMinimal => string.Empty,
            DeskBox.Services.SettingsService.WidgetCompactContentModeSmart when !hidesSensitiveContent =>
                string.IsNullOrWhiteSpace(primaryText) ? countText : primaryText,
            _ => countText
        };

        return new WidgetCompactPresentation(
            _titleViewModel.DisplayName,
            summary,
            "\uE77F",
            localization.T("Clipboard.Drop.AddToHistory"),
            UseStackedText: !string.IsNullOrWhiteSpace(summary),
            IsAttention: clipboard.ViewModel.IsPaused,
            LiveStateKey: string.Join(
                "|",
                clipboard.ViewModel.CapsuleRevision,
                clipboard.ViewModel.IsPaused,
                summary));
    }

    private WidgetCompactPresentation CreateSearchCompactPresentation(
        SearchWidgetContentAdapter search,
        string contentMode,
        LocalizationService localization)
    {
        bool hidesSensitiveContent =
            SettingsService.Settings.WidgetShell.WidgetCompactHideSensitiveContent;
        (string primaryText, string fallbackText) =
            search.ViewModel.BuildCapsuleSummary(hidesSensitiveContent);

        string summary = contentMode switch
        {
            DeskBox.Services.SettingsService.WidgetCompactContentModeMinimal => string.Empty,
            DeskBox.Services.SettingsService.WidgetCompactContentModeSmart when !hidesSensitiveContent =>
                string.IsNullOrWhiteSpace(primaryText) ? fallbackText : primaryText,
            _ => fallbackText
        };

        return new WidgetCompactPresentation(
            _titleViewModel.DisplayName,
            summary,
            "\uE721",
            localization.T("Search.Widget.ExpandPopup"),
            UseStackedText: !string.IsNullOrWhiteSpace(summary),
            LiveStateKey: string.Join(
                "|",
                search.ViewModel.CapsuleRevision,
                summary));
    }

    private WidgetCompactPresentation CreateGlanceCompactPresentation(
        GlanceWidgetContentAdapter glance)
    {
        GlanceWidgetViewModel viewModel = glance.ViewModel;
        string title = viewModel.ShowTime && !string.IsNullOrWhiteSpace(viewModel.TimeText)
            ? viewModel.TimeText
            : viewModel.ShowDate && !string.IsNullOrWhiteSpace(viewModel.DateText)
                ? viewModel.DateText
                : viewModel.ShowWeekday && !string.IsNullOrWhiteSpace(viewModel.WeekdayText)
                    ? viewModel.WeekdayText
                    : viewModel.HasTraditionalCalendar
                        ? viewModel.TraditionalCalendarTitle
                        : string.Empty;

        var summaryParts = new List<string>(3);
        if (viewModel.ShowDate &&
            !string.IsNullOrWhiteSpace(viewModel.DateText) &&
            !string.Equals(title, viewModel.DateText, StringComparison.Ordinal))
        {
            summaryParts.Add(viewModel.DateText);
        }
        if (viewModel.ShowWeekday && !string.IsNullOrWhiteSpace(viewModel.WeekdayText))
        {
            if (!string.Equals(title, viewModel.WeekdayText, StringComparison.Ordinal))
            {
                summaryParts.Add(viewModel.WeekdayText);
            }
        }
        if (viewModel.HasTraditionalCalendar &&
            !string.IsNullOrWhiteSpace(viewModel.TraditionalCalendarTitle) &&
            !string.Equals(title, viewModel.TraditionalCalendarTitle, StringComparison.Ordinal))
        {
            summaryParts.Add(viewModel.TraditionalCalendarTitle);
        }

        string summary = string.Join(" · ", summaryParts);
        bool hasText = !string.IsNullOrWhiteSpace(title) || !string.IsNullOrWhiteSpace(summary);
        bool hasShellCustomBackground = WidgetBackgroundCustomization.HasCustomBackground(_config);
        ImageSource? backgroundImage = viewModel.HasVisibleCurrentImage &&
            !hasShellCustomBackground &&
            Visible &&
            (IsWidgetCollapsed || IsCompactTransitionActive)

            ? glance.GetCompactBackgroundImage(
                ResolveGlanceCompactBackgroundDecodeWidth())
            : null;
        double compactLogicalWidth = UsesAlignedCompactWidth()
            ? Config.Width
            : Config.CompactWidth ?? WidgetCompactBoundsCalculator.SummaryWidth;
        bool? useLightForeground = viewModel.ResolveCompactUseLightForeground(
            isHostDarkTheme: RootGrid.ActualTheme == ElementTheme.Dark,
            hasShellCustomBackground: hasShellCustomBackground,
            hasCompactBackgroundImage: backgroundImage is not null,
            viewportWidth: Math.Max(120, compactLogicalWidth),
            viewportHeight: 48);
        return new WidgetCompactPresentation(
            title,
            summary,
            _descriptor.DefaultGlyph,
            string.Empty,
            Thumbnail: backgroundImage,
            UseStackedText: true,
            EnableMarquee: true,
            UseFullBleedBackground: backgroundImage is not null,
            LiveStateKey: string.Join(
                "|",
                viewModel.TimeText,
                viewModel.DateText,
                viewModel.WeekdayText,
                viewModel.TraditionalCalendarTitle,
                viewModel.CurrentImagePath,
                viewModel.TextColorMode,
                viewModel.HasExplicitWidgetForeground,
                WidgetForegroundSettings.ResolveMode(Config, SettingsService.Settings),
                useLightForeground,
                viewModel.CompactForegroundRevision),
            UseLightForeground: useLightForeground,
            FullBleedOverlayOpacity: hasText ? viewModel.ReadabilityStrengthOpacity : 0,
            UseUniformFullBleedOverlay: true,
            FullBleedBackgroundOpacity: viewModel.BackgroundImageOpacity);
    }

    /// <summary>
    /// Physical decode width for the glance capsule's full-bleed background:
    /// the capsule's actual logical width (aligned mode tracks the panel,
    /// otherwise the compact width) at the current DPI, with the same 1.25
    /// headroom the expanded surface uses. The old fixed 768 under-decoded
    /// wide capsules and paid ~3x on narrow ones.
    /// </summary>
    private int ResolveGlanceCompactBackgroundDecodeWidth()
    {
        double logicalWidth = UsesAlignedCompactWidth()
            ? Config.Width
            : Config.CompactWidth ?? WidgetCompactBoundsCalculator.SummaryWidth;
        double scale = RootElement.XamlRoot?.RasterizationScale ?? 1;
        if (!double.IsFinite(scale) || scale <= 0)
        {
            scale = 1;
        }

        double physicalWidth = logicalWidth * scale * GlanceImageDecodeSizeCalculator.CompactBackgroundSupersamplingFactor;
        return (int)Math.Clamp(Math.Ceiling(physicalWidth), 320, 1600);
    }

    private WidgetCompactPresentation CreateMusicCompactPresentation(
        MusicWidgetContentAdapter music,
        string contentMode)
    {
        bool hidesSensitiveContent = WidgetCompactPrivacyPolicy.HidesSensitiveContent(
            SettingsService.Settings.WidgetCompactHideSensitiveContent,
            Config.WidgetKind);
        string title = hidesSensitiveContent
            ? _titleViewModel.DisplayName
            : music.ViewModel.Title;
        string summary = contentMode == SettingsService.WidgetCompactContentModeMinimal
            ? string.Empty
            : hidesSensitiveContent
                ? music.ViewModel.StatusText
                : music.ViewModel.HasSession &&
                  music.ViewModel.ShowLyrics &&
                  music.ViewModel.ShowCapsuleLyrics &&
                  !string.IsNullOrWhiteSpace(music.ViewModel.CurrentLyricLine)
                    ? music.ViewModel.CurrentLyricLine
                    : music.ViewModel.Artist;

        // Plain, determinate progress shown below the artist name inside the
        // capsule. Mirrors the EXPANDED music view: the track is always
        // visible while a session exists, and the fill grows from 0. Uses
        // SeekValue/SeekMaximum (same source as the expanded view), so when
        // the player hasn't reported a duration yet (common for streaming in
        // the first ~40 s) SeekMaximum falls back to 1 and the fill reads 0
        // — i.e. an empty-but-visible track, identical to the expanded view.
        // Only when there is no session at all do we pass null (hide the bar).
        double? musicProgress = null;
        if (music.ViewModel.HasSession)
        {
            double max = music.ViewModel.SeekMaximum;
            musicProgress = max > 0
                ? Math.Clamp(music.ViewModel.SeekValue / max, 0, 1)
                : 0;
        }

        return new WidgetCompactPresentation(
            title,
            summary,
            _descriptor.DefaultGlyph,
            string.Empty,
            hidesSensitiveContent ? null : music.ViewModel.ThumbnailImage,
            ShowMediaControls: contentMode == SettingsService.WidgetCompactContentModeSmart,
            IsPlaying: music.ViewModel.IsPlaying,
            CanGoPrevious: music.ViewModel.CanGoPrevious,
            CanGoNext: music.ViewModel.CanGoNext,
            UseStackedText: contentMode == SettingsService.WidgetCompactContentModeSmart,
            EnableMarquee: !hidesSensitiveContent,
            Progress: null,
            IsProgressIndeterminate: false,
            UseFullBleedBackground: !hidesSensitiveContent,
            ShowSpectrum: !hidesSensitiveContent,
            LiveStateKey: hidesSensitiveContent
                ? string.Join(
                    "|",
                    music.ViewModel.PlaybackState,
                    music.ViewModel.Duration.Ticks)
                : string.Join(
                    "|",
                    music.ViewModel.Title,
                    music.ViewModel.Artist,
                    music.ViewModel.PlaybackState,
                    music.ViewModel.Duration.Ticks),
            ShowVinyl: !hidesSensitiveContent,
            MusicProgress: musicProgress);
    }

    private WidgetCompactPresentation CreateWeatherCompactPresentation(
        WeatherWidgetContentAdapter weather,
        string contentMode)
    {
        bool isDay = weather.ViewModel.IsDay;
        bool isAttention = IsCompactWeatherAttentionRequired(weather);
        bool usesRichSkin = weather.ViewModel.UsesRichSkin;
        Windows.UI.Color? colorStart = usesRichSkin
            ? weather.ViewModel.RichBackdropTopColor
            : null;
        Windows.UI.Color? colorEnd = usesRichSkin
            ? weather.ViewModel.RichBackdropBottomColor
            : null;

        return new WidgetCompactPresentation(
            string.IsNullOrWhiteSpace(weather.ViewModel.CurrentTemperatureText)
                ? _titleViewModel.DisplayName
                : weather.ViewModel.CurrentTemperatureText,
            BuildWeatherCompactSummary(weather, contentMode),
            _descriptor.DefaultGlyph,
            string.Empty,
            UseStackedText: contentMode == SettingsService.WidgetCompactContentModeSmart,
            EnableMarquee: true,
            Progress: isAttention ? 1 : null,
            IsAttention: isAttention,
            IconImage: weather.ViewModel.CurrentIcon,
            BackgroundColorStart: colorStart,
            BackgroundColorEnd: colorEnd,
            // Avoid the former 50 ms UI-thread particle timer (20 Canvas writes
            // per tick). The condition-aware color field and emoji retain the
            // weather identity without a permanent rendering tax.
            ParticleKind: CompactParticleKind.None,
            LiveStateKey: string.Join(
                "|",
                usesRichSkin,
                weather.ViewModel.CurrentTemperatureText,
                weather.ViewModel.CurrentDescription,
                weather.ViewModel.PrecipitationText));
    }

    private WidgetCompactPresentation CreateTodoCompactPresentation(
        TodoWidgetContentAdapter todo,
        string contentMode,
        LocalizationService localization)
    {
        if (SettingsService.Settings.WidgetCompactHideSensitiveContent &&
            contentMode == SettingsService.WidgetCompactContentModeSmart)
        {
            contentMode = SettingsService.WidgetCompactContentModeSummary;
        }

        var nextItem = GetNextCompactTodoItem(todo);
        DateTimeOffset now = DateTimeOffset.Now;
        int overdueCount = todo.ViewModel.Items.Count(
            item => item.IsOverdue && !TodoRecurrenceService.IsDeferredOccurrence(item.Item, now));
        string countSummary = localization.Format(
            "Widget.Compact.TodoSummary",
            todo.ViewModel.TodayDueOnlyCount,
            overdueCount);

        WidgetCompactPresentation presentation = contentMode switch
        {
            SettingsService.WidgetCompactContentModeMinimal => new WidgetCompactPresentation(
                _titleViewModel.DisplayName,
                string.Empty,
                _descriptor.DefaultGlyph,
                localization.T("Widget.Compact.TodoDropHint")),
            SettingsService.WidgetCompactContentModeSmart when nextItem is not null =>
                new WidgetCompactPresentation(
                    NormalizeCompactSingleLine(nextItem.Text),
                    BuildCompactTodoDueSummary(nextItem, countSummary, localization),
                    _descriptor.DefaultGlyph,
                    localization.T("Widget.Compact.TodoDropHint"),
                    ShowPrimaryAction: true),
            _ => new WidgetCompactPresentation(
                _titleViewModel.DisplayName,
                countSummary,
                _descriptor.DefaultGlyph,
                localization.T("Widget.Compact.TodoDropHint"))
        };

        int totalCount = todo.ViewModel.TotalCount;
        int completedCount = todo.ViewModel.CompletedCount;

        return presentation with
        {
            // Todo text can be arbitrarily long; the capsule stays static
            // instead of marqueeing (same policy as QuickCapture).
            Progress = totalCount > 0
                ? completedCount / (double)totalCount
                : null,
            IsAttention = overdueCount > 0,
            LiveStateKey = string.Join(
                "|",
                nextItem?.Id ?? string.Empty,
                nextItem?.Text ?? string.Empty,
                completedCount,
                totalCount,
                overdueCount)
        };
    }

    // GetMusicCompactProgress removed (deep review R17, G1 audit): zero
    // callers — the music capsule progress was rewritten inline in
    // CreateMusicCompactPresentation with the "0 when Duration unknown"
    // semantics preserved there.

    private static bool IsCompactWeatherAttentionRequired(WeatherWidgetContentAdapter weather)
    {
        int code = weather.ViewModel.CurrentWeatherCode;
        return code is >= 51 and <= 67 or
            >= 71 and <= 86 or
            >= 95 and <= 99;
    }

    private static string NormalizeCompactSingleLine(string? text)
    {
        return string.Join(
            " ",
            (text ?? string.Empty).Split(
                (char[]?)null,
                StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
    }

    private static string BuildCompactTodoDueSummary(
        TodoItemViewModel item,
        string fallback,
        LocalizationService localization)
    {
        if (item.DueDate is not { } dueDate)
        {
            return fallback;
        }

        if (item.IsOverdue)
        {
            return localization.T("Todo.Due.OverdueSuffix");
        }

        DateTimeOffset localDueDate = dueDate.ToLocalTime();
        DateTime today = TodoRecurrenceService.ScheduleDate(item.Item, DateTimeOffset.Now);
        if (localDueDate.Date == today)
        {
            return item.HasDueTime
                ? localization.Format("Todo.Due.TodayAt", localDueDate.ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture))
                : localization.T("Todo.Due.Today");
        }

        if (localDueDate.Date == today.AddDays(1))
        {
            return item.HasDueTime
                ? localization.Format("Todo.Due.TomorrowAt", localDueDate.ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture))
                : localization.T("Todo.Due.Tomorrow");
        }

        return localDueDate.ToString("M/d", System.Globalization.CultureInfo.InvariantCulture);
    }

    private static TodoItemViewModel? GetNextCompactTodoItem(TodoWidgetContentAdapter todo)
    {
        DateTimeOffset now = DateTimeOffset.Now;
        return todo.ViewModel.Items
            .Where(item => !item.IsCompleted && !TodoRecurrenceService.IsDeferredOccurrence(item.Item, now))
            .OrderByDescending(item => item.IsOverdue)
            .ThenByDescending(item => item.IsImportant)
            .ThenBy(item => item.DueDate ?? DateTimeOffset.MaxValue)
            .FirstOrDefault();
    }

    private static string BuildWeatherCompactSummary(
        WeatherWidgetContentAdapter weather,
        string contentMode)
    {
        if (contentMode == SettingsService.WidgetCompactContentModeMinimal)
        {
            return string.Empty;
        }

        string description = weather.ViewModel.CurrentDescription;
        if (contentMode != SettingsService.WidgetCompactContentModeSmart ||
            string.IsNullOrWhiteSpace(weather.ViewModel.PrecipitationText))
        {
            return description;
        }

        return string.IsNullOrWhiteSpace(description)
            ? weather.ViewModel.PrecipitationText
            : $"{description} · {weather.ViewModel.PrecipitationText}";
    }

    protected override async Task OnCompactPrimaryActionRequestedAsync()
    {
        if (CurrentContent is SearchWidgetContentAdapter search)
        {
            search.ViewModel.OpenFullPopup();
            return;
        }

        if (CurrentContent is CustomWidgetContentAdapter custom)
        {
            await custom.ViewModel.ExecuteCapsulePrimaryActionAsync();
            return;
        }

        if (CurrentContent is not TodoWidgetContentAdapter todo ||
            GetNextCompactTodoItem(todo) is not { } item)
        {
            return;
        }

        await todo.ViewModel.SetCompletedAsync(item.Id, true);
    }

    protected override Task OnCompactPreviousRequestedAsync()
    {
        return CurrentContent is MusicWidgetContentAdapter music
            ? music.ViewModel.PreviousAsync()
            : Task.CompletedTask;
    }

    protected override Task OnCompactPlayPauseRequestedAsync()
    {
        return CurrentContent is MusicWidgetContentAdapter music
            ? music.ViewModel.TogglePlayPauseAsync()
            : Task.CompletedTask;
    }

    protected override Task OnCompactNextRequestedAsync()
    {
        return CurrentContent is MusicWidgetContentAdapter music
            ? music.ViewModel.NextAsync()
            : Task.CompletedTask;
    }

    protected override void UpdateConfigBoundsFromPhysical(
        int x, int y, int width, int height, bool persist)
    {
        if (persist && !CanPersistBoundsChange(persist))
        {
            return;
        }

        if (IsCompactBoundsStateActive)
        {
            if (persist)
            {
                SettingsService.UpdateWidget(_config, notifySubscribers: false);
                SettingsService.SaveDebounced(notifySubscribers: false);
                SynchronizeWidgetGroupLayout();
            }
            return;
        }

        if (IsBelowExpandedCapsuleFloor(height))
        {
            // Logically expanded but only as tall as its capsule: capturing
            // these bounds is what persisted a capsule-sized strip as the
            // panel. The expanded size stays; only the position follows.
            LogDegenerateExpandedCaptureOnce(height, "config-bounds");
            _config.X = x;
            _config.Y = y;
            if (persist)
            {
                SettingsService.UpdateWidget(_config, notifySubscribers: false);
                SettingsService.SaveDebounced(notifySubscribers: false);
                SynchronizeWidgetGroupLayout();
            }
            return;
        }

        var bounds = CollapseHostBoundsToContent(
            new RectInt32(x, y, width, height));
        // Use center point for consistent monitor determination across drag/resize.
        var center = new PointInt32(
            bounds.X + Math.Max(1, bounds.Width) / 2,
            bounds.Y + Math.Max(1, bounds.Height) / 2);
        var workArea = DisplayArea.GetFromPoint(center, DisplayAreaFallback.Nearest).WorkArea;
        double previousWidth = _config.Width;
        double previousHeight = _config.Height;
        WidgetPositioningService.UpdateConfigFromPhysicalBounds(_config, bounds, workArea);
        if (Math.Abs(_config.Width - previousWidth) > 0.5 ||
            Math.Abs(_config.Height - previousHeight) > 0.5)
        {
            // Window-driven writes of an expanded size (resize commits, restores)
            // pass here; one line per real change says which pass last wrote it.
            App.Log(
                $"[Bounds] Expanded size stored kind={_config.WidgetKind} id={_config.Id} " +
                $"{previousWidth:0.#}x{previousHeight:0.#} -> {_config.Width:0.#}x{_config.Height:0.#} " +
                $"persist={persist} resize={IsResizing}");
        }

        if (persist)
        {
            SettingsService.UpdateWidget(_config, notifySubscribers: false);
            SettingsService.SaveDebounced(notifySubscribers: false);
            SynchronizeWidgetGroupLayout();
        }
    }

    protected override Windows.UI.Color BuildNativeBackdropTintColor(bool isDark)
    {
        var accentColor = App.Current.ThemeService?.GetEffectiveAccentColor()
            ?? AccentColorHelper.DefaultAccentColor;
        return WidgetMaterialVisualCalculator.BuildContentTintColor(isDark, accentColor);
    }

    protected override Windows.UI.Color BuildSolidColorBackdropTintColor(
        bool isDark,
        double surfaceOpacity)
    {
        var accentColor = App.Current.ThemeService?.GetEffectiveAccentColor()
            ?? AccentColorHelper.DefaultAccentColor;
        return WidgetMaterialVisualCalculator.BuildContentSolidSurfaceColor(
            isDark,
            accentColor,
            surfaceOpacity);
    }

    // ── Virtual hooks ──────────────────────────────────────────

    protected override void ApplySurfaceStyle()
    {
        bool isDark = RootGrid.ActualTheme == ElementTheme.Dark;
        double surfaceOpacity = Math.Clamp(SettingsService.Settings.WidgetOpacity, 0.0, 1.0);
        var accentColor = App.Current.ThemeService?.GetEffectiveAccentColor()
            ?? AccentColorHelper.DefaultAccentColor;
        string materialType = WindowsCompatibilityService.ResolveWidgetMaterialType(
            SettingsService.Settings.WidgetMaterialType);
        if (materialType == SettingsService.WidgetMaterialTypeLiquidGlass && surfaceOpacity <= 0)
            materialType = SettingsService.WidgetMaterialTypeSolid;

        if (HasLiquidGlass)
        {
            ContentWidgetShell.BackgroundSurface.Background = GetOrUpdateSolidColorBrush(
                ContentWidgetShell.BackgroundSurface.Background, Colors.Transparent);
        }
        else if (HasBuiltInMica)
        {
            ContentWidgetShell.BackgroundSurface.Background = GetOrUpdateSolidColorBrush(
                ContentWidgetShell.BackgroundSurface.Background,
                MicaWallpaper.BaseColor(isDark, materialType == SettingsService.WidgetMaterialTypeMicaAlt, accentColor));
        }
        else if (materialType is SettingsService.WidgetMaterialTypeSolid && !IsSolidColorBackdropActive)
        {
            var surfaceColor = WidgetMaterialVisualCalculator.BuildContentSolidSurfaceColor(
                isDark,
                accentColor,
                surfaceOpacity);
            if (surfaceColor.A == 0)
            {
                // Preserve XAML/Win32 pointer hit-testing inside 0%-opacity cards
                // while keeping pixels outside rounded corners at alpha 0.
                surfaceColor = Windows.UI.Color.FromArgb(1, surfaceColor.R, surfaceColor.G, surfaceColor.B);
            }

            ContentWidgetShell.BackgroundSurface.Background = GetOrUpdateSolidColorBrush(
                ContentWidgetShell.BackgroundSurface.Background,
                surfaceColor);
        }
        else if (materialType is not SettingsService.WidgetMaterialTypeSolid &&
            !MicaControllerAttached &&
            !AcrylicControllerAttached &&
            ContentWidgetShell.MaterialSurface.Visibility == Visibility.Collapsed)
        {
            var overlayColor = LegacyAccentBackdropActive
                ? WidgetMaterialVisualCalculator.BuildLegacyAcrylicSurfaceOverlayColor(
                    isDark,
                    accentColor,
                    materialType == SettingsService.WidgetMaterialTypeAcrylicBase,
                    surfaceOpacity,
                    SettingsService.Settings.WidgetMaterialIntensity)
                : WidgetMaterialVisualCalculator.BuildContentSolidSurfaceColor(
                    isDark,
                    accentColor,
                    Math.Clamp(Math.Max(surfaceOpacity, 0.72), 0.15, 0.96));
            ContentWidgetShell.BackgroundSurface.Background = GetOrUpdateSolidColorBrush(
                ContentWidgetShell.BackgroundSurface.Background,
                overlayColor);
        }
        else
        {
            ContentWidgetShell.BackgroundSurface.Background = GetOrUpdateSolidColorBrush(
                ContentWidgetShell.BackgroundSurface.Background,
                Colors.Transparent);
        }

        var (borderThickness, borderColor, dividerColor) = GetWidgetBorderVisuals(isDark, accentColor);
        var iconForeground = ColorHelper.FromArgb(
            isDark ? (byte)0xE2 : (byte)0xCC,
            accentColor.R,
            accentColor.G,
            accentColor.B);

        var zeroThickness = new Thickness(0);
        if (ContentWidgetShell.BackgroundSurface.BorderThickness != zeroThickness)
        {
            ContentWidgetShell.BackgroundSurface.BorderThickness = zeroThickness;
        }

        ContentWidgetShell.OutlineSurface.BorderBrush = GetOrUpdateSolidColorBrush(
            ContentWidgetShell.OutlineSurface.BorderBrush,
            borderColor);
        var desiredBorderThickness = new Thickness(borderThickness);
        if (ContentWidgetShell.OutlineSurface.BorderThickness != desiredBorderThickness)
        {
            ContentWidgetShell.OutlineSurface.BorderThickness = desiredBorderThickness;
        }
        ContentWidgetShell.NotifyOutlineBorderChanged();
        ContentWidgetShell.SetOuterSurfaceCornerRadius(GetCurrentSurfaceCornerRadius());
        ContentWidgetShell.Divider.Background = GetOrUpdateSolidColorBrush(
            ContentWidgetShell.Divider.Background,
            dividerColor);
        ContentWidgetShell.TitleIconAccentColor = iconForeground;
        ContentWidgetShell.TitleIconMode = WidgetTitleStyle.Resolve(SettingsService.Settings.WidgetShell, Config).IconMode;
        ApplyCustomTitleIcon();
        ApplyCustomWidgetBackground();
        bool hasImageBackground =
            ContentWidgetShell.CustomBackgroundSource is not null ||
            ContentWidgetShell.CustomBackgroundPanoramaSource is not null ||
            Config.WidgetKind is WidgetKind.Glance or WidgetKind.Music ||
            (Config.WidgetKind == WidgetKind.Weather &&
             SettingsService.Settings.Weather.WeatherSkin == SettingsService.WeatherSkinRich);
        double effectivePlateOpacity =
            WidgetMaterialVisualCalculator.ResolveEffectivePlateOpacity(
                materialType,
                isDark,
                surfaceOpacity,
                SettingsService.Settings.WidgetMaterialIntensity,
                acrylicControllerAttached: AcrylicController is { IsClosed: false } && AcrylicControllerAttached,
                micaControllerAttached: HasBuiltInMica || (MicaController is not null && MicaControllerAttached),
                legacyAccentBackdropActive: LegacyAccentBackdropActive,
                usesLegacyWindowAcrylic: WindowsCompatibilityService.UsesLegacyWindowAcrylic,
                hasOpaqueCustomColor: ContentWidgetShell.CustomBackgroundSource is null &&
                    ContentWidgetShell.CustomBackgroundPanoramaSource is null &&
                    ContentWidgetShell.CustomBackgroundColorHex is { } customColorHex &&
                    AccentColorHelper.TryParseHex(customColorHex, out _));
        WidgetTextShadow.SetPlateOpaque(
            RootGrid,
            WidgetTextShadow.ShouldSuppressForOpaquePlate(
                effectivePlateOpacity,
                materialType,
                hasImageBackground));
        WidgetTextShadow.SetEnabled(
            SettingsService.Settings.WidgetShell.WidgetTextShadowEnabled);
    }

    protected override void OnRootElementLoaded()
    {
        RootGrid.Focus(FocusState.Programmatic);
        QueueNativeFileDropTargetRegistration();
    }

    protected override void OnCustomWidgetBackgroundChanged(bool active)
    {
        // User-set background wins over the Glance surface's own background
        // image (per-widget customization rule). Never touch .View on any
        // WidgetContentAdapterBase here, or collapsed capsules materialize
        // their expanded XAML tree eagerly during appearance updates.
        if (CurrentContent is GlanceWidgetContentAdapter glanceAdapter)
        {
            glanceAdapter.SetShellCustomBackgroundActive(active);
            return;
        }

        if (CurrentContent is DeskBox.Controls.WidgetContents.WidgetContentAdapterBase)
        {
            return;
        }

        if (CurrentContent?.View is DeskBox.Controls.WidgetContents.GlanceWidgetContent glance)
        {
            glance.SetShellCustomBackgroundActive(active);
        }
    }

    // ── IDesktopWidgetWindow implementation ────────────────────

    public IntPtr WindowHandle => HWnd;
    public WidgetWindowIdentity Identity => Diagnostics.Identity;
    public Windows.Foundation.Rect AnimationBounds => GetCurrentAnimationBounds();
        public Windows.Foundation.Rect RestingAnimationBounds => TrayAnimation.GetRestingAnimationBounds();

    public new bool Visible
    {
        get => _isVisibleOnDesktop;
        private set => _isVisibleOnDesktop = value;
    }

    internal IWidgetContent? CurrentContent => _contentHost.CurrentContent;

    internal Task ContentReadyTask => _contentLoadTask;

    private protected override FileGridResize? CaptureFileGrid(RectInt32 bounds) =>
        (CurrentContent as FileWidgetContentAdapter)?.Surface?.CaptureGridResize(bounds);

    private protected override void ShowGridSize((double Columns, double Rows)? size)
    {
        if (size is { } measured)
            GridSizeText.Text = App.Current.LocalizationService.Format("Widget.GridDimensions", measured.Columns, measured.Rows);
        GridSizeHint.Visibility = size.HasValue ? Visibility.Visible : Visibility.Collapsed;
    }

    public void ApplyAppearancePreview()
    {
        ApplyAppearancePreview(invalidateContent: true);
    }

    private void ApplyAppearancePreview(bool invalidateContent)
    {
        if (!DispatcherQueue.HasThreadAccess)
        {
            DispatcherQueue.TryEnqueue(() => ApplyAppearancePreview(invalidateContent));
            return;
        }

        if (IsClosing)
        {
            return;
        }

        ApplyWindowCornerPreference();
        ApplyWidgetForegroundAppearance();
        ApplyBackdropPreference();
        if (IsWidgetCollapsed && !IsCompactTransitionActive)
        {
            ApplyCompactSurfaceState();
        }
        ContentWidgetShell.ShowHoverButtons = SettingsService.Settings.ShowHoverButtons;
        ApplyTitleBarLayout();
        _contentHost.ApplyAppearance(invalidate: invalidateContent);
    }

    protected override void OnRootElementThemeChanged()
    {
        base.OnRootElementThemeChanged();
        QueueCompactPresentationRefresh();
    }

    protected override void OnWidgetForegroundChanged()
    {
        if (CurrentContent is GlanceWidgetContentAdapter glanceAdapter &&
            WidgetForegroundSettings.GetModeOverride(Config) is not null &&
            glanceAdapter.ViewModel.TextColorMode is GlanceTextColorMode.Light or GlanceTextColorMode.Dark)
        {
            _ = glanceAdapter.ViewModel.SetTextColorModeAsync(GlanceTextColorMode.FollowWidget);
        }

        _contentHost.ApplyAppearance(invalidate: true);
        QueueCompactPresentationRefresh();
    }

    private bool _prepareAsSingleWidgetLifecycle;

    public void SetTrayAnimationOffsetOverride(double? offsetX, double? offsetY)
    {
        TrayAnimation.SetOffsetOverride(offsetX, offsetY);
    }

    public void SetTrayAnimationOptionsOverride(WidgetAnimationOptions? optionsOverride)
    {
        SetTrayAnimationOptionsOverrideCore(optionsOverride);
    }

    public void CancelTrayAnimationAndRestorePosition()
    {
        if (!Visible && IsHideAnimationRunning)
        {
            CompleteTrayHideAnimation();
            return;
        }

        long animationGeneration = TrayAnimation.NextGeneration();
        TrayAnimation.Stop();
        SetTrayAnimationOffsetOverride(null, null);
        SetTrayAnimationOptionsOverride(null);
        TrayAnimation.RestoreVisualState();
        TrayAnimation.RestoreWindowPosition();
        TrayAnimation.RevealWindowForTrayShow();
        SetTrayHideInputSuppressed(false);
        IsHideAnimationRunning = false;
        _isHidePrepared = false;
        if (Visible)
        {
            NotifyVisibleContentRevealCompleted();
        }
        LogTrayWindow($"CancelAnimationAndRestore gen={animationGeneration}");
    }

public void PrepareTrayShowAnimation()
{
PrepareTrayShowAnimationCore(restoreBoundsForCurrentTopology: false);
}

public void PrepareSingleWidgetShowAnimation()
{
_prepareAsSingleWidgetLifecycle = true;
try
{
    PrepareTrayShowAnimationCore(restoreBoundsForCurrentTopology: true);
}
finally
{
    _prepareAsSingleWidgetLifecycle = false;
}
}

internal bool PrepareTrayShowAnimationForCurrentTopology()
{
return PrepareTrayShowAnimationCore(restoreBoundsForCurrentTopology: true);
}

private bool PrepareTrayShowAnimationCore(bool restoreBoundsForCurrentTopology)
{
        bool boundsRestored = false;
        bool prepared = WidgetTrayAnimationPreparation.TryPrepare(() =>
        {
            NeedsColdTrayFrame = WidgetTrayAnimationPreparation.NeedsColdFrame(
                HiddenSinceTickMs, Environment.TickCount64, _contentHost.IsCurrentContentHibernated);
            SetTrayHideInputSuppressed(false);
            TrayAnimation.NextGeneration();
            TrayAnimation.StopAndRestoreWindowPosition();
            TrayAnimation.CloakWindowForTrayShow();
            _isHidePrepared = false;
            IsHideAnimationRunning = false;

            // A group detach changes this persistent HWND's topology identity.
            // Retarget it only after DWM cloak is active and before preparing the
            // animation offset; otherwise TryRestoreBounds sees an active position
            // transition and intentionally skips the move.
            boundsRestored = !restoreBoundsForCurrentTopology ||
                TryRestoreBoundsForCurrentTopology(allowHidden: true);

            var options = GetEffectiveTrayAnimationOptions();
            var profile = _prepareAsSingleWidgetLifecycle
                ? GetSingleWidgetAnimationProfile(isShowing: true)
                : GetTrayAnimationProfile(isShowing: true);
            IsTrayShowAnimationInFlight = profile.IsEnabled;
            LogTrayWindow(
                $"PrepareShow gen={TrayAnimation.Generation} topologyRetarget={restoreBoundsForCurrentTopology} " +
                $"boundsRestored={boundsRestored} effect={options.Effect} " +
                $"speed={options.Speed} enabled={profile.IsEnabled} durationMs={profile.DurationMs}");
            TrayAnimation.PrepareVisualState(
                profile.ShowOffsetX,
                profile.ShowOffsetY,
                profile.ShowStartOpacity,
                profile.ShowStartScale);
        }, CompleteTrayShowWithoutAnimation,
            ex => LogTrayWindow($"PrepareShow failed: {ex.Message}"));
        return prepared && boundsRestored;
    }

    public bool IsTrayShowWindowCloaked => TrayAnimation.IsWindowCloakedForTrayShow;

    public void ShowPreparedAtDesktopLayer(
        bool persistVisibility = true,
        bool deferRevealUntilAnimationReady = false)
    {
        if (!CanRevealOnDisplay()) return;
        ReconcileStaleExpandedWidgetLayerLease();
        ShowWithoutActivation(persistVisibility);
        TrayAnimation.PrepareHiddenState();
        PushToBottom(showWindow: false);
        if (!WidgetTrayAnimationPreparation.ShouldDeferWindowReveal(
                deferRevealUntilAnimationReady,
                IsTrayShowAnimationInFlight))
        {
            TrayAnimation.RevealWindowForTrayShow();
        }
    }

    public void ShowPreparedRaisedFromTray(
        bool persistVisibility = true,
        bool deferRevealUntilAnimationReady = false)
    {
        if (!CanRevealOnDisplay()) return;
        ReconcileStaleExpandedWidgetLayerLease();
        ShowWithoutActivation(persistVisibility);
        TrayAnimation.PrepareHiddenState();
        HoldTemporaryTopMost(showWindow: false);
        if (!WidgetTrayAnimationPreparation.ShouldDeferWindowReveal(
                deferRevealUntilAnimationReady,
                IsTrayShowAnimationInFlight))
        {
            TrayAnimation.RevealWindowForTrayShow();
        }
    }

    public void PlayTrayShowAnimation()
    {
        StartTrayRaiseAnimationAfterVisualCommit(activateOnReveal: false);
    }

    internal bool NeedsColdTrayFrame { get; private set; }

    public async Task WaitForPreparedTrayShowCommitAsync()
    {
        // A commit of an empty, newly reattached tree is not a painted frame.
        // Wait behind the cloak before starting the GPU and HWND clocks together.
        Task glassFrame = WaitForGlassFrameAsync();
        if (NeedsColdTrayFrame)
        {
            NeedsColdTrayFrame = false;
            await WidgetTrayAnimationPreparation.WaitForColdFrameAsync();
        }
        await glassFrame;
        await TrayAnimation.WaitForVisualCommitAsync();
    }

    public void RevealPreparedTrayShow()
    {
        if (!CanRevealOnDisplay()) return;
        NeedsColdTrayFrame = false;
        TrayAnimation.RevealWindowForTrayShow();
    }

    public void CompleteTrayShowWithoutAnimation()
    {
        IsHideAnimationRunning = false;
        _isHidePrepared = false;
        SetTrayHideInputSuppressed(false);
        TrayAnimation.NextGeneration();
        LogTrayWindow($"CompleteShowWithoutAnimation gen={TrayAnimation.Generation}");
        TrayAnimation.Stop();
        SetTrayAnimationOffsetOverride(null, null);
        TrayAnimation.RestoreVisualState();
        WidgetTrayAnimationPreparation.CompleteShow(
            TrayAnimation.RestoreWindowPosition,
            TrayAnimation.RevealWindowForTrayShow,
            NotifyVisibleContentRevealCompleted,
            ex => LogTrayWindow($"CompleteShowWithoutAnimation cleanup failed: {ex.Message}"));
    }

    public void RevealFromTray(bool autoRestore = true)
    {
        PrepareSingleWidgetShowAnimation();
        ShowPreparedRaisedFromTray(deferRevealUntilAnimationReady: true);
        StartTrayRaiseAnimationAfterVisualCommit(activateOnReveal: true);

        if (!autoRestore)
        {
            _autoRestoreTimer?.Stop();
            return;
        }

        if (_autoRestoreTimer is null)
        {
            _autoRestoreTimer = DispatcherQueue.CreateTimer();
            _autoRestoreTimer.IsRepeating = false;
            _autoRestoreTimer.Tick += AutoRestoreTimer_Tick;
            PerformanceLogger.RecordTransientUiTimerCreated();
        }
        else
        {
            _autoRestoreTimer.Stop();
        }

        _autoRestoreTimer.Interval = TimeSpan.FromMilliseconds(1200);
        _autoRestoreTimer.Start();
    }

    private void AutoRestoreTimer_Tick(
        Microsoft.UI.Dispatching.DispatcherQueueTimer sender,
        object args)
    {
        sender.Stop();
        if (Visible &&
            !IsHideAnimationRunning &&
            !IsDragging &&
            !IsResizing)
        {
            RestoreDesktopLayer(force: true);
        }
    }

    private void ReleaseAutoRestoreTimer()
    {
        Microsoft.UI.Dispatching.DispatcherQueueTimer? timer =
            _autoRestoreTimer;
        if (timer is null)
        {
            return;
        }

        _autoRestoreTimer = null;
        timer.Stop();
        timer.Tick -= AutoRestoreTimer_Tick;
        PerformanceLogger.RecordTransientUiTimerReleased();
    }

    protected override void OnWidgetBoundsInteractionStarting()
    {
        base.OnWidgetBoundsInteractionStarting();
        if (ContentWidgetShell.TitleEditorContent is not null)
        {
            CancelTitleRename();
        }

        if (CurrentContent is FileWidgetContentAdapter fileAdapter)
        {
            fileAdapter.CloseOpenStackPopover();
        }
    }

    public bool PrepareTrayHideAnimation(bool persistVisibility = true)
    {
        if (!Visible || IsHideAnimationRunning || _hideInProgress || IsClosing)
        {
            LogTrayWindow($"PrepareHide skipped visible={Visible} hideRunning={IsHideAnimationRunning}");
            return false;
        }

        InvalidateWindowInteractions();
        if (ContentWidgetShell.TitleEditorContent is not null)
        {
            CancelTitleRename();
        }

        if (CurrentContent is FileWidgetContentAdapter fileAdapter)
        {
            fileAdapter.CloseOpenStackPopover();
        }

        PrepareCompactHostForTrayHide();
        _autoRestoreTimer?.Stop();
        CancelPendingDesktopLayerRestore();
TrayAnimation.NextGeneration();
TrayAnimation.RevealWindowForTrayShow();
if (TrayAnimation.IsPositionTransitionActive)
{
    TrayAnimation.StopAndRestoreWindowPosition();
}
else
{
    TrayAnimation.Stop();
}
IsHideAnimationRunning = true;
        IsTrayShowAnimationInFlight = false;
        _isHidePrepared = true;
        SetTrayHideInputSuppressed(true);
        Visible = false;
        UpdateGlassPresentation();
        NotifyCompactHostVisibilityChanged(false);
        UpdatePersistedVisibility(isVisible: false, persistVisibility);

        LogTrayWindow($"PrepareHide gen={TrayAnimation.Generation}");
        return WidgetTrayAnimationPreparation.TryPrepare(
            () => TrayAnimation.PrepareVisualState(0, 0, WidgetTrayAnimationController.RestingOpacity, WidgetTrayAnimationController.RestingScale),
            CompleteTrayHideAnimation,
            ex => LogTrayWindow($"PrepareHide failed: {ex.Message}"));
    }

    public void PlayPreparedTrayHideAnimation()
    {
        if (!_isHidePrepared || !IsHideAnimationRunning)
        {
            return;
        }

        PlayTrayHideAnimation(CompleteTrayHideAnimation);
    }

    public void ActivateRaisedFromTrayBatch()
    {
        if (!Visible || !CanRevealOnDisplay())
        {
            return;
        }

        if (IsSuspendedForMonitorOcclusion)
        {
            ResumeContentFromMonitorOcclusion();
        }

        HoldTemporaryTopMost();
        base.Activate();
        _ = DeskBox.Services.UIAccessRelayService.TryTransferForegroundIfHigherIntegrity(HWnd);
        Win32Helper.SetForegroundWindow(HWnd);
        RootGrid.Focus(FocusState.Programmatic);
        _contentHost.OnActivated();
    }

    public void EnsureRaisedFromTrayTopMost()
    {
        if (!Visible || !CanRevealOnDisplay())
        {
            return;
        }

        if (IsSuspendedForMonitorOcclusion)
        {
            ResumeContentFromMonitorOcclusion();
        }

        AppWindow.Show(false);
        Win32Helper.ShowWindow(HWnd, Win32Helper.SW_SHOWNOACTIVATE);
        WidgetLayerService.BringToFront(HWnd);
        HoldTemporaryTopMost();
    }

    public void ForceRestoreDesktopLayerFromManager()
    {
        if (!Visible)
        {
            return;
        }

        // Manager teardown always wins over an expanded capsule lease: the
        // whole group is returning to its resting layer, so ending the lease
        // here keeps later interaction elevates working after the teardown.
        EndExpandedWidgetLayerLease();
        RestoreDesktopLayer(force: true);
        _contentHost.OnDeactivated();
    }

    public void RestoreDesktopLayerFromManager()
    {
        if (!Visible)
        {
            return;
        }

        // An expanded capsule lease owns this window's layer until its
        // collapse; a forced demote here would bury it beneath sibling
        // widgets the moment a flyout closes mid-use.
        if (!HasExpandedWidgetLayerLease)
        {
            RestoreDesktopLayer(force: true);
        }

        _contentHost.OnDeactivated();
    }

    public void PrepareForGroupDesktopRestoreFromManager()
    {
        if (!Visible)
        {
            return;
        }

        if (!IsExpandedCapsule)
        {
            EndExpandedWidgetLayerLease();
        }
        CancelPendingDesktopLayerRestore();
    }

    public void CompleteGroupDesktopRestoreFromManager(bool placedAtDesktopLayer)
    {
        if (!Visible)
        {
            return;
        }

        if (placedAtDesktopLayer)
        {
            IsAtDesktopLayer = true;
        }

        ApplyBackdropPreference();
        _contentHost.OnDeactivated();
    }

    public void MarkRaisedAboveDesktopLayerFromManager()
    {
        if (!Visible)
        {
            return;
        }

        IsAtDesktopLayer = false;
        if (IsSuspendedForMonitorOcclusion)
        {
            ResumeContentFromMonitorOcclusion();
        }
    }

    private bool CanRevealOnDisplay() => !ScreenPresence.Hidden(SettingsService.Settings, _config);

    public void HideWindow() => HideWindowCore(false);

    internal void HideForDisconnectedDisplay() => HideWindowCore(true);

    private void HideWindowCore(bool keepIntent)
    {
        if (IsClosing || _hideInProgress)
        {
            return;
        }

        _hideInProgress = true;
        InvalidateWindowInteractions();
        long started = Environment.TickCount64;
        try
        {
            RecordHideStage("prepare", started);
            if (ContentWidgetShell.TitleEditorContent is not null)
            {
                CancelTitleRename();
            }

            if (CurrentContent is FileWidgetContentAdapter fileAdapter)
            {
                fileAdapter.CloseOpenStackPopover();
            }

            App.Current?.WidgetManager?.CancelWidgetSurfaceSwitch(_config.Id);
            TrayAnimation.NextGeneration();
            TrayAnimation.Stop();
            IsHideAnimationRunning = false;
            IsTrayShowAnimationInFlight = false;
            _isHidePrepared = false;
            Visible = false;
            _autoRestoreTimer?.Stop();
            CancelPendingDesktopLayerRestore();
            RecordHideStage("visibility", started);
            if (!keepIntent) UpdatePersistedVisibility(isVisible: false, persistVisibility: true);
            FinishWindowHide(started, releaseBackdrop: true);
        }
        finally
        {
            _hideInProgress = false;
        }
    }

    private void RecordHideStage(string stage, long started) =>
        InteractionBreadcrumbRecorder.Record("widget-hide",
            $"{stage} hwnd=0x{HWnd.ToInt64():X} kind={_config.WidgetKind} " +
            $"layer={SettingsService.Settings.WidgetShell.WidgetLayerMode} elapsedMs={Environment.TickCount64 - started}");

    private void FinishWindowHide(long started, bool releaseBackdrop)
    {
        // Hide once, outside the pointer callback. Reattaching a disappearing
        // window to Explorer before hiding it can synchronously reorder the
        // entire desktop owner band. ShowPrepared* establishes the next layer.
        bool wasSuppressed = SuppressAppWindowCompactVisibilityNotification;
        SuppressAppWindowCompactVisibilityNotification = true;
        try
        {
            RecordHideStage("appwindow-hide", started);
            try
            {
                AppWindow.Hide();
            }
            catch (Exception ex)
            {
                App.Log($"[ContentWidget] AppWindow.Hide failed: {ex.Message}");
            }

            if (!Visible && !IsClosing && Win32Helper.IsWindowVisible(HWnd))
            {
                RecordHideStage("native-hide", started);
                Win32Helper.ShowWindow(HWnd, Win32Helper.SW_HIDE);
            }
        }
        finally
        {
            SuppressAppWindowCompactVisibilityNotification = wasSuppressed;
            SetTrayHideInputSuppressed(false);
        }

        if (Visible || IsClosing)
        {
            return;
        }

        if (Win32Helper.IsWindowTopMost(HWnd))
        {
            RecordHideStage("clear-topmost", started);
            Win32Helper.ClearWindowTopMost(HWnd);
        }

        UpdateGlassPresentation();
        if (releaseBackdrop)
        {
            RecordHideStage("backdrop", started);
            SuspendBackdropTargetsForHiddenWindow();
            ContentWidgetShell.ClearCompactBitmaps();
        }

        RecordHideStage("suspend-visuals", started);
        WidgetShellControl.SuspendVisualActivity();
        NotifyCompactHostVisibilityChanged(false);
        TrayAnimation.RevealWindowForTrayShow();
        TrayAnimation.RestoreVisualState();
        try { TrayAnimation.RestoreWindowPosition(); }
        catch (Exception ex) { LogTrayWindow($"CompleteHide position restore failed: {ex.Message}"); }
        RecordHideStage("suspend-content", started);
        _contentHost.OnDeactivated();
        NotifyVisibleContentSuspended();
        RecordHideStage("complete", started);
    }

    public void CloseWindow()
    {
        if (!DispatcherQueue.HasThreadAccess)
        {
            DispatcherQueue.TryEnqueue(CloseWindow);
            return;
        }

        if (IsClosing)
        {
            return;
        }

        IsClosing = true;
        InvalidateWindowInteractions();
        TrayAnimation.RevealWindowForTrayShow();
        WidgetLayerService.ReleaseWindow(HWnd);
        Close();
    }

    // ── Event setup ────────────────────────────────────────────

    private void OnLanguageChanged()
    {
        ApplyLocalizedFlowDirection();
        _titleViewModel.RefreshDisplayName();
        ApplyLocalizedTitleActionTooltips();
        RefreshCompactPresentation();
    }

    private async Task LoadContentAsync(IWidgetContent content)
    {
        await _contentHost.SetContentAsync(content);
        if (!ReferenceEquals(_contentHost.CurrentContent, content))
        {
            return;
        }

        AttachCompactPresentationSource(content);
        AttachFeedbackSource(content);
        AttachHostContextMenuSource(content);
        AttachCustomSurfaceChromeBridge(content);
        ArmCollapsedContentHibernationIfSettled();
        RefreshCompactPresentation();
        ApplyTitleBarLayout();
    }

    private void AttachFeedbackSource(IWidgetContent content)
    {
        if (_feedbackSource is not null)
        {
            _feedbackSource.FeedbackRequested -= FeedbackSource_FeedbackRequested;
        }

        _feedbackSource = content as IWidgetFeedbackSource;
        if (_feedbackSource is not null)
        {
            _feedbackSource.FeedbackRequested += FeedbackSource_FeedbackRequested;
        }
    }

    private void FeedbackSource_FeedbackRequested(
        object? sender,
        WidgetFeedbackRequestedEventArgs e)
    {
        if (!e.PresentedInline || IsWidgetCollapsed)
            ContentWidgetShell.ShowFeedback(e.Request);
    }

    private void AttachHostContextMenuSource(IWidgetContent content)
    {
        if (content is FileWidgetContentAdapter fileSurface)
        {
            fileSurface.SetHostWindowHandle(HWnd);
        }

        if (_hostContextMenuSource is not null)
        {
            _hostContextMenuSource.HostContextMenuOpening -=
                HostContextMenuSource_HostContextMenuOpening;
        }

        _hostContextMenuSource = content as IWidgetHostContextMenuSource;
        if (_hostContextMenuSource is not null)
        {
            _hostContextMenuSource.HostContextMenuOpening +=
                HostContextMenuSource_HostContextMenuOpening;
        }
    }

    private void HostContextMenuSource_HostContextMenuOpening(
        object? sender,
        WidgetHostContextMenuOpeningEventArgs e)
    {
        if (ReferenceEquals(sender, _contentHost.CurrentContent))
        {
            ProvideWidgetActionsForContentMenu(e);
        }
    }

    private void AttachCompactPresentationSource(IWidgetContent content)
    {
        if (_compactPresentationSource is not null)
        {
            _compactPresentationSource.PropertyChanged -= CompactPresentationSource_PropertyChanged;
        }

        _compactPresentationSource = content switch
        {
            FileWidgetContentAdapter file => file.ViewModel,
            TodoWidgetContentAdapter todo => todo.ViewModel,
            GlanceWidgetContentAdapter glance => glance.ViewModel,
            MusicWidgetContentAdapter music => music.ViewModel,
            WeatherWidgetContentAdapter weather => weather.ViewModel,
            QuickCaptureWidgetContentAdapter quickCapture => quickCapture.ViewModel,
            CustomWidgetContentAdapter custom => custom.ViewModel,
            ClipboardWidgetContentAdapter clipboard => clipboard.ViewModel,
            SearchWidgetContentAdapter search => search.ViewModel,
            _ => null
        };

        if (_compactPresentationSource is not null)
        {
            _compactPresentationSource.PropertyChanged += CompactPresentationSource_PropertyChanged;
        }
    }

    private void CompactPresentationSource_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        // A runtime folder remap rewrites the file view model's managed/mapped
        // identity; push it to the shell immediately instead of waiting for a
        // content switch or window recreation.
        if (sender is WidgetViewModel fileViewModel &&
            e.PropertyName is nameof(WidgetViewModel.TitleIconKind)
                or nameof(WidgetViewModel.IconGlyph))
        {
            ContentWidgetShell.TitleGlyph = fileViewModel.IconGlyph;
            ContentWidgetShell.TitleIconKind = fileViewModel.TitleIconKind;
        }
        else if (sender is CustomWidgetViewModel customViewModel &&
                 e.PropertyName is nameof(CustomWidgetViewModel.ManifestEmojiIcon)
                     or nameof(CustomWidgetViewModel.TitleIconKind)
                     or nameof(CustomWidgetViewModel.TitleGlyph))
        {
            ContentWidgetShell.TitleGlyph = customViewModel.TitleGlyph;
            ContentWidgetShell.TitleIconKind = customViewModel.TitleIconKind;
            SettingsService.UpdateWidget(Config, notifySubscribers: false);
            ApplyCustomTitleIconAndGroupIdentity();
        }

        if (!IsCompactPresentationPropertyRelevant(Config.WidgetKind, e.PropertyName))
        {
            return;
        }

        QueueCompactPresentationRefresh();
    }

    private void QueueCompactPresentationRefresh()
    {
        // The compact surface is refreshed synchronously when a collapse begins,
        // so expanded widgets do not need to keep rewriting their hidden capsule.
        if (IsClosing || !IsWidgetCollapsed || _compactPresentationRefreshQueued)
        {
            return;
        }

        _compactPresentationRefreshQueued = true;
        if (!DispatcherQueue.TryEnqueue(() =>
        {
            _compactPresentationRefreshQueued = false;
            if (!IsClosing && IsWidgetCollapsed)
            {
                RefreshCompactPresentation(reapplySurfaceState: false);
            }
        }))
        {
            _compactPresentationRefreshQueued = false;
        }
    }

    internal static bool IsCompactPresentationPropertyRelevant(
        WidgetKind widgetKind,
        string? propertyName)
    {
        if (string.IsNullOrEmpty(propertyName))
        {
            return true;
        }

        return widgetKind switch
        {
            WidgetKind.Weather => propertyName is
                nameof(WeatherWidgetViewModel.CurrentCondition) or
                nameof(WeatherWidgetViewModel.IsDay) or
                nameof(WeatherWidgetViewModel.UsesRichSkin) or
                nameof(WeatherWidgetViewModel.RichSkinUsesLightText) or
                nameof(WeatherWidgetViewModel.RichBackdropTopColor) or
                nameof(WeatherWidgetViewModel.RichBackdropBottomColor) or
                nameof(WeatherWidgetViewModel.CurrentWeatherCode) or
                nameof(WeatherWidgetViewModel.CurrentTemperatureText) or
                nameof(WeatherWidgetViewModel.CurrentDescription) or
                nameof(WeatherWidgetViewModel.PrecipitationText),
            WidgetKind.Music => propertyName is
                nameof(MusicWidgetViewModel.Title) or
                nameof(MusicWidgetViewModel.Artist) or
                nameof(MusicWidgetViewModel.CurrentLyricLine) or
                nameof(MusicWidgetViewModel.ShowLyrics) or
                nameof(MusicWidgetViewModel.ShowCapsuleLyrics) or
                nameof(MusicWidgetViewModel.StatusText) or
                nameof(MusicWidgetViewModel.ThumbnailImage) or
                nameof(MusicWidgetViewModel.HasSession) or
                nameof(MusicWidgetViewModel.IsPlaying) or
                nameof(MusicWidgetViewModel.CanGoPrevious) or
                nameof(MusicWidgetViewModel.CanGoNext) or
                nameof(MusicWidgetViewModel.PlaybackState) or
                nameof(MusicWidgetViewModel.Duration) or
                nameof(MusicWidgetViewModel.SeekMaximum) or
                nameof(MusicWidgetViewModel.SeekValue),
            WidgetKind.Glance => propertyName is
                nameof(GlanceWidgetViewModel.TimeText) or
                nameof(GlanceWidgetViewModel.DateText) or
                nameof(GlanceWidgetViewModel.WeekdayText) or
                nameof(GlanceWidgetViewModel.TraditionalCalendarTitle) or
                nameof(GlanceWidgetViewModel.HasTraditionalCalendar) or
                nameof(GlanceWidgetViewModel.CurrentImagePath) or
                nameof(GlanceWidgetViewModel.BackgroundImageOpacity) or
                nameof(GlanceWidgetViewModel.HasVisibleCurrentImage) or
                nameof(GlanceWidgetViewModel.ReadabilityStrengthOpacity) or
                nameof(GlanceWidgetViewModel.ReadabilityOpacity) or
                nameof(GlanceWidgetViewModel.TextColorMode) or
                nameof(GlanceWidgetViewModel.CompactForegroundRevision) or
                nameof(GlanceWidgetViewModel.AppearanceRevision) or
                nameof(GlanceWidgetViewModel.ShowTime) or
                nameof(GlanceWidgetViewModel.ShowDate) or
                nameof(GlanceWidgetViewModel.ShowWeekday),
            WidgetKind.Custom => propertyName is
                nameof(CustomWidgetViewModel.CapsuleTitle) or
                nameof(CustomWidgetViewModel.CapsuleSummary) or
                nameof(CustomWidgetViewModel.CapsuleGlyph) or
                nameof(CustomWidgetViewModel.CapsuleProgress) or
                nameof(CustomWidgetViewModel.CapsuleBadge) or
                nameof(CustomWidgetViewModel.CapsuleBadgeIsWarning) or
                nameof(CustomWidgetViewModel.CapsuleEnableBounce) or
                nameof(CustomWidgetViewModel.CapsuleHasPrimaryAction) or
                nameof(CustomWidgetViewModel.CapsulePrimaryActionGlyph) or
                nameof(CustomWidgetViewModel.CapsulePrimaryActionTooltip) or
                nameof(CustomWidgetViewModel.LiveStateKey) or
                nameof(CustomWidgetViewModel.AcceptsFileDrops) or
                nameof(CustomWidgetViewModel.EffectiveDropMode),
            WidgetKind.Clipboard => propertyName is
                nameof(ClipboardWidgetViewModel.CapsuleRevision) or
                nameof(ClipboardWidgetViewModel.TotalItemCount) or
                nameof(ClipboardWidgetViewModel.IsPaused),
            WidgetKind.Search => propertyName is
                nameof(SearchWidgetViewModel.CapsuleRevision),
            _ => true
        };
    }

    private void ApplyLocalizedTitleActionTooltips()
    {
        var localization = App.Current.LocalizationService;
        ToolTipService.SetToolTip(ContentWidgetShell.PositionLockActionButton, localization.T("Widget.LockPosition"));
        ToolTipService.SetToolTip(ContentWidgetShell.SizeLockActionButton, localization.T("Widget.LockSize"));
        ToolTipService.SetToolTip(ContentWidgetShell.AddActionButton, localization.T("Widget.Tooltip.Add"));
        ToolTipService.SetToolTip(ContentWidgetShell.QuickSettingsActionButton, localization.T("CustomWidget.QuickSettings.ButtonTip"));
        ToolTipService.SetToolTip(ContentWidgetShell.MoreActionButton, localization.T("Widget.Tooltip.More"));
        ToolTipService.SetToolTip(ContentWidgetShell.CloseActionButton, localization.T("Widget.FeatureWidget.Disable"));
        ApplyTitleActionAccessibleNames();
    }

    /// <summary>
    /// Accessible names for the shell title action buttons. The lock buttons are
    /// state-aware (lock/unlock wording), so this runs on language change and
    /// whenever the lock state is reapplied via ApplyLockActionIconState.
    /// </summary>
    private void ApplyTitleActionAccessibleNames()
    {
        var localization = App.Current.LocalizationService;
        AutomationProperties.SetName(
            ContentWidgetShell.PositionLockActionButton,
            localization.T(_config.IsPositionLocked ? "Widget.UnlockPosition" : "Widget.LockPosition"));
        AutomationProperties.SetName(
            ContentWidgetShell.SizeLockActionButton,
            localization.T(_config.IsSizeLocked ? "Widget.UnlockSize" : "Widget.LockSize"));
        AutomationProperties.SetName(ContentWidgetShell.AddActionButton, localization.T("Widget.Tooltip.Add"));
        AutomationProperties.SetName(ContentWidgetShell.QuickSettingsActionButton, localization.T("CustomWidget.QuickSettings.ButtonTip"));
        AutomationProperties.SetName(ContentWidgetShell.MoreActionButton, localization.T("Widget.Tooltip.More"));
        AutomationProperties.SetName(ContentWidgetShell.TitleOverflowButton, localization.T("Widget.Tooltip.More"));
        ToolTipService.SetToolTip(ContentWidgetShell.TitleOverflowButton, localization.T("Widget.Tooltip.More"));
        AutomationProperties.SetName(ContentWidgetShell.CloseActionButton, localization.T("Widget.FeatureWidget.Disable"));
        AutomationProperties.SetName(ContentWidgetShell.CollapseActionButton, localization.T("Widget.Shell.Collapse"));
    }

    private void SetupEventHandlers()
    {
        SettingsService.SettingsChanged += OnSettingsChanged;
        Activated += ContentWidgetWindow_Activated;
        AppWindow.Changed += OnAppWindowChanged;
        DisplayChangeWatcher = new WidgetDisplayChangeWatcher(HWnd, DispatcherQueue, RestoreBoundsAfterDisplayChange);
        ContentWidgetShell.RightTapped += ContentWidgetShell_RightTapped;
        ContentWidgetShell.TitleDoubleTapped += ContentWidgetShell_TitleDoubleTapped;
        InstallGroupFileDropFallbackHandlers();

        foreach (var child in ResizeGrid.Children.OfType<FrameworkElement>())
        {
            if (child.Tag is string tag && !string.IsNullOrWhiteSpace(tag))
            {
                child.PointerMoved += ResizeBorder_PointerMoved;
                child.PointerReleased += ResizeBorder_PointerReleased;
                child.PointerEntered += ResizeBorder_PointerEntered;
                child.PointerCaptureLost += ResizeBorder_PointerCaptureLost;
            }
        }

        Closed += ContentWidgetWindow_Closed;
    }

    private void ContentWidgetWindow_Closed(object sender, WindowEventArgs args)
    {
        Closed -= ContentWidgetWindow_Closed;
        IsClosing = true;
        InvalidateWindowInteractions();
        Visible = false;
        ReleaseAutoRestoreTimer();
        try { RemoveGroupFileDropFallbackHandlers(); } catch (Exception ex) { App.Log($"[ContentWidget] Remove group drop fallback failed during close: {ex.Message}"); }
        try { RemoveNativeFileDropBridge(); } catch (Exception ex) { App.Log($"[ContentWidget] Remove native file drop bridge failed during close: {ex.Message}"); }
        App.Current.LocalizationService.LanguageChanged -= OnLanguageChanged;
        SettingsService.SettingsChanged -= OnSettingsChanged;
        Activated -= ContentWidgetWindow_Activated;
        AppWindow.Changed -= OnAppWindowChanged;
        RootGrid.DragOver -= RootGrid_DragOver;
        RootGrid.Drop -= RootGrid_Drop;
        RootGrid.PreviewKeyDown -= RootGrid_PreviewKeyDown;
        RootGrid.PreviewKeyUp -= RootGrid_PreviewKeyUp;
        RootGrid.KeyDown -= RootGrid_KeyDown;
        ContentWidgetShell.RightTapped -= ContentWidgetShell_RightTapped;
        ContentWidgetShell.TitleDoubleTapped -= ContentWidgetShell_TitleDoubleTapped;
        if (_feedbackSource is not null)
        {
            _feedbackSource.FeedbackRequested -= FeedbackSource_FeedbackRequested;
            _feedbackSource = null;
        }
        if (_hostContextMenuSource is not null)
        {
            _hostContextMenuSource.HostContextMenuOpening -= HostContextMenuSource_HostContextMenuOpening;
            _hostContextMenuSource = null;
        }
        DetachCustomSurfaceChromeBridge();
        if (_compactPresentationSource is not null)
        {
            _compactPresentationSource.PropertyChanged -= CompactPresentationSource_PropertyChanged;
            _compactPresentationSource = null;
        }
        try { TrayAnimation.RevealWindowForTrayShow(); } catch { }
        try { CleanupBase(); } catch (Exception ex) { App.Log($"[ContentWidget] CleanupBase failed during close: {ex.Message}"); }
        try { _contentHost.DisposeContent(); } catch (Exception ex) { App.Log($"[ContentWidget] DisposeContent failed during close: {ex.Message}"); }
        try { DisposeCachedGroupContents(); } catch (Exception ex) { App.Log($"[ContentWidget] Dispose cached group content failed during close: {ex.Message}"); }

        foreach (var child in ResizeGrid.Children.OfType<FrameworkElement>())
        {
            if (child.Tag is string tag && !string.IsNullOrWhiteSpace(tag))
            {
                child.PointerPressed -= ResizeBorder_PointerPressed;
                child.PointerMoved -= ResizeBorder_PointerMoved;
                child.PointerReleased -= ResizeBorder_PointerReleased;
                child.PointerEntered -= ResizeBorder_PointerEntered;
                child.PointerCaptureLost -= ResizeBorder_PointerCaptureLost;
            }
        }

        ContentWidgetShell.DataContext = null;
        ResizeGrid.Children.Clear();
        RootGrid.Children.Clear();
        Content = null;
    }

    internal void DisposeHostedContentEarly() => _contentHost.DisposeContent();

    internal void RefreshCompactPresentationFromHost() => RefreshCompactPresentation();

    private void OnSettingsChanged()
    {
        bool appearanceOnly =
            SettingsService.LastNotifiedChangeKind == SettingsChangeKind.Appearance;
        if (!DispatcherQueue.HasThreadAccess)
        {
            DispatcherQueue.TryEnqueue(() => ApplySettingsChanged(appearanceOnly));
            return;
        }

        ApplySettingsChanged(appearanceOnly);
    }

    internal bool IsTitleEditorActive =>
        _isCommittingTitleRename || ContentWidgetShell.TitleEditorContent is not null;

    internal void RefreshTitlePresentation()
    {
        _titleViewModel.RefreshDisplayName();
        if (CurrentContent is Controls.WidgetContents.FileWidgetContentAdapter fileContent)
        {
            ContentWidgetShell.TitleIconKind = fileContent.ViewModel.TitleIconKind;
        }

        ApplyCustomTitleIconAndGroupIdentity();
    }

    private void ApplySettingsChanged(bool appearanceOnly)
    {
        if (appearanceOnly)
        {
            // The appearance preview channel already applied corner,
            // foreground, backdrop, title layout, and content appearance to
            // this window; the settings refreshed here are unchanged.
            return;
        }

        ContentWidgetShell.ShowHoverButtons = SettingsService.Settings.ShowHoverButtons;
        _titleViewModel.RefreshDisplayName();
        _titleViewModel.RefreshMetrics();
        ApplyAppearancePreview();
        TrimDetachedInactiveGroupContentViewsForVisibleIdle();
    }

    // ── Drag handlers (delegate to base) ───────────────────────

    private static Windows.UI.Color WithAlpha(Windows.UI.Color color, byte alpha)
    {
        return Windows.UI.Color.FromArgb(alpha, color.R, color.G, color.B);
    }

    // ── Nested: title view model ───────────────────────────────

#if DESKBOX_NATIVE_AOT
    [WinRT.GeneratedBindableCustomProperty([
        nameof(DisplayName),
        nameof(TitleIconSize),
        nameof(TitleTextSize)
    ], [])]
#endif
    private sealed partial class ContentWidgetTitleViewModel : System.ComponentModel.INotifyPropertyChanged
    {
        private readonly SettingsService _settingsService;
        private string? _cachedDisplayName;
        private string? _cachedName;
        private string? _cachedCultureName;
        private string? _cachedTemplateId;
        private bool _cachedIsDefaultTitle;
        private WidgetKind _cachedWidgetKind;

        public ContentWidgetTitleViewModel(WidgetConfig config, SettingsService settingsService)
        {
            Config = config;
            _settingsService = settingsService;
        }

        public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;

        public WidgetConfig Config { get; private set; }

        public string DisplayName
        {
            get
            {
                var localization = App.Current.LocalizationService;
                string currentCulture = localization.CurrentCultureName;
                string? currentName = Config.Name;
                bool isDefaultTitle = Config.IsDefaultTitle;
                WidgetKind kind = Config.WidgetKind;
                string? tplId = kind == WidgetKind.Custom &&
                                Config.Metadata.TryGetValue(CustomWidgetViewModel.TemplateMetadataKey, out string? rawTpl)
                    ? rawTpl
                    : null;

                if (_cachedDisplayName is not null &&
                    _cachedIsDefaultTitle == isDefaultTitle &&
                    _cachedWidgetKind == kind &&
                    string.Equals(_cachedName, currentName, StringComparison.Ordinal) &&
                    string.Equals(_cachedCultureName, currentCulture, StringComparison.Ordinal) &&
                    string.Equals(_cachedTemplateId, tplId, StringComparison.Ordinal))
                {
                    return _cachedDisplayName;
                }

                string resolved = CustomWidgetTemplates.ResolveAutoDisplayTitle(Config, localization);
                _cachedDisplayName = resolved;
                _cachedIsDefaultTitle = isDefaultTitle;
                _cachedWidgetKind = kind;
                _cachedName = currentName;
                _cachedCultureName = currentCulture;
                _cachedTemplateId = tplId;
                return resolved;
            }
        }

        public double TitleIconSize
        {
            get
            {
                double iconSize = SettingsService.NormalizeIconSize(_settingsService.Settings.IconSize);
                return Math.Clamp(Math.Round(iconSize * 0.72 * 0.56 * 0.54), 11, 18);
            }
        }

        public double TitleTextSize
        {
            get
            {
                double textSize = SettingsService.NormalizeTextSize(_settingsService.Settings.TextSize);
                return Math.Min(SettingsService.MaxTextSize + 2, textSize + 3);
            }
        }

        public void SetConfig(WidgetConfig config)
        {
            Config = config;
            RefreshDisplayName();
        }

        public void RefreshDisplayName()
        {
            _cachedDisplayName = null;
            PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(DisplayName)));
        }

        public void RefreshMetrics()
        {
            PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(TitleIconSize)));
            PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(TitleTextSize)));
        }
    }
}
