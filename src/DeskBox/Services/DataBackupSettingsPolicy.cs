using System.Text.Json;
using DeskBox.Contracts;
using DeskBox.Models;

namespace DeskBox.Services;

/// <summary>
/// Runtime options for automatic data snapshots, derived from
/// <see cref="AppSettings"/> and pushed into <see cref="DeskBoxDataBackupService"/>.
/// </summary>
public sealed record AutomaticBackupOptions(
    bool IsEnabled,
    int IntervalMinutes,
    int RetentionCount,
    string? CustomDirectory,
    bool IncludeClipboard = false)
{
    public static AutomaticBackupOptions Default { get; } = new(
        DataBackupSettingsPolicy.DefaultEnabled,
        DataBackupSettingsPolicy.DefaultIntervalMinutes,
        DataBackupSettingsPolicy.DefaultRetentionCount,
        CustomDirectory: null);
}

/// <summary>
/// Central policy for the automatic-backup settings: the enabled flag, the
/// discrete interval and retention presets, and the custom snapshot directory.
/// Values outside the presets are normalized so hand-edited settings files can
/// never reach the backup engine.
/// </summary>
public static class DataBackupSettingsPolicy
{
    // Canonical values/normalization live in Contracts (batch 49) so the
    // backup settings editor shares them without referencing Services.
    public const bool DefaultEnabled = BackupOptionKinds.DefaultLocalEnabled;
    public const int DefaultIntervalMinutes = BackupOptionKinds.DefaultLocalIntervalMinutes;
    public const int DefaultRetentionCount = BackupOptionKinds.DefaultLocalRetentionCount;

    /// <summary>Interval presets offered in settings, in ascending order.</summary>
    public static readonly int[] SupportedIntervalMinutes = BackupOptionKinds.LocalIntervalMinutes;

    /// <summary>Retention presets offered in settings, in ascending order.</summary>
    public static readonly int[] SupportedRetentionCounts = BackupOptionKinds.LocalRetentionCounts;

    public static int NormalizeIntervalMinutes(int value) =>
        BackupOptionKinds.NormalizeLocalIntervalMinutes(value);

    public static int NormalizeRetentionCount(int value) =>
        BackupOptionKinds.NormalizeLocalRetentionCount(value);

    public static string? NormalizeCustomDirectory(string? path) =>
        BackupOptionKinds.NormalizeLocalDirectory(path);

    public static AutomaticBackupOptions GetOptions(AppSettings settings) => new(
        settings.AutomaticBackupEnabled,
        NormalizeIntervalMinutes(settings.AutomaticBackupIntervalMinutes),
        NormalizeRetentionCount(settings.AutomaticBackupRetentionCount),
        NormalizeCustomDirectory(settings.AutomaticBackupDirectory),
        settings.Clipboard.ClipboardIncludeInAutomaticBackup);

    /// <summary>
    /// Reads the automatic-backup fields from a raw settings file before the
    /// full settings load runs, so the pre-normalization startup snapshot can
    /// already respect the user's schedule and folder. Any missing or invalid
    /// field falls back to the defaults; this path must never throw.
    /// </summary>
    public static AutomaticBackupOptions ReadStartupOptions(string? settingsPath)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(settingsPath) || !File.Exists(settingsPath))
            {
                return AutomaticBackupOptions.Default;
            }

            using JsonDocument document = JsonDocument.Parse(File.ReadAllText(settingsPath));
            JsonElement root = document.RootElement;
            // A non-object root makes TryGetProperty throw InvalidOperationException,
            // which is outside the catch filter below — bail out to defaults.
            if (root.ValueKind != JsonValueKind.Object)
            {
                return AutomaticBackupOptions.Default;
            }

            bool isEnabled = DefaultEnabled;
            if (root.TryGetProperty("automaticBackupEnabled", out JsonElement enabled))
            {
                isEnabled = enabled.ValueKind switch
                {
                    JsonValueKind.True => true,
                    JsonValueKind.False => false,
                    _ => DefaultEnabled
                };
            }

            // ValueKind first (a string or bool must read as the default), then
            // TryGetInt32, not GetInt32: a fractional or out-of-range number makes
            // GetInt32 throw FormatException, again outside the filter.
            return new AutomaticBackupOptions(
                isEnabled,
                NormalizeIntervalMinutes(
                    root.TryGetProperty("automaticBackupIntervalMinutes", out JsonElement interval) &&
                    interval.ValueKind == JsonValueKind.Number &&
                    interval.TryGetInt32(out int intervalValue)
                        ? intervalValue
                        : DefaultIntervalMinutes),
                NormalizeRetentionCount(
                    root.TryGetProperty("automaticBackupRetentionCount", out JsonElement retention) &&
                    retention.ValueKind == JsonValueKind.Number &&
                    retention.TryGetInt32(out int retentionValue)
                        ? retentionValue
                        : DefaultRetentionCount),
                NormalizeCustomDirectory(
                    root.TryGetProperty("automaticBackupDirectory", out JsonElement directory) &&
                    directory.ValueKind == JsonValueKind.String
                        ? directory.GetString()
                        : null),
                root.TryGetProperty("clipboardIncludeInAutomaticBackup", out JsonElement history) &&
                    history.ValueKind == JsonValueKind.True);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return AutomaticBackupOptions.Default;
        }
    }

    internal static bool Normalize(AppSettings settings)
    {
        bool changed = false;

        int normalizedInterval = NormalizeIntervalMinutes(settings.AutomaticBackupIntervalMinutes);
        if (settings.AutomaticBackupIntervalMinutes != normalizedInterval)
        {
            settings.AutomaticBackupIntervalMinutes = normalizedInterval;
            changed = true;
        }

        int normalizedRetention = NormalizeRetentionCount(settings.AutomaticBackupRetentionCount);
        if (settings.AutomaticBackupRetentionCount != normalizedRetention)
        {
            settings.AutomaticBackupRetentionCount = normalizedRetention;
            changed = true;
        }

        string normalizedDirectory = NormalizeCustomDirectory(settings.AutomaticBackupDirectory) ?? string.Empty;
        if (!string.Equals(settings.AutomaticBackupDirectory, normalizedDirectory, StringComparison.Ordinal))
        {
            settings.AutomaticBackupDirectory = normalizedDirectory;
            changed = true;
        }

        return changed;
    }
}
