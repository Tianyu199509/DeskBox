using System.Globalization;
using System.Text.Json;
using DeskBox.Models;
using DeskBox.Services.CustomWidgetCapabilities;
using DeskBox.ViewModels;
using static DeskBox.Services.DeskBoxAgentBridgeServer;

namespace DeskBox.Services;

internal sealed record TodoSyncCommand(
    string Op, string? WidgetId, string? Id, string? ExternalSource, string? ExternalId,
    string? Text, bool? Completed, TodoPriority? Priority, bool ChangeDue, DateTimeOffset? Due,
    bool IncludeDeleted, string? IfUpdatedAt, bool Session)
{
    internal static readonly string[] Operations = ["todo.list", "todo.add", "todo.update", "todo.remove"];

    // Both transports use this allowlist. Never deserialize arbitrary TodoItem properties.
    internal static IEnumerable<(string Name, string Type)> Fields(string op)
    {
        yield return ("widgetId", "string");
        if (op != "todo.add") yield return ("id", "string");
        yield return ("externalSource", "string");
        yield return ("externalId", "string");
        if (op != "todo.remove") yield return ("completed", "boolean");
        if (op == "todo.list") yield return ("includeDeleted", "boolean");
        else
        {
            yield return ("ifUpdatedAt", "string");
            if (op != "todo.remove")
            {
                yield return ("text", "string");
                yield return ("dueIso", "string");
                yield return ("priority", "string");
            }
        }
    }

    internal static TodoSyncCommand Parse(string op, JsonElement root)
    {
        var known = Fields(op).ToDictionary(x => x.Name, x => x.Type);
        known.Add("session", "boolean");
        known.Add("op", "string");
        foreach (var prop in root.EnumerateObject())
        {
            if (!known.Remove(prop.Name, out string? type) ||
                (type == "boolean" ? prop.Value.ValueKind is not (JsonValueKind.True or JsonValueKind.False)
                    : prop.Value.ValueKind != JsonValueKind.String))
                throw new ArgumentException($"Unknown, duplicate or malformed property: {prop.Name}.");
        }

        string? Read(string key, int max = 256)
        {
            if (!root.TryGetProperty(key, out var val)) return null;
            string s = val.GetString()!.Trim();
            if (s.Length == 0 || s.Length > max || s.Any(char.IsControl))
                throw new ArgumentException($"Invalid {key}. Use 1..{max} characters on one line.");
            return s;
        }
        bool? Bool(string key) => root.TryGetProperty(key, out var val) ? val.GetBoolean() : null;

        string? id = Read("id"), source = Read("externalSource", 100), external = Read("externalId");
        if ((external is not null && source is null) || (op != "todo.list" && (source is null) != (external is null)))
            throw new ArgumentException("Use externalSource and externalId together.");
        if (op is "todo.update" or "todo.remove" && (id is null) == (external is null))
            throw new ArgumentException("Specify exactly one identity: id or externalSource + externalId.");
        string? text = Read("text", 2048), rawDate = Read("dueIso"), version = Read("ifUpdatedAt");
        if (op == "todo.add" && text is null) throw new ArgumentException("text is required.");
        if (op == "todo.add" && version is not null && external is null)
            throw new ArgumentException("ifUpdatedAt requires an existing item.");
        DateTimeOffset? due = null;
        if (rawDate is not (null or "clear"))
        {
            if (!DateTime.TryParseExact(rawDate, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
                || date.Year is < 1900 or > 9998)
                throw new ArgumentException("dueIso must be yyyy-MM-dd or clear.");
            due = new DateTimeOffset(date);
        }
        TodoPriority? priority = Read("priority") switch
        {
            null => null, "normal" => TodoPriority.Normal, "medium" => TodoPriority.Medium, "high" => TodoPriority.High,
            _ => throw new ArgumentException("priority must be normal, medium or high.")
        };
        if (op == "todo.update" && text is null && priority is null && rawDate is null && Bool("completed") is null)
            throw new ArgumentException("Supply text, priority, dueIso or completed.");
        return new(op, Read("widgetId"), id, source, external, text, Bool("completed"), priority,
            rawDate is not null, due, Bool("includeDeleted") == true, version, Bool("session") == true);
    }

    private bool Matches(TodoItem item) =>
        (Id is null || item.Id == Id) && (ExternalSource is null || item.ExternalSource == ExternalSource) &&
        (ExternalId is null || item.ExternalId == ExternalId);

    internal async Task<string> ApplyAsync(TodoWidgetViewModel vm)
    {
        if (vm.IsDisposed || !vm.IsInitialized) return BuildErrorJson("todo.unavailable");
        var matches = vm.SyncItems.Where(Matches);
        if (Op == "todo.list")
        {
            return BuildSuccessJson(w =>
            {
                w.WriteString("widgetId", vm.WidgetId);
                w.WriteStartArray("items");
                foreach (var row in matches)
                {
                    if (row.IsDeleted ? IncludeDeleted && Completed is null : Completed is null || row.IsCompleted == Completed)
                        WriteItem(w, row);
                }
                w.WriteEndArray();
            });
        }

        if (vm.SyncReadOnly) return BuildErrorJson("todo.read_only");
        TodoItem[] found = Id is null && ExternalId is null ? [] : matches.Take(2).ToArray();
        if (found.Length > 1) return BuildErrorJson("todo.ambiguous_key");
        TodoItem? item = found.FirstOrDefault();
        if (item?.IsDeleted == true)
            return Op == "todo.remove" ? Result(vm.WidgetId, item, false) : BuildErrorJson("todo.deleted");
        if (IfUpdatedAt is not null && item?.UpdatedAt.ToString("O") != IfUpdatedAt)
            return BuildErrorJson("todo.conflict: re-read updatedAt before retrying.");
        if (item is null)
        {
            if (Op != "todo.add") return BuildErrorJson("todo.not_found");
            string newId = Guid.NewGuid().ToString("N");
            if (!await vm.AddExternalItemAsync(Text!, Due, Priority ?? TodoPriority.Normal,
                newId, ExternalSource, ExternalId, Completed ?? false))
                return BuildErrorJson("todo.invalid_item");
            return Result(vm.WidgetId, vm.SyncItems.First(x => x.Id == newId), true);
        }

        if (Op == "todo.remove")
        {
            if (!await vm.RemoveExternalItemAsync(item.Id) || !item.IsDeleted)
                return BuildErrorJson("todo.remove_failed");
            return Result(vm.WidgetId, item, true);
        }

        bool updateDue = ChangeDue && (item.HasDueTime && item.DueDate.HasValue ||
            item.DueDate?.LocalDateTime.Date != Due?.LocalDateTime.Date);
        TodoPriority? priority = Priority?.ToString().ToLowerInvariant() == TodoCapabilityMutations.ResolvePriorityString(item)
            ? null : Priority;
        bool? completed = Completed == item.IsCompleted ? null : Completed;
        string? text = item.Text == Text ? null : Text;
        if (text is null && !updateDue && priority is null && completed is null)
            return Result(vm.WidgetId, item, false);
        if (!await vm.UpdateExternalItemAsync(item.Id, text, Due, updateDue, priority, completed))
            return BuildErrorJson("todo.update_failed");
        return Result(vm.WidgetId, item, true);
    }

    private static string Result(string widgetId, TodoItem item, bool changed) => BuildSuccessJson(w =>
    {
        w.WriteString("widgetId", widgetId);
        w.WriteBoolean("changed", changed);
        w.WritePropertyName("item");
        WriteItem(w, item);
    });

    private static void WriteItem(Utf8JsonWriter w, TodoItem item)
    {
        w.WriteStartObject();
        w.WriteString("id", item.Id);
        w.WriteString("externalSource", item.ExternalSource);
        w.WriteString("externalId", item.ExternalId);
        w.WriteString("updatedAt", item.UpdatedAt.ToString("O"));
        w.WriteBoolean("deleted", item.IsDeleted);
        if (!item.IsDeleted)
        {
            w.WriteString("text", item.Text);
            w.WriteBoolean("completed", item.IsCompleted);
            w.WriteString("priority", TodoCapabilityMutations.ResolvePriorityString(item));
            w.WriteString("dueIso", item.DueDate?.ToLocalTime().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
            if (item.DueDate.HasValue && item.HasDueTime) w.WriteString("dueAt", item.DueDate.Value);
        }
        w.WriteEndObject();
    }
}
