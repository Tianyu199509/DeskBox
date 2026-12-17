using System.Text.Json;
using System.Text.Json.Nodes;
using DeskBox.Models;

namespace DeskBox.Services;

internal sealed record PersonalApprovalLine(string Key, string Summary)
{
    internal string? ListId { get; init; }
    internal string? TaskId { get; init; }
    internal string? NoteId { get; init; }

    internal static string Label(string value) => string.Concat(value.Take(128)
        .Where(c => !char.IsControl(c) && char.GetUnicodeCategory(c) != System.Globalization.UnicodeCategory.Format)) +
        (value.Length > 128 ? "…" : "");

    internal static PersonalApprovalLine Create(string op, PersonalInput input, WidgetConfig? list)
    {
        // Presentation only. The client cannot supply operation names, permission flags or markup.
        var fields = new List<string>();
        if (!string.IsNullOrWhiteSpace(list?.Name)) fields.Add(Label(list.Name));
        foreach (var p in input.Data.EnumerateObject())
        {
            if (p.Name is "op" or "session" || p.Name == "widgetId" && list is not null) continue;
            string text = p.Name switch
            {
                "imageBase64" => "PNG / JPEG",
                "addAttachments" => string.Join(", ", input.Array("addAttachments", 8).Select(e =>
                    Label(PersonalInput.Child(e, "fileName","dataBase64").Need("fileName")))),
                _ => Label(p.Value.ToString())
            };
            fields.Add(p.Name is "title" or "text" or "body" or "q" ? $"“{text}”" : $"{p.Name} = {text}");
        }
        bool task = op.StartsWith("todo.", StringComparison.Ordinal) || input.Read("kind") == "todo";
        return new(PersonalTools.ByOp(op)!.Key, string.Join(" · ", fields))
        {
            ListId = list?.Id,
            TaskId = task ? input.Read("id") : input.Read("todoId"),
            NoteId = task ? null : input.Read("noteId") ?? input.Read("id")
        };
    }
}

public sealed partial class DeskBoxAgentBridgeServer
{
    private sealed record PersonalCall(PersonalTool Tool, PersonalInput Args, WidgetConfig? List);

    private async Task<string> HandlePersonalAsync(PersonalTool tool, JsonElement root, TodoSession? session, CancellationToken token)
    {
        try
        {
            PersonalTools.Validate(tool, root, pipe: true);
            var manager = _widgetManagerProvider();
            if (manager is null || _commitApprovalProvider is null) return BuildErrorJson("personal.approval_unavailable");
            if (tool.Op.StartsWith("todo.", StringComparison.Ordinal))
            {
                var cmd = TodoSyncCommand.Parse(tool.Op, root);
                return await DispatchTodoAsync(cmd, await manager.GetSyncTodoListsAsync(), _commitApprovalProvider,
                    manager.SyncTodoAsync, session, token);
            }

            var input = new PersonalInput(root);
            bool batch = tool.Op == "todo_note.batch";
            bool preview = batch && input.Flag("preview") == true;
            var calls = new List<PersonalCall>();
            WidgetConfig[]? lists = null;
            var lines = new List<PersonalApprovalLine>();
            foreach (var element in batch ? input.Array("operations", PersonalTools.MaxBatch, 1) : new[] { root })
            {
                var operation = tool;
                var args = input;
                if (batch)
                {
                    var nested = PersonalInput.Child(element, "op", "arguments");
                    operation = PersonalTools.ByOp(nested.Need("op")) ?? throw PersonalInput.Invalid("op");
                    if (!PersonalTools.CanBatch(operation.Op) || !element.TryGetProperty("arguments", out var data))
                        throw PersonalInput.Invalid("batch operation");
                    PersonalTools.Validate(operation, data);
                    args = new(data);
                    if (args.Read("action") == "list") throw PersonalInput.Invalid("batch read");
                    foreach (var (field, index) in References(args))
                    {
                        bool task = field == "todoId" || field == "id" && operation.Op.StartsWith("todo.", StringComparison.Ordinal);
                        if (index >= calls.Count || !calls[index].Tool.Op.StartsWith(task ? "todo." : "note.", StringComparison.Ordinal))
                            throw PersonalInput.Invalid("batch reference");
                    }
                }

                WidgetConfig? list = null;
                if (!preview && (operation.Op.StartsWith("todo.", StringComparison.Ordinal) ||
                    operation.Op == "todo_note.link" || args.Read("kind") == "todo"))
                {
                    lists ??= await manager.GetSyncTodoListsAsync();
                    string? requested = args.Read("widgetId");
                    var targets = lists.Where(l => requested is null || requested == l.Id).ToArray();
                    if (targets.Length != 1) return BuildErrorJson(targets.Length == 0
                        ? "todo.no_enabled_list" : "todo.choose_widget: list first and specify widgetId.");
                    list = targets[0];
                }
                calls.Add(new(operation, args, list));
                lines.Add(PersonalApprovalLine.Create(operation.Op, args, list));
            }

            if (preview)
                return BuildSuccessJson(w =>
                {
                    w.WriteBoolean("preview", true);
                    w.WriteStartArray("operations");
                    for (int i = 0; i < calls.Count; i++)
                    {
                        var call = calls[i];
                        w.WriteStartObject();
                        w.WriteNumber("index", i);
                        w.WriteString("op", call.Tool.Op);
                        // A dry run must not reveal a local list name, existence of items, or file contents.
                        w.WriteString("summary", lines[i].Summary);
                        w.WriteEndObject();
                    }
                    w.WriteEndArray();
                });

            token.ThrowIfCancellationRequested();
            var request = new AgentCommitApprovalRequest(tool.Op, !tool.Read, false, false, null, tool.Op)
            {
                PersonalActions = lines
            };
            if (!await _commitApprovalProvider(request)) return BuildErrorJson("personal.denied");
            token.ThrowIfCancellationRequested();

            var results = new List<JsonElement>();
            foreach (var call in calls)
            {
                token.ThrowIfCancellationRequested();
                string result;
                try
                {
                    if (!ReferenceEquals(_widgetManagerProvider(), manager)) throw new InvalidOperationException();
                    var args = batch ? ResolveReferences(call.Args, results) : call.Args;
                    result = await manager.ExecutePersonalAsync(call.Tool.Op, args, call.List, _openNote, token);
                }
                catch (ArgumentException ex) { result = BuildErrorJson(ex.Message); }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    App.Log($"[PersonalMCP] {call.Tool.Op} failed ({ex.GetType().Name})");
                    result = BuildErrorJson("personal.operation_failed");
                }
                if (!batch) return result;
                using var doc = JsonDocument.Parse(result);
                results.Add(doc.RootElement.Clone());
            }

            return BuildSuccessJson(w =>
            {
                int succeeded = results.Count(row => row.GetProperty("ok").GetBoolean());
                w.WriteNumber("succeeded", succeeded);
                w.WriteNumber("failed", results.Count - succeeded);
                w.WriteStartArray("results");
                foreach (var row in results) row.WriteTo(w);
                w.WriteEndArray();
            });
        }
        catch (ArgumentException ex) { return BuildErrorJson(ex.Message); }
        catch (OperationCanceledException) { return BuildErrorJson("personal.cancelled"); }
        catch (Exception ex)
        {
            App.Log($"[PersonalMCP] {tool.Op} failed ({ex.GetType().Name})");
            return BuildErrorJson("personal.operation_failed");
        }
    }

    private static IEnumerable<(string Key, int Index)> References(PersonalInput input)
    {
        foreach (string key in new[] { "id", "todoId", "noteId" })
        {
            if (input.Read(key) is not { } id || !id.StartsWith('$')) continue;
            if (!int.TryParse(id.AsSpan(1), System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out int index))
                throw PersonalInput.Invalid("batch reference");
            yield return (key, index);
        }
    }

    private static PersonalInput ResolveReferences(PersonalInput input, List<JsonElement> results)
    {
        JsonObject? changed = null;
        foreach (var (key, index) in References(input))
        {
            if (index >= results.Count ||
                !results[index].TryGetProperty("result", out var result) ||
                !result.TryGetProperty("item", out var item) || !item.TryGetProperty("id", out var resolved))
                throw PersonalInput.Invalid("batch reference");
            changed ??= JsonNode.Parse(input.Data.GetRawText())!.AsObject();
            changed[key] = resolved.GetString();
        }
        if (changed is null) return input;
        using var doc = JsonDocument.Parse(changed.ToJsonString());
        return new(doc.RootElement.Clone());
    }
}
