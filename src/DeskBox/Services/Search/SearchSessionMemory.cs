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
    private readonly Dictionary<string, long> _used = new(StringComparer.OrdinalIgnoreCase);
    private ITimer? _timer;
    private SearchDraft? _draft;
    private SearchPosition? _position;
    private SearchInlineScope _category;
    private double? _answer;
    private long _draftUntil, _positionUntil, _categoryUntil, _answerUntil;

    internal event Action? Changed;
    private long Now => _clock.GetTimestamp();
    private long Until(TimeSpan duration) => Now + (long)(duration.TotalSeconds * _clock.TimestampFrequency);

    internal SearchDraft? Draft { get { lock (_gate) return Now < _draftUntil ? _draft : null; } }
    internal SearchPosition? Position { get { lock (_gate) return Now < _positionUntil ? _position : null; } }
    internal SearchInlineScope Category { get { lock (_gate) return Now < _categoryUntil ? _category : SearchInlineScope.None; } }
    internal double? Answer { get { lock (_gate) return Now < _answerUntil ? _answer : null; } }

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
            _draftUntil = Until(DraftLifetime);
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
            _draftUntil = 0;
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
            _positionUntil = Until(SearchLifetime);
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
            _categoryUntil = scope == SearchInlineScope.None ? 0 : Until(SearchLifetime);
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
            _answerUntil = Until(SearchLifetime);
            if (SearchCalculatorEvaluator.TryEvaluate(expression, out _))
            {
                _position = new(expression, SearchSettingsSlice.CategoryAll, ResultSortColumn.Relevance,
                    true, SearchResultFilter.All, null, 0, 0, 0, false, false, IsCalculation: true);
                _positionUntil = _answerUntil;
            }
            Schedule();
        }
        Changed?.Invoke();
    }

    internal bool WasUsed(string? path)
    {
        lock (_gate) return path is not null && _used.TryGetValue(path, out long until) && Now < until;
    }

    internal void MarkDropped(IEnumerable<string> paths)
    {
        lock (_gate)
        {
            long until = Until(SearchLifetime);
            foreach (string path in paths)
            {
                if (IsPrivate(path)) continue;
                if (_used.Count >= 512 && !_used.ContainsKey(path))
                    _used.Remove(_used.MinBy(pair => pair.Value).Key);
                _used[path] = until;
            }
            Schedule();
        }
        Changed?.Invoke();
    }

    internal void Clear()
    {
        lock (_gate)
        {
            _draft = null;
            _position = null;
            _category = SearchInlineScope.None;
            _answer = null;
            _used.Clear();
            _draftUntil = _positionUntil = _categoryUntil = _answerUntil = 0;
            Schedule();
        }
        Changed?.Invoke();
    }

    private void Expire(object? state)
    {
        lock (_gate)
        {
            long now = Now;
            if (now >= _draftUntil) { _draft = null; _draftUntil = 0; }
            if (now >= _positionUntil) { _position = null; _positionUntil = 0; }
            if (now >= _categoryUntil) { _category = SearchInlineScope.None; _categoryUntil = 0; }
            if (now >= _answerUntil) { _answer = null; _answerUntil = 0; }
            foreach (string key in _used.Where(pair => pair.Value <= now).Select(pair => pair.Key).ToArray())
                _used.Remove(key);
            Schedule();
        }
        Changed?.Invoke();
    }

    // A single one-shot timer also evicts private references while the popup is closed.
    private void Schedule()
    {
        long next = long.MaxValue;
        void Include(long deadline) { if (deadline != 0) next = Math.Min(deadline, next); }
        Include(_draftUntil);
        Include(_positionUntil);
        Include(_categoryUntil);
        Include(_answerUntil);
        foreach (long deadline in _used.Values) Include(deadline);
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
