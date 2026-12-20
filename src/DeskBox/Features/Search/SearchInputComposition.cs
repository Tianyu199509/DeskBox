namespace DeskBox.Features.Search;

/// <summary>
/// Keep the popup on its current results while TSF owns the text. The text
/// immediately preceding preedit may itself still be waiting on debounce.
/// </summary>
internal sealed class SearchInputComposition
{
    private string? _originalText;
    private bool _pendingDebounce;
    internal int Generation { get; private set; }
    internal bool Holding => _originalText is not null;

    internal void Begin(string text, bool pendingDebounce)
    {
        Generation++;
        _originalText ??= text;
        _pendingDebounce |= pendingDebounce;
    }

    internal bool TryFinish(int generation, string currentText, out bool apply)
    {
        apply = false;
        if (!Holding || generation != Generation) return false;
        apply = _pendingDebounce || !string.Equals(_originalText, currentText, StringComparison.Ordinal);
        Reset();
        return true;
    }

    internal void Reset()
    {
        Generation++;
        _pendingDebounce = false;
        _originalText = null;
    }
}
