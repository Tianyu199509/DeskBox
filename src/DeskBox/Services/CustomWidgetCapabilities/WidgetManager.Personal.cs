using System.Text.Json;
using System.Text.Json.Nodes;
using DeskBox.Models;
using DeskBox.ViewModels;
using static DeskBox.Services.DeskBoxAgentBridgeServer;

namespace DeskBox.Services;

public sealed partial class WidgetManager
{
    private bool NotesEnabled => FeatureWidgetSettings.IsEnabled(_settingsService.Settings, WidgetKind.QuickCapture);

    // Resolve cached titles only on the desktop UI thread, never in an MCP preview or reply.
    internal PersonalApprovalLine DescribePersonalTarget(PersonalApprovalLine line)
    {
        var names = new List<string>();
        if (line.TaskId is { } id && line.ListId is { } listId &&
            TryGetLiveTodoViewModel(listId)?.Items.FirstOrDefault(row => row.Id == id)?.Item.Text is { } task)
            names.Add(PersonalApprovalLine.Label(task));
        if (line.NoteId is { } noteId && NotesEnabled && _quickCaptureService.CachedTitleForApproval(noteId) is { } title)
            names.Add(PersonalApprovalLine.Label(title));
        return names.Count == 0 ? line : line with { Summary = string.Join(" ↔ ", names) + "\n" + line.Summary };
    }

    internal Task<string> ExecutePersonalAsync(string op, PersonalInput input, WidgetConfig? list,
        Action<string, bool>? openNote, CancellationToken token)
    {
        if (op.StartsWith("todo.", StringComparison.Ordinal))
            return SyncTodoAsync(list!, TodoSyncCommand.Parse(op, input.Data), token);
        if (op == "todo_note.link")
            return WithPersonalListAsync(list!, vm => LinkPersonalAsync(vm, list!, input, token), token);
        if (op == "todo_note.attachment" && input.Need("kind") == "todo")
            return WithPersonalListAsync(list!, vm => vm.ReadTaskAttachmentAsync(input, token), token);

        return RunOnUiThreadAsync(async () =>
        {
            if (!NotesEnabled) return BuildErrorJson("note.disabled");
            var reply = await _quickCaptureService.ExecutePersonalNoteAsync(op, input, token, () => NotesEnabled);
            if (op != "note.open") return reply;
            using var doc = JsonDocument.Parse(reply);
            if (!doc.RootElement.TryGetProperty("result", out var result)) return reply;
            token.ThrowIfCancellationRequested();
            if (!NotesEnabled || openNote is null) return BuildErrorJson("note.window_unavailable");
            openNote(result.GetProperty("item").GetProperty("id").GetString()!, input.Flag("alwaysOnTop") == true);
            return reply;
        });
    }

    private async Task<string> LinkPersonalAsync(TodoWidgetViewModel vm, WidgetConfig list, PersonalInput input, CancellationToken token)
    {
        if (!NotesEnabled) return BuildErrorJson("note.disabled");
        string action = input.Need("action");
        string? todoId = input.Read("todoId"), noteId = input.Read("noteId");
        string? source = input.Read("externalSource", 100), key = input.Read("externalId");
        if ((source is null) != (key is null) || action is "fromNote" && todoId is not null ||
            action is "fromTodo" && noteId is not null)
            throw PersonalInput.Invalid("link target");
        bool Valid() => !vm.IsDisposed && !vm.SyncReadOnly && NotesEnabled &&
            ListAvailable(list);
        var notes = await _quickCaptureService.GetPersonalNotesSnapshotAsync(token);
        token.ThrowIfCancellationRequested();
        if (!Valid()) return BuildErrorJson("personal.unavailable");
        var tasks = vm.SyncItems.Where(t => !t.IsDeleted);
        if (action == "list")
        {
            if (todoId is null && noteId is null) throw PersonalInput.Invalid("noteId or todoId");
            var liveIds = notes.Select(n => n.Id).ToHashSet(StringComparer.Ordinal);
            return BuildSuccessJson(w =>
            {
                w.WriteString("widgetId", vm.WidgetId);
                w.WriteStartArray("links");
                foreach (var row in tasks.Where(t => todoId is null || todoId == t.Id))
                {
                    foreach (string id in row.LinkedNoteIds ?? [])
                    {
                        if (!liveIds.Contains(id) || noteId is not null && noteId != id) continue;
                        w.WriteStartObject();
                        w.WriteString("todoId", row.Id);
                        w.WriteString("noteId", id);
                        w.WriteBoolean("completed", row.IsCompleted);
                        w.WriteEndObject();
                    }
                }
                w.WriteEndArray();
            });
        }

        var note = notes.FirstOrDefault(n => n.Id == noteId);
        var task = tasks.FirstOrDefault(t => t.Id == todoId);
        if (action != "fromNote" && task is null) return BuildErrorJson("todo.not_found");
        if (action != "fromTodo" && note is null) return BuildErrorJson("note.not_found");
        if (input.Read("ifUpdatedAt") is { } version &&
            version != (action == "fromNote" ? note!.UpdatedAt : task!.UpdatedAt).ToString("O"))
            return BuildErrorJson("personal.conflict");
        if (task is not null && vm.PersonalEditPending(task.Id)) return BuildErrorJson("todo.edit_in_progress");
        bool created = false;
        if (action is "fromTodo" or "fromNote")
        {
            source ??= "deskbox";
            key ??= action == "fromTodo" ? $"todo/{vm.WidgetId}/{task!.Id}" : $"note/{noteId}";
            var fields = new JsonObject { ["externalSource"] = source, ["externalId"] = key };
            if (action == "fromNote")
            {
                task = tasks.SingleOrDefault(t => t.ExternalSource == source && t.ExternalId == key);
                if (task is null)
                {
                    var title = input.Read("text", 2048) ?? note!.Title ??
                        note.Body.Split(['\n','\r'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
                    if (string.IsNullOrWhiteSpace(title)) return BuildErrorJson("note.needs_task_text");
                    fields["text"] = title;
                    fields["notes"] = note!.Body;
                    using var doc = JsonDocument.Parse(fields.ToJsonString());
                    string result = await TodoSyncCommand.Parse("todo.add", doc.RootElement).ApplyAsync(vm, token, Valid);
                    using var response = JsonDocument.Parse(result);
                    if (!response.RootElement.TryGetProperty("result", out var added)) return result;
                    todoId = added.GetProperty("item").GetProperty("id").GetString();
                    task = vm.SyncItems.Single(t => t.Id == todoId);
                    created = true;
                }
            }
            else
            {
                var originalVersion = task!.UpdatedAt;
                note = notes.SingleOrDefault(n => n.ExternalSource == source && n.ExternalId == key);
                if (note is null)
                {
                    fields["title"] = input.Read("title", 512) ?? task.Text[..Math.Min(task.Text.Length, 512)];
                    fields["format"] = "markdown";
                    fields["body"] = string.Join("\n", new[] { task.Notes ?? "" }
                        .Concat(task.Steps.Select(step => $"- [{(step.IsCompleted ? "x" : " ")}] {step.Text}")));
                    using var doc = JsonDocument.Parse(fields.ToJsonString());
                    string result = await _quickCaptureService.ExecutePersonalNoteAsync("note.create", new(doc.RootElement), token, Valid);
                    using var response = JsonDocument.Parse(result);
                    if (!response.RootElement.TryGetProperty("result", out var added)) return result;
                    noteId = added.GetProperty("item").GetProperty("id").GetString();
                    created = true;
                    if (task.UpdatedAt != originalVersion || !Valid())
                        return BuildErrorJson($"personal.partial: note {noteId} created, link needs retry");
                }
                else noteId = note.Id;
            }
        }
        if (task is null || noteId is null || !Valid()) return BuildErrorJson("personal.unavailable");
        token.ThrowIfCancellationRequested();
        bool changed = await vm.SetNoteReferenceAsync(task, noteId, action != "unlink");
        return BuildSuccessJson(w =>
        {
            w.WriteBoolean("created", created);
            w.WriteBoolean("changed", changed || created);
            w.WriteString("widgetId", vm.WidgetId);
            w.WriteString("todoId", task.Id);
            w.WriteString("noteId", noteId);
        });
    }
}
