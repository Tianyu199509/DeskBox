using DeskBox.Models;
using Microsoft.UI.Xaml.Media.Imaging;

namespace DeskBox.Helpers;

/// <summary>
/// One view of the last accepted artwork, separate from the authoritative
/// resource/version cache. Entries never pin an evicted WinUI surface.
/// </summary>
internal sealed class WidgetIconService
{
    internal static readonly WidgetIconService Shared = new();
    private readonly record struct Recent(
        FileThumbnailStamp Stamp, DateTime Modified, DateTime Created, int Profile, WeakReference<BitmapImage> Image);
    private readonly Dictionary<string, Recent> _recent = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Task<BitmapImage?>> _types = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _gate = new();

    public void Remember(WidgetItem item, int profile)
    {
        if (item.Icon is not { } icon || item.IsSharedTypeIcon || item.IsProvisionalIcon ||
            (!item.IsFolder && !IconHelper.RequiresInstanceIcon(item.Path))) return;
        lock (_gate)
        {
            if (_recent.Count >= 512 && !_recent.ContainsKey(item.Path))
                _recent.Remove(_recent.Keys.First());
            _recent[item.Path] = new(item.CaptureThumbnailStamp(), item.LastModified,
                item.CreatedAt, profile, new(icon));
        }
    }

    public BitmapImage? Find(WidgetItem item, int profile)
    {
        lock (_gate)
        {
            return _recent.TryGetValue(item.Path, out var hint) &&
                hint.Profile == profile && hint.Stamp == item.CaptureThumbnailStamp() &&
                hint.Modified == item.LastModified && hint.Created == item.CreatedAt &&
                hint.Image.TryGetTarget(out var image) ? image : null;
        }
    }

    public void Invalidate(string path)
    {
        lock (_gate) _recent.Remove(path);
    }

    public void Trim()
    {
        lock (_gate) { _recent.Clear(); _types.Clear(); }
    }

    internal const string FolderKey = "<folder>";
    internal const string ApplicationKey = "<application>";
    internal const string DocumentKey = "<document>";

    internal static string PreviewKey(WidgetItem item)
    {
        if (item.IsFolder) return FolderKey;
        if (item.IsShortcut) return DocumentKey;
        if (item.Path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) return ApplicationKey;
        return TypeKey(item) ?? DocumentKey;
    }

    internal void DiscardFailedPreview(WidgetItem item, BitmapImage failed)
    {
        string key = PreviewKey(item);
        lock (_gate)
        {
            if (_types.TryGetValue(key, out var task) && task.IsCompletedSuccessfully &&
                ReferenceEquals(task.Result, failed)) _types.Remove(key);
        }
    }

    // These are never promoted to final artwork or put into the thumbnail
    // cache. In particular, a shortcut cannot share another app's picture.
    public static string? TypeKey(WidgetItem item)
    {
        if (item.IsFolder) return FolderKey;
        if (IconHelper.RequiresInstanceIcon(item.Path)) return null;
        var extension = Path.GetExtension(item.Path);
        return extension.Length is > 0 and <= 32 ? extension : null;
    }

    public void PrimeTypes(IReadOnlyList<WidgetItem> snapshot)
    {
        foreach (var key in snapshot.Take(32).Select(PreviewKey)
                     .Distinct(StringComparer.OrdinalIgnoreCase).Take(8))
            _ = GetTypeAsync(key);
    }

    public Task<BitmapImage?> GetTypeAsync(string key)
    {
        lock (_gate)
        {
            if (_types.TryGetValue(key, out var image) &&
                (!image.IsCompleted || image.IsCompletedSuccessfully && image.Result is not null))
                return image;
            if (_types.Count >= 48)
            {
                string? victim = _types.FirstOrDefault(pair => pair.Value.IsCompleted).Key;
                if (victim is null) return Task.FromResult<BitmapImage?>(null);
                _types.Remove(victim);
            }
            return _types[key] = Task.Run(() => IconHelper.CreateTypePreviewAsync(key));
        }
    }
}
