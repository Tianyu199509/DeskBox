using DeskBox.Platform;
using Microsoft.UI.Dispatching;

namespace DeskBox.Controls;

/// <summary>
/// Polls physical mouse-button release when a <c>ListViewBase</c> is detached from
/// the visual tree mid-drag (for example after hovering a group tab switcher) and
/// WinUI 3 skips raising <c>DragItemsCompleted</c>.
/// </summary>
internal static class DetachedOutboundDragWatchdog
{
    public static DispatcherQueueTimer? Start(
        DispatcherQueue? dispatcherQueue,
        Func<bool> isStillActive,
        Action completeStaleDrag)
    {
        ArgumentNullException.ThrowIfNull(isStillActive);
        ArgumentNullException.ThrowIfNull(completeStaleDrag);

        if (dispatcherQueue is null || !isStillActive())
        {
            return null;
        }

        if (!Win32Helper.IsAnyMouseButtonDown())
        {
            completeStaleDrag();
            return null;
        }

        DispatcherQueueTimer timer = dispatcherQueue.CreateTimer();
        timer.Interval = TimeSpan.FromMilliseconds(120);
        timer.IsRepeating = true;
        int releasedTicks = 0;
        timer.Tick += (sender, _) =>
        {
            if (!isStillActive())
            {
                sender.Stop();
                return;
            }

            if (Win32Helper.IsAnyMouseButtonDown())
            {
                releasedTicks = 0;
                return;
            }

            releasedTicks++;
            if (releasedTicks < 2)
            {
                return;
            }

            sender.Stop();
            if (isStillActive())
            {
                completeStaleDrag();
            }
        };
        timer.Start();
        return timer;
    }
}
