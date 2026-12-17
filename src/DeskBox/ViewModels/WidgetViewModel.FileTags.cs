using DeskBox.Models;
using DeskBox.Services;

namespace DeskBox.ViewModels;

public sealed partial class WidgetViewModel
{
    private sealed record TagEdit(string? Expected, string? Replacement);
    private string? _tagJson;
    private FileTagCatalog? _tags;
    private long _tagVersion;
    private bool _tagScanRunning;

    internal sealed record TagTargets(string Folder, (WidgetItem Item, string Path, string Key)[] Files);
    private string? TagJson => Config.Metadata.GetValueOrDefault(FileTagCatalog.MetadataKey);
    internal FileTagCatalog Tags
    {
        get
        {
            string? raw = TagJson;
            if (_tags is null || _tagJson != raw)
            {
                _tagJson = raw;
                _tags = FileTagCatalog.Decode(raw) ?? new();
            }
            return _tags;
        }
    }

    internal bool IndexingTags => _tagScanRunning && GroupBy == FileGrouping.Tags;
    internal bool HasFilterResults => _filteredItems is not { Length: 0 };

    // Never enumerate the filesystem in a size, measure or collection callback.
    // One worker per widget, only while the user has actually chosen tag filtering.
    private void EnsureTagIndex(FileTagCatalog catalog)
    {
        if (_isDisposed || _tagScanRunning || !catalog.Tags.Any(t => t.Members.Count > 0) ||
            !Items.Any(item => item.TagIdentity is null)) return;
        _tagScanRunning = true;
        _ = ResolveTagIdentitiesAsync();
    }

    private async Task ResolveTagIdentitiesAsync()
    {
        try
        {
            await Task.Yield();
            while (!_isDisposed && GroupBy == FileGrouping.Tags)
            {
                long version = _tagVersion;
                var unindexed = Items.Where(i => i.TagIdentity is null)
                    .Select(item => (Item: item, Path: item.Path)).ToArray();
                if (unindexed.Length == 0) break;
                var identities = await Task.Run(() =>
                {
                    var ids = new string[unindexed.Length];
                    for (int i = 0; i < unindexed.Length; i++)
                    {
                        if (_isDisposed || version != Interlocked.Read(ref _tagVersion)) break;
                        ids[i] = FileTagCatalog.Identify(unindexed[i].Path) ?? "";
                    }
                    return ids;
                });
                if (_isDisposed) return;
                if (version != _tagVersion) continue;
                for (int i = 0; i < unindexed.Length; i++)
                {
                    var (item, path) = unindexed[i];
                    if (item.Path == path) item.TagIdentity ??= identities[i];
                }
            }
            if (!_isDisposed && GroupBy == FileGrouping.Tags) RefreshFilterResults();
        }
        catch (Exception ex) { App.Log($"[FileTags] Identity lookup failed: {ex.GetType().Name}"); }
        finally { _tagScanRunning = false; }
        if (!_isDisposed && GroupBy == FileGrouping.Tags) OnPropertyChanged(nameof(Sections));
    }

    private bool TargetsPresent(IEnumerable<WidgetItem> selected)
    {
        var current = (IsFiltered ? DisplayedItems : Items).ToHashSet();
        return selected.All(item => item is not WidgetStackItem && current.Contains(item));
    }

    // A command can outlive the selection that opened it. Resolve the visible
    // set again, then verify the physical keys used to produce a tag result.
    internal async Task<bool> CanUseFilterTargetsAsync(IReadOnlyList<WidgetItem> targets)
    {
        if (!IsFiltered) return true;
        string scope = SectionScope;
        string? key = ActiveFilter;
        var current = Items.ToHashSet();
        if (targets.Any(item => !current.Contains(item)) || !TargetsPresent(targets)) return false;
        if (GroupBy != FileGrouping.Tags || !Tags.Tags.Any(t => t.Members.Count > 0)) return true;
        var snapshot = targets.Select(item => (Item: item, Path: item.Path, Identity: item.TagIdentity)).ToArray();
        bool match = await Task.Run(() => snapshot.All(item => !string.IsNullOrEmpty(item.Identity) &&
            item.Identity == FileTagCatalog.Identify(item.Path)));
        return match && !_isDisposed && SectionScope == scope && key == ActiveFilter &&
            snapshot.All(x => x.Item.Path == x.Path && x.Item.TagIdentity == x.Identity) && TargetsPresent(targets);
    }

    private Func<string, bool>? TagDeleteGuard(IReadOnlyList<WidgetItem> selection)
    {
        if (!IsFiltered || GroupBy != FileGrouping.Tags || !Tags.Tags.Any(t => t.Members.Count > 0)) return null;
        var keys = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in selection) keys[Path.GetFullPath(item.Path)] = item.TagIdentity;
        return path => keys.TryGetValue(path, out var key) && !string.IsNullOrEmpty(key) &&
            FileTagCatalog.Identify(path) == key;
    }

    internal async Task<TagTargets?> CaptureTagTargetsAsync(IReadOnlyList<WidgetItem> selection)
    {
        if (selection.Count == 0 || _isDisposed || _historyRunning || CurrentFolderPath is not { } folder)
            return null;
        var paths = selection.Select(item => (Item: item, Path: item.Path)).ToArray();
        if (!TargetsPresent(selection) || !await CanUseFilterTargetsAsync(selection)) return null;
        var files = await Task.Run(() => paths.Select(pair =>
            (pair.Item, pair.Path, Key: FileTagCatalog.Identify(pair.Path) ?? "")).ToArray());
        if (_isDisposed || !SameScope(folder, CurrentFolderPath) ||
            files.Any(p => p.Key.Length == 0 || p.Item.Path != p.Path) || !TargetsPresent(selection)) return null;
        foreach (var file in files) file.Item.TagIdentity = file.Key;
        return new TagTargets(folder, files.Select(file =>
            (file.Item, file.Path, FileTagCatalog.Resolve(Config, file.Key)!)).ToArray());
    }

    internal async Task<bool> AssignTagsAsync(TagTargets targets, IReadOnlyDictionary<string, bool> changes,
        string? newName = null, int color = 0, Func<bool>? stillActive = null, bool pinned = true)
    {
        if (_historyRunning || _isDisposed || !SameScope(targets.Folder, CurrentFolderPath)) return false;
        var expected = TagJson;
        var keys = await Task.Run(() => targets.Files.Select(p => FileTagCatalog.Identify(p.Path)).ToArray());
        bool same = targets.Files.Select((file, i) => FileTagCatalog.Resolve(Config, keys[i]) == file.Key).All(x => x);
        if (!same || _isDisposed || !SameScope(targets.Folder, CurrentFolderPath) ||
            targets.Files.Any(p => p.Item.Path != p.Path) || !TargetsPresent(targets.Files.Select(p => p.Item)) ||
            TagJson != expected || stillActive?.Invoke() == false) return false;

        return EditTags(book =>
        {
            if (newName is not null && !book.Save(null, newName, color, pinned)) return false;
            foreach (var (id, apply) in changes)
            {
                if (book.Find(id) is not { } tag) return false;
                foreach (var file in targets.Files)
                    if (apply) tag.Members.Add(file.Key);
                    else tag.Members.Remove(file.Key);
            }
            if (newName is not null) book.Tags[^1].Members.UnionWith(targets.Files.Select(p => p.Key));
            return true;
        });
    }

    internal bool EditTags(Func<FileTagCatalog, bool> change)
    {
        if (_historyRunning || _isDisposed || CurrentFolderPath is not { } folder) return false;
        string? previous = TagJson;
        var book = FileTagCatalog.Decode(previous);
        if (book is null || !change(book)) return false;
        var next = book.Encode();
        if (previous == next) return true;

        // A tag operation has its own history entry and no file paths to replay.
        ClearFolderRedo(folder);
        PushEdit(_fileUndo, new Edit(Token(FolderEditKind.Tags, folder), [], Tags: new TagEdit(next, previous)));
        StoreTags(next);
        return true;
    }

    private void StoreTags(string? value)
    {
        FileTagCatalog.Store(Config, value);
        _settingsService.UpdateWidget(Config, notifySubscribers: false);
        if (GroupBy == FileGrouping.Tags) RefreshFilterResults();
        OnPropertyChanged(nameof(Tags));
    }

    private bool ReplayTags(Edit edit, TagEdit tags, List<Edit> stack, List<Edit> opposite)
    {
        if (TagJson != tags.Expected) return false;
        stack.Remove(edit);
        PushEdit(opposite, new Edit(Token(FolderEditKind.Tags, edit.Token.Directory), [],
            Tags: new TagEdit(tags.Replacement, tags.Expected)));
        StoreTags(tags.Replacement);
        return true;
    }
}
