using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DeskBox.Models;
using DeskBox.Platform;

namespace DeskBox.Services;

// Old builds rewrite search-history.json, dropping fields they do not know.
// Keep explicit pins separate. A fingerprint can only identify a live hit,
// never supply a path, arguments, or an activation command.
internal sealed class SearchResultPins
{
    private const int MaxStoreBytes = 1024 * 1024;
    private static readonly object WriteGate = new();
    private readonly string _path;
    private volatile HashSet<string> _keys;

    internal SearchResultPins(string path)
    {
        _path = path;
        _keys = Read() ?? [];
    }

    internal event Action? Changed;
    internal bool HasPins => _keys.Count > 0;

    internal static bool CanPin(SearchResultItem item) =>
        !item.IsFallback && item.Kind switch
        {
            SearchResultKind.File or SearchResultKind.Folder =>
                Path.IsPathFullyQualified(item.DetailPath ?? string.Empty) && !string.IsNullOrWhiteSpace(item.LaunchTarget),
            SearchResultKind.PackagedApp => !string.IsNullOrWhiteSpace(item.LaunchTarget),
            _ => false
        };

    internal static string Fingerprint(string identity) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity.ToUpperInvariant())));

    internal bool IsPinned(SearchResultItem item) => HasPins && CanPin(item) &&
        _keys.Contains(Fingerprint(SearchResultRanker.GetIdentityKey(item)));

    internal async Task<bool> SetAsync(SearchResultItem item, bool pinned)
    {
        if (!CanPin(item)) return false;
        string key = Fingerprint(SearchResultRanker.GetIdentityKey(item));
        if (!await Task.Run(() => Save(key, pinned))) return false;
        Changed?.Invoke();
        return true;
    }

    private HashSet<string>? Read()
    {
        try
        {
            using var file = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (file.Length > MaxStoreBytes) return null;
            var keys = JsonSerializer.Deserialize(file, SearchHistoryService.PinFingerprints);
            if (keys is null || keys.Any(k => k is not { Length: 64 } || !k.All(char.IsAsciiHexDigit))) return null;
            return new(keys, StringComparer.OrdinalIgnoreCase);
        }
        catch (FileNotFoundException) { return []; }
        catch (DirectoryNotFoundException) { return []; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            App.Log($"[SearchPins] Failed to read pins ({ex.GetType().Name}).");
            return null;
        }
    }

    private bool Save(string key, bool pinned)
    {
        lock (WriteGate)
        {
            var keys = Read();
            if (keys is null) return false; // unreadable/unknown store: preserve it
            string temp = $"{_path}.{Guid.NewGuid():N}.tmp";
            try
            {
                if (pinned ? keys.Add(key) : keys.Remove(key))
                {
                    if (Path.GetDirectoryName(_path) is { Length: > 0 } directory)
                        Directory.CreateDirectory(directory);
                    using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    {
                        JsonSerializer.Serialize(file, keys.ToArray(), SearchHistoryService.PinFingerprints);
                        if (file.Length > MaxStoreBytes) return false;
                    }
                    SearchHistoryFileOps.ReplaceStoreFileAtomically(temp, _path);
                }
                _keys = keys;
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                App.Log($"[SearchPins] Failed to persist pins ({ex.GetType().Name}).");
                return false;
            }
            finally { SearchHistoryFileOps.TryDeleteTempFile(temp); }
        }
    }
}
