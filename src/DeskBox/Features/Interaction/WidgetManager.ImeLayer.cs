using DeskBox.Helpers;
using DeskBox.Platform;
using Microsoft.UI.Xaml;

namespace DeskBox.Services;

public sealed partial class WidgetManager
{
    private bool _waitingForImeEnd;
    private int _imeLayerGeneration;
    private bool _imeLayerQueued;
    private DeferredDesktopSignals _imeDesktopSignals;

    // The shell consumes its settled notification before calling us. Preserve
    // that final pass even if more letters or a queued recheck arrive during
    // composition. Replay only the signal, never stale HWNDs or Z-order.
    internal struct DeferredDesktopSignals
    {
        private string? _pending;

        internal string? Observe(string source, bool defer)
        {
            if (source == "shell-settled" || (source == "recheck" && _pending is null))
                _pending = source;
            if (defer) return null;

            string effective = _pending ?? source;
            _pending = null;
            return effective;
        }
    }

    // A TSF candidate window can produce a burst of committed owner/reorder
    // messages while the editor retains focus. Re-bedding all the siblings on
    // each letter makes them blink. A real Win+D or foreground exit always wins.
    internal static bool ShouldDeferImeLayer(bool composingOrGrace, bool widgetFocused, bool desktopPromoted) =>
        composingOrGrace && widgetFocused && !desktopPromoted;

    private string? ResolveDesktopSignalForIme(string source)
    {
        bool composing = ImeCompositionGuard.IsComposingOrWithinGrace();
        nint foreground = composing ? Win32Helper.GetForegroundWindow() : 0;
        bool editing = foreground != 0 && (IsWidgetWindow(foreground) ||
            IsWidgetWindow(Win32Helper.GetAncestor(foreground, Win32Helper.GA_ROOT)));
        bool defer = ShouldDeferImeLayer(composing, editing, editing && WidgetLayerService.IsDesktopHostTopMost());
        if (_imeDesktopSignals.Observe(source, defer) is { } effective)
        {
            CancelImeLayerObservation();
            return effective;
        }

        if (ImeCompositionGuard.IsActivelyComposing())
        {
            if (!_waitingForImeEnd)
            {
                _waitingForImeEnd = true;
                ImeCompositionGuard.CompositionEnded += OnLayerCompositionEnded;
            }
        }
        else
        {
            QueueImeLayerObservation();
        }
        return null;
    }

    private void OnLayerCompositionEnded(DependencyObject _)
    {
        if (ImeCompositionGuard.IsActivelyComposing()) return;
        ImeCompositionGuard.CompositionEnded -= OnLayerCompositionEnded;
        _waitingForImeEnd = false;
        QueueImeLayerObservation();
    }

    private void QueueImeLayerObservation()
    {
        if (_imeLayerQueued || App.IsShuttingDown) return;
        _imeLayerQueued = true;
        _ = ObserveAfterCompositionAsync(++_imeLayerGeneration);
    }

    private async Task ObserveAfterCompositionAsync(int generation)
    {
        await Task.Delay(TimeSpan.FromMilliseconds(ImeCompositionGuard.PostCompositionGraceMs + 20));
        if (generation != _imeLayerGeneration || App.IsShuttingDown) return;
        _imeLayerQueued = false;
        try { ObserveShowDesktopLayer("ime-settled"); }
        catch (Exception ex) { App.Log($"[ShowDesktop] IME reconciliation failed: {ex.Message}"); }
    }

    private void CancelImeLayerObservation()
    {
        _imeDesktopSignals = default;
        if (_waitingForImeEnd)
        {
            ImeCompositionGuard.CompositionEnded -= OnLayerCompositionEnded;
            _waitingForImeEnd = false;
        }
        if (_imeLayerQueued)
        {
            _imeLayerQueued = false;
            _imeLayerGeneration++;
        }
    }
}
