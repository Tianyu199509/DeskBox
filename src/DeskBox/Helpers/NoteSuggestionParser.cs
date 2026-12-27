using System.Text.Json;
using DeskBox.Models;

namespace DeskBox.Helpers;

internal static class NoteSuggestionParser
{
    // Only exact quotations from the reviewed input can become candidates.
    // There are no model-provided actions, reminder dates, file paths or tools.
    public static IReadOnlyList<NoteAction> Parse(QuickCaptureItem note, string input, string json)
    {
        if (json.Length > 32768 || string.IsNullOrWhiteSpace(input)) return [];
        var rows = new List<NoteAction>();
        try
        {
            using var response = JsonDocument.Parse(json,new JsonDocumentOptions { MaxDepth = 6 });
            if (response.RootElement.ValueKind != JsonValueKind.Object ||
                !response.RootElement.TryGetProperty("actions",out var actions) ||
                actions.ValueKind != JsonValueKind.Array) return [];
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var row in actions.EnumerateArray())
            {
                if (rows.Count == 12) break;
                if (row.ValueKind != JsonValueKind.Object ||
                    !row.TryGetProperty("quote",out var quote) || quote.ValueKind != JsonValueKind.String ||
                    !row.TryGetProperty("task",out var task) || task.ValueKind != JsonValueKind.String) continue;
                string original = quote.GetString()!.Trim(), title = task.GetString()!.Trim();
                if (original.Length is < 2 or > 240 || title.Length is 0 or > 160 ||
                    !input.Contains(original,StringComparison.Ordinal) || title.Any(char.IsControl) ||
                    !seen.Add(title)) continue;
                string origin = NoteActions.Lines(note,[(original+" "+title,false)])[0].Origin;
                rows.Add(new(note,title,origin,Notes:original));
            }
        }
        catch (JsonException) { return []; }
        return rows;
    }
}
