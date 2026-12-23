using DeskBox.Models;

namespace DeskBox.Services;

/// <summary>
/// Central policy deciding whether the clipboard shell and its capture
/// listener run. The shell (history service plus quick-paste hotkey) stays
/// alive while the Clipboard widget is enabled or the quick-paste hotkey is
/// on, or while the user has explicitly opted in to standalone monitoring.
/// </summary>
internal static class ClipboardRuntimePolicy
{
    public static bool IsRuntimeNeeded(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        return FeatureWidgetSettings.IsEnabled(settings, WidgetKind.Clipboard) ||
               settings.Clipboard.ClipboardHotkeyEnabled ||
               (settings.Clipboard.ClipboardRecordingEnabled &&
                settings.Clipboard.ClipboardStandaloneRecordingAllowed);
    }

    /// <summary>The user's recording switch; the single source of truth for capturing.</summary>
    public static bool IsRecordingEnabled(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        return settings.Clipboard.ClipboardRecordingEnabled;
    }

    /// <summary>The capture listener runs only while recording is on and something uses the history.</summary>
    public static bool IsMonitoringActive(AppSettings settings) =>
        IsRecordingEnabled(settings) && IsRuntimeNeeded(settings);

    /// <summary>Whether clipboard history is in use (search scope, thumbnail and OCR providers).</summary>
    public static bool IsHistoryInUse(AppSettings settings) =>
        IsRecordingEnabled(settings) ||
        FeatureWidgetSettings.IsEnabled(settings, WidgetKind.Clipboard);

    public static bool IsQuickPasteHotkeyActive(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        return settings.Clipboard.ClipboardHotkeyEnabled;
    }
}

/// <summary>
/// Linkage between the Clipboard widget switch and the recording switch.
/// Enabling the widget always turns recording on. Disabling it turns
/// recording off again only while the user never set the switch by hand, so
/// a user who wants the quick-paste popup without the widget keeps recording.
/// </summary>
internal static class ClipboardRecordingPolicy
{
    /// <summary>
    /// Sets recording on the user's behalf (the settings switch, the quick-paste
    /// popup or the widget's pause button): an explicit choice, so closing the
    /// Clipboard widget later leaves it alone.
    /// </summary>
    public static void SetRecordingByUser(ClipboardSettingsSlice clipboard, bool enabled)
    {
        ArgumentNullException.ThrowIfNull(clipboard);
        clipboard.ClipboardRecordingEnabled = enabled;
        clipboard.ClipboardRecordingPinnedByUser = true;
        clipboard.ClipboardStandaloneRecordingAllowed = enabled;
    }

    /// <summary>
    /// Applies the widget linkage after the Clipboard widget's enabled state
    /// changed. Returns true when recording was turned off as a side effect.
    /// </summary>
    public static bool ApplyClipboardWidgetEnabledState(ClipboardSettingsSlice clipboard, bool widgetEnabled)
    {
        ArgumentNullException.ThrowIfNull(clipboard);
        if (widgetEnabled)
        {
            if (!clipboard.ClipboardRecordingEnabled)
            {
                clipboard.ClipboardRecordingEnabled = true;
                clipboard.ClipboardRecordingPinnedByUser = false;
            }

            return false;
        }

        if (clipboard.ClipboardRecordingEnabled && !clipboard.ClipboardRecordingPinnedByUser)
        {
            clipboard.ClipboardRecordingEnabled = false;
            return true;
        }

        return false;
    }

    /// <summary>
    /// Restores the clipboard preferences to their defaults. The recording
    /// switch follows the widget linkage afterwards, so a reset never leaves an
    /// enabled Clipboard widget without recording (the resident process would
    /// otherwise repair it behind the still-open settings page).
    /// </summary>
    public static void ApplyDefaultClipboardPreferences(AppSettings settings, bool preserveExcludedApps = false)
    {
        ArgumentNullException.ThrowIfNull(settings);
        SettingsService.ApplyDefaultClipboardPreferences(settings.Clipboard, preserveExcludedApps);
        ApplyClipboardWidgetEnabledState(
            settings.Clipboard,
            FeatureWidgetSettings.IsEnabled(settings, WidgetKind.Clipboard));
    }

    /// <summary>
    /// The Clipboard widget cannot work without recording. A profile that has
    /// the widget on but recording off without the user having turned it off
    /// (a backup from before the switch, an incomplete feature state) gets
    /// recording back on. Returns true when the profile was repaired.
    /// </summary>
    public static bool RepairClipboardWidgetRequiresRecording(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (settings.Clipboard.ClipboardRecordingEnabled && !ClipboardRuntimePolicy.IsRuntimeNeeded(settings))
        {
            settings.Clipboard.ClipboardRecordingEnabled = false;
            settings.Clipboard.ClipboardRecordingPinnedByUser = true;
            return true;
        }

        if (!FeatureWidgetSettings.IsEnabled(settings, WidgetKind.Clipboard) ||
            settings.Clipboard.ClipboardRecordingEnabled ||
            settings.Clipboard.ClipboardRecordingPinnedByUser)
        {
            return false;
        }

        settings.Clipboard.ClipboardRecordingEnabled = true;
        return true;
    }
}
