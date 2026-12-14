namespace DeskBox.Services;

/// <summary>One composer owns a key stroke even if XAML reports it through both input routes.</summary>
internal sealed class StudioComposerShortcut(Func<Action, bool> dispatch, Action send)
{
    private bool _queued;
    private bool _imeStroke;
    private bool _handled;

    internal bool Preview(bool sendOnEnter, bool control, bool shift, bool alt,
        bool imeOwnsKey, bool justComposed, bool repeat)
    {
        _imeStroke = imeOwnsKey;
        _handled = StudioWorkspaceLayout.ShouldSubmit(sendOnEnter, control, shift, alt, imeOwnsKey, justComposed);
        if (_handled && !repeat) QueueOnce();
        return _handled;
    }

    internal bool Accelerate(bool composing, bool shift, bool alt)
    {
        if (_imeStroke || composing || shift || alt) return false;
        if (!_handled) QueueOnce();
        return true;
    }

    internal void Release()
    {
        _imeStroke = false;
        _handled = false;
    }

    private void QueueOnce()
    {
        if (_queued) return;
        _queued = true;
        if (!dispatch(() =>
        {
            _queued = false;
            send();
        })) _queued = false;
    }
}
