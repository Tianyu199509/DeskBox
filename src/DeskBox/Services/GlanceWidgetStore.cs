using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using DeskBox.Models;

namespace DeskBox.Services;

[JsonSourceGenerationOptions(
    GenerationMode = JsonSourceGenerationMode.Metadata,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UseStringEnumConverter = true,
    WriteIndented = true)]
[JsonSerializable(
    typeof(GlanceWidgetData),
    TypeInfoPropertyName = "Preferences")]
internal sealed partial class GlancePreferencesJsonContext : JsonSerializerContext
{
}

/// <summary>
/// Owns the preferences for one Glance widget instance. The store is
/// deliberately separate from AppSettings so a future sync layer can classify
/// portable preferences, device-local paths, and disposable media independently.
/// </summary>
public sealed class GlanceWidgetStore
{
    private static readonly ConcurrentDictionary<string, GlanceWidgetStore> WidgetStores =
        new(StringComparer.Ordinal);

    internal static int CachedWidgetStoreCount => WidgetStores.Count;

    private readonly record struct FileStamp(
        bool Exists,
        DateTime LastWriteTimeUtc,
        long Length);

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly string _widgetId;
    private readonly string _storePath;
    private readonly string? _legacyStorePath;
    private GlanceWidgetData? _cached;
    private FileStamp _cachedStamp;

    /// <summary>
    /// Settings-host relay (batch R8): in the two-process world the settings
    /// section runs in the host process, but this store's live Changed
    /// listeners (the desktop Glance widgets) and the store file both belong
    /// to the MAIN process. When set (settings-host boot only), SaveAsync
    /// forwards the serialized data over the settings IPC pipe instead of
    /// writing disk — the main process stays the sole writer and its store
    /// instance raises Changed so open widgets update live. Null in the main
    /// process and the in-process settings harness: direct disk semantics.
    /// </summary>
    public static Func<string, string, Task>? SaveRelay { get; set; }

    public GlanceWidgetStore()
        : this(Path.Combine(DeskBoxDataPathService.Current.DataDirectory, "glance"))
    {
    }

    internal GlanceWidgetStore(string dataDirectory)
        : this(string.Empty, Path.Combine(dataDirectory, "glance.json"), legacyStorePath: null, exactPath: true)
    {
    }

    internal GlanceWidgetStore(string dataDirectory, string widgetId)
        : this(
            widgetId,
            Path.Combine(dataDirectory, $"{GetSafeWidgetFileName(widgetId)}.json"),
            legacyStorePath: null,
            exactPath: true)
    {
    }

    private GlanceWidgetStore(string widgetId, string storePath, string? legacyStorePath, bool exactPath)
    {
        _ = exactPath;
        Directory.CreateDirectory(Path.GetDirectoryName(storePath)!);
        _widgetId = widgetId;
        _storePath = storePath;
        _legacyStorePath = legacyStorePath;
    }

    internal string StorePath => _storePath;

    public static GlanceWidgetStore ForWidget(string widgetId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(widgetId);
        return WidgetStores.GetOrAdd(
            widgetId,
            static id =>
            {
                string glanceDirectory = Path.Combine(
                    DeskBoxDataPathService.Current.DataDirectory,
                    "glance");
                return new GlanceWidgetStore(
                    id,
                    Path.Combine(
                        glanceDirectory,
                        "widgets",
                        $"{GetSafeWidgetFileName(id)}.json"),
                    Path.Combine(glanceDirectory, "glance.json"),
                    exactPath: true);
            });
    }

    public event EventHandler? Changed;

    private bool _hasUnparseableFutureSchema;

    private GlanceWidgetData DeserializeGlanceDocument(string json)
    {
        GlanceWidgetData data = ResilientJsonStore.DeserializeWithFutureSchemaFallback(
            _storePath,
            json,
            GlanceWidgetData.CurrentVersion,
            raw => JsonSerializer.Deserialize(raw, GlancePreferencesJsonContext.Default.Preferences),
            static d => d.Version,
            Normalize,
            static ver => new GlanceWidgetData { Version = ver },
            out bool unparseable);
        _hasUnparseableFutureSchema = unparseable;
        return data;
    }

    public async Task<GlanceWidgetData> LoadAsync()
    {
        await _gate.WaitAsync();
        try
        {
            await MigrateLegacyStoreIfNeededLockedAsync();
            InvalidateCacheIfStaleLocked();
            _cached ??= await ResilientJsonStore.LoadAsync(
                _storePath,
                DeserializeGlanceDocument,
                () => new GlanceWidgetData(),
                nameof(GlanceWidgetStore));
            _cachedStamp = ReadFileStamp(_storePath);
            return Clone(_cached);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task SaveAsync(GlanceWidgetData data)
    {
        ArgumentNullException.ThrowIfNull(data);
        if (SaveRelay is { } relay && _widgetId.Length > 0)
        {
            GlanceWidgetData? previousCache;
            FileStamp previousStamp;
            GlanceWidgetData nextCache;
            await _gate.WaitAsync();
            try
            {
                // Keep this instance's cache in step for local re-reads; the
                // authoritative normalize + persist + Changed happen in the
                // MAIN process, whose store owns the file.
                previousCache = _cached;
                previousStamp = _cachedStamp;
                nextCache = Normalize(Clone(data));
                _cached = nextCache;
            }
            finally
            {
                _gate.Release();
            }

            try
            {
                await relay(
                    _widgetId,
                    JsonSerializer.Serialize(data, GlancePreferencesJsonContext.Default.Preferences));
                await _gate.WaitAsync();
                try
                {
                    if (ReferenceEquals(_cached, nextCache))
                    {
                        _cachedStamp = ReadFileStamp(_storePath);
                    }
                }
                finally
                {
                    _gate.Release();
                }
            }
            catch
            {
                // The authoritative save never landed in the MAIN process:
                // roll this cache back so local re-reads tell the truth
                // instead of a fabricated success (batch R9).
                await _gate.WaitAsync();
                try
                {
                    _cached = previousCache;
                    _cachedStamp = previousStamp;
                }
                finally
                {
                    _gate.Release();
                }

                throw;
            }

            return;
        }

        await _gate.WaitAsync();
        try
        {
            if (_hasUnparseableFutureSchema)
            {
                App.Log($"[GlanceWidgetStore] Skipping write to preserve unparseable newer schema document '{_storePath}'.");
                return;
            }

            _cached = Normalize(Clone(data));
            _cached.Version = GlanceWidgetData.CurrentVersion;
            await PersistLockedAsync();
        }
        finally
        {
            _gate.Release();
        }

        RaiseChanged();
    }

    public async Task UpdateAsync(Action<GlanceWidgetData> update)
    {
        ArgumentNullException.ThrowIfNull(update);
        await _gate.WaitAsync();
        try
        {
            await MigrateLegacyStoreIfNeededLockedAsync();
            InvalidateCacheIfStaleLocked();
            _cached ??= await ResilientJsonStore.LoadAsync(
                _storePath,
                DeserializeGlanceDocument,
                () => new GlanceWidgetData(),
                nameof(GlanceWidgetStore));
            if (_hasUnparseableFutureSchema)
            {
                App.Log($"[GlanceWidgetStore] Skipping UpdateAsync write to preserve unparseable newer schema document '{_storePath}'.");
                return;
            }

            update(_cached);
            _cached = Normalize(_cached);
            _cached.Version = GlanceWidgetData.CurrentVersion;
            await PersistLockedAsync();
        }
        finally
        {
            _gate.Release();
        }

        RaiseChanged();
    }

    public async Task ResetAsync()
    {
        await SaveAsync(new GlanceWidgetData());
    }

    public static async Task DeleteForWidgetAsync(string widgetId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(widgetId);
        GlanceWidgetStore store = ForWidget(widgetId);
        await store.DeleteAsync();
        WidgetStores.TryRemove(widgetId, out _);
    }

    private async Task DeleteAsync()
    {
        await _gate.WaitAsync();
        try
        {
            _cached = null;
            _cachedStamp = default;
            TryDeleteFile(_storePath);
            TryDeleteFile(ResilientJsonStore.GetBackupPath(_storePath));
        }
        finally
        {
            _gate.Release();
        }
    }

    private void InvalidateCacheIfStaleLocked()
    {
        if (_cached is not null && ReadFileStamp(_storePath) != _cachedStamp)
        {
            _cached = null;
        }
    }

    private static FileStamp ReadFileStamp(string path)
    {
        try
        {
            var info = new FileInfo(path);
            return info.Exists
                ? new FileStamp(true, info.LastWriteTimeUtc, info.Length)
                : default;
        }
        catch
        {
            return default;
        }
    }

    private async Task MigrateLegacyStoreIfNeededLockedAsync()
    {
        if (File.Exists(_storePath) ||
            string.IsNullOrWhiteSpace(_legacyStorePath) ||
            !File.Exists(_legacyStorePath))
        {
            return;
        }

        try
        {
            string legacyJson = await File.ReadAllTextAsync(_legacyStorePath);
            GlanceWidgetData migrated = Normalize(
                JsonSerializer.Deserialize(
                    legacyJson,
                    GlancePreferencesJsonContext.Default.Preferences));
            await ResilientJsonStore.SaveAsync(
                _storePath,
                JsonSerializer.Serialize(
                    migrated,
                    GlancePreferencesJsonContext.Default.Preferences));
            TryDeleteFile(_legacyStorePath);
            TryDeleteFile(ResilientJsonStore.GetBackupPath(_legacyStorePath));
            App.Log($"[GlanceWidgetStore] Migrated legacy preferences to '{_storePath}'.");
        }
        catch (Exception ex)
        {
            App.Log($"[GlanceWidgetStore] Legacy preference migration failed: {ex}");
        }
    }

    private async Task PersistLockedAsync()
    {
        string json = JsonSerializer.Serialize(
            _cached,
            GlancePreferencesJsonContext.Default.Preferences);
        await ResilientJsonStore.SaveAsync(_storePath, json);
        _cachedStamp = ReadFileStamp(_storePath);
    }

    private static GlanceWidgetData Normalize(GlanceWidgetData? data)
    {
        data ??= new GlanceWidgetData();
        data.Layout = Enum.IsDefined(data.Layout) ? data.Layout : GlanceLayoutMode.Centered;
        if (GlanceWidgetSettingsPolicy.ShouldAdoptLegacyLayout(data))
        {
            // v10 and earlier expressed the presentation through Layout (+
            // ShowCalendar); derive the authoritative Style once.
            GlanceWidgetSettingsPolicy.MigrateLegacyStyle(data);
        }

        data.Style = Enum.IsDefined(data.Style) ? data.Style : GlanceStyle.PhotoClock;
        data.PhotoClockAlignment = Enum.IsDefined(data.PhotoClockAlignment)
            ? data.PhotoClockAlignment
            : GlancePhotoClockAlignment.Center;
        // Keep the legacy mirrors coherent so an older build reading this
        // document still renders a sensible layout.
        GlanceWidgetSettingsPolicy.SyncLegacyMirrors(data);
        data.Version = Math.Max(data.Version, GlanceWidgetData.CurrentVersion);
        data.LocalImagePaths ??= [];
        data.LocalImagePaths = data.LocalImagePaths
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Select(path => path.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        data.LocalFolderPath = string.IsNullOrWhiteSpace(data.LocalFolderPath)
            ? null
            : data.LocalFolderPath.Trim();
        if (!data.ShowTime)
        {
            data.ShowSeconds = false;
        }
        if (!data.ShowDate)
        {
            data.ShowYear = false;
        }
        double[] supportedRotationIntervals =
        [
            0,
            10d / 60d,
            30d / 60d,
            1,
            2,
            5,
            10,
            30,
            60,
            360,
            1440
        ];
        double normalizedRotationInterval = supportedRotationIntervals.FirstOrDefault(
            interval => Math.Abs(interval - data.RotationIntervalMinutes) < 0.0001,
            double.NaN);
        data.RotationIntervalMinutes = double.IsNaN(normalizedRotationInterval)
            ? 30
            : normalizedRotationInterval;
        data.TimeScale = Math.Clamp(data.TimeScale, 0.75, 1.35);
        data.TimeFontFamily = string.IsNullOrWhiteSpace(data.TimeFontFamily)
            ? null
            : data.TimeFontFamily.Trim();
        data.TimeFormat = Enum.IsDefined(data.TimeFormat)
            ? data.TimeFormat
            : GlanceTimeFormatMode.FollowSystem;
        data.BackgroundSource = Enum.IsDefined(data.BackgroundSource)
            ? data.BackgroundSource
            : GlanceBackgroundSource.Bing;
        data.OnlineImageCategory = Enum.IsDefined(data.OnlineImageCategory)
            ? data.OnlineImageCategory
            : GlanceOnlineImageCategory.Featured;
        data.Transition = Enum.IsDefined(data.Transition) ? data.Transition : GlanceTransitionMode.CrossFade;
        data.TransitionSpeed = Enum.IsDefined(data.TransitionSpeed) ? data.TransitionSpeed : GlanceTransitionSpeed.Standard;
        data.Readability = Enum.IsDefined(data.Readability) ? data.Readability : GlanceReadabilityMode.Soft;
        data.BackgroundImageTransparency = double.IsFinite(data.BackgroundImageTransparency)
            ? Math.Clamp(data.BackgroundImageTransparency, 0.0, 1.0)
            : 0.0;
        data.CalendarMaterialMode = Enum.IsDefined(data.CalendarMaterialMode)
            ? data.CalendarMaterialMode
            : GlanceCalendarMaterialMode.FollowSystem;
        data.CalendarImageMaterialTransparency = double.IsFinite(data.CalendarImageMaterialTransparency)
            ? Math.Clamp(data.CalendarImageMaterialTransparency, 0.0, 1.0)
            : 0.32;
        data.TraditionalCalendarMode = Enum.IsDefined(data.TraditionalCalendarMode)
            ? data.TraditionalCalendarMode
            : GlanceTraditionalCalendarMode.None;
        data.ImageFit = Enum.IsDefined(data.ImageFit) ? data.ImageFit : GlanceImageFitMode.Fill;
        data.ImageFocus = Enum.IsDefined(data.ImageFocus) ? data.ImageFocus : GlanceImageFocus.Center;
        data.TextColorMode = Enum.IsDefined(data.TextColorMode)
            ? data.TextColorMode
            : GlanceTextColorMode.Adaptive;
        return data;
    }

    private static GlanceWidgetData Clone(GlanceWidgetData data)
    {
        string json = JsonSerializer.Serialize(
            data,
            GlancePreferencesJsonContext.Default.Preferences);
        return JsonSerializer.Deserialize(
                   json,
                   GlancePreferencesJsonContext.Default.Preferences) ??
               new GlanceWidgetData();
    }

    internal static string GetSafeWidgetFileName(string widgetId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(widgetId);
        const int MaxFileNameLength = 96;
        string trimmed = widgetId.Trim();
        var builder = new StringBuilder(Math.Min(trimmed.Length, MaxFileNameLength + 8));
        foreach (char ch in trimmed)
        {
            builder.Append((char.IsAsciiLetterOrDigit(ch) || ch is '.' or '_' or '-') ? ch : '_');
        }

        string sanitized = builder.ToString().Trim('.', ' ');
        if (sanitized.Length > MaxFileNameLength)
        {
            sanitized = sanitized[..MaxFileNameLength].Trim('.', ' ');
        }

        if (sanitized.Length == 0 ||
            sanitized is "." or ".." ||
            IsWindowsReservedDeviceFileName(sanitized))
        {
            return "invalid_" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(widgetId)))[..16];
        }

        return sanitized;
    }

    private static bool IsWindowsReservedDeviceFileName(string fileName)
    {
        int dotIndex = fileName.IndexOf('.');
        ReadOnlySpan<char> stem = (dotIndex >= 0 ? fileName.AsSpan(0, dotIndex) : fileName.AsSpan()).Trim();
        if (stem.Equals("CON", StringComparison.OrdinalIgnoreCase) ||
            stem.Equals("PRN", StringComparison.OrdinalIgnoreCase) ||
            stem.Equals("AUX", StringComparison.OrdinalIgnoreCase) ||
            stem.Equals("NUL", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (stem.Length == 4 &&
            (stem.StartsWith("COM", StringComparison.OrdinalIgnoreCase) ||
             stem.StartsWith("LPT", StringComparison.OrdinalIgnoreCase)) &&
            stem[3] is >= '0' and <= '9')
        {
            return true;
        }

        return false;
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception ex)
        {
            App.Log($"[GlanceWidgetStore] Failed to delete '{path}': {ex.Message}");
        }
    }

    private void RaiseChanged()
    {
        foreach (EventHandler handler in Changed?.GetInvocationList().Cast<EventHandler>() ?? [])
        {
            try
            {
                handler(this, EventArgs.Empty);
            }
            catch (Exception ex)
            {
                App.Log($"[GlanceWidgetStore] Observer failed: {ex}");
            }
        }
    }
}
