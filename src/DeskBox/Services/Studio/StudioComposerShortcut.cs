namespace DeskBox.Services;

/// <summary>One composer owns a key stroke even if XAML reports it through both input routes.</summary>
internal sealed class StudioComposerShortcut(Func<Action, bool> dispatch, Action send)
{
    private bool _queued;
    private bool _imeStroke;
    private bool _handled;
    private bool _confirming;
    private bool _composing;

    // Distinguish the Return that accepted an IME candidate from a new press after
    // Space, a number or a mouse click. A grace period cannot distinguish those.
    internal void CompositionStarted()
    {
        _composing = true;
        _confirming = false;
    }

    internal void CompositionEnded(bool returnIsDown)
    {
        _composing = false;
        _confirming = returnIsDown;
    }

    internal void Reset()
    {
        _composing = false;
        Release();
    }

    internal bool Route(bool sendOnEnter, bool control, bool shift, bool alt, bool imeKey, bool repeat)
    {
        if (_composing || imeKey)
        {
            _imeStroke = true;
            return false; // the text service still owns this keystroke
        }
        if (_confirming || _imeStroke)
        {
            _imeStroke = true;
            return true; // the IME has committed; suppress the trailing TextBox newline
        }
        return Preview(sendOnEnter, control, shift, alt, false, false, repeat);
    }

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
        if (_imeStroke || _composing || _confirming || composing || shift || alt) return false;
        if (!_handled) QueueOnce();
        return true;
    }

    internal void Release()
    {
        _imeStroke = false;
        _confirming = false;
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
