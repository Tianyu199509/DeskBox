using System.Text.Json;
using DeskBox.Helpers;
using DeskBox.Models;
using static DeskBox.Services.DeskBoxAgentBridgeServer;

namespace DeskBox.Services;

public sealed partial class QuickCaptureService
{
    private readonly PersonalUndo<QuickCaptureItem> _assistantUndo = new();
    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<object, Func<string?>> _editors = new();

    internal void TrackEditor(object owner, Func<string?> editingId) => _editors.AddOrUpdate(owner, editingId);

    private bool IsBeingEdited(string id) => _editors.Any(pair => pair.Value() == id);

    internal string? CachedTitleForApproval(string id)
    {
        if (!_gate.Wait(0)) return null;
        try
        {
            var note = _data?.Items.FirstOrDefault(n => n.Id == id && !n.IsDeleted && !n.IsRecent);
            return note?.Title ?? note?.Body.Split('\n', 2)[0];
        }
        finally { _gate.Release(); }
    }

    internal async Task<QuickCaptureItem[]> GetPersonalNotesSnapshotAsync(CancellationToken token)
    {
        await _gate.WaitAsync(token);
        try
        {
            await EnsureLoadedCoreAsync();
            return _data!.Items.Where(n => !n.IsDeleted && !n.IsRecent).Select(Clone).ToArray();
        }
        finally { _gate.Release(); }
    }

    // Run validation, version checking and publication under the same lock used by native editors.
    internal async Task<string> ExecutePersonalNoteAsync(string op, PersonalInput args, CancellationToken token, Func<bool> available)
    {
        await _gate.WaitAsync(token);
        try
        {
            await EnsureLoadedCoreAsync();
            token.ThrowIfCancellationRequested();
            if (!available()) return BuildErrorJson("note.disabled");
            if (_store.IsReadOnly) return BuildErrorJson("note.read_only");
            var rows = _data!.Items;
            if (op == "note.search") return SearchNotes(args, rows);
            if (op is "note.merge" or "note.split") return await TransformNotesAsync(op, args, token);

            args.Identity(op != "note.create");
            string? id = args.Read("id"), source = args.Read("externalSource", 100), external = args.Read("externalId");
            var found = rows.Where(n => !n.IsRecent).Where(n => id is not null ? n.Id == id :
                external is not null && n.ExternalId == external && n.ExternalSource == source).Take(2).ToArray();
            if (found.Length > 1) return BuildErrorJson("note.ambiguous_key");
            var current = found.FirstOrDefault();
            if (current is null && op != "note.create") return BuildErrorJson("note.not_found");
            if (current?.IsDeleted == true && op != "note.restore")
                return op == "note.remove" ? NoteResult(current, false) : BuildErrorJson("note.deleted");
            if (args.Read("ifUpdatedAt") is { } version && version != current?.UpdatedAt.ToString("O"))
                return BuildErrorJson("note.conflict");
            if (op is "note.get" or "note.open") return NoteResult(current!, false, op == "note.get");
            if (op == "todo_note.attachment")
                return await PersonalFiles.ReadAsync(current!.Attachments, args.Need("attachmentId"),
                    _store.AttachmentDirectory, token, current.ImagePath, _store.ImageDirectory);

            if (current is not null && IsBeingEdited(current.Id)) return BuildErrorJson("note.edit_in_progress");
            if (op == "note.remove")
            {
                var stub = CreateTombstoneStub(current!, DateTimeOffset.UtcNow, false);
                await PublishNoteChangesAsync(data =>
                {
                    RegisterUndoAttachmentProtectionCore(current!, PersonalUndo<QuickCaptureItem>.Lifetime);
                    data.Items[data.Items.FindIndex(n => n.Id == current!.Id)] = stub;
                    NormalizeSortOrders(data.Items);
                    NormalizePinnedSortOrders(data.Items);
                }, token);
                _assistantUndo.Keep(stub.Id, stub.UpdatedAt, current!);
                return NoteResult(stub, true);
            }
            if (op == "note.restore")
            {
                if (current is not { IsDeleted: true }) return BuildErrorJson("note.not_deleted");
                var previous = _assistantUndo.Find(current.Id, current.UpdatedAt);
                if (previous is null) return BuildErrorJson("note.undo_expired");
                var restored = Clone(previous);
                restored.UpdatedAt = DateTimeOffset.UtcNow;
                await PublishNoteChangesAsync(data => PlaceNote(data, current, restored, restored.IsPinned ? restored.PinnedSortOrder : restored.SortOrder), token);
                _assistantUndo.Forget(restored.Id);
                return NoteResult(restored, true);
            }

            if (op == "note.update" && !args.Data.EnumerateObject().Any(p => p.Name is not
                ("id" or "externalId" or "externalSource" or "ifUpdatedAt" or "op")))
                throw PersonalInput.Invalid("empty patch");
            var item = current is null
                ? new QuickCaptureItem { ExternalSource = source, ExternalId = external, CreatedAt = DateTimeOffset.UtcNow }
                : Clone(current);
            PatchNote(item, args);
            await using var files = new PersonalFiles(args, _recycleAttachmentFileAsync);
            int? index = args.Number("position", 0, 1_000_000);
            await files.ApplyAsync(item.Attachments, _store.AttachmentDirectory, item.Id, token, item.ImagePath);
            if (args.Flag("clearImage") == true)
            {
                if (files.HasImage) throw PersonalInput.Invalid("clearImage + imageBase64");
                if (item.ImagePath is not null)
                {
                    item.Attachments.RemoveAll(f => f.FilePath == item.ImagePath);
                    item.ImagePath = item.ContentHash = null;
                    item.Type = TryDetectUrl(item.Body, out var link) ? QuickCaptureItemType.Link : QuickCaptureItemType.Text;
                    item.Url = link;
                    item.SourceKind = QuickCaptureSourceKind.Manual;
                }
            }
            if (files.HasImage)
            {
                var previousImage = item.Attachments.FirstOrDefault(f => f.FilePath == item.ImagePath);
                var attachment = await files.StoreImageAsync(_store.ImageDirectory, previousImage, token);
                item.Attachments.RemoveAll(f => f.FilePath == item.ImagePath);
                item.ImagePath = attachment.FilePath;
                item.Attachments.Insert(0, attachment);
                item.ContentHash = ComputeContentHash(await File.ReadAllBytesAsync(attachment.FilePath, token));
                item.Type = QuickCaptureItemType.Image;
                item.SourceKind = QuickCaptureSourceKind.Image;
                item.Url = null;
            }
            if (string.IsNullOrWhiteSpace(item.Body) && string.IsNullOrWhiteSpace(item.Title) && item.Attachments.Count == 0)
                return BuildErrorJson("note.empty");
            if (!available()) return BuildErrorJson("note.disabled");
            if (IsBeingEdited(item.Id)) return BuildErrorJson("note.edit_in_progress");
            if (current is not null && (index is null ||
                    index == (current.IsPinned ? current.PinnedSortOrder : current.SortOrder)) &&
                SameNoteFields(current, item))
                return NoteResult(current, false);
            item.UpdatedAt = DateTimeOffset.UtcNow;
            item.DeviceId = DeviceIdentity.Id;
            await PublishNoteChangesAsync(data => PlaceNote(data, current, item, index), token);
            files.Commit();
            return NoteResult(item, true);
        }
        finally { _gate.Release(); }
    }

    private async Task PublishNoteChangesAsync(Action<QuickCaptureStoreData> change, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var before = _data!;
        _data = Clone(before);
        try
        {
            change(_data);
            await SaveCoreAsync(notify: false);
        }
        catch
        {
            _data = before;
            throw;
        }
        // Publication is complete even if a view has just closed.
        try { Changed?.Invoke(); }
        catch (Exception error) { App.Log($"[QuickCapture] Refresh failed ({error.GetType().Name})."); }
    }

    private static void PlaceNote(QuickCaptureStoreData data, QuickCaptureItem? current, QuickCaptureItem item, int? index)
    {
        int target = current is null ? 0 : data.Items.FindIndex(n => n.Id == current.Id);
        if (current is not null) data.Items.RemoveAt(target);
        if (!item.IsPinned && index.HasValue) target = index.Value;
        data.Items.Insert(Math.Clamp(target, 0, data.Items.Count), item);
        NormalizeSortOrders(data.Items);
        if (item.IsPinned)
        {
            var pinned = data.Items.Where(n => n != item && n.IsPinned && !n.IsDeleted)
                .OrderBy(n => n.PinnedSortOrder).ToList();
            int at = index ?? (current?.IsPinned == true ? current.PinnedSortOrder : 0);
            pinned.Insert(Math.Clamp(at, 0, pinned.Count), item);
            for (int i = 0; i < pinned.Count; i++) pinned[i].PinnedSortOrder = i;
        }
        else item.PinnedSortOrder = -1;
        NormalizePinnedSortOrders(data.Items);
    }

    private static bool SameNoteFields(QuickCaptureItem before, QuickCaptureItem after) =>
        before.Title == after.Title && before.Body == after.Body && before.ContentFormat == after.ContentFormat &&
        before.Type == after.Type && before.Url == after.Url && before.SourceKind == after.SourceKind &&
        before.ImagePath == after.ImagePath && before.ContentHash == after.ContentHash &&
        before.AppearancePreset == after.AppearancePreset && before.IsPinned == after.IsPinned &&
        before.ArchivedAt == after.ArchivedAt && before.Tags.SequenceEqual(after.Tags) &&
        PersonalFiles.SameAttachments(before.Attachments, after.Attachments);

    private static void PatchNote(QuickCaptureItem item, PersonalInput args)
    {
        string? title = args.Read("title", 512, empty: true);
        string? body = args.Read("body", MaxItemBodyCharacters, multiline: true, empty: true);
        var format = args.Read("format") switch
        {
            "markdown" => TextContentFormat.Markdown, "plain" => TextContentFormat.PlainText, _ => item.ContentFormat
        };
        if (args.Has("url"))
        {
            if (body is not null || item.Type == QuickCaptureItemType.Image || args.Has("imageBase64") ||
                !TryDetectUrl(args.Read("url", 4096) ?? throw PersonalInput.Invalid("url"), out body)) throw PersonalInput.Invalid("url");
        }
        string? oldTitle = item.Title;
        string oldBody = item.Body;
        if (title is not null) item.Title = NormalizeOptionalText(title);
        string mode = args.Read("bodyMode") ?? "replace";
        if (args.Has("bodyMode") && body is null || args.Has("anchor") && mode is "append" or "prepend" or "replace")
            throw PersonalInput.Invalid("bodyMode");
        if (body is not null)
        {
            string edited = mode switch
            {
                "append" => oldBody + body,
                "prepend" => body + oldBody,
                "replace" => body,
                _ => ReplaceUnique(oldBody, args.Read("anchor", MaxItemBodyCharacters, multiline: true)
                    ?? throw PersonalInput.Invalid("anchor"), body, mode)
            };
            item.Body = NormalizeBody(edited, format);
            if (item.Body.Length > MaxItemBodyCharacters) throw PersonalInput.Invalid("body length");
            if (item.Type != QuickCaptureItemType.Image)
            {
                item.Type = TryDetectUrl(item.Body, out var url) ? QuickCaptureItemType.Link : QuickCaptureItemType.Text;
                item.Url = url;
            }
        }
        item.ContentFormat = format;
        List<string>? tags = args.Has("tags")
            ? args.Strings("tags", QuickCaptureTagParser.MaxTagsPerItem).Select(raw =>
                QuickCaptureTagParser.NormalizeTag(raw) ?? throw PersonalInput.Invalid("tag")).ToList() : item.Tags;
        item.Tags = QuickCaptureTagParser.MergeInlineTags(tags, args.Has("tags") ? null : oldTitle,
            args.Has("tags") ? null : oldBody, item.Title, item.Body);
        if (args.Read("appearance") is { } preset)
            item.AppearancePreset = Enum.Parse<QuickCaptureAppearancePreset>(preset, ignoreCase: true);
        if (args.Flag("archived") is { } archived && archived != item.ArchivedAt.HasValue)
            item.ArchivedAt = archived ? DateTimeOffset.UtcNow : null;
        if (args.Flag("pinned") == true && item.ArchivedAt.HasValue) throw PersonalInput.Invalid("unarchive before pinning");
        item.IsPinned = !item.ArchivedAt.HasValue && (args.Flag("pinned") ?? item.IsPinned);
        if (!item.IsPinned) item.PinnedSortOrder = -1;
    }

    internal static string ReplaceUnique(string text, string anchor, string part, string mode)
    {
        int index = text.IndexOf(anchor, StringComparison.Ordinal);
        if (index < 0 || anchor.Length == 0 || text.LastIndexOf(anchor, StringComparison.Ordinal) != index)
            throw PersonalInput.Invalid("missing or ambiguous anchor");
        return mode switch
        {
            "insertAfter" => text.Insert(index + anchor.Length, part),
            "insertBefore" => text.Insert(index, part),
            "replaceText" => text.Remove(index, anchor.Length).Insert(index, part),
            _ => throw PersonalInput.Invalid("bodyMode")
        };
    }

    private async Task<string> TransformNotesAsync(string op, PersonalInput input, CancellationToken token)
    {
        string? origin = input.Read("externalSource", 100), key = input.Read("externalId", 240);
        if ((origin is null) != (key is null)) throw PersonalInput.Invalid("external pair");
        bool split = op == "note.split";
        string[] ids = split ? [input.Need("id")] : input.Strings("ids", 32, 2);
        var sources = ids.Select(id => _data!.Items.FirstOrDefault(n => n.Id == id && !n.IsDeleted && !n.IsRecent)
            ?? throw PersonalInput.Invalid("note id")).ToArray();
        if (sources.Any(row => IsBeingEdited(row.Id))) return BuildErrorJson("note.edit_in_progress");
        if (input.Read("ifUpdatedAt") is { } stamp && stamp != sources[0].UpdatedAt.ToString("O"))
            return BuildErrorJson("note.conflict");
        string separator = input.Read("separator", 1024, multiline: true, empty: true) ?? "\n\n";
        if (separator.Length == 0) throw PersonalInput.Invalid("separator");
        string[] parts = split
            ? sources[0].Body.Split(separator, 33, StringSplitOptions.RemoveEmptyEntries)
            : [string.Join(separator, sources.Select(n => string.IsNullOrEmpty(n.Title) ? n.Body : n.Title + "\n" + n.Body))];
        if (parts.Length > 32 || split && parts.Length < 2 ||
            parts.Any(p => string.IsNullOrWhiteSpace(p) || p.Length > MaxItemBodyCharacters)) throw PersonalInput.Invalid("text parts");
        var created = new List<QuickCaptureItem>();
        var output = new List<QuickCaptureItem>();
        for (int i = 0; i < parts.Length; i++)
        {
            parts[i] = NormalizeBody(parts[i], sources[0].ContentFormat);
            string? external = key is null ? null : split ? $"{key}/{i+1}" : key;
            if (external is not null && _data!.Items.FirstOrDefault(n => n.ExternalSource == origin && n.ExternalId == external) is { } prior)
            {
                if (prior.IsDeleted || prior.Body != parts[i]) return BuildErrorJson("note.conflict");
                output.Add(prior);
                continue;
            }
            string? title = input.Read("title", 512);
            var item = new QuickCaptureItem
            {
                Body = parts[i], Title = title, ExternalId = external, ExternalSource = origin,
                ContentFormat = sources[0].ContentFormat,
                Tags = QuickCaptureTagParser.MergeInlineTags(sources.SelectMany(n=>n.Tags).Distinct().Take(QuickCaptureTagParser.MaxTagsPerItem).ToList(),
                    null, null, title, parts[i])
            };
            created.Add(item);
            output.Add(item);
        }
        if (created.Count != 0)
            await PublishNoteChangesAsync(data =>
            {
                data.Items.InsertRange(0, created);
                NormalizeSortOrders(data.Items);
            }, token);
        return BuildSuccessJson(w =>
        {
            w.WriteBoolean("changed", created.Count > 0);
            w.WriteStartArray("ids");
            foreach (var item in output) w.WriteStringValue(item.Id);
            w.WriteEndArray();
        });
    }

    private static string SearchNotes(PersonalInput args, List<QuickCaptureItem> rows)
    {
        args.Identity(false, true);
        var search = new PersonalSearch(args);
        string? id = args.Read("id"), source = args.Read("externalSource"), external = args.Read("externalId");
        string? tag = args.Read("tag")?.TrimStart('#'), type = args.Read("type");
        bool? archived = args.Flag("archived"), pinned = args.Flag("pinned");
        bool Matches(QuickCaptureItem n) =>
            !n.IsRecent && (!n.IsDeleted || args.Flag("includeDeleted") == true) &&
            (id is null || n.Id == id) && (source is null || n.ExternalSource == source) &&
            (external is null || n.ExternalId == external) && (archived is null || n.ArchivedAt.HasValue == archived) &&
            (pinned is null || n.IsPinned == pinned) && (type is null || n.Type.ToString().Equals(type,StringComparison.OrdinalIgnoreCase)) &&
            (tag is null || n.Tags.Any(t => t.Equals(tag,StringComparison.OrdinalIgnoreCase) || t.StartsWith(tag + "/",StringComparison.OrdinalIgnoreCase))) &&
            search.Matches(n.CreatedAt,n.UpdatedAt,n.Title,n.Body,n.Url,string.Join(" ", n.Tags));
        return BuildSuccessJson(w => search.Write(w, rows.Where(Matches), (writer,n) => WriteNote(writer,n,false)));
    }

    private static string NoteResult(QuickCaptureItem item, bool changed, bool detail = false) =>
        BuildSuccessJson(w =>
        {
            w.WriteBoolean("changed", changed);
            w.WritePropertyName("item");
            WriteNote(w,item,detail, summary: !detail);
        });

    private static void WriteNote(Utf8JsonWriter w, QuickCaptureItem n, bool detail, bool summary = false)
    {
        w.WriteStartObject();
        w.WriteString("id",n.Id);
        w.WriteString("updatedAt",n.UpdatedAt.ToString("O"));
        w.WriteBoolean("deleted",n.IsDeleted);
        w.WriteString("externalSource",n.ExternalSource);
        w.WriteString("externalId",n.ExternalId);
        if (!n.IsDeleted)
        {
            if (!summary) w.WriteString("title",n.Title);
            w.WriteString("type",n.Type.ToString().ToLowerInvariant());
            if (summary)
            {
                w.WriteEndObject();
                return;
            }
            w.WriteString("createdAt",n.CreatedAt);
            w.WriteString("format",n.ContentFormat == TextContentFormat.Markdown ? "markdown" : "plain");
            w.WriteBoolean("pinned",n.IsPinned);
            w.WriteBoolean("archived",n.ArchivedAt.HasValue);
            w.WriteString("appearance",JsonNamingPolicy.CamelCase.ConvertName(n.AppearancePreset.ToString()));
            w.WriteNumber("position",n.IsPinned ? n.PinnedSortOrder : n.SortOrder);
            w.WriteStartArray("tags");
            foreach (string tag in n.Tags) w.WriteStringValue(tag);
            w.WriteEndArray();
            if (detail)
            {
                w.WriteString("body",n.Body);
                w.WriteString("url",n.Url);
                PersonalFiles.WriteMetadata(w,n.Attachments);
            }
            else w.WriteString("excerpt",n.Body[..Math.Min(n.Body.Length, 160)]);
        }
        w.WriteEndObject();
    }
}
