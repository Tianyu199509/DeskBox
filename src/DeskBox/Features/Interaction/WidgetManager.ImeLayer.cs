using DeskBox.Helpers;
using DeskBox.Platform;
using Microsoft.UI.Xaml;

namespace DeskBox.Services;

public sealed partial class WidgetManager
{
    private bool _waitingForImeEnd;
    private int _imeLayerGeneration;
    private bool _imeLayerQueued;

    // A TSF candidate window can produce a burst of committed owner/reorder
    // messages while the editor retains focus. Re-bedding all the siblings on
    // each letter makes them blink. A real Win+D or foreground exit always wins.
    internal static bool ShouldDeferImeLayer(bool composingOrGrace, bool widgetFocused, bool desktopPromoted) =>
        composingOrGrace && widgetFocused && !desktopPromoted;

    private bool DeferShowDesktopForIme()
    {
        bool composing = ImeCompositionGuard.IsComposingOrWithinGrace();
        nint foreground = composing ? Win32Helper.GetForegroundWindow() : 0;
        bool editing = foreground != 0 && (IsWidgetWindow(foreground) ||
            IsWidgetWindow(Win32Helper.GetAncestor(foreground, Win32Helper.GA_ROOT)));
        if (!ShouldDeferImeLayer(composing, editing, editing && WidgetLayerService.IsDesktopHostTopMost()))
        {
            CancelImeLayerObservation();
            return false;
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
        return true;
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
