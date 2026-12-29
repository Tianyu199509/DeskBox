using DeskBox.Models;
using DeskBox.Services;

namespace DeskBox.Views;

public abstract partial class WidgetWindowBase
{
    private void QueueCommittedExpansionOrder(long animation)
    {
        long lease = _expandedWidgetLayerLeaseGeneration;
        if (lease == 0 || IsClosing || !Visible) return;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (animation == _collapseAnimationGeneration && !_targetCollapsed &&
                lease == _expandedWidgetLayerLeaseGeneration && !IsClosing && Visible)
                LayerManager?.OnExpansionCommitted(HWnd, lease);
        });
    }

    private void ScheduleExpandedLayerRestoreAfterFrameCommit(long generation)
    {
        CancelDeferredExpandedLayerRestore();
        if (!_isRaisedForExpandedState)
        {
            return;
        }

        _compactLayerRestoreGeneration = generation;
        _compactLayerRestoreCommittedFrames = 0;
        _compactLayerRestoreFrameRegistration =
            WidgetCompactAnimationCoordinator.Register(() =>
            {
                _compactLayerRestoreCommittedFrames++;
                TryCompleteDeferredExpandedLayerRestore(deadlineElapsed: false);
            }, HWnd, onFault: CancelDeferredExpandedLayerRestore);
        ScheduleTimer(
            ref _compactLayerRestoreFallbackTimer,
            CompactLayerRestoreFallbackMs,
            () => TryCompleteDeferredExpandedLayerRestore(deadlineElapsed: true));
    }

    private void TryCompleteDeferredExpandedLayerRestore(bool deadlineElapsed)
    {
        bool anyTransitionActive =
            _isCollapseAnimationRendering ||
            _isShellTransitionActive ||
            WidgetCompactAnimationCoordinator.ActiveBoundsTransitionCount > 0;
        WidgetCompactLayerRestoreDecision decision =
            WidgetCompactLayerRestorePolicy.Decide(
                IsClosing,
                _collapseInitialized,
                _targetCollapsed,
                anyTransitionActive,
                _collapseAnimationGeneration,
                _compactLayerRestoreGeneration,
                _compactLayerRestoreCommittedFrames,
                deadlineElapsed);
        if (decision == WidgetCompactLayerRestoreDecision.WaitForFrameCommit)
        {
            if (deadlineElapsed && anyTransitionActive)
            {
                _compactLayerRestoreFrameRegistration?.Dispose();
                _compactLayerRestoreFrameRegistration = null;
                if (!_awaitingLayerRestoreIdle)
                {
                    _awaitingLayerRestoreIdle = true;
                    WidgetCompactAnimationCoordinator.BoundsTransitionsIdle += ResumeLayerRestoreWhenIdle;
                }
            }
            return;
        }

        CancelDeferredExpandedLayerRestore();
        if (decision == WidgetCompactLayerRestoreDecision.Restore)
        {
            RestoreLayerAfterExpandedState();
        }
    }

    private void ResumeLayerRestoreWhenIdle()
    {
        if (!_awaitingLayerRestoreIdle || _isCollapseAnimationRendering || _isShellTransitionActive ||
            WidgetCompactAnimationCoordinator.ActiveBoundsTransitionCount > 0) return;
        WidgetCompactAnimationCoordinator.BoundsTransitionsIdle -= ResumeLayerRestoreWhenIdle;
        _awaitingLayerRestoreIdle = false;
        long generation = _compactLayerRestoreGeneration;
        if (!DispatcherQueue.TryEnqueue(() =>
        {
            if (_compactLayerRestoreGeneration == generation)
                TryCompleteDeferredExpandedLayerRestore(deadlineElapsed: true);
        }))
        {
            CancelDeferredExpandedLayerRestore();
        }
    }

    private void CancelDeferredExpandedLayerRestore()
    {
        if (_awaitingLayerRestoreIdle)
        {
            WidgetCompactAnimationCoordinator.BoundsTransitionsIdle -= ResumeLayerRestoreWhenIdle;
            _awaitingLayerRestoreIdle = false;
        }
        _compactLayerRestoreGeneration = 0;
        _compactLayerRestoreCommittedFrames = 0;
        _compactLayerRestoreFrameRegistration?.Dispose();
        _compactLayerRestoreFrameRegistration = null;
        CancelTimer(ref _compactLayerRestoreFallbackTimer);
    }
}
