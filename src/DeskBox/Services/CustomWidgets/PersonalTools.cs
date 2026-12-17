using System.Text.Json;

namespace DeskBox.Services;

/// <summary>One allowlist for MCP discovery, stdio, and the independently validated desktop pipe.</summary>
internal sealed record PersonalTool(string Op, string Description, string Fields, string Required = "", bool Read = false)
{
    internal string Name => "deskbox_" + Op.Replace('.', '_');
    internal string Key => "CustomWidget.TodoBridge." + (Op.StartsWith("todo.", StringComparison.Ordinal)
        ? Op[5..] : Op.Replace('.', '_'));
    internal string[] Arguments { get; } = Fields.Split(' ', StringSplitOptions.RemoveEmptyEntries);
    internal string[] Mandatory { get; } = Required.Split(' ', StringSplitOptions.RemoveEmptyEntries);
}

internal static class PersonalTools
{
    internal const int MaxBatch = 32;
    private const string Identity = "id externalSource externalId";
    private const string Target = "widgetId " + Identity;
    private const string Write = " ifUpdatedAt";
    private const string Sync = "externalSource externalId";
    private const string Search = " q createdFrom createdTo updatedSince limit offset includeDeleted";
    private const string Files = " addAttachments removeAttachmentIds";
    private const string TaskFields = " text completed priority important color dueIso dueAt reminderMinutes snoozeUntil recurrence intervalDays weekdays notes steps position";
    private const string NoteFields = " title body format url tags pinned archived appearance position imageBase64";
    private const string Selector = " Use id or the pair externalSource + externalId. Use ifUpdatedAt from a fresh read for edits.";
    private const string TaskHelp = " Specify widgetId when several lists exist. dueIso is a local day, dueAt an ISO timestamp with offset. Use clear to remove dates. Supply the complete steps array to change steps.";

    internal static readonly PersonalTool[] All =
    [
        new("todo.list", "List enabled lists or task summaries. No notes or file contents. For multiple lists, select a widgetId and repeat. Dates are inclusive local days.",
            Target + Search + " completed priority important overdue dueFrom dueTo", Read: true),
        new("todo.add", "Create task. A stable external pair upserts within one list. Omitted fields are preserved." + TaskHelp,
            "widgetId " + Sync + TaskFields + Write + Files, "text"),
        new("todo.update", "Patch task, set completion, schedule, steps, notes or attachments." + Selector + TaskHelp,
            Target + TaskFields + Write + Files),
        new("todo.remove", "Soft delete one task. Also removes its deferred occurrence if applicable." + Selector, Target + Write),
        new("todo.get", "Get one task with steps, notes, links and attachment metadata. Use id or external pair.", Target, Read: true),
        new("todo.restore", "Restore a retained MCP deletion during the undo window in the same host process." + Selector, Target + Write),
        new("note.search", "Search notes by title, body, URL or tag. Returns summaries only. Does not search clipboard history.",
            Identity + Search + " pinned archived tag type", Read: true),
        new("note.get", "Read one note, including its text, tags and attachment metadata. Use id or external pair.", Identity, Read: true),
        new("note.create", "Create a note with body, title, HTTP(S) url or imageBase64. Stable external pair upserts, preserving omitted fields.",
            Sync + NoteFields + Write + Files),
        new("note.update", "Patch a note. bodyMode selects replace, append, prepend, insertBefore, insertAfter or replaceText. Targeted edits require a unique anchor. Prefer ifUpdatedAt." + Selector,
            Identity + NoteFields + Write + Files + " bodyMode anchor clearImage"),
        new("note.remove", "Soft delete one note, with temporary in-memory undo." + Selector, Identity + Write),
        new("note.restore", "Restore a retained MCP note deletion during the undo window in this process." + Selector, Identity + Write),
        new("note.open", "Show an existing note in its native desktop window. Optional alwaysOnTop.", Identity + " alwaysOnTop"),
        new("note.merge", "Combine active notes in ids order into one new note. Original notes remain intact. A new external pair makes retries safe.",
            "ids title separator " + Sync, "ids"),
        new("note.split", "Create new text notes at literal separator boundaries. Keep the source intact. With an external pair the output IDs use numbered suffixes.",
            "id separator externalSource externalId ifUpdatedAt", "id separator"),
        new("todo_note.link", "Link or unlink existing records. fromNote creates a linked task, fromTodo creates a linked Markdown note. list returns matching links in one enabled list. Sources are retained.",
            "widgetId action todoId noteId text title ifUpdatedAt externalSource externalId", "action"),
        new("todo_note.attachment", "Read one managed attachment after separate approval. Use its attachmentId, or image for a note's main image. Linked paths are not exposed.",
            "widgetId kind id attachmentId", "kind id attachmentId", true),
        new("todo_note.batch", "Preview or apply 1–32 mutations after one approval. operations are {op, arguments}, e.g. {op:'todo.add', arguments:{text:'Call'}}. No reads, windows or nested batches. $0, $1 etc. in id/todoId/noteId refer to earlier results. Independent results, not an atomic transaction.",
            "operations preview", "operations")
    ];

    internal static PersonalTool? ByOp(string op) => All.FirstOrDefault(t => t.Op == op);
    internal static PersonalTool? ByName(string name) => All.FirstOrDefault(t => t.Name == name);

    internal static bool CanBatch(string op) => ByOp(op) is { Read: false } &&
        op is not ("todo_note.batch" or "note.open" or "note.split" or "note.merge");

    internal static string Type(string key) => key switch
    {
        "important" or "completed" or "overdue" or "includeDeleted" or "pinned" or "archived" or "alwaysOnTop" or "preview" or "clearImage" => "boolean",
        "reminderMinutes" or "position" or "intervalDays" or "limit" or "offset" => "integer",
        "steps" or "tags" or "weekdays" or "addAttachments" or "removeAttachmentIds" or "operations" or "ids" => "array",
        _ => "string"
    };

    internal static string[] Choices(string key) => key switch
    {
        "priority" => ["normal", "medium", "high"],
        "color" => ["red","orange","yellow","green","blue","purple","teal","pink","clear"],
        "recurrence" => ["none","daily","weekly","monthly","weekdays"],
        "format" => ["plain","markdown"],
        "appearance" => ["default","paper","stickyYellow","rose","mint","mistBlue"],
        "type" => ["text","link","image","todo"],
        "kind" => ["todo","note"],
        "bodyMode" => ["replace","append","prepend","insertBefore","insertAfter","replaceText"],
        "action" => ["link","unlink","fromNote","fromTodo","list"],
        _ => []
    };

    internal static string? Hint(string key) => key switch
    {
        "dueIso" or "dueFrom" or "dueTo" or "createdFrom" or "createdTo" => "Local calendar day YYYY-MM-DD. Clear a due date with clear.",
        "dueAt" or "snoozeUntil" or "updatedSince" => "ISO 8601 with timezone, e.g. 2027-01-12T15:00:00+08:00. Use clear to remove a schedule.",
        "reminderMinutes" => "Minutes before due, 0–10080. -1 disables, -2 uses the app default.",
        "intervalDays" => "Every 1–365 days, for daily recurrence.",
        "weekdays" => "Weekly repeat days as integers. Sunday=0 through Saturday=6.",
        "position" => "Zero-based position in the list or note pin group.",
        "ifUpdatedAt" => "Optimistic concurrency check. Use the exact updatedAt value from the item.",
        "limit" => "Page size 1–200. Follow nextOffset when present.",
        "q" => "Case-insensitive literal search.",
        "clearImage" => "Remove a note’s main image, keeping other fields. The note must retain some content.",
        "imageBase64" => "PNG or JPEG bytes, base64 encoded without a data URL.",
        "addAttachments" => "Append named files from supplied bytes. No local paths. Up to 2 MiB total.",
        "tags" => "Full tag list. Nested tags use /.",
        "steps" => "Full ordered list. Keep the returned id for each existing step.",
        _ => null
    };

    internal static void Validate(PersonalTool tool, JsonElement input, bool pipe = false)
    {
        if (input.ValueKind != JsonValueKind.Object) throw new ArgumentException("Expected an arguments object.");
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var p in input.EnumerateObject())
        {
            if (!seen.Add(p.Name)) throw new ArgumentException("Duplicate argument.");
            if (pipe && p.Name == "op" && p.Value.ValueKind == JsonValueKind.String && p.Value.GetString() == tool.Op) continue;
            if (pipe && p.Name == "session" && tool.Op is "todo.list" or "todo.add" or "todo.update" or "todo.remove" &&
                p.Value.ValueKind is JsonValueKind.True or JsonValueKind.False) continue;
            if (!tool.Arguments.Contains(p.Name)) throw new ArgumentException("Unsupported argument.");
            bool valid = Type(p.Name) switch
            {
                "boolean" => p.Value.ValueKind is JsonValueKind.True or JsonValueKind.False,
                "integer" => p.Value.ValueKind == JsonValueKind.Number && p.Value.TryGetInt32(out _),
                "array" => p.Value.ValueKind == JsonValueKind.Array,
                _ => p.Value.ValueKind == JsonValueKind.String
            };
            if (!valid) throw new ArgumentException($"Invalid {p.Name} type.");
            var choices = Choices(p.Name);
            if (choices.Length > 0 && !choices.Contains(p.Value.GetString())) throw new ArgumentException($"Invalid {p.Name}.");
        }
        foreach (string key in tool.Mandatory)
            if (!seen.Contains(key)) throw new ArgumentException($"Missing {key}.");
    }
}
