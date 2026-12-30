using System.Text.Json;
using System.Text.Json.Nodes;
using DeskBox.Models;
using DeskBox.Platform;

namespace DeskBox.Services;

// Both v1.6.5 and early v1.6.6 writers replace the entire v4 document.
// Keep only identities that survive that rewrite, never titles, note bodies,
// attachment paths, write-back permissions or external provider keys.
internal sealed record TodoNoteOrigins(int Version, string WidgetId, TodoNoteOrigin[] Items)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? PendingWidgetId { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? PendingDirectoryId { get; init; }
}
internal sealed record TodoNoteOrigin(string ItemId, DateTimeOffset CreatedAt, string NoteId);

public sealed partial class TodoWidgetStore
{
    internal const string NoteOriginsFileName = "todo-note-origins.json";
    internal string NoteOriginsPath => Path.Combine(Path.GetDirectoryName(_storePath)!, NoteOriginsFileName);
    private const int MaxNoteOriginsBytes = 8 * 1024 * 1024;

    // A scoped archive carries only todo.json, and its widget ID may be
    // remapped on restore. Materialize verified links in the private copy
    // without normalizing, backing up or otherwise touching the live list.
    internal static async Task CompleteScopedCopyAsync(string source, string staged, CancellationToken token)
    {
        string directory = Path.GetDirectoryName(source)!;
        string index = Path.Combine(directory, NoteOriginsFileName);
        if (!File.Exists(index)) return;
        var gate = GateFor(source);
        await gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            string json = await File.ReadAllTextAsync(staged, token).ConfigureAwait(false);
            if (InspectStoredItems(json, true) is not { IsV4: true, HasOrigins: false }) return;
            if (ReadStamp(source) is not { } primary ||
                json != await File.ReadAllTextAsync(source, token).ConfigureAwait(false))
                throw new IOException("Task list changed during export.");
            string widgetId = Path.GetFileName(directory);
            if (SanitizeWidgetId(widgetId) != widgetId) return;
            var store = new TodoWidgetStore(Path.GetDirectoryName(directory)!, widgetId);
            var doc = JsonNode.Parse(json)!.AsObject();
            var data = doc.Deserialize(TodoJsonContext.Default.StoreData);
            if (data?.Items is not { Count: > 0 } rows || doc["items"] is not JsonArray nodes) return;
            if (!await store.ReconcileNoteOriginsAsync(data, rows, false, primary, ReadStamp(index)).ConfigureAwait(false))
                throw new IOException("Task origins changed during export.");
            bool changed = false;
            for (int i = 0; i < rows.Count; i++)
            {
                if (rows[i]?.ConvertedFromNoteId is not { } noteId) continue;
                nodes[i]!["convertedFromNoteId"] = noteId;
                changed = true;
            }
            if (changed) await File.WriteAllTextAsync(staged, doc.ToJsonString(), token).ConfigureAwait(false);
        }
        finally { gate.Release(); }
    }

    // Only editor initialization and a successful primary save may maintain
    // the index. A reader (search, export, diagnostics) can use it in memory.
    // A save always supplies null originalRows and never imports stale metadata.
    private async Task<bool> ReconcileNoteOriginsAsync(
        TodoWidgetData data,
        List<TodoItem>? originalRows,
        bool maintainIndex,
        FileStamp primary,
        FileStamp? origins)
    {
        if (!maintainIndex && originalRows is null) return true;
        // A valid legacy list can have its only copy of a conversion ID in
        // this file. A sharing violation is temporary, unlike malformed JSON.
        bool needOrigins = originalRows?.Any(row => row is not null && CanTrackOrigin(row)) == true;
        try
        {
            TodoNoteOrigins? existing = null;
            if (origins.HasValue)
            {
                if (origins.Value.Length > MaxNoteOriginsBytes ||
                    (File.GetAttributes(NoteOriginsPath) & FileAttributes.ReparsePoint) != 0) return true;
                await using (var stream = File.OpenRead(NoteOriginsPath))
                {
                    if (stream.Length > MaxNoteOriginsBytes) return true;
                    try
                    {
                        using var document = await JsonDocument.ParseAsync(stream).ConfigureAwait(false);
                        var root = document.RootElement;
                        // A future writer may also change the shape of Items.
                        // Guard the header before attempting typed deserialization.
                        if (root.ValueKind == JsonValueKind.Object && root.EnumerateObject().Any(p =>
                            (p.Name.Equals("version", StringComparison.OrdinalIgnoreCase) ||
                             p.Name.Equals("schemaVersion", StringComparison.OrdinalIgnoreCase)) &&
                            p.Value.ValueKind == JsonValueKind.Number && p.Value.TryGetInt64(out long version) &&
                            version > 1)) return true;
                        existing = JsonSerializer.Deserialize(root, TodoJsonContext.Default.NoteOrigins);
                    }
                    catch (JsonException)
                    {
                        // An authoritative current document can rebuild a bad
                        // companion. Never fall back to an older set of origins.
                    }
                }

                if (origins != ReadStamp(NoteOriginsPath))
                {
                    _requiresReload = needOrigins;
                    return false;
                }
                if (existing is { Version: 1, Items.Length: > 0 } &&
                    (existing.WidgetId == _widgetId ||
                     (existing.PendingWidgetId == _widgetId &&
                      existing.PendingDirectoryId == AdoptionDirectoryId(Path.GetDirectoryName(_storePath)!))) &&
                    originalRows is not null)
                {
                    RestoreNoteOrigins(originalRows, existing.Items);
                }
                needOrigins = false;
            }

            if (!maintainIndex) return true;

            List<TodoNoteOrigin>? live = null;
            foreach (TodoItem row in data.Items)
            {
                if (CanTrackOrigin(row) && !string.IsNullOrWhiteSpace(row.ConvertedFromNoteId))
                    (live ??= []).Add(new(row.Id, row.CreatedAt, row.ConvertedFromNoteId));
            }
            if (live is null && !origins.HasValue) return true;
            if (existing is { Version: 1, Items: not null, PendingWidgetId: null } && existing.WidgetId == _widgetId &&
                live is not null && existing.Items.SequenceEqual(live)) return true;

            // No second-generation .bak. A removed task must not regain its
            // old link via an out-of-date recovery file.
            if (primary != ReadStamp(_storePath) || origins != ReadStamp(NoteOriginsPath)) return false;
            if (live is null)
            {
                if (existing is { Version: 1 } && existing.WidgetId == _widgetId)
                    TryDeleteFile(NoteOriginsPath);
                return !File.Exists(NoteOriginsPath) || existing?.WidgetId != _widgetId;
            }
            byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(
                new TodoNoteOrigins(1, _widgetId, live.ToArray()), TodoJsonContext.Default.NoteOrigins);
            if (bytes.Length <= MaxNoteOriginsBytes)
                await LocalStateFileOps.WriteBytesAtomicallyAsync(
                    NoteOriginsPath, bytes, CancellationToken.None).ConfigureAwait(false);
            return true;
        }
        catch (Exception error)
        {
            if (needOrigins && error is IOException or UnauthorizedAccessException)
                _requiresReload = true;
            // Never quarantine the primary or report a failed conversion
            // because this optional compatibility file is unavailable.
            App.Log($"[TodoWidgetStore] Note origin index unavailable hr=0x{error.HResult:X8}");
            return false;
        }
    }

    private static bool CanTrackOrigin(TodoItem row) =>
        !row.IsDeleted && row.CreatedAt != default && !string.IsNullOrWhiteSpace(row.Id) &&
        row.ExternalSource is null && row.ExternalId is null;

    private static void RestoreNoteOrigins(List<TodoItem> originalRows, TodoNoteOrigin[] origins)
    {
        // A checklist can produce several task IDs for a single note. Only
        // duplicate task IDs (in either document) make a match ambiguous.
        var byId = new Dictionary<string, TodoNoteOrigin?>(StringComparer.Ordinal);
        foreach (var origin in origins)
        {
            if (origin is null || string.IsNullOrWhiteSpace(origin.ItemId)) continue;
            if (!byId.TryAdd(origin.ItemId, origin)) byId[origin.ItemId] = null;
        }
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in originalRows)
        {
            if (row?.Id is { } id && byId.ContainsKey(id) && !seen.Add(id)) byId[id] = null;
        }
        foreach (var row in originalRows)
        {
            if (row is not null && CanTrackOrigin(row) && row.ConvertedFromNoteId is null &&
                byId.GetValueOrDefault(row.Id) is { } origin && origin.CreatedAt == row.CreatedAt &&
                !string.IsNullOrWhiteSpace(origin.NoteId))
                row.ConvertedFromNoteId = origin.NoteId;
        }
    }
}
