using DeskBox.Helpers;
using DeskBox.Models;

namespace DeskBox.ViewModels;

public sealed partial class TodoWidgetViewModel
{
    internal TodoItemViewModel? FindPromotedTask(string parent, string step)
    {
        string key = NoteActions.StepId(parent,step);
        return Items.FirstOrDefault(t => t.Item.ExternalSource == "deskbox" && t.Item.ExternalId == key);
    }

    internal IReadOnlyList<TodoItemViewModel> PendingStepTasks(TodoItemViewModel parent)
    {
        if (parent.Steps.Count == 0) return [];
        var origins = parent.Steps.Select(step => NoteActions.StepId(parent.Id, step.Id)).ToHashSet(StringComparer.Ordinal);
        return Items.Where(row => !row.IsCompleted && row.Item.ExternalSource == "deskbox" &&
            row.Item.ExternalId is { } id && origins.Contains(id)).ToArray();
    }

    internal async Task<bool> DisconnectStepAsync(string parentId, string stepId, string expectedChild)
    {
        await _persistenceGate.WaitAsync();
        try
        {
            var child = FindPromotedTask(parentId, stepId);
            if (child is null || child.Id != expectedChild) return false;
            var before = (child.Item.ExternalSource, child.Item.ExternalId, child.UpdatedAt);
            child.Item.ExternalId = child.Item.ExternalSource = null;
            child.UpdatedAt = CurrentUtcNow;
            try { await PersistCurrentAsync([], false); }
            catch
            {
                (child.Item.ExternalSource, child.Item.ExternalId, child.UpdatedAt) = before;
                throw;
            }
            FindItem(parentId)?.RefreshDetailProperties();
            return true;
        }
        finally { _persistenceGate.Release(); }
    }

    internal async Task<TodoItemViewModel?> PromoteStepAsync(string parentId, string stepId, DateTimeOffset? due = null)
    {
        if (FindPromotedTask(parentId,stepId) is { } prior) return prior;
        var parent = Items.FirstOrDefault(t => t.Id == parentId);
        var step = parent?.Steps.FirstOrDefault(s => s.Id == stepId);
        if (parent is null || parent.IsCompleted || step is null || step.IsCompleted ||
            string.IsNullOrWhiteSpace(step.Text)) return null;
        var now = CurrentUtcNow;
        var child = new TodoItem
        {
            Text = step.Text.Trim(), CreatedAt = now, UpdatedAt = now,
            ExternalSource = "deskbox", ExternalId = NoteActions.StepId(parentId,stepId),
            LinkedNoteIds = parent.Item.LinkedNoteIds?.ToList(), HasDueTime = false,
            DueDate = due.HasValue ? Services.TodoWidgetStore.NormalizeAllDayDueDate(due.Value) : null
        };
        var rows = await CommitNewItemsAsync([child], _localizationService.T("Todo.Dropped"),
            _ => Items.Contains(parent) && parent.Steps.Contains(step) && !step.IsCompleted && !parent.IsCompleted &&
                FindPromotedTask(parentId,stepId) is null);
        return rows.FirstOrDefault() ?? FindPromotedTask(parentId,stepId);
    }

    internal async Task<bool> MoveStepAsync(string itemId, string stepId, int delta)
    {
        if (FindItem(itemId) is not { } parent || delta is not (-1 or 1)) return false;
        int i = parent.Item.Steps.FindIndex(s => s.Id == stepId);
        int to = i + delta;
        if (i < 0 || to < 0 || to >= parent.Steps.Count) return false;
        void Move(int from, int target)
        {
            var row = parent.Item.Steps[from];
            parent.Item.Steps.RemoveAt(from);
            parent.Item.Steps.Insert(target,row);
            parent.Steps.Move(from,target);
            for (int n=0; n<parent.Steps.Count; n++) parent.Steps[n].SortOrder = n;
            parent.UpdatedAt = CurrentUtcNow;
            parent.RefreshDetailProperties();
            SyncStepsToDeferredOccurrence(parent,parent.UpdatedAt);
        }
        Move(i,to);
        try { await SaveAsync(); }
        catch
        {
            if (parent.Steps.Count > to && parent.Steps[to].Id == stepId) Move(to,i);
            throw;
        }
        return true;
    }

    // Only the concrete occurrence has a link. New recurrence steps are created
    // with fresh IDs. Older readers still see a normal task and a normal step.
    private void SynchronizeLinkedSteps()
    {
        Dictionary<string, TodoItemViewModel>? parents = null;
        foreach (var task in Items)
        {
            if (task.Item.ExternalSource != "deskbox" || task.Item.ExternalId is not { } key ||
                !key.StartsWith("step/", StringComparison.Ordinal)) continue;
            int separator = key.LastIndexOf('/');
            if (separator <= 5) continue;
            parents ??= Items.Where(i => i.Steps.Count > 0).ToDictionary(i => i.Id,StringComparer.Ordinal);
            if (!parents.TryGetValue(key[5..separator],out var parent)) continue;
            string stepId = key[(separator+1)..];
            if (parent.Steps.FirstOrDefault(s => s.Id == stepId) is not { } step ||
                step.IsCompleted == task.IsCompleted) continue;
            step.IsCompleted = task.IsCompleted;
            parent.UpdatedAt = CurrentUtcNow;
            parent.RefreshDetailProperties();
        }
    }
}
