using DeskBox.Models;
using DeskBox.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Windows.ApplicationModel.DataTransfer;

namespace DeskBox.Controls.WidgetContents;

public sealed partial class FileSurfaceContent
{
    private bool CommitLayoutUndoTransaction(Func<bool> applyMutation)
    {
        ViewModel.BeginInteractiveLayoutUndoBatch();
        try
        {
            bool committed = applyMutation();
            if (committed)
            {
                ViewModel.CommitInteractiveLayoutUndoBatch();
            }
            else
            {
                ViewModel.RevertAndClearInteractiveLayoutUndoBatch();
            }

            return committed;
        }
        catch
        {
            ViewModel.RevertAndClearInteractiveLayoutUndoBatch();
            throw;
        }
    }

    private bool CommitStackMembershipDropTransaction(
        WidgetStackItem stack,
        WidgetItem[] items,
        bool isStackPopoverMemberDrag,
        ref string targetStackKey,
        int? preferredStackMemberIndex)
    {
        string resolvedStackKey = targetStackKey;
        bool added = CommitLayoutUndoTransaction(() =>
        {
            bool itemAdded = false;
            string committedKey = stack.StackKey;
            if (isStackPopoverMemberDrag)
            {
                ApplyStackProjectionChange(() =>
                    itemAdded = ViewModel.AddItemsToStack(
                        stack.StackKey,
                        items,
                        out committedKey));
            }
            else
            {
                itemAdded = ViewModel.AddItemsToStack(
                    stack.StackKey,
                    items,
                    out committedKey);
            }

            if (!itemAdded)
            {
                return false;
            }

            resolvedStackKey = SynchronizeResolvedStackKeyAndInsertMembers(
                committedKey,
                items,
                preferredStackMemberIndex,
                fallbackStack: stack);
            return true;
        });
        targetStackKey = resolvedStackKey;
        return added;
    }

    private bool CommitSameStackReorderTransaction(Func<bool> applyReorder) =>
        CommitLayoutUndoTransaction(applyReorder);

    private bool CommitDetachStackItemsTransaction(
        string sourceStackKey,
        WidgetItem[] detachItems,
        int detachInsertionIndex) =>
        CommitLayoutUndoTransaction(() =>
            DetachStackItemsToSurfaceIndex(
                sourceStackKey,
                detachItems,
                detachInsertionIndex));

    private void NotifyHostWidgetShellDropCompleted()
    {
        for (DependencyObject? current = VisualTreeHelper.GetParent(this);
             current is not null;
             current = VisualTreeHelper.GetParent(current))
        {
            if (current is WidgetShell shell)
            {
                shell.NotifyHostedSurfaceDropCompleted();
                return;
            }
        }
    }

    private void LogStackMembershipDropCompleted(
        string stackKey,
        bool added,
        int itemCount,
        DataPackageOperation accepted,
        bool fromPopoverSurface)
    {
        int memberCount = ViewModel.FindStackByKey(stackKey)?.Members.Count ?? -1;
        App.Log(
            $"[DragProtocol] stage=StackDropCompleted widget={WidgetId} " +
            $"stack={stackKey} added={added} items={itemCount} " +
            $"memberCount={memberCount} accepted={accepted} " +
            $"popover={fromPopoverSurface}");
    }
}
