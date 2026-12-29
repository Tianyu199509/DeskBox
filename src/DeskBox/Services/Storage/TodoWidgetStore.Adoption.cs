using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using DeskBox.Models;
using DeskBox.Platform;

namespace DeskBox.Services;

public sealed partial class TodoWidgetStore
{
    // v1.6.5 and current builds resolve an existing managed-relative path
    // first, then the absolute path. Keep the relative source live until the
    // directory rename. Canonicalization afterwards is only an optimization.
    internal static async Task<bool> AdoptUnderGatesAsync(
        string source, string target, CancellationToken token, Action publish)
    {
        string primary = Path.Combine(source, "todo.json");
        string destination = Path.Combine(target, "todo.json");
        return await WithStoreGatesAsync(primary, destination, token, async () =>
        {
            ManagedPath.RejectLink(source);
            ManagedPath.RejectLink(target);
            if (!File.Exists(primary) || File.Exists(target) ||
                (Directory.Exists(target) && Directory.EnumerateFileSystemEntries(target).Any()))
                return false;

            string sourceId = Path.GetFileName(source);
            if (SanitizeWidgetId(sourceId) != sourceId) return false;
            string index = Path.Combine(source, NoteOriginsFileName);
            string backup = ResilientJsonStore.GetBackupPath(primary);
            string[] paths = [primary, backup, index];
            foreach (string path in paths)
                ManagedPath.RejectLink(path);
            var stamps = paths.ToDictionary(path => path, ReadStamp);
            if (stamps[index]?.Length > MaxNoteOriginsBytes) return false;

            var edits = new List<AdoptionEdit>();
            var damaged = new List<string>();
            string targetId = Path.GetFileName(target);
            string directoryId = AdoptionDirectoryId(source);
            // Probe the actual primary without the normal loader's backup
            // recovery or quarantine. Merely inspecting an orphan must not
            // promote stale data, including when a restore is interrupted.
            byte[] original = await File.ReadAllBytesAsync(primary, token).ConfigureAwait(false);
            JsonObject document;
            TodoWidgetData data;
            List<TodoItem>? originalRows;
            try
            {
                document = ReadAdoptionObject(original);
                if (HasFutureVersion(document, 4)) return false;
                ResolveAdoptionPaths(document, source);
                data = ReadAdoptionData(document);
                originalRows = document["version"]?.GetValue<int>() == 4 &&
                    !document["items"]!.AsArray().OfType<JsonObject>().Any(row => row.ContainsKey("convertedFromNoteId"))
                        ? data.Items : null;
                Normalize(data, currentDataDirectory: TryInferDataDirectoryFromStorePath(primary));
                if (!data.Items.Any(row => !row.IsDeleted)) return false;
            }
            catch (Exception error) when (InvalidMetadata(error)) { return false; }

            foreach (string path in new[] { backup, index })
            {
                token.ThrowIfCancellationRequested();
                if (stamps[path] is null) continue;
                byte[] bytes = await File.ReadAllBytesAsync(path, token).ConfigureAwait(false);
                try
                {
                    var doc = ReadAdoptionObject(bytes);
                    if (HasFutureVersion(doc, path == index ? 1 : 4)) return false;
                    byte[] prepared;
                    if (path == index)
                    {
                        var existing = doc.Deserialize(TodoJsonContext.Default.NoteOrigins);
                        if (existing is not { Version: 1, Items: not null } ||
                            (existing.WidgetId != sourceId &&
                             (existing.PendingWidgetId != sourceId || existing.PendingDirectoryId != directoryId)))
                            throw new InvalidDataException("Unrelated task origin index.");
                        if (originalRows is not null) RestoreNoteOrigins(originalRows, existing.Items);
                        doc["widgetId"] = sourceId;
                        doc["pendingWidgetId"] = targetId;
                        doc["pendingDirectoryId"] = directoryId;
                        prepared = Encoding.UTF8.GetBytes(doc.ToJsonString());
                        doc.Remove("pendingWidgetId");
                        doc.Remove("pendingDirectoryId");
                        doc["widgetId"] = targetId;
                    }
                    else
                    {
                        _ = ReadAdoptionData(doc);
                        ResolveAdoptionPaths(doc, source);
                        if (!RebaseAdoptionDocument(doc, source, target, null, directoryId, out prepared)) continue;
                    }
                    edits.Add(new(path, bytes, prepared, Encoding.UTF8.GetBytes(doc.ToJsonString()), File.GetLastWriteTimeUtc(path)));
                }
                catch (Exception error) when (InvalidMetadata(error))
                {
                    // Preserve untrusted bytes outside active filenames. A
                    // stale index could otherwise match the destination ID.
                    damaged.Add(path);
                }
            }
            try
            {
                // Never backfill a second raw row from a duplicate ID that
                // survived normalization of a current-format document.
                if (RebaseAdoptionDocument(document, source, target, originalRows is null ? null : data,
                        directoryId, out var preparedPrimary))
                    edits.Add(new(primary, original, preparedPrimary, Encoding.UTF8.GetBytes(document.ToJsonString()),
                        File.GetLastWriteTimeUtc(primary)));
            }
            catch (Exception error) when (InvalidMetadata(error)) { return false; }
            if (paths.Any(path => ReadStamp(path) != stamps[path])) return false;

            // Preserve the exact pre-adoption bytes, including the resilient
            // backup. A normal Save would rotate the old paths into .bak.
            var applied = new Stack<(AdoptionEdit Edit, FileStamp? Stamp)>();
            var isolated = new Stack<(string Path, string Kept)>();
            try
            {
                foreach (string path in damaged)
                {
                    token.ThrowIfCancellationRequested();
                    if (ReadStamp(path) != stamps[path]) throw new IOException("Task metadata changed during adoption.");
                    string kept = LocalStateFileOps.SetAside(path, quarantine: true);
                    isolated.Push((path, kept));
                }
                foreach (var edit in edits)
                {
                    if (ReadStamp(edit.Path) != stamps[edit.Path])
                        throw new IOException("Task list changed during adoption.");
                    await LocalStateFileOps.WriteBytesAtomicallyAsync(edit.Path, edit.Prepared, token).ConfigureAwait(false);
                    applied.Push((edit, ReadStamp(edit.Path)));
                }
                token.ThrowIfCancellationRequested();
                publish();
            }
            catch
            {
                while (applied.TryPop(out var written))
                {
                    var edit = written.Edit;
                    try
                    {
                        if (ReadStamp(edit.Path) != written.Stamp)
                            throw new IOException("Task list changed during adoption rollback.");
                        LocalStateFileOps.WriteBytesAtomically(edit.Path, edit.Before);
                        File.SetLastWriteTimeUtc(edit.Path, edit.WriteTime);
                    }
                    catch (Exception ex) { App.Log($"[Todo] Adoption rollback failed hr=0x{ex.HResult:X8}"); }
                }
                while (isolated.TryPop(out var entry))
                {
                    try { LocalStateFileOps.RestoreAside(entry.Kept, Path.GetFileName(entry.Path)); }
                    catch (Exception ex) { App.Log($"[Todo] Metadata rollback failed hr=0x{ex.HResult:X8}"); }
                }
                throw;
            }
            foreach (var (edit, stamp) in applied)
            {
                try
                {
                    string path = Path.Combine(target, Path.GetFileName(edit.Path));
                    if (ReadStamp(path) == stamp)
                        LocalStateFileOps.WriteBytesAtomically(path, edit.After);
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
            return true;
        }).ConfigureAwait(false);
    }

    private static async Task<bool> WithStoreGatesAsync(string primary, string destination,
        CancellationToken token, Func<Task<bool>> action)
    {
        int a = GateIndex(primary), b = GateIndex(destination);
        var first = s_storeGates[Math.Min(a, b)];
        var second = a == b ? null : s_storeGates[Math.Max(a, b)];
        await first.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (second is not null) await second.WaitAsync(token).ConfigureAwait(false);
            try
            {
                return await action().ConfigureAwait(false);
            }
            finally
            {
                InvalidateSnapshotCache(primary);
                InvalidateSnapshotCache(destination);
                second?.Release();
            }
        }
        finally { first.Release(); }
    }

    private sealed record AdoptionEdit(string Path, byte[] Before, byte[] Prepared, byte[] After, DateTime WriteTime);

    private static bool InvalidMetadata(Exception error) =>
        error is JsonException or InvalidDataException or InvalidOperationException or FormatException or ArgumentException;

    private static JsonObject ReadAdoptionObject(byte[] bytes)
    {
        int offset = bytes.AsSpan().StartsWith(Encoding.UTF8.Preamble) ? Encoding.UTF8.Preamble.Length : 0;
        return JsonNode.Parse(bytes.AsSpan(offset)) as JsonObject ??
            throw new InvalidDataException("Invalid task list metadata.");
    }

    private static bool HasFutureVersion(JsonObject doc, int supported) =>
        doc.Any(pair => (pair.Key.Equals("version", StringComparison.OrdinalIgnoreCase) ||
                         pair.Key.Equals("schemaVersion", StringComparison.OrdinalIgnoreCase)) &&
            pair.Value is JsonValue version && version.TryGetValue<long>(out long number) && number > supported);

    private static string AdoptionDirectoryId(string path)
    {
        using var handle = ManagedPath.OpenDirectory(path, follow: false);
        var id = ManagedPath.Identity(handle);
        return $"{id.Volume:X}:{id.High:X}:{id.Low:X}";
    }

    private static string ResolveAdoptionPaths(string raw, string path)
    {
        if (!raw.Contains("\"adoptionDirectoryId\"", StringComparison.Ordinal) ||
            JsonNode.Parse(raw) is not JsonObject doc) return raw;
        return ResolveAdoptionPaths(doc, Path.GetDirectoryName(path)!) ? doc.ToJsonString() : raw;
    }

    // A crash can leave either name in use. Only the original physical
    // directory and a matching pair of recorded paths authorize this repair.
    // Do this before normal path healing, even if the other name was reused.
    private static bool ResolveAdoptionPaths(JsonObject doc, string directory)
    {
        static string? Value(JsonNode? node) =>
            node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
        string current = Path.GetFileName(directory);
        if (Value(doc["adoptionDirectoryId"]) is not { } identity ||
            Value(doc["adoptionSourceId"]) is not { } source ||
            Value(doc["adoptionTargetId"]) is not { } target ||
            (current != source && current != target) ||
            SanitizeWidgetId(source) != source || SanitizeWidgetId(target) != target ||
            doc["items"] is not JsonArray rows || AdoptionDirectoryId(directory) != identity) return false;

        string before = $"widgets/{source}/";
        string widgets = Path.GetDirectoryName(Path.GetFullPath(directory))!;
        foreach (var row in rows.OfType<JsonObject>())
        {
            if (row["attachments"] is not JsonArray attachments) continue;
            foreach (var file in attachments.OfType<JsonObject>())
            {
                if (TodoAttachment.NormalizeStorageMode(Value(file["storageMode"])) != TodoAttachment.ManagedStorageMode ||
                    Value(file["managedRelativePath"]) is not { } rel ||
                    !rel.StartsWith(before, StringComparison.Ordinal)) continue;
                string tail = rel[before.Length..];
                if (tail.Contains(':') || tail.Contains('\\') || tail.Split('/').Any(part => part is "" or "." or ".."))
                    continue;
                string suffix = tail.Replace('/', Path.DirectorySeparatorChar);
                if (!string.Equals(Value(file["filePath"]), Path.Combine(widgets, target, suffix),
                        StringComparison.OrdinalIgnoreCase)) continue;
                file["managedRelativePath"] = $"widgets/{current}/{tail}";
                file["filePath"] = Path.Combine(widgets, current, suffix);
            }
        }
        return true;
    }

    private static bool RebaseAdoptionDocument(JsonObject doc, string source, string target, TodoWidgetData? current,
        string directoryId, out byte[] prepared)
    {
        prepared = [];
        if (doc["version"]?.GetValue<int>() > 4)
            throw new InvalidDataException("Cannot move a task list from a newer version.");
        string oldRoot = Path.GetFullPath(source) + Path.DirectorySeparatorChar;
        string newRoot = Path.GetFullPath(target) + Path.DirectorySeparatorChar;
        string oldRelative = $"widgets/{Path.GetFileName(source)}/";
        string newRelative = $"widgets/{Path.GetFileName(target)}/";
        var origins = current?.Items.Where(row => CanTrackOrigin(row) && row.ConvertedFromNoteId is not null)
            .ToDictionary(row => row.Id, StringComparer.Ordinal);
        bool changed = false;
        var moved = new List<(JsonObject Attachment, string Tail)>();
        foreach (var row in doc["items"]?.AsArray().OfType<JsonObject>() ?? [])
        {
            if (row["isDeleted"]?.GetValue<bool>() != true &&
                !row.ContainsKey("convertedFromNoteId") && row["id"]?.GetValue<string>() is { } id &&
                origins?.GetValueOrDefault(id) is { } item && row["createdAt"]?.GetValue<DateTimeOffset>() == item.CreatedAt)
            {
                row["convertedFromNoteId"] = item.ConvertedFromNoteId;
                changed = true;
            }
            foreach (var attachment in row["attachments"]?.AsArray().OfType<JsonObject>() ?? [])
            {
                if (TodoAttachment.NormalizeStorageMode(attachment["storageMode"]?.GetValue<string>()) !=
                    TodoAttachment.ManagedStorageMode) continue;
                string? path = AttachmentStorageService.TryHealManagedDataPath(
                    attachment["filePath"]?.GetValue<string>(), attachment["managedRelativePath"]?.GetValue<string>(),
                    Path.GetDirectoryName(Path.GetDirectoryName(source)), out string? relative);
                string? tail = relative?.StartsWith(oldRelative, StringComparison.OrdinalIgnoreCase) == true
                    ? relative[oldRelative.Length..]
                    : path?.StartsWith(oldRoot, StringComparison.OrdinalIgnoreCase) == true
                        ? path[oldRoot.Length..].Replace('\\', '/') : null;
                if (tail is null) continue;
                string rebased = Path.GetFullPath(Path.Combine(newRoot, tail));
                if (!rebased.StartsWith(newRoot, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("Task attachment outside the adopted directory.");
                attachment["filePath"] = rebased;
                attachment["managedRelativePath"] = oldRelative + tail;
                moved.Add((attachment, tail));
                changed = true;
            }
        }
        if (!changed) return false;
        doc["adoptionDirectoryId"] = directoryId;
        doc["adoptionSourceId"] = Path.GetFileName(source);
        doc["adoptionTargetId"] = Path.GetFileName(target);
        prepared = Encoding.UTF8.GetBytes(doc.ToJsonString());
        doc.Remove("adoptionDirectoryId");
        doc.Remove("adoptionSourceId");
        doc.Remove("adoptionTargetId");
        foreach (var (attachment, tail) in moved) attachment["managedRelativePath"] = newRelative + tail;
        return changed;
    }
}
