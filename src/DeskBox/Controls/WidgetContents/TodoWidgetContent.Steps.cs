using DeskBox.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace DeskBox.Controls.WidgetContents;

public sealed partial class TodoWidgetContent
{
    private async Task<bool> SetCheckedStepAsync(TodoItemViewModel item, TodoStepViewModel step, bool value)
    {
        if (ViewModel is not { } vm) return false;
        try
        {
            if (!await vm.SetStepCompletedAsync(item.Id, step.Id, value)) return false;
            if (!_isDisposed && !item.IsCompleted && item.CompletedStepCount == item.Steps.Count && value)
            {
                TaskResult.Show(TaskLabel("Todo.Steps.Ready"), TaskLabel("Todo.Steps.Finish"), () =>
                {
                    if (item.Steps.Count > 0 && item.CompletedStepCount == item.Steps.Count && !item.IsCompleted)
                        _ = SetCompletedWithFeedbackAsync(item,true);
                });
            }
            else _taskResult?.Hide();
            return true;
        }
        catch (Exception e) { TaskError(e); return false; }
    }

    private bool ConfirmPendingSteps(TodoItemViewModel parent)
    {
        if (ViewModel is not { } vm) return false;
        var children = vm.PendingStepTasks(parent);
        if (children.Count == 0) return false;
        var snapshot = children.Select(row => (row.Id, row.UpdatedAt)).ToArray();
        var text = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            Text = TaskLabel("Content.KeepChildren") + "\n\n" + string.Join("\n", children.Select(row => "• " + row.Text))
        };
        var prompt = new ContentChoicePanel(RootGrid, text, parent.Text, TaskLabel("Common.Cancel"));
        var finish = new Button { Content = TaskLabel("Todo.Steps.Finish") };
        finish.Click += async (_, _) =>
        {
            prompt.Hide();
            if (_isDisposed || ViewModel != vm || parent.IsCompleted || vm.FindItem(parent.Id) != parent) return;
            if (!snapshot.SequenceEqual(vm.PendingStepTasks(parent).Select(row => (row.Id, row.UpdatedAt))))
            {
                TaskResult.Show(TaskLabel("Content.Conflict"));
                return;
            }
            try { await SetCompletedWithFeedbackAsync(parent, true, childrenConfirmed: true); }
            catch (Exception e) { TaskError(e); }
        };
        prompt.Present(finish);
        return true;
    }

    private void StepActions_Click(object sender, RoutedEventArgs args)
    {
        if (ViewModel is not { SelectedDetailItem: { } task } vm ||
            sender is not Button { DataContext: TodoStepViewModel step } button) return;
        int index = task.Steps.IndexOf(step);
        var menu = new MenuFlyout();
        if (index > 0)
            ContentActionBar.Command(menu, TaskLabel("Todo.Steps.Up"), () => _ = StepActionAsync(-1));
        if (index+1 < task.Steps.Count)
            ContentActionBar.Command(menu, TaskLabel("Todo.Steps.Down"), () => _ = StepActionAsync(1));
        if (vm.FindPromotedTask(task.Id,step.Id) is { } linked)
        {
            ContentActionBar.Command(menu, TaskLabel("Content.OpenTask"), () => _ = OpenDetailItemAsync(linked.Id));
            ContentActionBar.Command(menu, TaskLabel("Content.Unlink"), async () =>
            {
                try
                {
                    bool done = await vm.DisconnectStepAsync(task.Id, step.Id, linked.Id);
                    if (!_isDisposed) TaskResult.Show(TaskLabel(done ? "Content.Unlinked" : "Content.Conflict"));
                }
                catch (Exception ex) { TaskError(ex); }
            });
        }
        else if (!task.IsCompleted && !step.IsCompleted)
            ContentActionBar.Command(menu, TaskLabel("Todo.Steps.Promote"), () => _ = StepActionAsync(0));
        if (menu.Items.Count == 0) return;
        menu.ShowAt(button);

        async Task StepActionAsync(int delta)
        {
            try
            {
                if (_isDisposed || vm.SelectedDetailItem != task) return;
                if (delta != 0)
                    await vm.MoveStepAsync(task.Id,step.Id,delta);
                else if (await vm.PromoteStepAsync(task.Id,step.Id) is { } child && !_isDisposed)
                {
                    await OpenDetailItemAsync(child.Id);
                    TaskResult.Show(TaskLabel("Todo.Steps.Created"), TaskLabel("Content.Back"),
                        () => _ = OpenDetailItemAsync(task.Id));
                }
            }
            catch (Exception e) { TaskError(e); }
        }
    }
}
