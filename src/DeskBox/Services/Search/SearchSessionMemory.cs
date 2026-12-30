using DeskBox.Models;

namespace DeskBox.Services;

internal sealed record SearchDraft(WidgetKind Kind, string Body, int Caret,
    Helpers.TodoScheduleDraft? Schedule = null, string? Prefix = null);

internal sealed record SearchPosition(
    string Query, string TabId, ResultSortColumn Sort, bool Ascending, SearchResultFilter Filter,
    string? SelectedIdentity, int SelectedIndex, int LoadedFiles, double ScrollOffset,
    bool ShowDetails, bool ShowSortHeader, bool IsCalculation = false);

/// <summary>Process-local state shared by successive popup windows. Never serialize results, drafts or drag sessions.</summary>
internal sealed class SearchSessionMemory(TimeProvider? clock = null)
{
    private static readonly TimeSpan DraftLifetime = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan SearchLifetime = TimeSpan.FromMinutes(3);
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly object _gate = new();
    private readonly record struct Expiry(long Until, long Version);
    private readonly Dictionary<string, Expiry> _used = new(StringComparer.OrdinalIgnoreCase);
    private ITimer? _timer;
    private SearchDraft? _draft;
    private SearchPosition? _position;
    private SearchInlineScope _category;
    private double? _answer;
    private long _version;
    private Expiry _draftExpiry, _positionExpiry, _categoryExpiry, _answerExpiry;

    internal event Action? Changed;
    private long Now => _clock.GetTimestamp();
    private Expiry Lifetime(TimeSpan duration) =>
        new(Now + (long)(duration.TotalSeconds * _clock.TimestampFrequency), _version);

    internal SearchDraft? Draft { get { lock (_gate) return Now < _draftExpiry.Until ? _draft : null; } }
    internal SearchPosition? Position { get { lock (_gate) return Now < _positionExpiry.Until ? _position : null; } }
    internal SearchInlineScope Category { get { lock (_gate) return Now < _categoryExpiry.Until ? _category : SearchInlineScope.None; } }
    internal double? Answer { get { lock (_gate) return Now < _answerExpiry.Until ? _answer : null; } }

    internal static bool IsPrivate(string? text)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Length > 32768) return true;
        try
        {
            if (ClipboardClassifier.IsHighConfidenceSecret(text)) return true;
        }
        catch (System.Text.RegularExpressions.RegexMatchTimeoutException)
        {
            return true;
        }

        string value = text.Trim();
        if (value.Length is >= 4 and <= 8 && value.All(char.IsDigit)) return true;
        return value.Contains("://", StringComparison.Ordinal) ||
               value.Contains("验证码", StringComparison.Ordinal) ||
               value.Contains("密码", StringComparison.Ordinal) ||
               value.Contains("password", StringComparison.OrdinalIgnoreCase) ||
               value.Contains("passcode", StringComparison.OrdinalIgnoreCase) ||
               value.Contains("bearer ", StringComparison.OrdinalIgnoreCase) ||
               value.Contains("otp:", StringComparison.OrdinalIgnoreCase) ||
               value.Contains("token=", StringComparison.OrdinalIgnoreCase);
    }

    internal static bool CanRememberQuery(string? query)
    {
        if (IsPrivate(query) || query!.Length > 512) return false;
        var parsed = SearchQuerySyntaxParser.Parse(query);
        if (parsed.IsLiteral)
        {
            // Quotes and the entry prefix can disguise a private draft, e.g.
            // a digits-only code. A leading plus here is not calculator input.
            SearchQuerySyntaxParser.SplitQuickCreateInput(parsed.EffectiveQuery, out var body, preferCalculator: false);
            if (IsPrivate(body)) return false;
        }
        return parsed.Scope != SearchInlineScope.Clipboard &&
               !parsed.IsQuickNoteIntent && !parsed.IsQuickTodoIntent &&
               !IsPrivate(parsed.EffectiveQuery);
    }

    internal bool MatchesDraft(string? text) =>
        Draft is { } draft && string.Equals(draft.Body.Trim(), text?.Trim(), StringComparison.Ordinal);

    internal void RememberDraft(WidgetKind kind, string body, int caret,
        Helpers.TodoScheduleDraft? schedule = null, string? prefix = null)
    {
        if (kind is not (WidgetKind.Todo or WidgetKind.QuickCapture) || IsPrivate(body)) return;
        lock (_gate)
        {
            _draft = new(kind, body, Math.Clamp(caret, 0, body.Length), schedule?.Snapshot(), prefix);
            _draftExpiry = Lifetime(DraftLifetime);
            Schedule();
        }
        Changed?.Invoke();
    }

    internal void DiscardDraft(WidgetKind? kind = null)
    {
        lock (_gate)
        {
            if (_draft is null || (kind.HasValue && _draft.Kind != kind)) return;
            _draft = null;
            _draftExpiry = default;
            Schedule();
        }
        Changed?.Invoke();
    }

    internal void RememberPosition(SearchPosition position)
    {
        if (!CanRememberQuery(position.Query) ||
            position.TabId == SearchSettingsSlice.CategoryClipboard ||
            position.SelectedIdentity?.StartsWith("clipboard:", StringComparison.OrdinalIgnoreCase) == true)
            return;
        lock (_gate)
        {
            if (_draft?.Body.Trim() == position.Query.Trim()) return;
            _position = position;
            _positionExpiry = Lifetime(SearchLifetime);
            Schedule();
        }
        Changed?.Invoke();
    }

    internal void RememberCategory(SearchInlineScope scope)
    {
        if (scope is not (SearchInlineScope.None or SearchInlineScope.Files or SearchInlineScope.Folders or
            SearchInlineScope.Apps or SearchInlineScope.Images or SearchInlineScope.Documents or
            SearchInlineScope.Music or SearchInlineScope.Videos or SearchInlineScope.Archives)) return;
        lock (_gate)
        {
            _category = scope;
            _categoryExpiry = scope == SearchInlineScope.None ? default : Lifetime(SearchLifetime);
            Schedule();
        }
        Changed?.Invoke();
    }

    internal void AcceptCalculation(string expression, double answer)
    {
        if (!double.IsFinite(answer) || IsPrivate(expression)) return;
        lock (_gate)
        {
            // Freeze the previous operand so restoring "ans * 2" does not double it again.
            if (_answer is double previous && expression.Contains("ans", StringComparison.OrdinalIgnoreCase))
            {
                string literal = previous.ToString("R", System.Globalization.CultureInfo.InvariantCulture);
                expression = expression.Replace("ans", $"({literal})", StringComparison.OrdinalIgnoreCase);
            }
            _answer = answer;
            _answerExpiry = Lifetime(SearchLifetime);
            if (SearchCalculatorEvaluator.TryEvaluate(expression, out _))
            {
                _position = new(expression, SearchSettingsSlice.CategoryAll, ResultSortColumn.Relevance,
                    true, SearchResultFilter.All, null, 0, 0, 0, false, false, IsCalculation: true);
                _positionExpiry = _answerExpiry;
            }
            Schedule();
        }
        Changed?.Invoke();
    }

    internal bool WasUsed(string? path)
    {
        lock (_gate) return path is not null && _used.TryGetValue(path, out var expiry) && Now < expiry.Until;
    }

    internal void MarkDropped(IEnumerable<string> paths)
    {
        lock (_gate)
        {
            var expiry = Lifetime(SearchLifetime);
            foreach (string path in paths)
            {
                if (IsPrivate(path)) continue;
                if (_used.Count >= 512 && !_used.ContainsKey(path))
                    _used.Remove(_used.MinBy(pair => pair.Value.Until).Key);
                _used[path] = expiry;
            }
            Schedule();
        }
        Changed?.Invoke();
    }

    // Capture a boundary, not draft text or file paths. A successful disk clear
    // expires only entries that existed at the click, even within one clock tick.
    internal long BeginClear()
    {
        lock (_gate) return _version++;
    }

    internal void Clear() => ClearThrough(long.MaxValue);

    internal void ClearThrough(long version)
    {
        lock (_gate) RemoveWhere(expiry => expiry.Version <= version);
        Changed?.Invoke();
    }

    private void Expire(object? state)
    {
        lock (_gate)
        {
            long now = Now;
            RemoveWhere(expiry => now >= expiry.Until);
        }
        Changed?.Invoke();
    }

    private void RemoveWhere(Func<Expiry, bool> remove)
    {
        if (remove(_draftExpiry)) { _draft = null; _draftExpiry = default; }
        if (remove(_positionExpiry)) { _position = null; _positionExpiry = default; }
        if (remove(_categoryExpiry)) { _category = SearchInlineScope.None; _categoryExpiry = default; }
        if (remove(_answerExpiry)) { _answer = null; _answerExpiry = default; }
        foreach (string key in _used.Where(pair => remove(pair.Value)).Select(pair => pair.Key).ToArray())
            _used.Remove(key);
        Schedule();
    }

    // A single one-shot timer also evicts private references while the popup is closed.
    private void Schedule()
    {
        long next = long.MaxValue;
        void Include(long deadline) { if (deadline != 0) next = Math.Min(deadline, next); }
        Include(_draftExpiry.Until);
        Include(_positionExpiry.Until);
        Include(_categoryExpiry.Until);
        Include(_answerExpiry.Until);
        foreach (var expiry in _used.Values) Include(expiry.Until);
        if (next == long.MaxValue)
        {
            _timer?.Dispose();
            _timer = null;
            return;
        }

        var delay = _clock.GetElapsedTime(Now, next);
        if (delay < TimeSpan.FromMilliseconds(1)) delay = TimeSpan.FromMilliseconds(1);
        _timer ??= _clock.CreateTimer(Expire, null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        _timer.Change(delay, Timeout.InfiniteTimeSpan);
    }
}
