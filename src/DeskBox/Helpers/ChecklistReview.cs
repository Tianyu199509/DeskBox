using System.Security.Cryptography;
using System.Text;
using DeskBox.Models;
using DeskBox.Services;
using Markdig.Extensions.TaskLists;
using Markdig.Syntax;

namespace DeskBox.Helpers;

internal sealed record ChecklistEdit(int Position, string Label, bool Done);
internal sealed record ChecklistReview(QuickCaptureItem Source, IReadOnlyList<ChecklistEdit> Edits, bool Conflict)
{
    // Fingerprint everything except the single mark in each actual Markdown
    // checkbox. Formatting, order, line endings and code fences are material.
    // The full, unmasked body and UpdatedAt are checked again at commit time.
    private static (string? Fingerprint, Dictionary<string, int> Positions) Map(QuickCaptureItem note)
    {
        var positions = new Dictionary<string, int>(StringComparer.Ordinal);
        if (note.ContentFormat != TextContentFormat.Markdown ||
            note.Body.Length > MarkdownDocumentService.MaxCharacters ||
            !note.Body.Contains('[', StringComparison.Ordinal))
            return (null, positions);
        var parsed = new MarkdownDocumentService().Parse(note.Body);
        if (parsed.WasTruncated || parsed.Source != note.Body) return (null, positions);
        char[] chars = note.Body.ToCharArray();
        foreach (var node in parsed.Document.Descendants<TaskList>())
        {
            var span = node.Span;
            if (span.Length != 3 || span.Start < 0 || span.End >= chars.Length ||
                chars[span.Start] != '[' || chars[span.End] != ']' ||
                chars[span.Start + 1] is not (' ' or 'x' or 'X')) return (null, positions);
            int from = span.End + 1;
            int length = note.Body.AsSpan(from).IndexOfAny('\r', '\n');
            string text = note.Body.AsSpan(from, length < 0 ? chars.Length - from : length).Trim().ToString();
            if (text.Length == 0) continue;
            if (!positions.TryAdd(text, span.Start + 1)) positions[text] = -1;
            chars[span.Start + 1] = ' ';
        }
        return (positions.Count == 0 ? null : Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(chars))), positions);
    }

    internal static string? Fingerprint(QuickCaptureItem note) => Map(note).Fingerprint;

    internal static ChecklistReview Prepare(QuickCaptureItem note, IReadOnlyList<TodoItem> tasks)
    {
        var (fingerprint, positions) = Map(note);
        string prefix = NoteActions.Root(note.Id);
        var edits = new Dictionary<int, ChecklistEdit>();
        bool conflict = false;
        void Compare(string text, bool completed)
        {
            if (!positions.TryGetValue(text, out int pos) || pos < 0)
            {
                conflict = true;
                return;
            }
            if (edits.TryGetValue(pos, out var prior) && prior.Done != completed) conflict = true;
            edits[pos] = new(pos, text, completed);
        }
        foreach (var task in tasks)
        {
            if (task.IsDeleted || task.IsGeneratedOccurrence || task.ExternalSource != "deskbox" ||
                task.ExternalId is not { } key || task.LinkedNoteIds?.Contains(note.Id) != true ||
                task.ChecklistSourceFingerprint is null || !key.StartsWith(prefix + "/", StringComparison.Ordinal)) continue;
            if (task.ChecklistSourceFingerprint != fingerprint || fingerprint is null)
            {
                conflict = true;
                continue;
            }
            if (key.StartsWith(prefix + "/line/", StringComparison.Ordinal))
            {
                var action = NoteActions.Lines(note, [(task.Text, task.IsCompleted)]).FirstOrDefault();
                if (action?.Origin != key) conflict = true;
                else Compare(task.Text, task.IsCompleted);
            }
            else if (key.StartsWith(prefix + "/group/", StringComparison.Ordinal))
            {
                var rows = NoteActions.Lines(note, task.Steps.Select(s => (s.Text, s.IsCompleted)));
                if (rows.Count == 0 || NoteActions.Group(rows, task.Text).Origin != key) conflict = true;
                else foreach (var row in rows) Compare(row.Text, row.Completed);
            }
        }
        return new(note, edits.Values.Where(edit => (note.Body[edit.Position] != ' ') != edit.Done)
            .OrderBy(edit => edit.Position).ToArray(), conflict);
    }

    internal string Apply()
    {
        if (Conflict || Edits.Count == 0) return Source.Body;
        char[] chars = Source.Body.ToCharArray();
        foreach (var edit in Edits) chars[edit.Position] = edit.Done ? 'x' : ' ';
        return new string(chars);
    }
}
