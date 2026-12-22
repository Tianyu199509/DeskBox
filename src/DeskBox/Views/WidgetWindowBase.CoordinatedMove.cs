using DeskBox.Helpers;
using DeskBox.Services;
using Windows.Graphics;

namespace DeskBox.Views;

public abstract partial class WidgetWindowBase
{
    public bool CanParticipateInCoordinatedMove =>
        !IsPositionLocked &&
        !IsClosing &&
        !IsHideAnimationRunning;

    public RectInt32 CoordinatedMoveBounds => GetActualWindowBounds();

    public void BeginCoordinatedMoveParticipation(bool isSource)
    {
        if (!isSource)
        {
            SimplifyBackdropForInteraction();
            BeginWidgetBoundsInteraction();
            DisplayChangeWatcher?.SuppressRestore();
        }
    }

    public void PrepareCoordinatedMoveBounds(RectInt32 bounds)
    {
        if (IsClosing)
        {
            return;
        }

        IsApplyingBounds = true;
        if (IsCompactBoundsStateActive)
        {
            // Group translation owns the preview origin only. Size overrides
            // are exclusively owned by the bar and must never follow a free
            // capsule to the next display mode.
            _stableCompactBounds = bounds;
        }
    }

    public void CompleteCoordinatedMoveBoundsPreview()
    {
        IsApplyingBounds = false;
    }

    public void ApplyCoordinatedMoveBoundsFallback(RectInt32 bounds)
    {
        if (IsClosing)
        {
            return;
        }

        ApplyWindowBounds(
            bounds.X,
            bounds.Y,
            bounds.Width,
            bounds.Height,
            persist: false,
            updateConfig: false);
    }

    public void CompleteCoordinatedMoveParticipation(bool hasMoved, bool isSource)
    {
        try
        {
            if (hasMoved && !IsClosing)
            {
                RectInt32 finalBounds = GetActualWindowBounds();
                finalBounds = CompleteExpandedWidgetDrag(
                    finalBounds,
                    coordinateCapsuleBar: false);
                CommitUserPlacementFromWindow(WidgetPlacementSource.CoordinatedMove);
            }
        }
        finally
        {
            EndWidgetBoundsInteraction();
            DisplayChangeWatcher?.ResumeRestore();
            if (isSource)
            {
                OnDragEnd(hasMoved);
            }
            RestoreBackdropAfterInteraction();
            QueueBackdropRefresh();
        }
    }
}
