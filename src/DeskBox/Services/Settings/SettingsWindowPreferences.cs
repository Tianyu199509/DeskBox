using System.Text.Json;
using System.Text.Json.Serialization;
using DeskBox.Contracts;
using DeskBox.Helpers;
using DeskBox.Platform;

namespace DeskBox.Services;

// Local settings-window state, next to window placement. Applying a theme still
// goes through the regular settings transaction and settings-host IPC.
internal sealed record SettingsWindowPreferences(bool Advanced = false, string? ThemeName = null, VisualTheme? SavedTheme = null);

[JsonSourceGenerationOptions(GenerationMode = JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(SettingsWindowPreferences))]
internal sealed partial class WindowPreferencesJsonContext : JsonSerializerContext;

internal sealed class SettingsWindowPreferencesStore(string? path = null)
{
    private readonly string _path = path ?? Path.Combine(DeskBoxDataPathService.Current.DataDirectory,
        "settings-window-preferences.json");

    public SettingsWindowPreferences Read()
    {
        try
        {
            if (!File.Exists(_path) || new FileInfo(_path).Length > 65536) return new();
            var value = JsonSerializer.Deserialize(File.ReadAllText(_path),
                WindowPreferencesJsonContext.Default.SettingsWindowPreferences);
            if (value is null) return new();
            return value.ThemeName is { Length: > 0 and <= 40 } && value.SavedTheme is { } saved && IsUsable(saved)
                ? value : new(value.Advanced);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            App.Log($"[Settings] Could not load window preferences: {ex.Message}");
            return new();
        }
    }

    public bool TryWrite(SettingsWindowPreferences value)
    {
        try
        {
            string json = JsonSerializer.Serialize(value, WindowPreferencesJsonContext.Default.SettingsWindowPreferences);
            CustomWidgetStorageFileOps.ReplaceTextFileAtomically(_path, json);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            App.Log($"[Settings] Could not save window preferences: {ex.Message}");
            return false;
        }
    }

    private static bool IsUsable(VisualTheme t) =>
        t.Mode is "System" or "Light" or "Dark" &&
        t.AccentMode is "System" or "Custom" &&
        AccentColorHelper.TryParseHex(t.Accent, out _) && AccentColorHelper.TryParseHex(t.ForegroundColor, out _) &&
        t.Material is WidgetMaterialKinds.Acrylic or WidgetMaterialKinds.AcrylicBase or WidgetMaterialKinds.Mica
            or WidgetMaterialKinds.MicaAlt or WidgetMaterialKinds.Solid &&
        t.Opacity is >= 0 and <= 1 && t.Intensity is >= 0 and <= 1 &&
        t.Background == WidgetBackgroundModeKinds.Normalize(t.Background) &&
        (t.Image is null || WidgetBackgroundCustomization.IsValidImageFileName(t.Image)) &&
        (t.ImageFit is null || t.ImageFit == WidgetBackgroundKinds.NormalizeFit(t.ImageFit)) &&
        (t.ImageDim is null or >= 0 and <= 100) &&
        t.Corner == WidgetCornerKinds.Normalize(t.Corner) &&
        t.Border == WidgetBorderKinds.NormalizeColorMode(t.Border) &&
        t.Weight == WidgetBorderKinds.NormalizeStyle(t.Weight) &&
        t.Foreground == WidgetForegroundKinds.NormalizeMode(t.Foreground) &&
        t.TitleIcon is WidgetTitleIconKinds.Color or WidgetTitleIconKinds.Hidden or WidgetTitleIconKinds.FilledMono
            or WidgetTitleIconKinds.LineMono or WidgetTitleIconKinds.TextLabel &&
        t.Spacing.IconSize is >= SettingsService.MinIconSize and <= SettingsService.MaxIconSize &&
        t.Spacing.TextSize is >= SettingsService.MinTextSize and <= SettingsService.MaxTextSize &&
        t.Spacing.DensityScale is >= 0 and <= 1 && t.Spacing.HorizontalSpacingScale is >= 0 and <= 1 &&
        t.Spacing.VerticalSpacingScale is >= 0 and <= 1 && t.Spacing.FileNameWidthScale is >= 0 and <= 1 &&
        t.Effect == WidgetAnimationKinds.NormalizeEffect(t.Effect) &&
        t.Speed == WidgetAnimationKinds.NormalizeSpeed(t.Speed) &&
        t.Direction == WidgetAnimationKinds.NormalizeSlideDirection(t.Direction) &&
        t.Easing == WidgetAnimationKinds.NormalizeEasingIntensity(t.Easing);
}
