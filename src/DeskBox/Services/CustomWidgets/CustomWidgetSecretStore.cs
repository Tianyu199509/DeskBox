using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using DeskBox.Platform;

namespace DeskBox.Services;

/// <summary>
/// Per-user, per-widget Windows DPAPI (<c>CryptProtectData</c>) secret vault stored in
/// <c>%LOCALAPPDATA%\DeskBox\data\widget-secrets.json</c>.
/// Secrets are strictly isolated from <c>manifest.json</c>, <c>store.json</c>, and <c>.dbxwidget</c>
/// package exports so sharing a widget never leaks personal API tokens.
/// </summary>
public sealed class CustomWidgetSecretStore
{
    private static readonly Lazy<CustomWidgetSecretStore> SharedInstance =
        new(() => new CustomWidgetSecretStore());

    private readonly object _sync = new();
    private readonly string _filePath;
    private Dictionary<string, Dictionary<string, string>>? _cache;
    private Dictionary<string, Dictionary<string, string>>? _cipherCache;
    private long _lastLoadedWriteUtcTicks = -1;
    private long _lastLoadedLength = -1;
    private bool _transientLoadFailed;

    public CustomWidgetSecretStore(string? rootDataDirectory = null)
    {
        string baseDir = string.IsNullOrWhiteSpace(rootDataDirectory)
            ? DeskBoxDataPathService.Current.DataDirectory
            : rootDataDirectory;
        Directory.CreateDirectory(baseDir);
        _filePath = Path.Combine(baseDir, "widget-secrets.json");
    }

    public static CustomWidgetSecretStore Shared => SharedInstance.Value;

    public string FilePath => _filePath;

    public IReadOnlyDictionary<string, string> GetSecretsForWidget(string? widgetId)
    {
        if (string.IsNullOrWhiteSpace(widgetId))
        {
            return new Dictionary<string, string>(StringComparer.Ordinal);
        }

        lock (_sync)
        {
            EnsureLoadedNoLock();
            if (_cache!.TryGetValue(widgetId.Trim(), out Dictionary<string, string>? map))
            {
                return new Dictionary<string, string>(map, StringComparer.Ordinal);
            }

            return new Dictionary<string, string>(StringComparer.Ordinal);
        }
    }

    public string GetSecret(string? widgetId, string? key)
    {
        if (string.IsNullOrWhiteSpace(widgetId) || string.IsNullOrWhiteSpace(key))
        {
            return string.Empty;
        }

        lock (_sync)
        {
            EnsureLoadedNoLock();
            if (_cache!.TryGetValue(widgetId.Trim(), out Dictionary<string, string>? map) &&
                map.TryGetValue(key.Trim(), out string? val))
            {
                return val;
            }

            return string.Empty;
        }
    }

    public void SetSecret(string widgetId, string key, string? plaintext)
    {
        if (string.IsNullOrWhiteSpace(widgetId) || string.IsNullOrWhiteSpace(key))
        {
            return;
        }

        string normWidget = widgetId.Trim();
        string normKey = key.Trim();
        string normVal = plaintext?.Trim() ?? string.Empty;

        lock (_sync)
        {
            EnsureLoadedNoLock();
            if (string.IsNullOrEmpty(normVal))
            {
                bool removed = false;
                if (_cache!.TryGetValue(normWidget, out Dictionary<string, string>? existing))
                {
                    removed |= existing.Remove(normKey);
                    if (existing.Count == 0)
                    {
                        _cache.Remove(normWidget);
                    }
                }

                if (_cipherCache!.TryGetValue(normWidget, out Dictionary<string, string>? existingCipher))
                {
                    removed |= existingCipher.Remove(normKey);
                    if (existingCipher.Count == 0)
                    {
                        _cipherCache.Remove(normWidget);
                    }
                }

                if (removed)
                {
                    SaveNoLock();
                }

                return;
            }

            string cipher;
            try
            {
                cipher = DpapiSecretProtector.ProtectUtf8ToBase64(normVal);
            }
            catch
            {
                return;
            }

            if (string.IsNullOrWhiteSpace(cipher))
            {
                return;
            }

            if (!_cache!.TryGetValue(normWidget, out Dictionary<string, string>? map))
            {
                map = new Dictionary<string, string>(StringComparer.Ordinal);
                _cache[normWidget] = map;
            }

            if (!_cipherCache!.TryGetValue(normWidget, out Dictionary<string, string>? cipherMap))
            {
                cipherMap = new Dictionary<string, string>(StringComparer.Ordinal);
                _cipherCache[normWidget] = cipherMap;
            }

            map[normKey] = normVal;
            cipherMap[normKey] = cipher;
            SaveNoLock();
        }
    }

    public void DeleteWidgetSecrets(string? widgetId) =>
        RemoveAllForWidget(widgetId);

    public void RemoveAllForWidget(string? widgetId)
    {
        if (string.IsNullOrWhiteSpace(widgetId))
        {
            return;
        }

        string normWidget = widgetId.Trim();
        lock (_sync)
        {
            EnsureLoadedNoLock();
            bool removedPlain = _cache!.Remove(normWidget);
            bool removedCipher = _cipherCache!.Remove(normWidget);
            if (removedPlain || removedCipher)
            {
                SaveNoLock();
            }
        }
    }

    public void InvalidateCache()
    {
        lock (_sync)
        {
            _cache = null;
            _cipherCache = null;
            _lastLoadedWriteUtcTicks = -1;
            _lastLoadedLength = -1;
        }
    }

    public static string MaskSecret(string? raw) =>
        CustomWidgetAiCredentialStore.MaskApiKey(raw);

    private void EnsureLoadedNoLock()
    {
        long currentTicks = 0;
        long currentLength = 0;
        if (File.Exists(_filePath))
        {
            var info = new FileInfo(_filePath);
            currentTicks = info.LastWriteTimeUtc.Ticks;
            currentLength = info.Length;
        }

        if (_cache is not null &&
            _cipherCache is not null &&
            !_transientLoadFailed &&
            _lastLoadedWriteUtcTicks == currentTicks &&
            _lastLoadedLength == currentLength)
        {
            return;
        }

        if (currentTicks == 0)
        {
            _transientLoadFailed = false;
            _lastLoadedWriteUtcTicks = 0;
            _lastLoadedLength = 0;
            _cache = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
            _cipherCache = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
            return;
        }

        string? raw = null;
        for (int attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                using var fs = new FileStream(
                    _filePath,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete);
                using var sr = new StreamReader(fs, Encoding.UTF8);
                raw = sr.ReadToEnd();
                break;
            }
            catch (FileNotFoundException)
            {
                raw = string.Empty;
                break;
            }
            catch (DirectoryNotFoundException)
            {
                raw = string.Empty;
                break;
            }
            catch (IOException) when (attempt < 2)
            {
                Thread.Sleep(12);
            }
            catch (IOException)
            {
                _transientLoadFailed = true;
                _cache ??= new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
                _cipherCache ??= new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
                return;
            }
        }

        _transientLoadFailed = false;
        _lastLoadedWriteUtcTicks = currentTicks;
        _lastLoadedLength = currentLength;
        var nextCache = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
        var nextCipherCache = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);

        try
        {
            using JsonDocument doc = JsonDocument.Parse(raw ?? string.Empty);
            if (!doc.RootElement.TryGetProperty("widgets", out JsonElement widgetsObj) ||
                widgetsObj.ValueKind != JsonValueKind.Object)
            {
                _cache = nextCache;
                _cipherCache = nextCipherCache;
                return;
            }

            foreach (JsonProperty widgetProp in widgetsObj.EnumerateObject())
            {
                if (widgetProp.Value.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                var secretMap = new Dictionary<string, string>(StringComparer.Ordinal);
                var cipherMap = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (JsonProperty keyProp in widgetProp.Value.EnumerateObject())
                {
                    if (keyProp.Value.ValueKind != JsonValueKind.String)
                    {
                        continue;
                    }

                    string cipher = keyProp.Value.GetString() ?? string.Empty;
                    if (string.IsNullOrWhiteSpace(cipher))
                    {
                        continue;
                    }

                    string plain = DpapiSecretProtector.UnprotectBase64ToUtf8(cipher);
                    if (!string.IsNullOrEmpty(plain))
                    {
                        cipherMap[keyProp.Name] = cipher;
                        secretMap[keyProp.Name] = plain;
                    }
                }

                if (cipherMap.Count > 0)
                {
                    nextCipherCache[widgetProp.Name] = cipherMap;
                }

                if (secretMap.Count > 0)
                {
                    nextCache[widgetProp.Name] = secretMap;
                }
            }
        }
        catch
        {
            // Corrupted file falls back cleanly to empty vault. The next SetSecret/Remove
            // then overwrites the file from that empty cache, so keep a copy of the damaged
            // file: every other widget's ciphertext would otherwise be lost for good.
            TryPreserveCorruptedVaultFileNoLock();
        }

        _cache = nextCache;
        _cipherCache = nextCipherCache;
    }

    private void TryPreserveCorruptedVaultFileNoLock()
    {
        try
        {
            var info = new FileInfo(_filePath);
            if (!info.Exists || info.Length == 0)
            {
                return;
            }

            string backupPath = _filePath + ".corrupt.bak";
            if (!File.Exists(backupPath) || new FileInfo(backupPath).Length != info.Length)
            {
                CustomWidgetStorageFileOps.CopyFileOverwrite(_filePath, backupPath);
            }
        }
        catch
        {
            // Best effort only: preserving the damaged file must never block the fallback.
        }
    }

    private void SaveNoLock()
    {
        if (_transientLoadFailed)
        {
            return;
        }

        using var ms = new MemoryStream();
        using (var writer = new Utf8JsonWriter(
                   ms,
                   new JsonWriterOptions
                   {
                       Indented = true,
                       Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
                   }))
        {
            writer.WriteStartObject();
            writer.WriteNumber("version", 1);
            writer.WriteStartObject("widgets");
            if (_cipherCache is not null)
            {
                foreach ((string widgetId, Dictionary<string, string> ciphers) in _cipherCache)
                {
                    var validEntries = new List<(string Key, string Cipher)>(ciphers.Count);
                    foreach ((string k, string existingCipher) in ciphers)
                    {
                        string cipherToWrite = existingCipher;
                        if (_cache is not null &&
                            _cache.TryGetValue(widgetId, out Dictionary<string, string>? plainMap) &&
                            plainMap.TryGetValue(k, out string? plain) &&
                            !string.IsNullOrEmpty(plain))
                        {
                            try
                            {
                                string freshCipher = DpapiSecretProtector.ProtectUtf8ToBase64(plain);
                                if (!string.IsNullOrWhiteSpace(freshCipher))
                                {
                                    cipherToWrite = freshCipher;
                                }
                            }
                            catch
                            {
                                // Keep existing verified ciphertext on transient DPAPI failure.
                            }
                        }

                        if (!string.IsNullOrWhiteSpace(cipherToWrite))
                        {
                            validEntries.Add((k, cipherToWrite));
                        }
                    }

                    if (validEntries.Count == 0)
                    {
                        continue;
                    }

                    writer.WriteStartObject(widgetId);
                    foreach ((string k, string cipher) in validEntries)
                    {
                        writer.WriteString(k, cipher);
                    }

                    writer.WriteEndObject();
                }
            }

            writer.WriteEndObject();
            writer.WriteEndObject();
        }

        string tempPath = $"{_filePath}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllBytes(tempPath, ms.ToArray());
            CustomWidgetStorageFileOps.ReplaceJsonFileAtomically(tempPath, _filePath);
        }
        finally
        {
            CustomWidgetStorageFileOps.DeleteFileIfExists(tempPath);
        }

        if (File.Exists(_filePath))
        {
            var info = new FileInfo(_filePath);
            _lastLoadedWriteUtcTicks = info.LastWriteTimeUtc.Ticks;
            _lastLoadedLength = info.Length;
        }
        else
        {
            _lastLoadedWriteUtcTicks = 0;
            _lastLoadedLength = 0;
        }
    }
}
