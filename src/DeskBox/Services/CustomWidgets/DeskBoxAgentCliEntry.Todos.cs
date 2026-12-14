using System.Text.Json;

namespace DeskBox.Services;

public static partial class DeskBoxAgentCliEntry
{
    private static void WriteTodoTools(Utf8JsonWriter writer)
    {
        foreach (string op in TodoSyncCommand.Operations)
        {
            string operation = op switch
            {
                "todo.list" => "Read enabled Todo tasks. Omit completed for both. includeDeleted includes retained tombstones. If multiple lists exist, choose a returned widgetId and call again.",
                "todo.add" => "Create with text. Supplying externalSource + externalId upserts within this widget, preserving omitted fields. Never match by title.",
                "todo.update" => "Patch the task by id OR externalSource + externalId. Set completed true/false explicitly. Omitted fields are preserved.",
                _ => "Delete the task by id OR externalSource + externalId. Retained tombstones make retries safe."
            };
            writer.WriteStartObject();
            writer.WriteString("name", "deskbox_" + op.Replace('.', '_'));
            writer.WriteString("description", operation + " Requires DeskBox approval. ifUpdatedAt (writes) checks the exact updatedAt from list. dueIso: yyyy-MM-dd or clear. priority: normal, medium, high.");
            writer.WriteStartObject("inputSchema");
            writer.WriteString("type", "object");
            writer.WriteBoolean("additionalProperties", false);
            if (op == "todo.add")
            {
                writer.WriteStartArray("required");
                writer.WriteStringValue("text");
                writer.WriteEndArray();
            }
            writer.WriteStartObject("properties");
            foreach (var field in TodoSyncCommand.Fields(op))
            {
                writer.WriteStartObject(field.Name);
                writer.WriteString("type", field.Type);
                if (field.Name == "priority")
                {
                    writer.WriteStartArray("enum");
                    foreach (string level in new[] { "normal", "medium", "high" }) writer.WriteStringValue(level);
                    writer.WriteEndArray();
                }
                writer.WriteEndObject();
            }
            writer.WriteEndObject();
            writer.WriteEndObject();
            WriteToolAnnotations(writer, readOnlyHint: op == "todo.list", destructiveHint: op != "todo.list",
                idempotentHint: op != "todo.add");
            writer.WriteEndObject();
        }
    }
}
