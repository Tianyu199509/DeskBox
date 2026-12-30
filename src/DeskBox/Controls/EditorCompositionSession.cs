using DeskBox.Helpers;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.System;

namespace DeskBox.Controls;

// Global IME tracking protects window activation. A draft, however, must
// wait only for its own TextBox. Focus loss can end TSF input without
// delivering a final TextCompositionEnded event.
internal sealed class EditorCompositionSession
{
    private TextBox? _editor;
    private Action<TextBox>? _synchronize;
    private long _lastCommit = -10_000;
    private int _version;
    internal bool Active { get; private set; }

    internal void Attach(TextBox editor, Action<TextBox>? synchronize = null)
    {
        if (ReferenceEquals(editor, _editor)) return;
        Detach();
        _editor = editor;
        _synchronize = synchronize;
        editor.TextCompositionStarted += Started;
        editor.TextCompositionEnded += Ended;
        editor.LostFocus += Interrupted;
        editor.Unloaded += Interrupted;
        ImeCompositionGuard.AttachAncestors(editor);
    }

    internal void Detach()
    {
        if (_editor is { } editor)
        {
            editor.TextCompositionStarted -= Started;
            editor.TextCompositionEnded -= Ended;
            editor.LostFocus -= Interrupted;
            editor.Unloaded -= Interrupted;
        }
        _editor = null;
        _synchronize = null;
        Reset();
    }

    internal void Reset()
    {
        _version++;
        Active = false;
        _lastCommit = -10_000;
    }

    internal bool Ignores(KeyRoutedEventArgs e) => Ignores(e.Key, e.OriginalKey, Environment.TickCount64);

    internal bool Ignores(VirtualKey key, VirtualKey originalKey, long now) =>
        Active || ImeCompositionGuard.IsVkProcessKey(key, originalKey) ||
        now - _lastCommit is >= 0 and < ImeCompositionGuard.PostCompositionGraceMs;

    internal void Begin()
    {
        _version++;
        Active = true;
    }

    internal bool Finish(bool committed, long now)
    {
        if (!Active) return false;
        Active = false;
        _lastCommit = committed ? now : -10_000;
        return true;
    }

    private void Started(TextBox sender, TextCompositionStartedEventArgs args) => Begin();
    private void Ended(TextBox sender, TextCompositionEndedEventArgs args) => Complete(sender, true);
    private void Interrupted(object sender, RoutedEventArgs args) => Complete((TextBox)sender, false);

    private void Complete(TextBox sender, bool committed)
    {
        if (!Finish(committed, Environment.TickCount64) || _synchronize is null) return;
        int version = _version;
        sender.DispatcherQueue.TryEnqueue(() =>
        {
            if (_editor == sender && version == _version && !Active)
                _synchronize?.Invoke(sender);
        });
    }
}

// Identical selection offsets can refer to a different note after an await.
internal readonly record struct EditorPasteSelection(
    long Session, long Revision, int Start, int Length, string SelectedText)
{
    internal static EditorPasteSelection Capture(TextBox editor, long session, long revision) =>
        new(session, revision, editor.SelectionStart, editor.SelectionLength, editor.SelectedText);

    internal bool Matches(TextBox editor, long session, long revision) =>
        this == Capture(editor, session, revision);
}
