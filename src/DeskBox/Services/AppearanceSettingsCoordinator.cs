using DeskBox.Contracts;
using DeskBox.Models;

namespace DeskBox.Services;

/// <summary>
/// Sole settings-page writer for the appearance section fields. Numeric
/// sliders only normalize and persist the raw value; the settings shell keeps
/// deciding when to request a live preview and when to schedule the debounced
/// save, so drag-to-preview timing is unchanged. Option fields persist with
/// the same save semantics the settings page used before the migration.
/// </summary>
public sealed class AppearanceSettingsCoordinator : IAppearanceSettings
{
    private const string TrayIconStyleSystem = "System";
    private const string TrayIconStyleColorful = "Colorful";
    private const string TrayIconStyleBlack = "Black";
    private const string TrayIconStyleWhite = "White";
    private const string TrayIconStyleHidden = "Hidden";

    private readonly SettingsService _settings;
    private readonly Func<Task>? _clearPerWidgetBackgroundsExternal;
    private bool _stopped;

    internal bool IsStopped => _stopped;

    public AppearanceSettingsCoordinator(
        SettingsService settings,
        Func<Task>? clearPerWidgetBackgroundsExternal = null)
    {
        _settings = settings;
        _clearPerWidgetBackgroundsExternal = clearPerWidgetBackgroundsExternal;
    }

    public AppearanceMaterialSettings ReadMaterial()
    {
        WidgetShellSettingsSlice shell = _settings.Settings.WidgetShell;
        // Read snapshots apply the legacy shell-constructor normalization so
        // the editor can project them without touching the adapter or the
        // platform compatibility probes.
        return new(
            WindowsCompatibilityService.ResolveWidgetMaterialType(
                shell.WidgetMaterialType),
            shell.WidgetOpacity,
            shell.WidgetMaterialIntensity,
            WindowsCompatibilityService.ResolveEffectiveWidgetCornerPreference(
                shell.WidgetCornerPreference),
            WidgetBorderKinds.NormalizeColorMode(shell.WidgetBorderColorMode),
            WidgetBorderKinds.NormalizeStyle(shell.WidgetBorderStyle),
            MicaSourceKinds.Normalize(shell.WidgetMicaSource),
            WidgetMaterialKinds.GlassBlur(shell.WidgetLiquidGlassBlur));
    }

    public FileIconProfile? ReadFileProfile() => _settings.Settings.FileWidget.FileIconProfile;

    public void SetFileProfile(FileIconProfile? profile)
    {
        ThrowIfStopped();
        _settings.Settings.FileWidget.FileIconProfile = profile?.Normalized();
    }

    public AppearanceDensitySettings ReadDensity()
    {
        WidgetShellSettingsSlice shell = _settings.Settings.WidgetShell;
        FileWidgetSettingsSlice fileWidget = _settings.Settings.FileWidget;
        return new(
            LayoutDensityKinds.ResolvePreset(
                shell.IconSize,
                shell.TextSize,
                shell.LayoutDensityScale,
                shell.HorizontalSpacingScale,
                shell.VerticalSpacingScale,
                fileWidget.FileNameWidthScale,
                fileWidget.FileNameLineCount),
            shell.IconSize,
            shell.TextSize,
            shell.LayoutDensityScale,
            shell.HorizontalSpacingScale,
            shell.VerticalSpacingScale,
            fileWidget.FileNameWidthScale,
            LayoutDensityKinds.NormalizeFileNameLineCount(
                fileWidget.FileNameLineCount));
    }

    public AppearanceWindowChromeSettings ReadWindowChrome()
    {
        WidgetShellSettingsSlice shell = _settings.Settings.WidgetShell;
        return new(
            shell.DefaultWidgetWidth,
            shell.DefaultWidgetHeight,
            WidgetChromeModeNames.NormalizeSettingValue(
                shell.DisplayWidgetChromeMode,
                WidgetChromeMode.Overlay),
            WidgetChromeModeNames.NormalizeSettingValue(
                shell.InteractiveWidgetChromeMode,
                WidgetChromeMode.Standard),
            WidgetTitleIconModeNames.NormalizeSettingValue(shell.WidgetTitleIconMode),
            WidgetTitleStyle.Read(shell));
    }

    public AppearanceAnimationSettings ReadAnimation()
    {
        WidgetShellSettingsSlice shell = _settings.Settings.WidgetShell;
        string effect = WidgetAnimationKinds.NormalizeEffect(shell.WidgetAnimationEffect);
        return new(
            effect,
            WidgetAnimationKinds.NormalizeSpeed(shell.WidgetAnimationSpeed),
            WidgetAnimationKinds.NormalizeSlideDirectionForEffect(
                shell.WidgetAnimationEffect,
                shell.WidgetAnimationSlideDirection),
            WidgetAnimationKinds.NormalizeEasingIntensity(
                shell.WidgetAnimationEasingIntensity),
            shell.WidgetAnimationStaggerEnabled);
    }

    public AppearanceForegroundSettings ReadForeground()
    {
        WidgetShellSettingsSlice shell = _settings.Settings.WidgetShell;
        return new(
            WidgetForegroundKinds.NormalizeMode(shell.WidgetForegroundMode),
            shell.WidgetForegroundColor);
    }

    public string ReadTrayIconStyle()
    {
        string style = _settings.Settings.Core.TrayIconStyle;
        return style is TrayIconStyleColorful or TrayIconStyleBlack or
            TrayIconStyleWhite or TrayIconStyleHidden
            ? style
            : TrayIconStyleSystem;
    }

    public void SetTrayIconStyle(string? style)
    {
        ThrowIfStopped();
        string normalized = style is TrayIconStyleColorful or TrayIconStyleBlack or
            TrayIconStyleWhite or TrayIconStyleHidden
            ? style
            : TrayIconStyleSystem;
        CoreSettingsSlice core = _settings.Settings.Core;
        if (core.TrayIconStyle == normalized) return;
        core.TrayIconStyle = normalized;
        _settings.SaveDebounced();
    }

    public AppearanceValueUpdate UpdateWidgetOpacity(double value)
    {
        ThrowIfStopped();
        if (double.IsNaN(value))
        {
            return AppearanceValueUpdate.Rejected(
                _settings.Settings.WidgetShell.WidgetOpacity);
        }

        double normalized = Normalize(value, 0.02d,
            SettingsService.MinWidgetOpacity, SettingsService.MaxWidgetOpacity);
        if (NeedsReentry(normalized, value))
        {
            return AppearanceValueUpdate.NeedsNormalization(normalized);
        }

        _settings.Settings.WidgetShell.WidgetOpacity = normalized;
        return AppearanceValueUpdate.CommittedValue(normalized);
    }

    public AppearanceValueUpdate UpdateWidgetMaterialIntensity(double value)
    {
        ThrowIfStopped();
        if (!double.IsFinite(value))
        {
            return AppearanceValueUpdate.Rejected(
                _settings.Settings.WidgetShell.WidgetMaterialIntensity);
        }

        double normalized = Normalize(value, 0.02d,
            SettingsService.MinWidgetMaterialIntensity,
            SettingsService.MaxWidgetMaterialIntensity);
        if (NeedsReentry(normalized, value))
        {
            return AppearanceValueUpdate.NeedsNormalization(normalized);
        }

        _settings.Settings.WidgetShell.WidgetMaterialIntensity = normalized;
        return AppearanceValueUpdate.CommittedValue(normalized);
    }

    public AppearanceValueUpdate UpdateGlassBlur(double value)
    {
        ThrowIfStopped();
        var shell = _settings.Settings.WidgetShell;
        if (!double.IsFinite(value))
            return AppearanceValueUpdate.Rejected(WidgetMaterialKinds.GlassBlur(shell.WidgetLiquidGlassBlur));
        double normalized = Normalize(value, 0.02, 0, 1);
        if (NeedsReentry(normalized, value)) return AppearanceValueUpdate.NeedsNormalization(normalized);
        shell.WidgetLiquidGlassBlur = normalized;
        return AppearanceValueUpdate.CommittedValue(normalized);
    }

    public AppearanceValueUpdate UpdateIconSize(double value)
    {
        ThrowIfStopped();
        if (double.IsNaN(value))
        {
            return AppearanceValueUpdate.Rejected(
                _settings.Settings.WidgetShell.IconSize);
        }

        double normalized = Normalize(value, 2d,
            SettingsService.MinIconSize, SettingsService.MaxIconSize);
        if (NeedsReentry(normalized, value))
        {
            return AppearanceValueUpdate.NeedsNormalization(normalized);
        }

        _settings.Settings.WidgetShell.IconSize = normalized;
        return AppearanceValueUpdate.CommittedValue(normalized);
    }

    public AppearanceValueUpdate UpdateTextSize(double value)
    {
        ThrowIfStopped();
        if (double.IsNaN(value))
        {
            return AppearanceValueUpdate.Rejected(
                _settings.Settings.WidgetShell.TextSize);
        }

        double normalized = Normalize(value, 0.5d,
            SettingsService.MinTextSize, SettingsService.MaxTextSize);
        if (NeedsReentry(normalized, value))
        {
            return AppearanceValueUpdate.NeedsNormalization(normalized);
        }

        _settings.Settings.WidgetShell.TextSize = normalized;
        return AppearanceValueUpdate.CommittedValue(normalized);
    }

    public AppearanceValueUpdate UpdateLayoutDensityScale(double value)
    {
        ThrowIfStopped();
        if (double.IsNaN(value))
        {
            return AppearanceValueUpdate.Rejected(
                _settings.Settings.WidgetShell.LayoutDensityScale);
        }

        double normalized = Normalize(value, 0.02d,
            SettingsService.MinLayoutDensityScale,
            SettingsService.MaxLayoutDensityScale);
        if (NeedsReentry(normalized, value))
        {
            return AppearanceValueUpdate.NeedsNormalization(normalized);
        }

        _settings.Settings.WidgetShell.LayoutDensityScale = normalized;
        return AppearanceValueUpdate.CommittedValue(normalized);
    }

    public AppearanceValueUpdate UpdateHorizontalSpacingScale(double value) =>
        UpdateSpacingScale(
            value,
            () => _settings.Settings.WidgetShell.HorizontalSpacingScale,
            scale => _settings.Settings.WidgetShell.HorizontalSpacingScale = scale);

    public AppearanceValueUpdate UpdateVerticalSpacingScale(double value) =>
        UpdateSpacingScale(
            value,
            () => _settings.Settings.WidgetShell.VerticalSpacingScale,
            scale => _settings.Settings.WidgetShell.VerticalSpacingScale = scale);

    public AppearanceValueUpdate UpdateFileNameWidthScale(double value) =>
        UpdateSpacingScale(
            value,
            () => _settings.Settings.FileWidget.FileNameWidthScale,
            scale => _settings.Settings.FileWidget.FileNameWidthScale = scale);

    private AppearanceValueUpdate UpdateSpacingScale(
        double value,
        Func<double> readStored,
        Action<double> store)
    {
        ThrowIfStopped();
        if (double.IsNaN(value))
        {
            return AppearanceValueUpdate.Rejected(readStored());
        }

        double normalized = Normalize(value, 0.02d,
            SettingsService.MinSpacingScale, SettingsService.MaxSpacingScale);
        if (NeedsReentry(normalized, value))
        {
            return AppearanceValueUpdate.NeedsNormalization(normalized);
        }

        store(normalized);
        return AppearanceValueUpdate.CommittedValue(normalized);
    }

    public void SetWidgetMaterialType(string? materialType)
    {
        ThrowIfStopped();
        string normalized = materialType is
            SettingsService.WidgetMaterialTypeMica or
            SettingsService.WidgetMaterialTypeMicaAlt or
            SettingsService.WidgetMaterialTypeAcrylic or
            SettingsService.WidgetMaterialTypeAcrylicBase or
            SettingsService.WidgetMaterialTypeLiquidGlass or
            SettingsService.WidgetMaterialTypeSolid
                ? materialType
                : SettingsService.WidgetMaterialTypeAcrylic;
        WidgetShellSettingsSlice shell = _settings.Settings.WidgetShell;
        if (shell.WidgetMaterialType == normalized) return;
        shell.WidgetMaterialType = normalized;
        // Same order the settings page used: preview the new backdrop, then
        // schedule the debounced save.
        _settings.RequestAppearancePreview();
        _settings.SaveDebounced();
    }

    public void SetWidgetMicaSource(string? source)
    {
        ThrowIfStopped();
        WidgetShellSettingsSlice shell = _settings.Settings.WidgetShell;
        string? stored = MicaSourceKinds.Stored(source);
        if (shell.WidgetMicaSource == stored) return;
        shell.WidgetMicaSource = stored;
        _settings.RequestAppearancePreview();
        _settings.SaveDebounced();
    }

    public void SetWidgetCornerPreference(string? preference)
    {
        ThrowIfStopped();
        string normalized = preference is
            SettingsService.WidgetCornerPreferenceSquare or
            SettingsService.WidgetCornerPreferenceSmall or
            SettingsService.WidgetCornerPreferenceRound or
            SettingsService.WidgetCornerPreferenceLarge
                ? preference
                : SettingsService.WidgetCornerPreferenceRound;
        WidgetShellSettingsSlice shell = _settings.Settings.WidgetShell;
        if (shell.WidgetCornerPreference == normalized) return;
        shell.WidgetCornerPreference = normalized;
        _settings.RequestAppearancePreview();
        _settings.SaveDebounced();
    }

    public void SetWidgetBorderColorMode(string? mode)
    {
        ThrowIfStopped();
        string normalized = mode is
            SettingsService.WidgetBorderColorModeNeutral or
            SettingsService.WidgetBorderColorModeAccent or
            SettingsService.WidgetBorderColorModeNone
                ? mode
                : SettingsService.WidgetBorderColorModeNeutral;
        WidgetShellSettingsSlice shell = _settings.Settings.WidgetShell;
        if (shell.WidgetBorderColorMode == normalized) return;
        shell.WidgetBorderColorMode = normalized;
        _settings.RequestAppearancePreview();
        _settings.SaveDebounced();
    }

    public void SetWidgetBorderStyle(string? style)
    {
        ThrowIfStopped();
        string normalized = style is
            SettingsService.WidgetBorderStyleThin or
            SettingsService.WidgetBorderStyleMedium or
            SettingsService.WidgetBorderStyleThick
                ? style
                : SettingsService.WidgetBorderStyleThin;
        WidgetShellSettingsSlice shell = _settings.Settings.WidgetShell;
        if (shell.WidgetBorderStyle == normalized) return;
        shell.WidgetBorderStyle = normalized;
        _settings.RequestAppearancePreview();
        _settings.SaveDebounced();
    }

    public AppearanceWidgetBackgroundSettings ReadWidgetBackground()
    {
        WidgetShellSettingsSlice shell = _settings.Settings.WidgetShell;
        return new(
            WidgetBackgroundModeKinds.Normalize(shell.WidgetBackgroundMode),
            shell.WidgetBackgroundUnifiedImage,
            shell.WidgetBackgroundPanoramaImage,
            shell.WidgetBackgroundDim ?? WidgetBackgroundCustomization.DefaultDimPercent,
            WidgetBackgroundCustomization.NormalizeFit(shell.WidgetBackgroundUnifiedFit));
    }

    public void SetWidgetBackgroundMode(string? mode)
    {
        ThrowIfStopped();
        string normalized = WidgetBackgroundModeKinds.Normalize(mode);
        WidgetShellSettingsSlice shell = _settings.Settings.WidgetShell;
        string? stored = normalized == WidgetBackgroundModeKinds.Material ? null : normalized;
        if (shell.WidgetBackgroundMode == stored)
        {
            return;
        }

        shell.WidgetBackgroundMode = stored;
        // Background changes repaint every widget, so preview like the
        // material switch and debounce the save.
        _settings.RequestAppearancePreview();
        _settings.SaveDebounced();
    }

    public void SetWidgetBackgroundUnifiedImage(string? fileName)
    {
        ThrowIfStopped();
        WidgetShellSettingsSlice shell = _settings.Settings.WidgetShell;
        // Deep review R13-4 (E8 audit): a same-extension repick lands the
        // SAME storage name (background.png → background.png) with NEW file
        // content underneath. Skipping on value-equal turned the explicit
        // user action into a full no-op — no preview, no save, no notify —
        // and the live windows kept the old pixels until a rebuild. Equal
        // non-null picks now run the full apply; the stamp-keyed shared
        // cache picks up the new content. Only null==null stays a no-op.
        if (shell.WidgetBackgroundUnifiedImage == fileName && fileName is null) return;
        shell.WidgetBackgroundUnifiedImage = fileName;
        _settings.RequestAppearancePreview();
        _settings.SaveDebounced();
    }

    public void SetWidgetBackgroundPanoramaImage(string? fileName)
    {
        ThrowIfStopped();
        WidgetShellSettingsSlice shell = _settings.Settings.WidgetShell;
        if (shell.WidgetBackgroundPanoramaImage == fileName) return;
        shell.WidgetBackgroundPanoramaImage = fileName;
        _settings.RequestAppearancePreview();
        _settings.SaveDebounced();
    }

    public void SetWidgetBackgroundUnifiedFit(string? fit)
    {
        ThrowIfStopped();
        string normalized = WidgetBackgroundCustomization.NormalizeFit(fit);
        WidgetShellSettingsSlice shell = _settings.Settings.WidgetShell;
        string? stored = normalized == WidgetBackgroundCustomization.FitFill ? null : normalized;
        if (shell.WidgetBackgroundUnifiedFit == stored) return;
        shell.WidgetBackgroundUnifiedFit = stored;
        _settings.RequestAppearancePreview();
        _settings.SaveDebounced();
    }

    public AppearanceValueUpdate UpdateWidgetBackgroundDim(double percent)
    {
        ThrowIfStopped();
        double normalized = Math.Clamp(
            double.IsFinite(percent) ? percent : WidgetBackgroundCustomization.DefaultDimPercent,
            WidgetBackgroundCustomization.MinDimPercent,
            WidgetBackgroundCustomization.MaxDimPercent);
        WidgetShellSettingsSlice shell = _settings.Settings.WidgetShell;
        if (Math.Abs((shell.WidgetBackgroundDim ?? WidgetBackgroundCustomization.DefaultDimPercent) - normalized) < 0.0001)
        {
            return AppearanceValueUpdate.CommittedValue(normalized);
        }

        shell.WidgetBackgroundDim = normalized;
        _settings.RequestAppearancePreview();
        _settings.SaveDebounced();
        return AppearanceValueUpdate.CommittedValue(normalized);
    }

    /// <summary>
    /// Removes every per-widget background override (metadata plus stored
    /// asset files) so all widgets follow the global background mode again.
    /// </summary>
    public bool ReadWidgetTextShadowEnabled()
    {
        return _settings.Settings.WidgetShell.WidgetTextShadowEnabled;
    }

    public void SetWidgetTextShadowEnabled(bool enabled)
    {
        ThrowIfStopped();
        WidgetShellSettingsSlice shell = _settings.Settings.WidgetShell;
        if (shell.WidgetTextShadowEnabled == enabled) return;
        shell.WidgetTextShadowEnabled = enabled;
        _settings.RequestAppearancePreview();
        _settings.SaveDebounced();
    }

    public int ClearPerWidgetBackgrounds()
    {
        ThrowIfStopped();
        if (_clearPerWidgetBackgroundsExternal is { } clearExternal)
        {
            // Two-process mode: the overrides live in the layout domain,
            // which only the MAIN process accepts writes for — the clear
            // rides the appearance.clear-per-widget-backgrounds command
            // (asset deletion included, response slice re-merges the
            // mirror). The count comes from a read-only scan of the live
            // mirror so the result toast stays accurate (batch R8).
            int predicted = CountPerWidgetBackgroundOverrides();
            _ = clearExternal();
            return predicted;
        }

        int cleared = 0;
        foreach (WidgetConfig widget in _settings.Settings.WidgetLayout.Widgets)
        {
            string? fileName = WidgetBackgroundCustomization.GetImageFileNameOverride(widget);
            if (fileName is null &&
                WidgetBackgroundCustomization.GetColorOverride(widget) is null)
            {
                continue;
            }

            WidgetBackgroundCustomization.Clear(widget);
            if (fileName is not null)
            {
                WidgetTitleIconAssetStore.Current.DeleteImage(widget.Id, fileName);
            }

            cleared++;
        }

        if (cleared > 0)
        {
            _settings.RequestAppearancePreview();
            _settings.SaveDebounced(notifySubscribers: true);
        }

        return cleared;
    }

    public int CountPerWidgetBackgroundOverrides() =>
        _settings.Settings.WidgetLayout.Widgets.Count(widget =>
            WidgetBackgroundCustomization.GetImageFileNameOverride(widget) is not null ||
            WidgetBackgroundCustomization.GetColorOverride(widget) is not null);

    public void SetFileNameLineCount(int lineCount)
    {
        ThrowIfStopped();
        int normalized = SettingsService.NormalizeFileNameLineCount(lineCount);
        FileWidgetSettingsSlice fileWidget = _settings.Settings.FileWidget;
        if (fileWidget.FileNameLineCount == normalized) return;
        fileWidget.FileNameLineCount = normalized;
    }

    public void MarkLayoutDensityCustom()
    {
        ThrowIfStopped();
        _settings.Settings.WidgetShell.LayoutDensity =
            SettingsService.LayoutDensityCustom;
    }

    public Action ApplyLayoutDensityPreset(string preset)
    {
        ThrowIfStopped();
        // Writes the seven preset fields without scheduling a save; the shell
        // runs its single preview+save pass once the preset application and
        // its slider bindings settle.
        if (LayoutDensityKinds.IsDesktop(preset))
        {
            var oldProfile = ReadFileProfile();
            var newProfile = FileIconProfile.FromPreset(preset);
            SetFileProfile(newProfile);
            return () =>
            {
                if (ReadFileProfile() == newProfile) SetFileProfile(oldProfile);
            };
        }
        var previous = ReadDensity();
        SettingsService.ApplyLayoutDensityPreset(_settings.Settings, preset);
        var applied = ReadDensity();
        return () =>
        {
            ThrowIfStopped();
            _settings.MutateGraphUnderLock(() =>
            {
                var current = ReadDensity();
                if (current != (applied with { FileNameLineCount = current.FileNameLineCount })) return;
                var shell = _settings.Settings.WidgetShell;
                shell.LayoutDensity = previous.LayoutDensity;
                shell.IconSize = previous.IconSize;
                shell.TextSize = previous.TextSize;
                shell.LayoutDensityScale = previous.LayoutDensityScale;
                shell.HorizontalSpacingScale = previous.HorizontalSpacingScale;
                shell.VerticalSpacingScale = previous.VerticalSpacingScale;
                _settings.Settings.FileWidget.FileNameWidthScale = previous.FileNameWidthScale;
            });
        };
    }

    public AppearanceValueUpdate UpdateDefaultWidgetWidth(double value)
    {
        ThrowIfStopped();
        if (double.IsNaN(value))
        {
            return AppearanceValueUpdate.Rejected(
                _settings.Settings.WidgetShell.DefaultWidgetWidth);
        }

        double normalized = Normalize(value, 10d,
            SettingsService.MinWidgetWidth, 1200d);
        if (NeedsReentry(normalized, value))
        {
            return AppearanceValueUpdate.NeedsNormalization(normalized);
        }

        _settings.Settings.WidgetShell.DefaultWidgetWidth = normalized;
        _settings.SaveDebounced();
        return AppearanceValueUpdate.CommittedValue(normalized);
    }

    public AppearanceValueUpdate UpdateDefaultWidgetHeight(double value)
    {
        ThrowIfStopped();
        if (double.IsNaN(value))
        {
            return AppearanceValueUpdate.Rejected(
                _settings.Settings.WidgetShell.DefaultWidgetHeight);
        }

        double normalized = Normalize(value, 10d,
            SettingsService.MinWidgetHeight, 1200d);
        if (NeedsReentry(normalized, value))
        {
            return AppearanceValueUpdate.NeedsNormalization(normalized);
        }

        _settings.Settings.WidgetShell.DefaultWidgetHeight = normalized;
        _settings.SaveDebounced();
        return AppearanceValueUpdate.CommittedValue(normalized);
    }

    public void SetDisplayWidgetChromeMode(string? mode)
    {
        ThrowIfStopped();
        SetChromeMode(
            mode,
            WidgetChromeMode.Overlay,
            value => _settings.Settings.WidgetShell.DisplayWidgetChromeMode = value);
    }

    public void SetInteractiveWidgetChromeMode(string? mode)
    {
        ThrowIfStopped();
        SetChromeMode(
            mode,
            WidgetChromeMode.Standard,
            value => _settings.Settings.WidgetShell.InteractiveWidgetChromeMode = value);
    }

    private void SetChromeMode(
        string? mode,
        WidgetChromeMode fallback,
        Action<string> store)
    {
        string normalized = SettingsService.NormalizeWidgetChromeModeSetting(mode, fallback);
        store(normalized);
        _settings.SaveDebounced();
    }

    public void SetTitleText(TitleTextSettings text)
    {
        ThrowIfStopped();
        var shell = _settings.Settings.WidgetShell;
        var normalized = text.Normalized();
        shell.WidgetTitleAlignment = normalized.Alignment;
        shell.WidgetTitleFontSize = normalized.FontSize;
        shell.WidgetTitleOpacity = normalized.Opacity;
    }

    public void SetWidgetTitleIconMode(string? mode)
    {
        ThrowIfStopped();
        string normalized = SettingsService.NormalizeWidgetTitleIconModeSetting(mode);
        WidgetShellSettingsSlice shell = _settings.Settings.WidgetShell;
        if (shell.WidgetTitleIconMode == normalized) return;
        shell.WidgetTitleIconMode = normalized;
    }

    public void SetAnimationEffect(string? effect, bool scheduleSave = true)
    {
        ThrowIfStopped();
        WidgetShellSettingsSlice shell = _settings.Settings.WidgetShell;
        string normalized = SettingsService.NormalizeWidgetAnimationEffect(effect);
        string normalizedDirection = WidgetAnimationKinds.NormalizeSlideDirectionForEffect(
            effect,
            shell.WidgetAnimationSlideDirection);
        if (shell.WidgetAnimationEffect == normalized &&
            shell.WidgetAnimationSlideDirection == normalizedDirection)
        {
            return;
        }

        shell.WidgetAnimationEffect = normalized;
        shell.WidgetAnimationSlideDirection = normalizedDirection;
        if (scheduleSave)
        {
            _settings.NotifyWidgetAnimationSettingsChangedNow();
            _settings.SaveDebounced(changeKind: SettingsChangeKind.Appearance);
        }
    }

    public void SetAnimationSpeed(string? speed, bool scheduleSave = true)
    {
        ThrowIfStopped();
        WidgetShellSettingsSlice shell = _settings.Settings.WidgetShell;
        string normalized = SettingsService.NormalizeWidgetAnimationSpeed(speed);
        if (shell.WidgetAnimationSpeed == normalized)
        {
            return;
        }

        shell.WidgetAnimationSpeed = normalized;
        if (scheduleSave)
        {
            _settings.NotifyWidgetAnimationSettingsChangedNow();
            _settings.SaveDebounced(changeKind: SettingsChangeKind.Appearance);
        }
    }

    public void SetAnimationSlideDirection(string? direction, bool scheduleSave = true)
    {
        ThrowIfStopped();
        WidgetShellSettingsSlice shell = _settings.Settings.WidgetShell;
        string normalized = SettingsService.NormalizeWidgetAnimationSlideDirection(direction);
        if (shell.WidgetAnimationSlideDirection == normalized)
        {
            return;
        }

        shell.WidgetAnimationSlideDirection = normalized;
        if (scheduleSave)
        {
            _settings.NotifyWidgetAnimationSettingsChangedNow();
            _settings.SaveDebounced(changeKind: SettingsChangeKind.Appearance);
        }
    }

    public void SetAnimationEasingIntensity(string? intensity, bool scheduleSave = true)
    {
        ThrowIfStopped();
        WidgetShellSettingsSlice shell = _settings.Settings.WidgetShell;
        string normalized = SettingsService.NormalizeWidgetAnimationEasingIntensity(intensity);
        if (shell.WidgetAnimationEasingIntensity == normalized)
        {
            return;
        }

        shell.WidgetAnimationEasingIntensity = normalized;
        if (scheduleSave)
        {
            _settings.NotifyWidgetAnimationSettingsChangedNow();
            _settings.SaveDebounced(changeKind: SettingsChangeKind.Appearance);
        }
    }

    public void SetAnimationStaggerEnabled(bool enabled, bool scheduleSave = true)
    {
        ThrowIfStopped();
        WidgetShellSettingsSlice shell = _settings.Settings.WidgetShell;
        if (shell.WidgetAnimationStaggerEnabled == enabled)
        {
            return;
        }

        shell.WidgetAnimationStaggerEnabled = enabled;
        if (scheduleSave)
        {
            _settings.NotifyWidgetAnimationSettingsChangedNow();
            _settings.SaveDebounced(changeKind: SettingsChangeKind.Appearance);
        }
    }

    public void SetWidgetForegroundMode(string? mode)
    {
        ThrowIfStopped();
        string normalized = WidgetForegroundSettings.NormalizeMode(mode);
        WidgetShellSettingsSlice shell = _settings.Settings.WidgetShell;
        if (shell.WidgetForegroundMode == normalized) return;
        shell.WidgetForegroundMode = normalized;
    }

    public void SetWidgetForegroundColor(string colorHex)
    {
        ThrowIfStopped();
        WidgetShellSettingsSlice shell = _settings.Settings.WidgetShell;
        if (shell.WidgetForegroundColor == colorHex) return;
        shell.WidgetForegroundColor = colorHex;
    }

    private static double Normalize(double value, double step, double min, double max) =>
        Math.Clamp(
            Math.Round(value / step, MidpointRounding.AwayFromZero) * step,
            min,
            max);

    private static bool NeedsReentry(double normalized, double value) =>
        Math.Abs(normalized - value) > 0.0001;

    private void ThrowIfStopped() => ObjectDisposedException.ThrowIf(_stopped, this);

    internal void Stop() => _stopped = true;
}
