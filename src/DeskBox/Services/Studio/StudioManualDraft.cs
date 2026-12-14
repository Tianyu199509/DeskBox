using System.Text.Json.Nodes;
using DeskBox.Models;
using DeskBox.Services.Studio;

namespace DeskBox.Services;

/// <summary>One undo history for the authored layout and its translated labels.</summary>
internal sealed class StudioManualDraft(WidgetVisualEdit edit, string culture)
{
    private sealed record Snapshot(JsonObject Graph, CustomWidgetLocaleCatalog? Locales, string Selection);

    private readonly List<Snapshot> _undo = [];
    private readonly List<Snapshot> _redo = [];
    private CustomWidgetLocaleCatalog? _locales = edit.Source.Locales;
    private string? _typing;
    internal string Culture { get; } = CustomWidgetLocaleCatalog.NormalizeLocaleFileCode(culture);
    internal bool CanUndo => _undo.Count > 0;
    internal bool CanRedo => _redo.Count > 0;
    internal bool HasChanges => edit.Changes().Count > 0 ||
        (!ReferenceEquals(_locales, edit.Source.Locales) && _locales?.ComputeSha256() != edit.Source.Locales?.ComputeSha256());

    internal WidgetPreviewBundle Build() => edit.Build(null, _locales);

    private Snapshot Capture(string selected) => new(edit.Document.DeepClone().AsObject(), _locales, selected);

    internal void EndTyping() => _typing = null;

    private void Remember(Snapshot? before, string? group)
    {
        if (before is not null)
        {
            if (ReferenceEquals(before.Locales, _locales) && JsonNode.DeepEquals(before.Graph, edit.Document)) return;
            if (_undo.Count >= 24) _undo.RemoveAt(0);
            _undo.Add(before);
        }
        _typing = group;
        _redo.Clear();
    }

    internal void Update(string selected, Action action, string? typingField = null)
    {
        string? group = typingField is null ? null : selected + "/" + typingField;
        var before = group is not null && _typing == group ? null : Capture(selected);
        action();
        Remember(before, group);
    }

    internal string Change(string selected, Func<string> operation)
    {
        var before = Capture(selected);
        try
        {
            string next = operation();
            Build();
            Remember(before, null);
            return next;
        }
        catch
        {
            edit.Restore(before.Graph);
            _locales = before.Locales;
            throw;
        }
    }

    internal string? Travel(string selected, bool forward)
    {
        var from = forward ? _redo : _undo;
        var to = forward ? _undo : _redo;
        if (from.Count == 0) return null;
        EndTyping();
        to.Add(Capture(selected));
        var saved = from[^1];
        from.RemoveAt(from.Count - 1);
        edit.Restore(saved.Graph);
        _locales = saved.Locales;
        return saved.Selection;
    }

    internal bool TryReadTranslation(string? raw, out string key, out string value)
    {
        key = value = "";
        if (_locales is null || !StudioManifestInspector.TryExtractPureI18nKey(raw, out string name) ||
            !_locales.Locales.TryGetValue(Culture, out var labels) || !labels.TryGetValue(name, out var text))
            return false;
        // Do not turn a shared translation into an unintended bulk edit.
        int hits = 0;
        bool IsShared(JsonNode? node)
        {
            if (node is JsonObject obj) return obj.Any(p => IsShared(p.Value));
            if (node is JsonArray array) return array.Any(IsShared);
            if (node is not JsonValue scalar || !scalar.TryGetValue<string>(out var str)) return false;
            string token = "$i18n." + name;
            int at = 0;
            while ((at = str.IndexOf(token, at, StringComparison.Ordinal)) >= 0)
            {
                at += token.Length;
                if (at < str.Length && (char.IsLetterOrDigit(str[at]) || str[at] is '_' or '-' or '.')) continue;
                if (++hits > 1) return true;
            }
            return false;
        }
        if (IsShared(edit.Document)) return false;
        key = name;
        value = text;
        return true;
    }

    internal void SetTranslation(string key, string value)
    {
        if (value.Length > 1024 || value.Contains("${", StringComparison.Ordinal) ||
            _locales is null || !_locales.Locales.TryGetValue(Culture, out var labels) || !labels.ContainsKey(key))
            throw new ArgumentException("Expected an existing translated label and literal text.");
        if (labels[key] != value)
            _locales = CustomWidgetManifestCompatibility.WithUpdatedLocaleKey(_locales, key, value, Culture);
    }
}
