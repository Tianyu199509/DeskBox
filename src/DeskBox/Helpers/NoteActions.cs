using System.Security.Cryptography;
using System.Text;
using DeskBox.Models;

namespace DeskBox.Helpers;

internal sealed record NoteAction(QuickCaptureItem Source, string Text, string Origin,
    bool Completed = false, IReadOnlyList<TodoStep>? Steps = null, string? Notes = null);
internal sealed record NoteLinkResult(string WidgetId, IReadOnlyList<TodoItem> Created, IReadOnlyList<TodoItem> Existing)
{
    internal string? FirstId => Created.FirstOrDefault()?.Id ?? Existing.FirstOrDefault()?.Id;
}

// Keep the v4 contract. A note is authoritative for its body and files. The optional
// identity fields already used by the local bridge provide retry identity for tasks.
internal static class NoteActions
{
    internal static string Root(string id) => "note/" + id;
    internal static string StepId(string parentId, string stepId) => $"step/{parentId}/{stepId}";

    internal static IReadOnlyList<NoteAction> DefaultSelection(IReadOnlyList<QuickCaptureItem> sources, string fallback)
    {
        var result = new List<NoteAction>();
        foreach (QuickCaptureItem source in sources)
        {
            if (source is null || source.IsDeleted || string.IsNullOrEmpty(source.Id) ||
                (string.IsNullOrWhiteSpace(source.Body) && string.IsNullOrWhiteSpace(source.Title) &&
                 string.IsNullOrWhiteSpace(source.Url) && (source.Attachments?.Count ?? 0) == 0)) continue;
            var parts = QuickCaptureTagParser.SplitItemsForTodoConversion(source, fallback);
            if (parts.Count == 1)
            {
                var part = parts[0];
                result.Add(new(source, part.Title, Root(source.Id), part.IsCompleted, part.Steps, part.Notes));
            }
            else
            {
                result.AddRange(Lines(source, parts.Select(part => (part.Title, part.IsCompleted))));
            }
        }
        return result;
    }

    internal static IReadOnlyList<NoteAction> Propose(QuickCaptureItem source, string fallback)
    {
        var parts = QuickCaptureTagParser.SplitForTodoConversion(source, fallback);
        if (parts.Steps.Count > 0)
            return Lines(source, parts.Steps.Select(s => (s.Text, s.IsCompleted)));
        return DefaultSelection([source], fallback);
    }

    internal static IReadOnlyList<NoteAction> Lines(QuickCaptureItem source, IEnumerable<(string Text, bool Completed)> parts)
    {
        var seen = new Dictionary<string,int>(StringComparer.Ordinal);
        var result = new List<NoteAction>();
        foreach (var (text, completed) in parts)
        {
            string trimmed = text.Trim();
            if (trimmed.Length == 0) continue;
            string hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(trimmed)));
            int ordinal = seen.GetValueOrDefault(hash);
            seen[hash] = ordinal + 1;
            result.Add(new(source, trimmed, $"{Root(source.Id)}/line/{hash}/{ordinal}", completed));
        }
        return result;
    }

    internal static NoteAction Group(IReadOnlyList<NoteAction> rows, string name) =>
        new(rows[0].Source, name.Trim(), Root(rows[0].Source.Id) + "/group/" +
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
                string.Join('\n', rows.Select(c => c.Origin).Order(StringComparer.Ordinal))))),
            Steps: rows.Select((row,i) => new TodoStep { Text = row.Text, SortOrder = i, IsCompleted = row.Completed }).ToArray());

    internal static bool Matches(NoteAction choice, TodoItem row)
    {
        if (row.IsDeleted || row.IsGeneratedOccurrence) return false;
        if (row.ExternalSource == "deskbox" && row.ExternalId == choice.Origin) return true;
        if (row.LinkedNoteIds?.Contains(choice.Source.Id) != true) return false;
        if (choice.Origin.Contains("/extra/", StringComparison.Ordinal)) return false;
        if (row.ExternalSource == "deskbox" && row.ExternalId?.StartsWith(Root(choice.Source.Id) + "/line/", StringComparison.Ordinal) == true)
            return false;
        return choice.Origin == Root(choice.Source.Id) || string.Equals(row.Text, choice.Text, StringComparison.Ordinal) ||
            row.Steps.Any(s => s.Text == choice.Text);
    }
}
