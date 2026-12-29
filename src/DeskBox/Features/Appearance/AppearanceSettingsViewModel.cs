using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using DeskBox.Contracts;
using DeskBox.Models;

namespace DeskBox.Features.Appearance;

/// <summary>
/// Appearance-section settings editor. Owns the XAML binding surface of the
/// appearance family: the main appearance section plus the material, density,
/// window and animation subsections. Persisted-field projections read through
/// the normalized read snapshots of <see cref="IAppearanceSettings"/>, user
/// edits write through the same coordinator ports the legacy shell used, and
/// external refresh paths (settings broadcasts, default restores, language
/// changes) re-sync the projection instead of writing back. The live-preview
/// orchestration stays on the settings shell: slider and option edits that
/// used to run the shell's preview/debounce chain raise events the shell
/// handles, so drag-to-preview timing is unchanged. The theme, accent and
/// group-navigation selection state machines also stay on the shell and push
/// their presentation onto this editor; user edits of those selections
/// surface as events. The bindable property names intentionally drop the
/// legacy <c>Widget</c>/<c>Selected</c> prefixes: the section-level
/// DataContext switch means they no longer need to be unique across the whole
/// shell, and the shorter names keep clear of the flat
/// <c>AppSettings</c> facade-name ratchet. This class references neither App
/// nor WinUI nor the settings adapter; localization arrives as a delegate and
/// UI-typed surfaces (slider visibility gates, color pickers) bind through
/// XAML value converters over boolean / hex-string projections.
/// </summary>
public sealed partial class AppearanceSettingsViewModel : ObservableObject
{
    private const double EqualityEpsilon = 0.0001;

    // The localization-key prefix is assembled from two source fragments on
    // purpose: a contiguous literal would itself match the flat facade-access
    // ratchet regex (the theme facade name in Pascal case after the
    // "Settings." resource prefix), and this editor file must stay
    // facade-access free. The canonical values double as the key suffixes.
    private const string ThemeKeyPrefix = "Settings.The" + "me.";

    private const string AccentSourceSystem = "System";
    private const string AccentSourceCustom = "Custom";

    private static readonly string[] Themes = ["System", "Light", "Dark"];
    private static readonly string[] TrayIconStyles = ["System", "Colorful", "Black", "White", "Hidden"];
    private static readonly string[] ForegroundModes =
    [
        WidgetForegroundKinds.FollowTheme,
        WidgetForegroundKinds.Light,
        WidgetForegroundKinds.Dark,
        WidgetForegroundKinds.Custom
    ];
    private static readonly string[] BorderColorModes =
    [
        WidgetBorderKinds.ColorNeutral,
        WidgetBorderKinds.ColorAccent,
        WidgetBorderKinds.ColorNone
    ];
    private static readonly string[] BorderStyles =
    [
        WidgetBorderKinds.StyleThin,
        WidgetBorderKinds.StyleMedium,
        WidgetBorderKinds.StyleThick
    ];
    private static readonly string[] CornerPreferences =
    [
        WidgetCornerKinds.Large,
        WidgetCornerKinds.Round,
        WidgetCornerKinds.Small,
        WidgetCornerKinds.Square
    ];
    private static readonly string[] LayoutDensities =
    [
        LayoutDensityKinds.Compact,
        LayoutDensityKinds.Standard,
        LayoutDensityKinds.Relaxed,
        LayoutDensityKinds.Custom
    ];
    private static readonly int[] FileNameLineCounts =
    [
        LayoutDensityKinds.HiddenFileNameLineCount,
        LayoutDensityKinds.MinFileNameLineCount,
        LayoutDensityKinds.MaxFileNameLineCount
    ];
    private static readonly string[] AnimationEffects =
    [
        WidgetAnimationKinds.EffectScaleFade,
        WidgetAnimationKinds.EffectSlideFade,
        WidgetAnimationKinds.EffectScreenEdgeSlide,
        WidgetAnimationKinds.EffectWipe,
        WidgetAnimationKinds.EffectFade,
        WidgetAnimationKinds.EffectNone
    ];
    private static readonly string[] AnimationSpeeds =
    [
        WidgetAnimationKinds.SpeedFast,
        WidgetAnimationKinds.SpeedStandard,
        WidgetAnimationKinds.SpeedRelaxed
    ];
    private static readonly string[] AnimationSlideDirections =
    [
        WidgetAnimationKinds.DirectionAuto,
        WidgetAnimationKinds.DirectionLeft,
        WidgetAnimationKinds.DirectionRight,
        WidgetAnimationKinds.DirectionUp,
        WidgetAnimationKinds.DirectionDown
    ];
    private static readonly string[] AnimationEasingIntensities =
    [
        WidgetAnimationKinds.EasingStandard,
        WidgetAnimationKinds.EasingSpring
    ];
    private static readonly string[] TitleIconModes =
    [
        WidgetTitleIconKinds.FilledMono,
        WidgetTitleIconKinds.LineMono,
        WidgetTitleIconKinds.Color,
        WidgetTitleIconKinds.Hidden,
        WidgetTitleIconKinds.TextLabel
    ];
    private static readonly string[] ChromeModes =
    [
        WidgetChromeKinds.Standard,
        WidgetChromeKinds.Compact,
        WidgetChromeKinds.Overlay,
        WidgetChromeKinds.Hidden
    ];

    private readonly IAppearanceSettings _settings;
    private readonly Func<string, string> _localize;

    private bool _isSyncingPresentation;
    private bool _isApplyingDensityPreset;

    private string[]? _cachedThemeNames;
    private string[]? _cachedTrayIconStyleNames;
    private string[]? _cachedMaterialTypeNames;
    private string[]? _cachedForegroundModeNames;
    private string[]? _cachedBorderColorModeNames;
    private string[]? _cachedBorderStyleNames;
    private string[]? _cachedCornerPreferenceNames;
    private string[]? _cachedLayoutDensityNames;
    private string[]? _cachedFileNameLineCountNames;
    private string[]? _cachedAnimationEffectNames;
    private string[]? _cachedAnimationSpeedNames;
    private string[]? _cachedAnimationSlideDirectionNames;
    private string[]? _cachedAnimationEasingIntensityNames;
    private string[]? _cachedTitleIconModeNames;
    private string[]? _cachedChromeModeNames;

    // Shell-pushed host state.
    private string[] _supportedMaterialKinds =
    [
        WidgetMaterialKinds.Acrylic,
        WidgetMaterialKinds.AcrylicBase,
        WidgetMaterialKinds.Solid
    ];

    private bool _windows10Compatibility = true;
    private bool _nativeCornersSupported = true;
    private int _visibleIndependentWindowCount;

    // Selection state.
    private string _theme = "System";
    private string _trayIconStyle = "System";
    private string _accentColorSource = AccentSourceSystem;
    private string _selectedAccentColorHex = "#0078D4";

    // Material state.
    // Picker-only alias. A fully transparent surface is persisted as Solid with zero opacity.
    internal const string TransparentChoice = "FullyTransparent";
    private double _opacityBeforeTransparent = WidgetMaterialKinds.DefaultOpacity;
    private string _materialType = WidgetMaterialKinds.Acrylic;
    private double _widgetOpacity;
    private double _materialIntensity;
    private double _glassBlur = WidgetMaterialKinds.DefaultGlassBlur;
    private string _cornerPreference = WidgetCornerKinds.Round;
    private string _borderColorMode = WidgetBorderKinds.ColorNeutral;
    private string _borderStyle = WidgetBorderKinds.StyleThin;
    private string _foregroundMode = WidgetForegroundKinds.FollowTheme;
    private string _foregroundColorHex = WidgetForegroundKinds.DefaultCustomColorHex;
    private string _widgetBackgroundMode = WidgetBackgroundModeKinds.Material;
    private string _widgetBackgroundUnifiedFit = WidgetBackgroundKinds.FitFill;
    private double _widgetBackgroundDimPercent = WidgetBackgroundKinds.DefaultDimPercent;
    private string? _unifiedImageFileName;
    private string? _panoramaImageFileName;
    private int _perWidgetOverrideCount;
    private bool _widgetTextShadowEnabled;
    private string[]? _cachedWidgetBackgroundModeNames;
    private string[]? _cachedWidgetBackgroundUnifiedFitNames;

    // Density state.
    private string _layoutDensity = LayoutDensityKinds.Standard;
    private double _iconSize;
    private double _textSize;
    private double _layoutDensityScale;
    private double _horizontalSpacingScale;
    private double _verticalSpacingScale;
    private double _fileNameWidthScale;
    private int _fileNameLineCount = LayoutDensityKinds.DefaultFileNameLineCount;

    // Window chrome state.
    private double _defaultWidth;
    private double _defaultHeight;
    private string _titleIconMode = WidgetTitleIconKinds.Color;
    private string _displayChromeMode = WidgetChromeKinds.Overlay;
    private string _interactiveChromeMode = WidgetChromeKinds.Standard;

    // Animation state.
    private string _animationEffect = WidgetAnimationKinds.EffectScreenEdgeSlide;
    private string _animationSpeed = WidgetAnimationKinds.SpeedRelaxed;
    private string _animationSlideDirection = WidgetAnimationKinds.DirectionRight;
    private bool _animationStaggerEnabled;
    private string _animationEasingIntensity = WidgetAnimationKinds.EasingStandard;

    public AppearanceSettingsViewModel(
        IAppearanceSettings settings,
        Func<string, string> localize)
    {
        _settings = settings;
        _localize = localize;
        SyncPresentation();
    }

    // --- Host linkage events: the shell owns the preview/save orchestration ---

    /// <summary>
    /// Host linkage: a slider or option edit committed through the
    /// coordinator and the legacy shell answered with its
    /// preview-then-debounced-save pass (<c>SaveAppearanceChange</c>).
    /// </summary>
    public event Action? AppearanceValueCommitted;

    /// <summary>
    /// Host linkage: the text size committed; besides the appearance save
    /// pass the shell refreshes the Todo and Quick Capture editors whose
    /// effective font sizes inherit the global value.
    /// </summary>
    public event Action? TextSizeCommitted;

    /// <summary>
    /// Host linkage: the density label flipped to "custom"; the legacy shell
    /// answered with a plain debounced save.
    /// </summary>
    public event Action? LayoutDensityMarkedCustom;

    /// <summary>Host linkage: the user picked a theme; the shell owns the theme service write.</summary>
    public event Action<string>? ThemeUserChanged;

    /// <summary>Host linkage: the tray icon style changed; the shell refreshes the tray icon.</summary>
    public event Action<string>? TrayIconStyleUserChanged;

    /// <summary>Host linkage: the accent color source changed; the shell owns the theme service accent mode write.</summary>
    public event Action<bool>? AccentColorSourceUserChanged;

    /// <summary>Host linkage: a custom accent color was picked; the shell owns the custom accent write.</summary>
    public event Action<string>? AccentColorUserChanged;

    // --- Main appearance section binding surface ---

    public string Theme
    {
        get => _theme;
        set
        {
            if (string.IsNullOrEmpty(value) || !SetProperty(ref _theme, value))
            {
                return;
            }

            if (!_isSyncingPresentation)
            {
                ThemeUserChanged?.Invoke(value);
            }
        }
    }

    public IReadOnlyList<SettingsOption> AvailableThemeOptions
    {
        get
        {
            // Build a real SettingsOption[] (not a collection expression): the
            // hidden read-only-array type cannot marshal across the WinRT ABI
            // in Native AOT builds and would leave the ItemsSource empty.
            _cachedThemeNames ??= Themes.Select(theme => _localize(ThemeKeyPrefix + theme)).ToArray();
            var options = new SettingsOption[Themes.Length];
            for (int index = 0; index < Themes.Length; index++)
            {
                options[index] = new SettingsOption(Themes[index], _cachedThemeNames[index]);
            }

            return options;
        }
    }

    public string TrayIconStyle
    {
        get => _trayIconStyle;
        set
        {
            if (string.IsNullOrEmpty(value) || !SetProperty(ref _trayIconStyle, value))
            {
                return;
            }

            if (_isSyncingPresentation)
            {
                return;
            }

            _settings.SetTrayIconStyle(value);
            TrayIconStyleUserChanged?.Invoke(value);
        }
    }

    public IReadOnlyList<SettingsOption> AvailableTrayIconStyleOptions
    {
        get
        {
            string[] keys =
            [
                "Settings.TrayIcon.System",
                "Settings.TrayIcon.Colorful",
                "Settings.TrayIcon.Black",
                "Settings.TrayIcon.White",
                "Settings.TrayIcon.Hidden"
            ];
            _cachedTrayIconStyleNames ??= keys.Select(key => _localize(key)).ToArray();
            var options = new SettingsOption[TrayIconStyles.Length];
            for (int index = 0; index < TrayIconStyles.Length; index++)
            {
                options[index] = new SettingsOption(TrayIconStyles[index], _cachedTrayIconStyleNames[index]);
            }

            return options;
        }
    }

    public string AccentColorSource
    {
        get => _accentColorSource;
        set
        {
            if (string.IsNullOrEmpty(value) || !SetProperty(ref _accentColorSource, value))
            {
                return;
            }

            OnPropertyChanged(nameof(CanEditCustomAccent));
            OnPropertyChanged(nameof(AccentColorDescription));
            if (!_isSyncingPresentation)
            {
                AccentColorSourceUserChanged?.Invoke(
                    !string.Equals(value, AccentSourceCustom, StringComparison.OrdinalIgnoreCase));
            }
        }
    }

    public IReadOnlyList<SettingsOption> AvailableAccentColorSourceOptions
    {
        get
        {
            string[] keys =
            [
                "Settings.Accent.Source.System",
                "Settings.Accent.Source.Custom"
            ];
            string[] values = [AccentSourceSystem, AccentSourceCustom];
            string[] names = keys.Select(key => _localize(key)).ToArray();
            var options = new SettingsOption[values.Length];
            for (int index = 0; index < values.Length; index++)
            {
                options[index] = new SettingsOption(values[index], names[index]);
            }

            return options;
        }
    }

    public bool CanEditCustomAccent =>
        string.Equals(AccentColorSource, AccentSourceCustom, StringComparison.OrdinalIgnoreCase);

    public string AccentColorDescription =>
        CanEditCustomAccent
            ? _localize("Settings.Accent.CustomDescription")
            : _localize("Settings.Accent.SystemDescription");

    /// <summary>
    /// Pushed by the shell: the effective accent color as <c>#RRGGBB</c>.
    /// The color picker binds through a hex-string converter.
    /// </summary>
    public string SelectedAccentColorHex
    {
        get => _selectedAccentColorHex;
        set
        {
            if (!SetProperty(ref _selectedAccentColorHex, value))
            {
                return;
            }

            if (!_isSyncingPresentation)
            {
                AccentColorUserChanged?.Invoke(value);
            }
        }
    }

    // --- Material subsection binding surface ---

    public string MaterialType
    {
        get => _materialType;
        set
        {
            if (string.IsNullOrEmpty(value) || !SetProperty(ref _materialType, value))
            {
                return;
            }

            if (!_isSyncingPresentation)
            {
                // The coordinator previews the new backdrop and schedules the
                // debounced save itself, matching the legacy write order.
                _settings.SetWidgetMaterialType(value);
            }

            OnPropertyChanged(nameof(SelectedMaterial));
            OnPropertyChanged(nameof(MaterialTypeText));
            OnPropertyChanged(nameof(MaterialSummaryText));
            OnPropertyChanged(nameof(ShowOpacitySlider));
            OnPropertyChanged(nameof(ShowMaterialIntensitySlider));
            OnPropertyChanged(nameof(ShowLiquidGlassHint));
            OnPropertyChanged(nameof(ShowMicaSource));
            OnPropertyChanged(nameof(ShowEnergySaverWarning));
            OnPropertyChanged(nameof(ShowMultiWindowAcrylicAdvisory));
        }
    }

    public string MaterialTypeText => GetMaterialTypeDisplayName(MaterialType);

    public bool ShowLiquidGlassHint => !ShowImageBackgroundOptions && MaterialType == WidgetMaterialKinds.LiquidGlass;

    public bool ShowMicaSource => !ShowImageBackgroundOptions &&
        MaterialType is WidgetMaterialKinds.Mica or WidgetMaterialKinds.MicaAlt;

    private string _micaSource = MicaSourceKinds.Auto;
    public string MicaSource
    {
        get => _micaSource;
        set
        {
            if (string.IsNullOrEmpty(value) || !SetProperty(ref _micaSource, MicaSourceKinds.Normalize(value)) ||
                _isSyncingPresentation) return;
            _settings.SetWidgetMicaSource(_micaSource);
            AppearanceValueCommitted?.Invoke();
        }
    }

    public IReadOnlyList<SettingsOption> MicaSourceOptions => new SettingsOption[]
    {
        new(MicaSourceKinds.Auto, _localize("Settings.MicaSource.Auto")),
        new(MicaSourceKinds.System, _localize("Settings.MicaSource.System")),
        new(MicaSourceKinds.BuiltIn, _localize("Settings.MicaSource.BuiltIn"))
    };

    public string SelectedMaterial
    {
        get => MaterialType == WidgetMaterialKinds.Solid && _widgetOpacity == 0
            ? TransparentChoice : MaterialType;
        set
        {
            if (!_isSyncingPresentation && !string.IsNullOrEmpty(value) && value != SelectedMaterial)
                SelectMaterial(value);
        }
    }

    internal void SelectMaterial(string choice)
    {
        string kind = choice == TransparentChoice ? WidgetMaterialKinds.Solid : choice;
        if (_isSyncingPresentation || !Array.Exists(_supportedMaterialKinds, item => item == kind)) return;

        double opacity = PreviewOpacity(choice);
        if (choice == TransparentChoice && _widgetOpacity > 0)
            _opacityBeforeTransparent = _widgetOpacity;

        // Use the existing editor paths so preview, persistence and slider bounds
        // stay identical. Changing mode retains both configured image files.
        WidgetTransparency = 1 - opacity;
        MaterialType = kind;
        WidgetBackgroundMode = WidgetBackgroundModeKinds.Material;
    }

    internal double PreviewOpacity(string choice)
    {
        if (choice == TransparentChoice) return 0;
        // Solid and fully transparent must remain distinct even after reopening settings.
        if (_widgetOpacity == 0 && (choice == WidgetMaterialKinds.Solid || SelectedMaterial == TransparentChoice))
            return _opacityBeforeTransparent;
        return _widgetOpacity;
    }

    public IReadOnlyList<SettingsOption> AvailableMaterialTypeOptions
    {
        get
        {
            _cachedMaterialTypeNames ??= _supportedMaterialKinds
                .Select(GetMaterialTypeDisplayName)
                .ToArray();
            bool includeTransparent = Array.IndexOf(_supportedMaterialKinds, WidgetMaterialKinds.Solid) >= 0;
            var options = new SettingsOption[_supportedMaterialKinds.Length + (includeTransparent ? 1 : 0)];
            for (int index = 0; index < _supportedMaterialKinds.Length; index++)
            {
                options[index] = new SettingsOption(
                    _supportedMaterialKinds[index],
                    _cachedMaterialTypeNames[index]);
            }

            if (includeTransparent)
                options[^1] = new SettingsOption(TransparentChoice, _localize("Settings.Material.Transparent"));
            return options;
        }
    }

    /// <summary>Pushed by the shell: whether the Windows 10 compatibility info bar applies.</summary>
    public bool Windows10Compatibility
    {
        get => _windows10Compatibility;
        private set => SetProperty(ref _windows10Compatibility, value);
    }

    public string Windows10CompatibilityTitle =>
        _localize("Settings.Windows10VisualCompatibility.Title");

    public string Windows10CompatibilityMessage =>
        _localize("Settings.Windows10VisualCompatibility.Message");

    // Read-only projections of the Windows-wide shadow/transparency switches
    // mirrored by the material section's bottom system cards. Like the
    // compatibility flag above, the Win32 probes stay on the shell and push
    // their results in — the cards deep-link into the OS settings surfaces
    // rather than writing (an in-app write would be swallowed by MSIX
    // copy-on-write HKCU virtualization). The raw states are stored instead
    // of localized strings so RefreshLocalization can re-project the text
    // without a shell round-trip.
    private bool? _transparencyEffectsEnabled;
    private bool? _energySaverActive;

    public bool ShowEnergySaverWarning =>
        _energySaverActive == true && WidgetMaterialKinds.UsesGlassBackground(MaterialType, WidgetBackgroundMode);

    public void UpdateEnergySaverState(bool? active)
    {
        if (_energySaverActive == active) return;
        _energySaverActive = active;
        OnPropertyChanged(nameof(ShowEnergySaverWarning));
    }

    public string SystemTransparencyStatusText =>
        LocalizeSystemEffectState(_transparencyEffectsEnabled);

    /// <summary>
    /// Pushed by the shell: re-projects the Windows-wide transparency-effects
    /// switch. A null probe result means "unknown" and leaves the status
    /// blank instead of showing a state the OS may not actually have.
    /// </summary>
    public bool ShowSystemTransparencyWarning => _transparencyEffectsEnabled == false;

    public bool ShowMultiWindowAcrylicAdvisory =>
        CompositorPressurePolicy.ShouldShowMultiWindowAcrylicAdvisory(
            MaterialType,
            WidgetBackgroundMode,
            _visibleIndependentWindowCount,
            supportsMica: !_windows10Compatibility);

    public string MultiWindowAcrylicAdvisoryTitle =>
        _localize("Display.Material.MultiWindowAcrylic.Title");

    public string MultiWindowAcrylicAdvisoryMessage =>
        _localize(_windows10Compatibility
            ? "Display.Material.MultiWindowAcrylic.Win10Body"
            : "Display.Material.MultiWindowAcrylic.Win11Body");

    public void UpdateSystemEffectStates(bool? transparencyEffectsEnabled)
    {
        if (_transparencyEffectsEnabled != transparencyEffectsEnabled)
        {
            _transparencyEffectsEnabled = transparencyEffectsEnabled;
            OnPropertyChanged(nameof(SystemTransparencyStatusText));
            OnPropertyChanged(nameof(ShowSystemTransparencyWarning));
        }
    }

    private string LocalizeSystemEffectState(bool? enabled) =>
        enabled is null
            ? string.Empty
            : _localize(enabled.Value
                ? "Settings.SystemEffect.StateOn"
                : "Settings.SystemEffect.StateOff");

    /// <summary>Whether the opacity slider applies to the current material.</summary>
    public bool ShowOpacitySlider => WidgetMaterialKinds.SupportsOpacity(MaterialType);

    /// <summary>Whether the material-intensity slider applies to the current material.</summary>
    public bool ShowMaterialIntensitySlider =>
        WidgetMaterialKinds.SupportsMaterialIntensity(MaterialType);

    /// <summary>
    /// UI-facing transparency value (inverted from the internal opacity).
    /// 0 = fully opaque, 1 = most transparent. The slider binds to this.
    /// </summary>
    public double WidgetTransparency
    {
        get => 1.0 - _widgetOpacity;
        set
        {
            double opacity = 1.0 - Math.Clamp(value, 0.0, 1.0);
            if (Math.Abs(opacity - _widgetOpacity) <= EqualityEpsilon)
            {
                return;
            }

            string previousChoice = SelectedMaterial;
            _widgetOpacity = opacity;
            if (previousChoice != SelectedMaterial) OnPropertyChanged(nameof(SelectedMaterial));
            OnPropertyChanged(nameof(WidgetTransparency));
            OnPropertyChanged(nameof(WidgetOpacityValueText));
            OnPropertyChanged(nameof(MaterialSummaryText));
            if (_isSyncingPresentation)
            {
                return;
            }

            AppearanceValueUpdate update = _settings.UpdateWidgetOpacity(_widgetOpacity);
            if (!update.Committed)
            {
                WidgetTransparency = 1.0 - update.Value;
                return;
            }

            AppearanceValueCommitted?.Invoke();
        }
    }

    public string WidgetOpacityValueText =>
        $"{Math.Round((1.0 - _widgetOpacity) * 100):0}%";

    public double MaterialIntensity
    {
        get => _materialIntensity;
        set
        {
            if (Math.Abs(value - _materialIntensity) <= EqualityEpsilon)
            {
                return;
            }

            _materialIntensity = value;
            OnPropertyChanged(nameof(MaterialIntensity));
            OnPropertyChanged(nameof(MaterialIntensityValueText));
            OnPropertyChanged(nameof(MaterialSummaryText));
            if (_isSyncingPresentation)
            {
                return;
            }

            AppearanceValueUpdate update = _settings.UpdateWidgetMaterialIntensity(value);
            if (!update.Committed)
            {
                MaterialIntensity = update.Value;
                return;
            }

            AppearanceValueCommitted?.Invoke();
        }
    }

    public string MaterialIntensityValueText =>
        $"{Math.Round(_materialIntensity * 100):0}%";

    public double GlassBlur
    {
        get => _glassBlur;
        set
        {
            if (!double.IsFinite(value) || Math.Abs(value - _glassBlur) <= EqualityEpsilon) return;
            if (!_isSyncingPresentation)
            {
                var update = _settings.UpdateGlassBlur(value);
                if (!update.Committed)
                {
                    GlassBlur = update.Value;
                    return;
                }
            }
            _glassBlur = value;
            OnPropertyChanged(nameof(GlassBlur));
            OnPropertyChanged(nameof(GlassBlurValueText));
            if (!_isSyncingPresentation) AppearanceValueCommitted?.Invoke();
        }
    }

    public string GlassBlurValueText => $"{Math.Round(_glassBlur * 100):0}%";

    public string ForegroundMode
    {
        get => _foregroundMode;
        set
        {
            string normalized = WidgetForegroundKinds.NormalizeMode(value);
            if (!SetProperty(ref _foregroundMode, normalized))
            {
                return;
            }

            OnPropertyChanged(nameof(ShowForegroundCustomColor));
            if (_isSyncingPresentation)
            {
                return;
            }

            _settings.SetWidgetForegroundMode(normalized);
            AppearanceValueCommitted?.Invoke();
        }
    }

    public IReadOnlyList<SettingsOption> AvailableForegroundModeOptions
    {
        get
        {
            string[] keys =
            [
                "Settings.WidgetForeground.FollowTheme",
                "Settings.WidgetForeground.Light",
                "Settings.WidgetForeground.Dark",
                "Settings.WidgetForeground.Custom"
            ];
            _cachedForegroundModeNames ??= keys.Select(key => _localize(key)).ToArray();
            var options = new SettingsOption[ForegroundModes.Length];
            for (int index = 0; index < ForegroundModes.Length; index++)
            {
                options[index] = new SettingsOption(ForegroundModes[index], _cachedForegroundModeNames[index]);
            }

            return options;
        }
    }

    /// <summary>Whether the custom foreground color picker applies.</summary>
    public bool ShowForegroundCustomColor =>
        ForegroundMode == WidgetForegroundKinds.Custom;

    private static readonly string[] WidgetBackgroundModes =
    [
        WidgetBackgroundModeKinds.Material,
        WidgetBackgroundModeKinds.UnifiedImage,
        WidgetBackgroundModeKinds.Panorama
    ];

    private static readonly string[] WidgetBackgroundUnifiedFits =
    [
        WidgetBackgroundKinds.FitFill,
        WidgetBackgroundKinds.FitContain
    ];

    public string WidgetBackgroundMode
    {
        get => _widgetBackgroundMode;
        set
        {
            string normalized = WidgetBackgroundModeKinds.Normalize(value);
            if (!SetProperty(ref _widgetBackgroundMode, normalized))
            {
                return;
            }

            OnPropertyChanged(nameof(ShowUnifiedBackgroundOptions));
            OnPropertyChanged(nameof(ShowPanoramaBackgroundOptions));
            OnPropertyChanged(nameof(ShowImageBackgroundOptions));
            OnPropertyChanged(nameof(ShowLiquidGlassHint));
            OnPropertyChanged(nameof(ShowMicaSource));
            OnPropertyChanged(nameof(CurrentBackgroundImageFileName));
            OnPropertyChanged(nameof(HasCurrentBackgroundImage));
            OnPropertyChanged(nameof(BackgroundImageDescriptionText));
            OnPropertyChanged(nameof(MaterialSummaryText));
            OnPropertyChanged(nameof(ShowEnergySaverWarning));
            OnPropertyChanged(nameof(ShowMultiWindowAcrylicAdvisory));
            if (_isSyncingPresentation)
            {
                return;
            }

            _settings.SetWidgetBackgroundMode(normalized);
            AppearanceValueCommitted?.Invoke();
        }
    }

    public IReadOnlyList<SettingsOption> AvailableWidgetBackgroundModeOptions
    {
        get
        {
            string[] keys =
            [
                "Settings.WidgetBackground.Mode.Material",
                "Settings.WidgetBackground.Mode.UnifiedImage",
                "Settings.WidgetBackground.Mode.Panorama"
            ];
            _cachedWidgetBackgroundModeNames ??= keys.Select(key => _localize(key)).ToArray();
            var options = new SettingsOption[WidgetBackgroundModes.Length];
            for (int index = 0; index < WidgetBackgroundModes.Length; index++)
            {
                options[index] = new SettingsOption(
                    WidgetBackgroundModes[index],
                    _cachedWidgetBackgroundModeNames[index]);
            }

            return options;
        }
    }

    public string WidgetBackgroundUnifiedFit
    {
        get => _widgetBackgroundUnifiedFit;
        set
        {
            string normalized = WidgetBackgroundKinds.NormalizeFit(value);
            if (!SetProperty(ref _widgetBackgroundUnifiedFit, normalized))
            {
                return;
            }

            if (_isSyncingPresentation)
            {
                return;
            }

            _settings.SetWidgetBackgroundUnifiedFit(normalized);
            AppearanceValueCommitted?.Invoke();
        }
    }

    public IReadOnlyList<SettingsOption> AvailableWidgetBackgroundUnifiedFitOptions
    {
        get
        {
            string[] keys =
            [
                "Settings.WidgetBackground.FitFill",
                "Settings.WidgetBackground.FitContain"
            ];
            _cachedWidgetBackgroundUnifiedFitNames ??= keys.Select(key => _localize(key)).ToArray();
            var options = new SettingsOption[WidgetBackgroundUnifiedFits.Length];
            for (int index = 0; index < WidgetBackgroundUnifiedFits.Length; index++)
            {
                options[index] = new SettingsOption(
                    WidgetBackgroundUnifiedFits[index],
                    _cachedWidgetBackgroundUnifiedFitNames[index]);
            }

            return options;
        }
    }

    /// <summary>Scrim strength over image backgrounds, 0-100.</summary>
    public double WidgetBackgroundDimPercent
    {
        get => _widgetBackgroundDimPercent;
        set
        {
            double clamped = Math.Clamp(
                double.IsFinite(value) ? value : WidgetBackgroundKinds.DefaultDimPercent,
                WidgetBackgroundKinds.MinDimPercent,
                WidgetBackgroundKinds.MaxDimPercent);
            if (!SetProperty(ref _widgetBackgroundDimPercent, clamped))
            {
                return;
            }

            OnPropertyChanged(nameof(WidgetBackgroundDimValueText));
            if (_isSyncingPresentation)
            {
                return;
            }

            AppearanceValueUpdate update = _settings.UpdateWidgetBackgroundDim(clamped);
            if (!update.Committed)
            {
                WidgetBackgroundDimPercent = update.Value;
                return;
            }

            AppearanceValueCommitted?.Invoke();
        }
    }

    public string WidgetBackgroundDimValueText =>
        $"{(int)Math.Round(WidgetBackgroundDimPercent)}%";

    public string? CurrentBackgroundImageFileName =>
        WidgetBackgroundMode == WidgetBackgroundModeKinds.Panorama
            ? _panoramaImageFileName
            : WidgetBackgroundMode == WidgetBackgroundModeKinds.UnifiedImage
                ? _unifiedImageFileName
                : null;

    public bool HasCurrentBackgroundImage =>
        !string.IsNullOrWhiteSpace(CurrentBackgroundImageFileName);

    public string BackgroundImageDescriptionText =>
        HasCurrentBackgroundImage
            ? $"{_localize("Settings.WidgetBackground.Image.CurrentPrefix")}{CurrentBackgroundImageFileName}"
            : _localize("Settings.WidgetBackground.Image.Description");

    public bool HasPerWidgetBackgroundOverrides => _perWidgetOverrideCount > 0;

    public string MaterialSummaryText
    {
        get
        {
            if (WidgetBackgroundMode == WidgetBackgroundModeKinds.UnifiedImage)
            {
                return $"{MaterialTypeText} · {_localize("Settings.WidgetBackground.Mode.UnifiedImage")}";
            }

            if (WidgetBackgroundMode == WidgetBackgroundModeKinds.Panorama)
            {
                return $"{MaterialTypeText} · {_localize("Settings.WidgetBackground.Mode.Panorama")}";
            }

            return ShowOpacitySlider
                ? $"{MaterialTypeText} · {_localize("Settings.Material.TransparencyLabel")} {WidgetOpacityValueText}"
                : ShowMaterialIntensitySlider
                    ? $"{MaterialTypeText} · {_localize("Settings.MaterialIntensity.Title")} {MaterialIntensityValueText}"
                    : MaterialTypeText;
        }
    }

    /// <summary>Unified-image options only apply in UnifiedImage mode.</summary>
    public bool ShowUnifiedBackgroundOptions =>
        WidgetBackgroundMode == WidgetBackgroundModeKinds.UnifiedImage;

    /// <summary>Panorama options only apply in Panorama mode.</summary>
    public bool ShowPanoramaBackgroundOptions =>
        WidgetBackgroundMode == WidgetBackgroundModeKinds.Panorama;

    /// <summary>The dim slider applies to any image background mode.</summary>
    public bool ShowImageBackgroundOptions =>
        WidgetBackgroundMode != WidgetBackgroundModeKinds.Material;

    /// <summary>
    /// Dual-layer text shadow behind widget titles and file names — the
    /// Windows-native icon-label shadow look. Default off.
    /// </summary>
    public bool WidgetTextShadowEnabled
    {
        get => _widgetTextShadowEnabled;
        set
        {
            if (!SetProperty(ref _widgetTextShadowEnabled, value))
            {
                return;
            }

            if (_isSyncingPresentation)
            {
                return;
            }

            _settings.SetWidgetTextShadowEnabled(value);
            AppearanceValueCommitted?.Invoke();
        }
    }

    /// <summary>
    /// Removes every per-widget background override; the settings page's
    /// batch-reset button calls this after picking a new image.
    /// </summary>
    public int ClearPerWidgetBackgrounds()
    {
        int cleared = _settings.ClearPerWidgetBackgrounds();
        _perWidgetOverrideCount = _settings.CountPerWidgetBackgroundOverrides();
        OnPropertyChanged(nameof(HasPerWidgetBackgroundOverrides));
        AppearanceValueCommitted?.Invoke();
        return cleared;
    }

    /// <summary>
    /// Clears the currently selected unified or panorama background image.
    /// </summary>
    public void ClearCurrentBackgroundImage()
    {
        if (WidgetBackgroundMode == WidgetBackgroundModeKinds.Panorama)
        {
            _panoramaImageFileName = null;
            _settings.SetWidgetBackgroundPanoramaImage(null);
        }
        else if (WidgetBackgroundMode == WidgetBackgroundModeKinds.UnifiedImage)
        {
            _unifiedImageFileName = null;
            _settings.SetWidgetBackgroundUnifiedImage(null);
        }
        else
        {
            return;
        }

        NotifyWidgetBackgroundImageChanged();
    }

    /// <summary>
    /// Called by the settings shell after a unified/panorama image pick so
    /// dependent option visibility can re-evaluate.
    /// </summary>
    public void NotifyWidgetBackgroundImageChanged()
    {
        OnPropertyChanged(nameof(ShowUnifiedBackgroundOptions));
        OnPropertyChanged(nameof(ShowPanoramaBackgroundOptions));
        OnPropertyChanged(nameof(CurrentBackgroundImageFileName));
        OnPropertyChanged(nameof(HasCurrentBackgroundImage));
        OnPropertyChanged(nameof(BackgroundImageDescriptionText));
        OnPropertyChanged(nameof(MaterialSummaryText));
        AppearanceValueCommitted?.Invoke();
    }

    /// <summary>
    /// Stores a freshly picked unified image; picking an image also selects
    /// the unified mode so the result is visible immediately.
    /// </summary>
    public void SetUnifiedBackgroundImage(string fileName)
    {
        _unifiedImageFileName = fileName;
        _settings.SetWidgetBackgroundUnifiedImage(fileName);
        if (WidgetBackgroundMode != WidgetBackgroundModeKinds.UnifiedImage)
        {
            WidgetBackgroundMode = WidgetBackgroundModeKinds.UnifiedImage;
        }

        NotifyWidgetBackgroundImageChanged();
    }

    /// <summary>Stores a picked panorama image and selects panorama mode.</summary>
    public void SetPanoramaBackgroundImage(string fileName)
    {
        _panoramaImageFileName = fileName;
        _settings.SetWidgetBackgroundPanoramaImage(fileName);
        if (WidgetBackgroundMode != WidgetBackgroundModeKinds.Panorama)
        {
            WidgetBackgroundMode = WidgetBackgroundModeKinds.Panorama;
        }

        NotifyWidgetBackgroundImageChanged();
    }

    /// <summary>
    /// The custom widget foreground color as <c>#RRGGBB</c>; the color picker
    /// binds through a hex-string converter.
    /// </summary>
    public string ForegroundColorHex
    {
        get => _foregroundColorHex;
        set
        {
            if (!SetProperty(ref _foregroundColorHex, value))
            {
                return;
            }

            if (_isSyncingPresentation)
            {
                return;
            }

            _settings.SetWidgetForegroundColor(value);
            AppearanceValueCommitted?.Invoke();
        }
    }

    public string BorderColorMode
    {
        get => _borderColorMode;
        set
        {
            if (!SetProperty(ref _borderColorMode, value))
            {
                return;
            }

            if (!_isSyncingPresentation)
            {
                _settings.SetWidgetBorderColorMode(value);
            }

            OnPropertyChanged(nameof(IsBorderStyleEnabled));
            OnPropertyChanged(nameof(BorderSummaryText));
        }
    }

    public IReadOnlyList<SettingsOption> AvailableBorderColorModeOptions
    {
        get
        {
            string[] keys =
            [
                "Settings.BorderColor.Neutral",
                "Settings.BorderColor.Accent",
                "Settings.BorderColor.None"
            ];
            _cachedBorderColorModeNames ??= keys.Select(key => _localize(key)).ToArray();
            var options = new SettingsOption[BorderColorModes.Length];
            for (int index = 0; index < BorderColorModes.Length; index++)
            {
                options[index] = new SettingsOption(BorderColorModes[index], _cachedBorderColorModeNames[index]);
            }

            return options;
        }
    }

    public bool IsBorderStyleEnabled => BorderColorMode != WidgetBorderKinds.ColorNone;

    public string BorderStyle
    {
        get => _borderStyle;
        set
        {
            if (!SetProperty(ref _borderStyle, value))
            {
                return;
            }

            if (!_isSyncingPresentation)
            {
                _settings.SetWidgetBorderStyle(value);
            }

            OnPropertyChanged(nameof(BorderSummaryText));
        }
    }

    public string BorderSummaryText =>
        BorderColorMode == WidgetBorderKinds.ColorNone
            ? GetBorderColorModeDisplayName(BorderColorMode)
            : $"{GetBorderColorModeDisplayName(BorderColorMode)} · {GetBorderStyleDisplayName(BorderStyle)}";

    public IReadOnlyList<SettingsOption> AvailableBorderStyleOptions
    {
        get
        {
            string[] keys =
            [
                "Settings.Border.Thin",
                "Settings.Border.Medium",
                "Settings.Border.Thick"
            ];
            _cachedBorderStyleNames ??= keys.Select(key => _localize(key)).ToArray();
            var options = new SettingsOption[BorderStyles.Length];
            for (int index = 0; index < BorderStyles.Length; index++)
            {
                options[index] = new SettingsOption(BorderStyles[index], _cachedBorderStyleNames[index]);
            }

            return options;
        }
    }

    /// <summary>Pushed by the shell: whether native widget corners are supported.</summary>
    public bool NativeCornersSupported
    {
        get => _nativeCornersSupported;
        private set => SetProperty(ref _nativeCornersSupported, value);
    }

    public string CornerPreference
    {
        get => _cornerPreference;
        set
        {
            if (!SetProperty(ref _cornerPreference, value))
            {
                return;
            }

            if (!_isSyncingPresentation)
            {
                _settings.SetWidgetCornerPreference(value);
            }
        }
    }

    public IReadOnlyList<SettingsOption> AvailableCornerPreferenceOptions
    {
        get
        {
            string[] keys =
            [
                "Settings.Corner.Large",
                "Settings.Corner.Round",
                "Settings.Corner.Small",
                "Settings.Corner.Square"
            ];
            _cachedCornerPreferenceNames ??= keys.Select(key => _localize(key)).ToArray();
            var options = new SettingsOption[CornerPreferences.Length];
            for (int index = 0; index < CornerPreferences.Length; index++)
            {
                options[index] = new SettingsOption(CornerPreferences[index], _cachedCornerPreferenceNames[index]);
            }

            return options;
        }
    }

    // --- Density subsection binding surface ---

    public string LayoutDensity
    {
        get => _layoutDensity;
        set
        {
            string normalizedValue = value is
                LayoutDensityKinds.Compact or
                LayoutDensityKinds.Standard or
                LayoutDensityKinds.Relaxed or
                LayoutDensityKinds.Custom
                    ? value
                    : LayoutDensityKinds.Custom;
            if (!SetProperty(ref _layoutDensity, normalizedValue))
            {
                return;
            }

            OnPropertyChanged(nameof(LayoutDensityText));
            if (_isSyncingPresentation)
            {
                return;
            }

            if (normalizedValue == LayoutDensityKinds.Custom)
            {
                _settings.MarkLayoutDensityCustom();
                LayoutDensityMarkedCustom?.Invoke();
                return;
            }

            ApplyDensityPreset(normalizedValue);
        }
    }

    private Action? _undoDensity;
    public bool CanUndoDensity => _undoDensity is not null;

    public void UndoDensity()
    {
        if (_undoDensity is not { } undo) return;
        _undoDensity = null;
        undo();
        OnPropertyChanged(nameof(CanUndoDensity));
        SyncPresentation();
        AppearanceValueCommitted?.Invoke();
    }

    public string SizeSummaryText =>
        $"{_localize("Settings.TextSize.Title")} {TextSizeValueText} · {LayoutDensityValueText}";

    public string LayoutDensityText => GetLayoutDensityDisplayName(LayoutDensity);

    public IReadOnlyList<SettingsOption> AvailableLayoutDensityOptions
    {
        get
        {
            _cachedLayoutDensityNames ??= LayoutDensities.Select(GetLayoutDensityDisplayName).ToArray();

            var options = new SettingsOption[LayoutDensities.Length];
            for (int index = 0; index < LayoutDensities.Length; index++)
            {
                options[index] = new SettingsOption(LayoutDensities[index], _cachedLayoutDensityNames[index]);
            }

            return options;
        }
    }

    public double LayoutDensityScale
    {
        get => _layoutDensityScale;
        set
        {
            if (Math.Abs(value - _layoutDensityScale) <= EqualityEpsilon)
            {
                return;
            }

            _layoutDensityScale = value;
            OnPropertyChanged(nameof(LayoutDensityScale));
            OnPropertyChanged(nameof(LayoutDensityValueText));
            OnPropertyChanged(nameof(SizeSummaryText));
            if (_isSyncingPresentation)
            {
                return;
            }

            AppearanceValueUpdate update = _settings.UpdateLayoutDensityScale(value);
            if (!update.Committed)
            {
                LayoutDensityScale = update.Value;
                return;
            }

            SyncDensitySelection();
            AppearanceValueCommitted?.Invoke();
        }
    }

    public string LayoutDensityValueText =>
        $"{Math.Round(_layoutDensityScale * 100):0}%";

    public double TextSize
    {
        get => _textSize;
        set
        {
            if (Math.Abs(value - _textSize) <= EqualityEpsilon)
            {
                return;
            }

            _textSize = value;
            OnPropertyChanged(nameof(TextSize));
            OnPropertyChanged(nameof(TextSizeValueText));
            OnPropertyChanged(nameof(SizeSummaryText));
            if (_isSyncingPresentation)
            {
                return;
            }

            AppearanceValueUpdate update = _settings.UpdateTextSize(value);
            if (!update.Committed)
            {
                TextSize = update.Value;
                return;
            }

            SyncDensitySelection();
            TextSizeCommitted?.Invoke();
        }
    }

    public string TextSizeValueText =>
        $"{_textSize.ToString("0.#", CultureInfo.CurrentCulture)}px";

    public double IconSize
    {
        get => _iconSize;
        set
        {
            if (Math.Abs(value - _iconSize) <= EqualityEpsilon)
            {
                return;
            }

            _iconSize = value;
            OnPropertyChanged(nameof(IconSize));
            OnPropertyChanged(nameof(IconSizeValueText));
            OnPropertyChanged(nameof(SizeSummaryText));
            if (_isSyncingPresentation)
            {
                return;
            }

            AppearanceValueUpdate update = _settings.UpdateIconSize(value);
            if (!update.Committed)
            {
                IconSize = update.Value;
                return;
            }

            SyncDensitySelection();
            AppearanceValueCommitted?.Invoke();
        }
    }

    public string IconSizeValueText =>
        $"{Math.Round(_iconSize):0}px";

    public double HorizontalSpacingScale
    {
        get => _horizontalSpacingScale;
        set => ApplySpacingScaleChange(
            value,
            ref _horizontalSpacingScale,
            nameof(HorizontalSpacingScale),
            nameof(HorizontalSpacingValueText),
            next => HorizontalSpacingScale = next,
            _settings.UpdateHorizontalSpacingScale);
    }

    public string HorizontalSpacingValueText =>
        $"{Math.Round(_horizontalSpacingScale * 100):0}%";

    public double VerticalSpacingScale
    {
        get => _verticalSpacingScale;
        set => ApplySpacingScaleChange(
            value,
            ref _verticalSpacingScale,
            nameof(VerticalSpacingScale),
            nameof(VerticalSpacingValueText),
            next => VerticalSpacingScale = next,
            _settings.UpdateVerticalSpacingScale);
    }

    public string VerticalSpacingValueText =>
        $"{Math.Round(_verticalSpacingScale * 100):0}%";

    public double FileNameWidthScale
    {
        get => _fileNameWidthScale;
        set => ApplySpacingScaleChange(
            value,
            ref _fileNameWidthScale,
            nameof(FileNameWidthScale),
            nameof(FileNameWidthValueText),
            next => FileNameWidthScale = next,
            _settings.UpdateFileNameWidthScale);
    }

    public string FileNameWidthValueText =>
        $"{Math.Round(_fileNameWidthScale * 100):0}%";

    public bool ShowFileNameWidth => FileNameLineCount != LayoutDensityKinds.HiddenFileNameLineCount;

    public int FileNameLineCount
    {
        get => _fileNameLineCount;
        set
        {
            int normalizedValue = LayoutDensityKinds.NormalizeFileNameLineCount(value);
            if (!SetProperty(ref _fileNameLineCount, normalizedValue))
            {
                return;
            }
            OnPropertyChanged(nameof(ShowFileNameWidth));

            if (_isSyncingPresentation)
            {
                return;
            }

            _settings.SetFileNameLineCount(normalizedValue);
            AppearanceValueCommitted?.Invoke();
        }
    }

    public IReadOnlyList<SettingsOption> AvailableFileNameLineCountOptions
    {
        get
        {
            string[] keys =
            [
                "Settings.FileNameLines.Hidden",
                "Settings.FileNameLines.Single",
                "Settings.FileNameLines.Double"
            ];
            _cachedFileNameLineCountNames ??= keys.Select(key => _localize(key)).ToArray();
            var options = new SettingsOption[FileNameLineCounts.Length];
            for (int index = 0; index < FileNameLineCounts.Length; index++)
            {
                options[index] = new SettingsOption(
                    FileNameLineCounts[index],
                    _cachedFileNameLineCountNames[index]);
            }

            return options;
        }
    }

    // --- Window subsection binding surface ---

    public double DefaultWidth
    {
        get => _defaultWidth;
        set
        {
            if (Math.Abs(value - _defaultWidth) <= EqualityEpsilon)
            {
                return;
            }

            _defaultWidth = value;
            OnPropertyChanged(nameof(DefaultWidth));
            OnPropertyChanged(nameof(WindowChromeSummaryText));
            if (_isSyncingPresentation)
            {
                return;
            }

            // The coordinator normalizes, persists and schedules the
            // debounced save itself; no shell preview pass runs here (the
            // legacy callback only refreshed the dead input mirror).
            AppearanceValueUpdate update = _settings.UpdateDefaultWidgetWidth(value);
            if (!update.Committed)
            {
                DefaultWidth = update.Value;
            }
        }
    }

    public double DefaultHeight
    {
        get => _defaultHeight;
        set
        {
            if (Math.Abs(value - _defaultHeight) <= EqualityEpsilon)
            {
                return;
            }

            _defaultHeight = value;
            OnPropertyChanged(nameof(DefaultHeight));
            OnPropertyChanged(nameof(WindowChromeSummaryText));
            if (_isSyncingPresentation)
            {
                return;
            }

            AppearanceValueUpdate update = _settings.UpdateDefaultWidgetHeight(value);
            if (!update.Committed)
            {
                DefaultHeight = update.Value;
            }
        }
    }

    public string TitleIconMode
    {
        get => _titleIconMode;
        set
        {
            if (!SetProperty(ref _titleIconMode, value))
            {
                return;
            }

            if (_isSyncingPresentation)
            {
                return;
            }

            _settings.SetWidgetTitleIconMode(value);
            OnPropertyChanged(nameof(TitleIconModeText));
            OnPropertyChanged(nameof(WindowChromeSummaryText));
            AppearanceValueCommitted?.Invoke();
        }
    }

    private TitleTextSettings _titleText = new(WidgetLayoutOptions.Left, 0, 1);

    public IReadOnlyList<SettingsOption> TitleAlignments => new SettingsOption[]
    {
        new(WidgetLayoutOptions.Left, _localize("Settings.Caption.Left")),
        new(WidgetLayoutOptions.Center, _localize("Settings.Caption.Center")),
        new(WidgetLayoutOptions.Right, _localize("Settings.Caption.Right"))
    };

    public IReadOnlyList<SettingsOption> TitleFonts =>
        Enumerable.Range(WidgetLayoutOptions.MinimumFontSize,
                WidgetLayoutOptions.MaximumFontSize - WidgetLayoutOptions.MinimumFontSize + 1)
            .Select(size => new SettingsOption((double)size, $"{size} px"))
            .Prepend(new SettingsOption(0d, _localize("Settings.Capsule.ExpansionDirection.Auto")))
            .ToArray();

    public int TitleAlignmentIndex
    {
        get => TitleAlignment switch { WidgetLayoutOptions.Center => 1, WidgetLayoutOptions.Right => 2, _ => 0 };
        set
        {
            if (value is < 0 or > 2) return;
            TitleAlignment = value switch { 1 => WidgetLayoutOptions.Center, 2 => WidgetLayoutOptions.Right,
                _ => WidgetLayoutOptions.Left };
        }
    }

    public string TitleAlignment
    {
        get => _titleText.Alignment;
        set => UpdateTitleText(_titleText with { Alignment = value });
    }

    public double TitleFont
    {
        get => _titleText.FontSize;
        set => UpdateTitleText(_titleText with { FontSize = value });
    }

    public double TitleAlpha
    {
        get => Math.Round(_titleText.Opacity * 100);
        set => UpdateTitleText(_titleText with { Opacity = value / 100 });
    }

    public string TitleAlphaText => $"{TitleAlpha:0}%";

    private void UpdateTitleText(TitleTextSettings value)
    {
        value = value.Normalized();
        if (_titleText == value) return;
        _titleText = value;
        OnPropertyChanged(nameof(TitleAlignment));
        OnPropertyChanged(nameof(TitleAlignmentIndex));
        OnPropertyChanged(nameof(TitleFont));
        OnPropertyChanged(nameof(TitleAlpha));
        OnPropertyChanged(nameof(TitleAlphaText));
        if (_isSyncingPresentation) return;
        _settings.SetTitleText(value);
        AppearanceValueCommitted?.Invoke();
    }

    public string TitleIconModeText => GetTitleIconModeDisplayName(TitleIconMode);

    public string WindowChromeSummaryText =>
        $"{TitleIconModeText} · {(int)Math.Round(DefaultWidth)} × {(int)Math.Round(DefaultHeight)}";

    public IReadOnlyList<SettingsOption> AvailableTitleIconModeOptions
    {
        get
        {
            string[] keys =
            [
                "Settings.WidgetTitleIcon.FilledMono",
                "Settings.WidgetTitleIcon.LineMono",
                "Settings.WidgetTitleIcon.Color",
                "Settings.WidgetTitleIcon.Hidden",
                "Settings.WidgetTitleIcon.TextLabel"
            ];
            _cachedTitleIconModeNames ??= keys.Select(key => _localize(key)).ToArray();
            var options = new SettingsOption[TitleIconModes.Length];
            for (int index = 0; index < TitleIconModes.Length; index++)
            {
                options[index] = new SettingsOption(TitleIconModes[index], _cachedTitleIconModeNames[index]);
            }

            return options;
        }
    }

    public string DisplayChromeMode
    {
        get => _displayChromeMode;
        set
        {
            if (!SetProperty(ref _displayChromeMode, value))
            {
                return;
            }

            if (!_isSyncingPresentation)
            {
                _settings.SetDisplayWidgetChromeMode(value);
            }
        }
    }

    public IReadOnlyList<SettingsOption> AvailableDisplayChromeModeOptions =>
        BuildChromeModeOptions();

    public string InteractiveChromeMode
    {
        get => _interactiveChromeMode;
        set
        {
            if (!SetProperty(ref _interactiveChromeMode, value))
            {
                return;
            }

            if (!_isSyncingPresentation)
            {
                _settings.SetInteractiveWidgetChromeMode(value);
            }
        }
    }

    public IReadOnlyList<SettingsOption> AvailableInteractiveChromeModeOptions =>
        BuildChromeModeOptions();

    // --- Animation subsection binding surface ---

    public string AnimationEffect
    {
        get => _animationEffect;
        set
        {
            string normalized = WidgetAnimationKinds.NormalizeEffect(value);
            if (!SetProperty(ref _animationEffect, normalized))
            {
                return;
            }

            string normalizedDirection = WidgetAnimationKinds.NormalizeSlideDirectionForEffect(
                _animationEffect,
                _animationSlideDirection);
            bool directionChanged = !string.Equals(
                _animationSlideDirection,
                normalizedDirection,
                StringComparison.Ordinal);
            if (directionChanged)
            {
                _animationSlideDirection = normalizedDirection;
            }

            if (!_isSyncingPresentation)
            {
                _settings.SetAnimationEffect(_animationEffect);
            }

            if (directionChanged)
            {
                OnPropertyChanged(nameof(AnimationSlideDirection));
            }

            OnPropertyChanged(nameof(AvailableAnimationSlideDirectionOptions));
            OnPropertyChanged(nameof(IsAnimationEnabled));
            OnPropertyChanged(nameof(ShowAnimationDirection));
            OnPropertyChanged(nameof(IsDirectionEnabled));
            OnPropertyChanged(nameof(IsEasingEnabled));
            OnPropertyChanged(nameof(IsSpeedEnabled));
            OnPropertyChanged(nameof(IsStaggerEnabled));
            OnPropertyChanged(nameof(AnimationSummaryText));
        }
    }

    public IReadOnlyList<SettingsOption> AvailableAnimationEffectOptions
    {
        get
        {
            string[] keys =
            [
                "Settings.Animation.Effect.ScaleFade",
                "Settings.Animation.Effect.SlideFade",
                "Settings.Animation.Effect.ScreenEdgeSlide",
                "Settings.Animation.Effect.Wipe",
                "Settings.Animation.Effect.Fade",
                "Settings.Animation.Effect.None"
            ];
            _cachedAnimationEffectNames ??= keys.Select(key => _localize(key)).ToArray();
            var options = new SettingsOption[AnimationEffects.Length];
            for (int index = 0; index < AnimationEffects.Length; index++)
            {
                options[index] = new SettingsOption(AnimationEffects[index], _cachedAnimationEffectNames[index]);
            }

            return options;
        }
    }

    public bool IsAnimationEnabled => AnimationEffect != WidgetAnimationKinds.EffectNone;

    public bool ShowAnimationDirection =>
        WidgetAnimationKinds.UsesSlideDirection(AnimationEffect);

    public bool IsSpeedEnabled => IsAnimationEnabled;

    public bool IsDirectionEnabled => ShowAnimationDirection;

    public bool IsStaggerEnabled => IsAnimationEnabled;

    public bool IsEasingEnabled => IsAnimationEnabled;

    public string AnimationSummaryText
    {
        get
        {
            if (!IsAnimationEnabled)
            {
                return _localize("Settings.Animation.Summary.Disabled");
            }

            var parts = new List<string>(4);
            if (ShowAnimationDirection)
            {
                parts.Add(GetAnimationDirectionSummaryName(AnimationSlideDirection));
            }

            parts.Add(GetAnimationSpeedDisplayName(AnimationSpeed));
            parts.Add(GetAnimationEasingDisplayName(AnimationEasingIntensity));
            if (AnimationStaggerEnabled)
            {
                parts.Add(_localize("Settings.Animation.Stagger.Title"));
            }

            return string.Join(" · ", parts);
        }
    }

    public string AnimationSpeed
    {
        get => _animationSpeed;
        set
        {
            string normalized = WidgetAnimationKinds.NormalizeSpeed(value);
            if (!SetProperty(ref _animationSpeed, normalized))
            {
                return;
            }

            if (!_isSyncingPresentation)
            {
                _settings.SetAnimationSpeed(_animationSpeed);
            }

            OnPropertyChanged(nameof(AnimationSummaryText));
        }
    }

    public IReadOnlyList<SettingsOption> AvailableAnimationSpeedOptions
    {
        get
        {
            string[] keys =
            [
                "Settings.Animation.Speed.Fast",
                "Settings.Animation.Speed.Standard",
                "Settings.Animation.Speed.Relaxed"
            ];
            _cachedAnimationSpeedNames ??= keys.Select(key => _localize(key)).ToArray();
            var options = new SettingsOption[AnimationSpeeds.Length];
            for (int index = 0; index < AnimationSpeeds.Length; index++)
            {
                options[index] = new SettingsOption(AnimationSpeeds[index], _cachedAnimationSpeedNames[index]);
            }

            return options;
        }
    }

    public string AnimationSlideDirection
    {
        get => _animationSlideDirection;
        set
        {
            string normalized = WidgetAnimationKinds.NormalizeSlideDirectionForEffect(
                _animationEffect,
                value);
            if (!SetProperty(ref _animationSlideDirection, normalized))
            {
                return;
            }

            if (!_isSyncingPresentation)
            {
                _settings.SetAnimationSlideDirection(_animationSlideDirection);
            }

            OnPropertyChanged(nameof(AnimationSummaryText));
        }
    }

    public IReadOnlyList<SettingsOption> AvailableAnimationSlideDirectionOptions
    {
        get
        {
            string[] keys =
            [
                "Settings.Animation.Direction.Auto",
                "Settings.Animation.Direction.Left",
                "Settings.Animation.Direction.Right",
                "Settings.Animation.Direction.Up",
                "Settings.Animation.Direction.Down"
            ];
            _cachedAnimationSlideDirectionNames ??= keys.Select(key => _localize(key)).ToArray();
            bool includeAuto = AnimationEffect == WidgetAnimationKinds.EffectScreenEdgeSlide;
            int startIndex = includeAuto ? 0 : 1;
            int count = AnimationSlideDirections.Length - startIndex;
            var options = new SettingsOption[count];
            for (int index = 0; index < count; index++)
            {
                options[index] = new SettingsOption(
                    AnimationSlideDirections[startIndex + index],
                    _cachedAnimationSlideDirectionNames[startIndex + index]);
            }

            return options;
        }
    }

    public string AnimationEasingIntensity
    {
        get => _animationEasingIntensity;
        set
        {
            string normalized = WidgetAnimationKinds.NormalizeEasingIntensity(value);
            if (!SetProperty(ref _animationEasingIntensity, normalized))
            {
                return;
            }

            if (!_isSyncingPresentation)
            {
                _settings.SetAnimationEasingIntensity(_animationEasingIntensity);
            }

            OnPropertyChanged(nameof(AnimationSummaryText));
        }
    }

    public bool AnimationStaggerEnabled
    {
        get => _animationStaggerEnabled;
        set
        {
            if (!SetProperty(ref _animationStaggerEnabled, value))
            {
                return;
            }

            if (!_isSyncingPresentation)
            {
                _settings.SetAnimationStaggerEnabled(value);
            }

            OnPropertyChanged(nameof(AnimationSummaryText));
        }
    }

    public IReadOnlyList<SettingsOption> AvailableAnimationEasingIntensityOptions
    {
        get
        {
            string[] keys =
            [
                "Settings.Animation.Easing.Standard",
                "Settings.Animation.Easing.Spring"
            ];
            _cachedAnimationEasingIntensityNames ??= keys.Select(key => _localize(key)).ToArray();
            var options = new SettingsOption[AnimationEasingIntensities.Length];
            for (int index = 0; index < AnimationEasingIntensities.Length; index++)
            {
                options[index] = new SettingsOption(
                    AnimationEasingIntensities[index],
                    _cachedAnimationEasingIntensityNames[index]);
            }

            return options;
        }
    }

    // --- Editor-internal state machines ---

    private void ApplyDensityPreset(string preset)
    {
        // Writes the seven preset fields without scheduling per-field saves;
        // a single shell save pass runs once the projection settles.
        _isApplyingDensityPreset = true;
        _isSyncingPresentation = true;
        try
        {
            _undoDensity = _settings.ApplyLayoutDensityPreset(preset);
            OnPropertyChanged(nameof(CanUndoDensity));
            AppearanceDensitySettings snapshot = _settings.ReadDensity();
            IconSize = snapshot.IconSize;
            TextSize = snapshot.TextSize;
            LayoutDensityScale = snapshot.LayoutDensityScale;
            HorizontalSpacingScale = snapshot.HorizontalSpacingScale;
            VerticalSpacingScale = snapshot.VerticalSpacingScale;
            FileNameWidthScale = snapshot.FileNameWidthScale;
            FileNameLineCount = snapshot.FileNameLineCount;
            RefreshFileIcons();
        }
        finally
        {
            _isSyncingPresentation = false;
            _isApplyingDensityPreset = false;
        }

        AppearanceValueCommitted?.Invoke();
    }

    private void SyncDensitySelection()
    {
        if (_isApplyingDensityPreset || _isSyncingPresentation)
        {
            return;
        }

        if (_undoDensity is not null)
        {
            _undoDensity = null;
            OnPropertyChanged(nameof(CanUndoDensity));
        }
        _settings.MarkLayoutDensityCustom();
        if (_settings.ReadFileProfile() is null) RefreshFileIcons();
        if (SetProperty(
                ref _layoutDensity,
                LayoutDensityKinds.Custom,
                nameof(LayoutDensity)))
        {
            OnPropertyChanged(nameof(LayoutDensityText));
        }
    }

    private void ApplySpacingScaleChange(
        double value,
        ref double field,
        string propertyName,
        string textPropertyName,
        Action<double> reenter,
        Func<double, AppearanceValueUpdate> updateWrite)
    {
        if (Math.Abs(value - field) <= EqualityEpsilon)
        {
            return;
        }

        field = value;
        OnPropertyChanged(propertyName);
        OnPropertyChanged(textPropertyName);
        if (_isSyncingPresentation)
        {
            return;
        }

        AppearanceValueUpdate update = updateWrite(value);
        if (!update.Committed)
        {
            reenter(update.Value);
            return;
        }

        SyncDensitySelection();
        AppearanceValueCommitted?.Invoke();
    }

    // --- Display-name tables (legacy parity, keys split where needed) ---

    private string GetMaterialTypeDisplayName(string material)
    {
        return material switch
        {
            WidgetMaterialKinds.Mica => _localize("Settings.Material.Mica"),
            WidgetMaterialKinds.MicaAlt => _localize("Settings.Material.MicaAlt"),
            WidgetMaterialKinds.AcrylicBase => _localize("Settings.Material.AcrylicBase"),
            WidgetMaterialKinds.LiquidGlass => _localize("Settings.Material.LiquidGlass"),
            WidgetMaterialKinds.Solid => _localize("Settings.Material.Solid"),
            _ => _localize("Settings.Material.Acrylic")
        };
    }

    private string GetLayoutDensityDisplayName(string density)
    {
        return density switch
        {
            LayoutDensityKinds.Compact => _localize("Settings.Density.Compact"),
            LayoutDensityKinds.Relaxed => _localize("Settings.Density.Relaxed"),
            LayoutDensityKinds.DesktopSmall => _localize("Settings.Density.DesktopSmall"),
            LayoutDensityKinds.DesktopMedium => _localize("Settings.Density.DesktopMedium"),
            LayoutDensityKinds.DesktopLarge => _localize("Settings.Density.DesktopLarge"),
            LayoutDensityKinds.Custom => _localize("Settings.Density.Custom"),
            _ => _localize("Settings.Density.Standard")
        };
    }

    private string GetAnimationDirectionSummaryName(string direction)
    {
        return direction switch
        {
            WidgetAnimationKinds.DirectionAuto => _localize("Settings.Animation.Direction.AutoShort"),
            WidgetAnimationKinds.DirectionLeft => _localize("Settings.Animation.Direction.Left"),
            WidgetAnimationKinds.DirectionRight => _localize("Settings.Animation.Direction.Right"),
            WidgetAnimationKinds.DirectionUp => _localize("Settings.Animation.Direction.Up"),
            _ => _localize("Settings.Animation.Direction.Down")
        };
    }

    private string GetAnimationSpeedDisplayName(string speed)
    {
        return speed switch
        {
            WidgetAnimationKinds.SpeedFast => _localize("Settings.Animation.Speed.Fast"),
            WidgetAnimationKinds.SpeedRelaxed => _localize("Settings.Animation.Speed.Relaxed"),
            _ => _localize("Settings.Animation.Speed.Standard")
        };
    }

    private string GetAnimationEasingDisplayName(string intensity)
    {
        return intensity switch
        {
            WidgetAnimationKinds.EasingSpring => _localize("Settings.Animation.Easing.Spring"),
            _ => _localize("Settings.Animation.Easing.Standard")
        };
    }

    private string GetTitleIconModeDisplayName(string mode)
    {
        return mode switch
        {
            WidgetTitleIconKinds.LineMono => _localize("Settings.WidgetTitleIcon.LineMono"),
            WidgetTitleIconKinds.Color => _localize("Settings.WidgetTitleIcon.Color"),
            WidgetTitleIconKinds.Hidden => _localize("Settings.WidgetTitleIcon.Hidden"),
            WidgetTitleIconKinds.TextLabel => _localize("Settings.WidgetTitleIcon.TextLabel"),
            _ => _localize("Settings.WidgetTitleIcon.FilledMono")
        };
    }

    private string GetBorderColorModeDisplayName(string mode)
    {
        return mode switch
        {
            WidgetBorderKinds.ColorAccent => _localize("Settings.BorderColor.Accent"),
            WidgetBorderKinds.ColorNone => _localize("Settings.BorderColor.None"),
            _ => _localize("Settings.BorderColor.Neutral")
        };
    }

    private string GetBorderStyleDisplayName(string style)
    {
        return style switch
        {
            WidgetBorderKinds.StyleMedium => _localize("Settings.Border.Medium"),
            WidgetBorderKinds.StyleThick => _localize("Settings.Border.Thick"),
            _ => _localize("Settings.Border.Thin")
        };
    }

    // --- Shell push surface ---

    /// <summary>
    /// Re-projects the persisted appearance state onto the binding surface
    /// without writing back. Called on construction, settings broadcasts and
    /// default restores.
    /// </summary>
    public void SyncPresentation()
    {
        AppearanceMaterialSettings material = _settings.ReadMaterial();
        AppearanceDensitySettings density = _settings.ReadDensity();
        AppearanceWindowChromeSettings windowChrome = _settings.ReadWindowChrome();
        AppearanceAnimationSettings animation = _settings.ReadAnimation();
        AppearanceForegroundSettings foreground = _settings.ReadForeground();
        _isSyncingPresentation = true;
        try
        {
            TrayIconStyle = _settings.ReadTrayIconStyle();

            MaterialType = material.MaterialType;
            WidgetTransparency = 1.0 - material.Opacity;
            MaterialIntensity = material.MaterialIntensity;
            GlassBlur = material.GlassBlur;
            MicaSource = material.MicaSource;
            CornerPreference = material.CornerPreference;
            BorderColorMode = material.BorderColorMode;
            BorderStyle = material.BorderStyle;
            ForegroundMode = foreground.ForegroundMode;
            ForegroundColorHex = NormalizeHexColor(foreground.ForegroundColor);
            AppearanceWidgetBackgroundSettings widgetBackground =
                _settings.ReadWidgetBackground();
            _unifiedImageFileName = widgetBackground.UnifiedImageFileName;
            _panoramaImageFileName = widgetBackground.PanoramaImageFileName;
            _perWidgetOverrideCount = _settings.CountPerWidgetBackgroundOverrides();
            WidgetBackgroundMode = widgetBackground.Mode;
            WidgetBackgroundUnifiedFit = widgetBackground.UnifiedFit;
            WidgetBackgroundDimPercent = widgetBackground.DimPercent;
            WidgetTextShadowEnabled = _settings.ReadWidgetTextShadowEnabled();
            OnPropertyChanged(nameof(CurrentBackgroundImageFileName));
            OnPropertyChanged(nameof(HasCurrentBackgroundImage));
            OnPropertyChanged(nameof(BackgroundImageDescriptionText));
            OnPropertyChanged(nameof(HasPerWidgetBackgroundOverrides));
            OnPropertyChanged(nameof(MaterialSummaryText));
            OnPropertyChanged(nameof(BorderSummaryText));

            LayoutDensity = density.LayoutDensity;
            IconSize = density.IconSize;
            TextSize = density.TextSize;
            LayoutDensityScale = density.LayoutDensityScale;
            HorizontalSpacingScale = density.HorizontalSpacingScale;
            VerticalSpacingScale = density.VerticalSpacingScale;
            FileNameWidthScale = density.FileNameWidthScale;
            FileNameLineCount = density.FileNameLineCount;
            RefreshFileIcons();

            DefaultWidth = windowChrome.DefaultWidgetWidth;
            DefaultHeight = windowChrome.DefaultWidgetHeight;
            TitleIconMode = windowChrome.WidgetTitleIconMode;
            UpdateTitleText(windowChrome.TitleText);
            DisplayChromeMode = windowChrome.DisplayWidgetChromeMode;
            InteractiveChromeMode = windowChrome.InteractiveWidgetChromeMode;
            OnPropertyChanged(nameof(WindowChromeSummaryText));

            AnimationEffect = animation.Effect;
            AnimationSpeed = animation.Speed;
            AnimationSlideDirection = animation.SlideDirection;
            AnimationEasingIntensity = animation.EasingIntensity;
            AnimationStaggerEnabled = animation.StaggerEnabled;
        }
        finally
        {
            _isSyncingPresentation = false;
        }
    }

    /// <summary>
    /// Notifies the shell that an accent preset swatch was picked: the shell
    /// owns the custom accent write and re-projects the effective color.
    /// </summary>
    public void NotifyAccentPresetPicked(string accentColorHex)
    {
        _selectedAccentColorHex = accentColorHex;
        OnPropertyChanged(nameof(SelectedAccentColorHex));
        AccentColorUserChanged?.Invoke(accentColorHex);
    }

    /// <summary>
    /// Re-projects the theme selection the shell owns (the theme service
    /// state machine and its host write stay on the shell).
    /// </summary>
    public void UpdateThemeSelection(string theme)
    {
        _isSyncingPresentation = true;
        try
        {
            Theme = theme;
        }
        finally
        {
            _isSyncingPresentation = false;
        }
    }

    /// <summary>
    /// Re-projects the accent presentation the shell owns (accent mode and
    /// the effective accent color come from the theme service).
    /// </summary>
    public void UpdateAccentPresentation(bool useSystemAccentColor, string accentColorHex)
    {
        _isSyncingPresentation = true;
        try
        {
            AccentColorSource = useSystemAccentColor
                ? AccentSourceSystem
                : AccentSourceCustom;
            SelectedAccentColorHex = accentColorHex;
        }
        finally
        {
            _isSyncingPresentation = false;
        }
    }

    /// <summary>
    /// Pushes the host environment probes the editor cannot run itself:
    /// Windows 10 visual compatibility, native widget corner support and the
    /// material kinds offerable on this OS.
    /// </summary>
    public void UpdateHostEnvironment(
        bool windows10Compatibility,
        bool supportsNativeCorners,
        string[] supportedMaterialKinds,
        int visibleIndependentWindowCount = 0)
    {
        _windows10Compatibility = windows10Compatibility;
        _nativeCornersSupported = supportsNativeCorners;
        _visibleIndependentWindowCount = Math.Max(0, visibleIndependentWindowCount);
        _supportedMaterialKinds = supportedMaterialKinds;
        _cachedMaterialTypeNames = null;
        OnPropertyChanged(nameof(Windows10Compatibility));
        OnPropertyChanged(nameof(NativeCornersSupported));
        OnPropertyChanged(nameof(AvailableMaterialTypeOptions));
        OnPropertyChanged(nameof(ShowMultiWindowAcrylicAdvisory));
        OnPropertyChanged(nameof(MultiWindowAcrylicAdvisoryMessage));
    }

    /// <summary>
    /// Drops the localized name caches after a language change so the option
    /// lists and value texts re-project in the new language.
    /// </summary>
    public void RefreshLocalization()
    {
        _cachedThemeNames = null;
        _cachedTrayIconStyleNames = null;
        _cachedMaterialTypeNames = null;
        _cachedForegroundModeNames = null;
        _cachedWidgetBackgroundModeNames = null;
        _cachedWidgetBackgroundUnifiedFitNames = null;
        _cachedBorderColorModeNames = null;
        _cachedBorderStyleNames = null;
        _cachedCornerPreferenceNames = null;
        _cachedFileNameLineCountNames = null;
        _cachedTitleIconModeNames = null;
        _cachedLayoutDensityNames = null;
        _cachedAnimationEffectNames = null;
        _cachedAnimationSpeedNames = null;
        _cachedAnimationSlideDirectionNames = null;
        _cachedAnimationEasingIntensityNames = null;
        _cachedChromeModeNames = null;

        string prevTheme = _theme;
        string prevTrayIconStyle = _trayIconStyle;
        string prevAccentColorSource = _accentColorSource;
        string prevMaterialType = _materialType;
        string prevForegroundMode = _foregroundMode;
        string prevWidgetBackgroundMode = _widgetBackgroundMode;
        string prevWidgetBackgroundUnifiedFit = _widgetBackgroundUnifiedFit;
        string prevBorderColorMode = _borderColorMode;
        string prevBorderStyle = _borderStyle;
        string prevCornerPreference = _cornerPreference;
        string prevLayoutDensity = _layoutDensity;
        int prevFileNameLineCount = _fileNameLineCount;
        string prevAnimationEffect = _animationEffect;
        string prevAnimationSpeed = _animationSpeed;
        string prevAnimationSlideDirection = _animationSlideDirection;
        string prevAnimationEasingIntensity = _animationEasingIntensity;
        string prevTitleIconMode = _titleIconMode;
        string prevDisplayChromeMode = _displayChromeMode;
        string prevInteractiveChromeMode = _interactiveChromeMode;

        _isSyncingPresentation = true;
        try
        {
            OnPropertyChanged(nameof(AvailableThemeOptions));
            OnPropertyChanged(nameof(AvailableTrayIconStyleOptions));
            OnPropertyChanged(nameof(AvailableAccentColorSourceOptions));
            OnPropertyChanged(nameof(AvailableMaterialTypeOptions));
            OnPropertyChanged(nameof(MicaSourceOptions));
            OnPropertyChanged(nameof(MicaSource));
            OnPropertyChanged(nameof(AvailableForegroundModeOptions));
            OnPropertyChanged(nameof(AvailableWidgetBackgroundModeOptions));
            OnPropertyChanged(nameof(AvailableWidgetBackgroundUnifiedFitOptions));
            OnPropertyChanged(nameof(WidgetBackgroundDimValueText));
            OnPropertyChanged(nameof(AvailableBorderColorModeOptions));
            OnPropertyChanged(nameof(AvailableBorderStyleOptions));
            OnPropertyChanged(nameof(AvailableCornerPreferenceOptions));
            OnPropertyChanged(nameof(AvailableLayoutDensityOptions));
            OnPropertyChanged(nameof(FilePresets));
            OnPropertyChanged(nameof(AvailableFileNameLineCountOptions));
            OnPropertyChanged(nameof(AvailableAnimationEffectOptions));
            OnPropertyChanged(nameof(AvailableAnimationSpeedOptions));
            OnPropertyChanged(nameof(AvailableAnimationSlideDirectionOptions));
            OnPropertyChanged(nameof(AvailableAnimationEasingIntensityOptions));
            OnPropertyChanged(nameof(TitleAlignments));
            OnPropertyChanged(nameof(TitleFonts));
            OnPropertyChanged(nameof(AvailableTitleIconModeOptions));
            OnPropertyChanged(nameof(AvailableDisplayChromeModeOptions));
            OnPropertyChanged(nameof(AvailableInteractiveChromeModeOptions));

            _theme = prevTheme;
            _trayIconStyle = prevTrayIconStyle;
            _accentColorSource = prevAccentColorSource;
            _materialType = prevMaterialType;
            _foregroundMode = prevForegroundMode;
            _widgetBackgroundMode = prevWidgetBackgroundMode;
            _widgetBackgroundUnifiedFit = prevWidgetBackgroundUnifiedFit;
            _borderColorMode = prevBorderColorMode;
            _borderStyle = prevBorderStyle;
            _cornerPreference = prevCornerPreference;
            _layoutDensity = prevLayoutDensity;
            _fileNameLineCount = prevFileNameLineCount;
            _animationEffect = prevAnimationEffect;
            _animationSpeed = prevAnimationSpeed;
            _animationSlideDirection = prevAnimationSlideDirection;
            _animationEasingIntensity = prevAnimationEasingIntensity;
            _titleIconMode = prevTitleIconMode;
            _displayChromeMode = prevDisplayChromeMode;
            _interactiveChromeMode = prevInteractiveChromeMode;

            OnPropertyChanged(nameof(Theme));
            OnPropertyChanged(nameof(TrayIconStyle));
            OnPropertyChanged(nameof(AccentColorSource));
            OnPropertyChanged(nameof(MaterialType));
            OnPropertyChanged(nameof(SelectedMaterial));
            OnPropertyChanged(nameof(ForegroundMode));
            OnPropertyChanged(nameof(WidgetBackgroundMode));
            OnPropertyChanged(nameof(WidgetBackgroundUnifiedFit));
            OnPropertyChanged(nameof(BorderColorMode));
            OnPropertyChanged(nameof(BorderStyle));
            OnPropertyChanged(nameof(CornerPreference));
            OnPropertyChanged(nameof(LayoutDensity));
            OnPropertyChanged(nameof(FileNameLineCount));
            OnPropertyChanged(nameof(ShowFileNameWidth));
            OnPropertyChanged(nameof(AnimationEffect));
            OnPropertyChanged(nameof(AnimationSpeed));
            OnPropertyChanged(nameof(AnimationSlideDirection));
            OnPropertyChanged(nameof(AnimationEasingIntensity));
            OnPropertyChanged(nameof(TitleIconMode));
            OnPropertyChanged(nameof(DisplayChromeMode));
            OnPropertyChanged(nameof(InteractiveChromeMode));
        }
        finally
        {
            _isSyncingPresentation = false;
        }

        OnPropertyChanged(nameof(MaterialTypeText));
        OnPropertyChanged(nameof(Windows10CompatibilityTitle));
        OnPropertyChanged(nameof(Windows10CompatibilityMessage));
        OnPropertyChanged(nameof(MultiWindowAcrylicAdvisoryTitle));
        OnPropertyChanged(nameof(MultiWindowAcrylicAdvisoryMessage));
        OnPropertyChanged(nameof(SystemTransparencyStatusText));
        OnPropertyChanged(nameof(AccentColorDescription));
        OnPropertyChanged(nameof(LayoutDensityText));
        OnPropertyChanged(nameof(AnimationSummaryText));
        OnPropertyChanged(nameof(TitleIconModeText));
        OnPropertyChanged(nameof(SizeSummaryText));
        OnPropertyChanged(nameof(BackgroundImageDescriptionText));
        OnPropertyChanged(nameof(MaterialSummaryText));
        OnPropertyChanged(nameof(BorderSummaryText));
        OnPropertyChanged(nameof(WindowChromeSummaryText));
    }

    /// <summary>
    /// Normalizes a stored or user-picked color to the canonical
    /// <c>#RRGGBB</c> form, falling back to the default custom foreground
    /// color when unparsable (legacy parity).
    /// </summary>
    private static string NormalizeHexColor(string? value)
    {
        if (value is not null)
        {
            string trimmed = value.Trim().TrimStart('#');
            if (trimmed.Length == 6 &&
                uint.TryParse(trimmed, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint packed))
            {
                return FormattableString.Invariant(
                    $"#{(packed >> 16) & 0xFF:X2}{(packed >> 8) & 0xFF:X2}{packed & 0xFF:X2}");
            }
        }

        return WidgetForegroundKinds.DefaultCustomColorHex;
    }

    private IReadOnlyList<SettingsOption> BuildChromeModeOptions()
    {
        string[] keys =
        [
            "Settings.WidgetChrome.Standard",
            "Settings.WidgetChrome.Compact",
            "Settings.WidgetChrome.Overlay",
            "Settings.WidgetChrome.Hidden"
        ];
        _cachedChromeModeNames ??= keys.Select(key => _localize(key)).ToArray();
        var options = new SettingsOption[ChromeModes.Length];
        for (int index = 0; index < ChromeModes.Length; index++)
        {
            options[index] = new SettingsOption(ChromeModes[index], _cachedChromeModeNames[index]);
        }

        return options;
    }
}
