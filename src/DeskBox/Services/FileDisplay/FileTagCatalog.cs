using System.Text.Json;
using System.Text.Json.Serialization;
using DeskBox.Models;

namespace DeskBox.Services;

// Tag records belong to the widget. Filenames, file contents and NTFS streams
// are never changed by a tag edit. An unverified path is not a tag identity.
internal sealed class FileTag
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "";
    public int Color { get; set; }
    public bool Pinned { get; set; } = true;
    public HashSet<string> Members { get; set; } = new(StringComparer.Ordinal);
}

[JsonSerializable(typeof(FileTagCatalog))]
internal sealed partial class FileTagJson : JsonSerializerContext { }

internal sealed class FileTagCatalog
{
    internal const string MetadataKey = "FileTags.v1";
    internal const string Untagged = "@untagged";
    internal const int ColorCount = 6;
    public List<FileTag> Tags { get; set; } = [];

    internal static string? KeyOf(FileService.FileTransferSourceIdentity? identity)
    {
        if (identity is not { VolumeSerialNumber: not 0, FileId: { } id, CreationTimeUtc: { } created } file ||
            (id.High == 0 && id.Low == 0) || created.Ticks <= 0) return null;
        return $"{file.VolumeSerialNumber:X16}{id.High:X16}{id.Low:X16}{created.Ticks:X16}";
    }

    internal static string? Identify(string path) => KeyOf(FileService.TryCaptureSourceIdentity(path));

    // Store the logical identity separately. Existing tag edits can then be
    // undone after a move changes the physical file ID on a different volume.
    private const string AliasPrefix = "FileTagObject.";
    internal static string? Resolve(WidgetConfig config, string? key) =>
        string.IsNullOrEmpty(key) ? key : config.Metadata.GetValueOrDefault(AliasPrefix + key, key);

    internal static bool CarryMoves(IEnumerable<WidgetConfig> widgets,
        IReadOnlyList<FileService.FileTransferResult> completed)
    {
        if (!completed.Any(x => x.MovedIdentities is { Count: > 0 })) return false;
        bool changed = false;
        foreach (var widget in widgets)
        {
            var raw = widget.Metadata?.GetValueOrDefault(MetadataKey);
            if (raw is null || Decode(raw) is not { } book) continue;
            var tagged = book.Tags.SelectMany(t => t.Members).ToHashSet(StringComparer.Ordinal);
            if (tagged.Count == 0) continue;
            foreach (var result in completed)
            {
                if (result.HadOverwrite || result.MovedIdentities is null) continue;
                foreach (var (source, destination) in result.MovedIdentities)
                {
                    if (KeyOf(source) is not { } from || KeyOf(destination) is not { } to || from == to ||
                        Resolve(widget, from) is not { } logical || !tagged.Contains(logical)) continue;
                    widget.Metadata!.Remove(AliasPrefix + from);
                    if (logical != to) widget.Metadata[AliasPrefix + to] = logical;
                    changed = true;
                }
            }
        }
        return changed;
    }

    internal static FileTagCatalog? Decode(string? value)
    {
        if (value is null) return new();
        try
        {
            var catalog = JsonSerializer.Deserialize(value, FileTagJson.Default.FileTagCatalog);
            if (catalog?.Tags is null) return null;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var tag in catalog.Tags)
            {
                if (tag is null || !Guid.TryParseExact(tag.Id, "N", out _) || !seen.Add(tag.Id) ||
                    string.IsNullOrWhiteSpace(tag.Name) || tag.Color is < 0 or >= ColorCount ||
                    tag.Members is null || tag.Members.Any(key => key is not { Length: 64 } || !key.All(Uri.IsHexDigit)))
                    return null;
            }
            return catalog;
        }
        catch (JsonException) { return null; }
    }

    internal string? Encode() => Tags.Count == 0 ? null :
        JsonSerializer.Serialize(this, FileTagJson.Default.FileTagCatalog);

    internal static void Store(WidgetConfig config, string? value)
    {
        if (value is null) config.Metadata.Remove(MetadataKey);
        else config.Metadata[MetadataKey] = value;
    }

    internal FileTag? Find(string id) => Tags.FirstOrDefault(t => t.Id == id);

    internal bool Save(string? id, string name, int color, bool pinned)
    {
        name = name.Trim();
        if (name.Length is 0 or > 32 || name.Any(char.IsControl) || color is < 0 or >= ColorCount ||
            Tags.Any(t => t.Id != id && string.Equals(t.Name, name, StringComparison.OrdinalIgnoreCase)))
            return false;
        var tag = id is null ? new FileTag() : Find(id);
        if (tag is null) return false;
        tag.Name = name;
        tag.Color = color;
        tag.Pinned = pinned;
        if (id is null) Tags.Add(tag);
        return true;
    }

    internal bool Reorder(string id, int offset)
    {
        int i = Tags.FindIndex(t => t.Id == id);
        int next = i + offset;
        if (i < 0 || (uint)next >= (uint)Tags.Count) return false;
        (Tags[i], Tags[next]) = (Tags[next], Tags[i]);
        return true;
    }

    internal IReadOnlyList<FileSectionData> Classify(IEnumerable<WidgetItem> items,
        Func<WidgetItem, string?> identify, string untagged)
    {
        var buckets = Tags.ToDictionary(t => t.Id, _ => new List<WidgetItem>());
        var other = new List<WidgetItem>();
        bool anyTagged = Tags.Any(t => t.Members.Count > 0);
        foreach (var item in items)
        {
            if (!anyTagged) { other.Add(item); continue; }
            if (identify(item) is not { Length: > 0 } key) continue;
            bool matched = false;
            foreach (var tag in Tags)
            {
                if (!tag.Members.Contains(key)) continue;
                buckets[tag.Id].Add(item);
                matched = true;
            }
            if (!matched) other.Add(item);
        }

        var result = Tags.Select(t => new FileSectionData(t.Id, t.Name, [.. buckets[t.Id]], t.Color, t.Pinned)).ToList();
        result.Add(new FileSectionData(Untagged, untagged, [.. other], Pinned: false));
        return result;
    }
}
