using System.Text.Json;
using DeskBox.Models;
using DeskBox.Services;
using DeskBox.ViewModels;

namespace DeskBox.Tests;

public sealed class TodoStepPromotionTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("DeskBox-Step-");
    private readonly WidgetConfig _config = new() { Id = Guid.NewGuid().ToString("N"), WidgetKind = WidgetKind.Todo };
    private static readonly DateTimeOffset Now = new(new DateTime(2026, 11, 9, 14, 0, 0, DateTimeKind.Local));
    private TodoWidgetStore Store() => new(_root.FullName, _config.Id);
    private TodoWidgetViewModel Open() => new(Store(), TestServices.CreateLocalizationService(), _config, clock: () => Now);
    public void Dispose() => _root.Delete(recursive: true);

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task PromotionAndUndoPreserveTheExactStepAndParent(bool done, bool parentDone)
    {
        using var vm = Open();
        await vm.InitializeAsync();
        var parent = (await vm.AddItemAsync("parent", isImportant: true, dueDate: Now))!;
        var first = (await vm.AddStepAsync(parent.Id, "same"))!;
        var move = (await vm.AddStepAsync(parent.Id, "same"))!;
        var last = (await vm.AddStepAsync(parent.Id, "end"))!;
        await vm.SetStepCompletedAsync(parent.Id, move.Id, done);
        if (parentDone) await vm.SetCompletedAsync(parent.Id, true);

        var attempts = await Task.WhenAll(vm.PromoteStepAsync(parent.Id, move.Id),
            vm.PromoteStepAsync(parent.Id, move.Id));
        var task = Assert.Single(attempts, value => value is not null)!;
        Assert.Equal("same", task.Text);
        Assert.Equal(done, task.IsCompleted);
        Assert.Equal(done, task.CompletedAt.HasValue);
        Assert.Null(task.DueDate);
        Assert.False(task.IsImportant);
        Assert.Null(task.Recurrence);
        Assert.Equal(parentDone, parent.IsCompleted);
        Assert.Equal([first.Id, last.Id], parent.Steps.Select(step => step.Id));
        Assert.Equal([0, 1], parent.Steps.Select(step => step.SortOrder));
        Assert.Equal("0/2", parent.StepProgressText);
        var saved = await Store().LoadAsync();
        Assert.Equal(4, saved.Version);
        Assert.Equal(done, Assert.Single(saved.Items, row => row.Id == task.Id).IsCompleted);
        Assert.Equal(2, Assert.Single(saved.Items, row => row.Id == parent.Id).Steps.Count);

        await vm.UpdateNotesAsync(parent.Id, "changed separately");
        Assert.True(await vm.UndoLastActionAsync());
        Assert.False(await vm.UndoLastActionAsync());
        Assert.Same(parent, Assert.Single(vm.Items));
        Assert.Equal([first.Id, move.Id, last.Id], parent.Steps.Select(step => step.Id));
        Assert.Equal(done, parent.Steps[1].IsCompleted);
        Assert.Equal([0, 1, 2], parent.Steps.Select(step => step.SortOrder));
        Assert.Equal(parentDone, parent.IsCompleted);
        using var restored = Open();
        await restored.InitializeAsync();
        Assert.Equal("changed separately", Assert.Single(restored.Items).Item.Notes);
        Assert.Equal(move.Id, restored.Items[0].Steps[1].Id);
        Assert.True(Assert.Single((await Store().LoadAsync()).Items, row => row.Id == task.Id).IsDeleted);
    }

    [Fact]
    public async Task WriteFailureLeavesTheSourceAndUndoRetryable()
    {
        using var vm = Open();
        await vm.InitializeAsync();
        var parent = (await vm.AddItemAsync("parent"))!;
        var step = (await vm.AddStepAsync(parent.Id, "keep me"))!;
        string path = Store().StorePath;
        byte[] before = await File.ReadAllBytesAsync(path);
        using (File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            await Assert.ThrowsAnyAsync<IOException>(() => vm.PromoteStepAsync(parent.Id, step.Id));
        Assert.Equal(before, await File.ReadAllBytesAsync(path));
        Assert.Same(step, Assert.Single(Assert.Single(vm.Items).Steps));
        Assert.False(vm.CanUndoLastAction);
        Assert.NotNull(await vm.PromoteStepAsync(parent.Id, step.Id));
        using (File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            await Assert.ThrowsAnyAsync<IOException>(() => vm.UndoLastActionAsync());
        Assert.Empty(parent.Steps);
        Assert.Equal(2, vm.Items.Count);
        Assert.True(vm.CanUndoLastAction);
        Assert.True(await vm.UndoLastActionAsync());
        Assert.Equal(step.Id, Assert.Single(Assert.Single(vm.Items).Steps).Id);
    }

    [Fact]
    public async Task UndoCannotEraseAnEditedNewTaskEvenWithTheSameClockTick()
    {
        using var vm = Open();
        await vm.InitializeAsync();
        var parent = (await vm.AddItemAsync("parent"))!;
        var step = (await vm.AddStepAsync(parent.Id, "step"))!;
        var task = (await vm.PromoteStepAsync(parent.Id, step.Id))!;
        Assert.True(await vm.UpdateNotesAsync(task.Id, "new work"));
        Assert.False(await vm.UndoLastActionAsync());
        Assert.Equal("new work", vm.FindItem(task.Id)!.Item.Notes);
        Assert.Empty(parent.Steps);
        Assert.False(vm.CanUndoLastAction);
    }

    [Fact]
    public async Task RecurrenceKeepsBothChecklistsAndTheirIndependentCompletionStates()
    {
        using var vm = Open();
        await vm.InitializeAsync();
        var parent = (await vm.AddItemAsync("daily", recurrenceMode: TodoRecurrenceMode.Daily))!;
        var step = (await vm.AddStepAsync(parent.Id, "practice"))!;
        await vm.SetStepCompletedAsync(parent.Id, step.Id, true);
        await vm.SetCompletedAsync(parent.Id, true);
        var next = vm.FindItem(parent.Item.GeneratedNextItemId!)!;
        var nextId = Assert.Single(next.Steps).Id;
        var task = (await vm.PromoteStepAsync(parent.Id, step.Id))!;
        Assert.True(task.IsCompleted);
        Assert.Empty(next.Steps);
        Assert.True(await vm.UndoLastActionAsync());
        Assert.True(Assert.Single(parent.Steps).IsCompleted);
        Assert.False(Assert.Single(next.Steps).IsCompleted);
        Assert.Equal(nextId, next.Steps[0].Id);
    }

    [Theory]
    [InlineData("delete-parent")]
    [InlineData("edit-task")]
    [InlineData("complete-task")]
    [InlineData("move-task")]
    public async Task UndoRechecksBothEndpointsWhileAnEditorSaveIsQueued(string operation)
    {
        using var vm = Open();
        await vm.InitializeAsync();
        vm.SelectedFilter = TodoFilter.All;
        var parent = (await vm.AddItemAsync("parent"))!;
        var step = (await vm.AddStepAsync(parent.Id, "keep"))!;
        var task = (await vm.PromoteStepAsync(parent.Id, step.Id))!;
        Assert.Equal(0, task.SortOrder);

        // SaveAsync queues behind the undo, but each operation mutates the
        // live rows immediately. Shutdown also replays the pending undo on
        // those newer rows before the dispatcher's continuation can run.
        await DuringBlockedWriteAsync(async (started, release) =>
        {
            var undo = vm.UndoLastActionAsync();
            await started;
            var edit = operation switch
            {
                "delete-parent" => vm.DeleteItemAsync(parent.Id),
                "edit-task" => vm.UpdateItemTextAsync(task.Id, "renamed"),
                "complete-task" => vm.SetCompletedAsync(task.Id, true),
                "move-task" => vm.MoveItemAsync(task.Id, 1),
                _ => throw new ArgumentOutOfRangeException(nameof(operation))
            };
            var flush = vm.FlushForEndSession(() => { });
            release.Set();
            await Task.WhenAll(undo, edit, flush).WaitAsync(TimeSpan.FromSeconds(10));
            Assert.False(await undo);
            Assert.True(await edit);
        });

        Assert.Same(task, vm.FindItem(task.Id));
        var live = (await Store().LoadAsync()).Items.Where(row => !row.IsDeleted).ToList();
        var saved = Assert.Single(live, row => row.Id == task.Id);
        Assert.Equal(operation == "edit-task" ? "renamed" : "keep", saved.Text);
        Assert.Equal(operation == "complete-task", saved.IsCompleted);
        Assert.Equal(operation == "move-task" ? 1 : 0, saved.SortOrder);
        if (operation == "delete-parent")
        {
            Assert.Single(live);
            Assert.True(await vm.UndoLastActionAsync()); // The newer deletion owns undo.
            Assert.Empty(vm.FindItem(parent.Id)!.Steps);
            Assert.Same(task, vm.FindItem(task.Id));
        }
        else
        {
            Assert.Empty(parent.Steps);
            Assert.Empty(Assert.Single(live, row => row.Id == parent.Id).Steps);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ShutdownCannotSplitAMoveOrUndoDuringPublication(bool undo)
    {
        var store = Store();
        using var vm = Open();
        await vm.InitializeAsync();
        var parent = (await vm.AddItemAsync("parent"))!;
        var step = (await vm.AddStepAsync(parent.Id, "one"))!;
        if (undo) Assert.NotNull(await vm.PromoteStepAsync(parent.Id, step.Id));
        await DuringBlockedWriteAsync(async (started, release) =>
        {
            Task write = undo ? vm.UndoLastActionAsync() : vm.PromoteStepAsync(parent.Id, step.Id);
            await started;
            Assert.Equal(undo, parent.Steps.Count == 0);
            var flush = vm.FlushForEndSession(() => _ = vm.UpdateItemTextAsync(parent.Id, "last edit"));
            release.Set();
            await Task.WhenAll(write, flush).WaitAsync(TimeSpan.FromSeconds(10));
            var saved = (await store.LoadAsync()).Items.Where(row => !row.IsDeleted).ToList();
            Assert.Equal(undo ? 1 : 2, saved.Count);
            var owner = Assert.Single(saved, row => row.Id == parent.Id);
            Assert.Equal("last edit", owner.Text);
            Assert.Equal(undo ? 1 : 0, owner.Steps.Count);
        });
    }


    [Theory]
    [InlineData("rename")]
    [InlineData("append")]
    [InlineData("delete-before")]
    [InlineData("edit-source")]
    [InlineData("check-source")]
    public async Task RecurringPromotionRebasesEditsAndUndoOnBothLists(string edit)
    {
        using var vm = Open();
        await vm.InitializeAsync();
        var parent = (await vm.AddItemAsync("daily", recurrenceMode: TodoRecurrenceMode.Daily))!;
        var twin = (await vm.AddStepAsync(parent.Id, "same"))!;
        var source = (await vm.AddStepAsync(parent.Id, "same"))!;
        var sibling = (await vm.AddStepAsync(parent.Id, "keep"))!;
        await vm.SetCompletedAsync(parent.Id, true);
        var next = vm.FindItem(parent.Item.GeneratedNextItemId!)!;
        string nextTwin = next.Steps[0].Id, nextSource = next.Steps[1].Id, nextSibling = next.Steps[2].Id;
        string[] parentIds = [twin.Id, sibling.Id], nextIds = [nextTwin, nextSibling];
        string[] titles = ["same", "keep"];
        await DuringBlockedWriteAsync(async (started, release) =>
        {
            var writing = vm.PromoteStepAsync(parent.Id, source.Id);
            await started;
            Task queued = edit switch
            {
                "rename" => vm.UpdateStepTextAsync(parent.Id, sibling.Id, "changed"),
                "append" => vm.AddStepAsync(parent.Id, "extra"),
                "delete-before" => vm.DeleteStepAsync(parent.Id, twin.Id),
                "edit-source" => vm.UpdateStepTextAsync(parent.Id, source.Id, "changed"),
                "check-source" => vm.SetStepCompletedAsync(parent.Id, source.Id, true),
                _ => throw new ArgumentOutOfRangeException(nameof(edit))
            };
            if (edit == "append")
            {
                parentIds = [.. parentIds, parent.Steps[^1].Id];
                nextIds = [.. nextIds, next.Steps[^1].Id];
                titles = [.. titles, "extra"];
            }
            if (edit == "rename") titles[1] = "changed";
            if (edit == "delete-before")
            {
                parentIds = [sibling.Id];
                nextIds = [nextSibling];
                titles = ["keep"];
            }

            var final = vm.FlushForEndSession(() => { });
            release.Set();
            await Task.WhenAll(writing, queued, final).WaitAsync(TimeSpan.FromSeconds(10));
            var moved = (await writing)!;
            Assert.Equal(edit == "edit-source" ? "changed" : "same", moved.Text);
            Assert.Equal(edit == "check-source", moved.IsCompleted);
            Assert.Equal(moved.IsCompleted, moved.CompletedAt.HasValue);
        });

        await CheckListsAsync();
        Assert.True(await vm.UndoLastActionAsync());
        int restoredAt = edit == "delete-before" ? 0 : 1;
        parentIds = [.. parentIds.Take(restoredAt), source.Id, .. parentIds.Skip(restoredAt)];
        nextIds = [.. nextIds.Take(restoredAt), nextSource, .. nextIds.Skip(restoredAt)];
        titles = [.. titles.Take(restoredAt), source.Text, .. titles.Skip(restoredAt)];
        await CheckListsAsync();
        Assert.Equal(edit == "check-source", parent.Steps[restoredAt].IsCompleted);
        Assert.False(next.Steps[restoredAt].IsCompleted);
        Assert.False(await vm.UndoLastActionAsync());

        async Task CheckListsAsync()
        {
            Assert.Equal(parentIds, parent.Steps.Select(s => s.Id));
            Assert.Equal(nextIds, next.Steps.Select(s => s.Id));
            Assert.Equal(titles, parent.Steps.Select(s => s.Text));
            Assert.Equal(titles, next.Steps.Select(s => s.Text));
            using var cold = Open();
            await cold.InitializeAsync();
            Assert.Equal(vm.Items.Count, cold.Items.Count);
            foreach (var row in vm.Items)
            {
                var saved = cold.FindItem(row.Id)!;
                Assert.Equal(row.Text, saved.Text);
                Assert.Equal(row.IsCompleted, saved.IsCompleted);
                Assert.Equal(row.Steps.Select(s => (s.Id, s.Text, s.IsCompleted)),
                    saved.Steps.Select(s => (s.Id, s.Text, s.IsCompleted)));
                Assert.Equal(Enumerable.Range(0, row.Steps.Count), row.Steps.Select(s => s.SortOrder));
            }
        }
    }

    [Fact]
    public async Task UndoOfConcurrentParentDeletionDoesNotRestoreAnAlreadyMovedStep()
    {
        using var vm = Open();
        await vm.InitializeAsync();
        var parent = (await vm.AddItemAsync("daily", recurrenceMode: TodoRecurrenceMode.Daily))!;
        var step = (await vm.AddStepAsync(parent.Id, "move"))!;
        await vm.AddStepAsync(parent.Id, "keep");
        await vm.SetCompletedAsync(parent.Id, true);
        var nextId = parent.Item.GeneratedNextItemId!;
        await DuringBlockedWriteAsync(async (started, release) =>
        {
            var move = vm.PromoteStepAsync(parent.Id, step.Id);
            await started;
            var delete = vm.DeleteItemAsync(parent.Id);
            var final = vm.FlushForEndSession(() => { });
            release.Set();
            await Task.WhenAll(move, delete, final).WaitAsync(TimeSpan.FromSeconds(10));
            Assert.True(await delete);
            Assert.Same(await move, Assert.Single(vm.Items));
        });
        Assert.True(await vm.UndoLastActionAsync());
        using var cold = Open();
        await cold.InitializeAsync();
        Assert.Equal("move", Assert.Single(cold.Items, row => row.Id != parent.Id && row.Id != nextId).Text);
        Assert.Equal("keep", Assert.Single(cold.FindItem(parent.Id)!.Steps).Text);
        Assert.Equal("keep", Assert.Single(cold.FindItem(nextId)!.Steps).Text);
    }

    [Theory]
    [InlineData("delete-step")]
    [InlineData("delete-parent")]
    [InlineData("clear-completed")]
    [InlineData("replace-undo")]
    [InlineData("complete-clear")]
    [InlineData("complete-clear-replace")]
    public async Task ClosingBeforePublicationKeepsLastStepEditsEvenAfterDeletion(string operation)
    {
        using var vm = Open();
        await vm.InitializeAsync();
        var other = (await vm.AddItemAsync("other"))!;
        var parent = (await vm.AddItemAsync("daily", recurrenceMode: TodoRecurrenceMode.Daily))!;
        var source = (await vm.AddStepAsync(parent.Id, "same"))!;
        var twin = (await vm.AddStepAsync(parent.Id, "same"))!;
        bool completeDuringWrite = operation is "complete-clear" or "complete-clear-replace";
        bool replaceUndo = operation is "replace-undo" or "complete-clear-replace";
        if (!completeDuringWrite) await vm.SetCompletedAsync(parent.Id, true);
        string nextId = "", nextTwin = "";

        await DuringBlockedWriteAsync(async (started, release) =>
        {
            // Only the shutdown receipt can be joined in WM_ENDSESSION. Letting
            // the queued UI saves run first would conceal a stale final snapshot.
            var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var move = PromoteWithPausedDispatcher(vm, parent.Id, source.Id, resume.Task);
            await started;
            var rename = vm.UpdateStepTextAsync(parent.Id, source.Id, "edited");
            var check = vm.SetStepCompletedAsync(parent.Id, source.Id, true);
            Task complete = completeDuringWrite ? vm.SetCompletedAsync(parent.Id, true) : Task.CompletedTask;
            nextId = parent.Item.GeneratedNextItemId!;
            nextTwin = vm.FindItem(nextId)!.Steps[1].Id;
            Task delete = operation switch
            {
                "delete-step" => vm.DeleteStepAsync(parent.Id, source.Id),
                "delete-parent" => vm.DeleteItemAsync(parent.Id),
                _ => vm.ClearCompletedAsync()
            };
            Task replace = replaceUndo ? vm.DeleteItemAsync(other.Id) : Task.CompletedTask;
            try
            {
                var flush = vm.FlushForEndSession(() => { });
                release.Set();
                await flush.WaitAsync(TimeSpan.FromSeconds(10));
                Assert.False(move.IsCompleted);
                await CheckSavedAsync();
            }
            finally
            {
                resume.SetResult();
                await Task.WhenAll(move, rename, check, complete, delete, replace).WaitAsync(TimeSpan.FromSeconds(10));
            }
            var moved = (await move)!;
            Assert.Equal("edited", moved.Text);
            Assert.True(moved.IsCompleted);
        });

        await CheckSavedAsync();
        if (operation == "delete-step")
        {
            Assert.False(await vm.UndoLastActionAsync());
            Assert.Equal(twin.Id, Assert.Single(parent.Steps).Id);
        }
        else
        {
            Assert.True(await vm.UndoLastActionAsync());
            if (replaceUndo) Assert.NotNull(vm.FindItem(other.Id));
            else Assert.Equal(twin.Id, Assert.Single(vm.FindItem(parent.Id)!.Steps).Id);
        }
        Assert.Equal(nextTwin, Assert.Single(vm.FindItem(nextId)!.Steps).Id);
        Assert.Equal("edited", Assert.Single(vm.Items, row => row.Id != parent.Id && row.Id != nextId && row.Id != other.Id).Text);

        async Task CheckSavedAsync()
        {
            var rows = (await Store().LoadAsync()).Items;
            var moved = Assert.Single(rows, row => row.Id != parent.Id && row.Id != nextId && row.Id != other.Id);
            Assert.Equal("edited", moved.Text);
            Assert.True(moved.IsCompleted);
            Assert.NotNull(moved.CompletedAt);
            var owner = Assert.Single(rows, row => row.Id == parent.Id);
            var future = Assert.Single(rows, row => row.Id == nextId);
            if (operation == "delete-step") Assert.Equal(twin.Id, Assert.Single(owner.Steps).Id);
            else Assert.True(owner.IsDeleted && owner.Steps.Count == 0);
            if (operation == "delete-parent") Assert.True(future.IsDeleted && future.Steps.Count == 0);
            else Assert.Equal(nextTwin, Assert.Single(future.Steps).Id);
        }
    }

    private static Task<TodoItemViewModel?> PromoteWithPausedDispatcher(
        TodoWidgetViewModel vm, string ownerId, string stepId, Task resume)
    {
        var original = SynchronizationContext.Current;
        try
        {
            SynchronizationContext.SetSynchronizationContext(new PausedDispatcher(resume));
            return vm.PromoteStepAsync(ownerId, stepId);
        }
        finally { SynchronizationContext.SetSynchronizationContext(original); }
    }

    private sealed class PausedDispatcher(Task resume) : SynchronizationContext
    {
        public override void Post(SendOrPostCallback callback, object? state) =>
            _ = resume.ContinueWith(_ => callback(state), TaskScheduler.Default);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UndoAfterDayChangeDistinguishesSameNamedReplacementFromOriginalSibling(bool replace)
    {
        var clock = Now;
        using var vm = new TodoWidgetViewModel(Store(), TestServices.CreateLocalizationService(), _config, clock: () => clock);
        await vm.InitializeAsync();
        var parent = (await vm.AddItemAsync("daily", recurrenceMode: TodoRecurrenceMode.Daily))!;
        var move = (await vm.AddStepAsync(parent.Id, "same"))!;
        var sibling = (await vm.AddStepAsync(parent.Id, "same"))!;
        await vm.SetCompletedAsync(parent.Id, true);
        var next = vm.FindItem(parent.Item.GeneratedNextItemId!)!;
        var before = next.Steps.Select(step => step.Id).ToArray();
        await vm.PromoteStepAsync(parent.Id, move.Id);
        clock = clock.AddDays(1);
        vm.RefreshIfDateChanged();
        if (replace)
        {
            await vm.DeleteStepAsync(next.Id, before[1]);
            var replacement = (await vm.AddStepAsync(next.Id, "same"))!;
            before = [replacement.Id];
        }
        Assert.True(await vm.UndoLastActionAsync());
        Assert.Equal([move.Id, sibling.Id], parent.Steps.Select(step => step.Id));
        Assert.Equal(before, next.Steps.Select(step => step.Id));
        var rows = (await Store().LoadAsync()).Items;
        Assert.Equal(before, Assert.Single(rows, row => row.Id == next.Id).Steps.Select(step => step.Id));
    }

    [Fact]
    public async Task UnrelatedOccurrenceEditsKeepTheirOwnIdsAndCompletionAndDoNotAcquireUndo()
    {
        var clock = Now;
        using var vm = new TodoWidgetViewModel(Store(), TestServices.CreateLocalizationService(), _config, clock: () => clock);
        await vm.InitializeAsync();
        var parent = (await vm.AddItemAsync("daily", recurrenceMode: TodoRecurrenceMode.Daily))!;
        var a = (await vm.AddStepAsync(parent.Id, "same"))!;
        var b = (await vm.AddStepAsync(parent.Id, "same"))!;
        await vm.SetCompletedAsync(parent.Id, true);
        var next = vm.FindItem(parent.Item.GeneratedNextItemId!)!;
        var nextA = next.Steps[0];
        var nextB = next.Steps[1];
        await vm.SetStepCompletedAsync(next.Id, nextB.Id, true);
        await vm.UpdateStepTextAsync(parent.Id, a.Id, "changed");
        Assert.Same(nextA, next.Steps[0]);
        Assert.Same(nextB, next.Steps[1]);
        Assert.True(nextB.IsCompleted);
        await vm.PromoteStepAsync(parent.Id, b.Id);
        Assert.Same(nextB, next.Steps[1]);
        Assert.True(await vm.UndoLastActionAsync());
        Assert.Equal([nextA.Id, nextB.Id], next.Steps.Select(step => step.Id));

        await vm.PromoteStepAsync(parent.Id, a.Id);
        clock = clock.AddDays(1);
        vm.RefreshIfDateChanged();
        await vm.UpdateStepTextAsync(next.Id, nextB.Id, "edited independently");
        Assert.True(await vm.UndoLastActionAsync());
        Assert.Equal([a.Id, b.Id], parent.Steps.Select(step => step.Id));
        Assert.Equal("edited independently", Assert.Single(next.Steps).Text);
        using var cold = Open();
        await cold.InitializeAsync();
        Assert.Equal("edited independently", Assert.Single(cold.FindItem(next.Id)!.Steps).Text);
    }

    [Fact]
    public async Task RecurringUndoResolvesRemainingAnchorsAfterASeparateSiblingDeletion()
    {
        using var vm = Open();
        await vm.InitializeAsync();
        var parent = (await vm.AddItemAsync("daily", recurrenceMode: TodoRecurrenceMode.Daily))!;
        var left = (await vm.AddStepAsync(parent.Id, "left"))!;
        var middle = (await vm.AddStepAsync(parent.Id, "middle"))!;
        var right = (await vm.AddStepAsync(parent.Id, "right"))!;
        await vm.SetCompletedAsync(parent.Id, true);
        var next = vm.FindItem(parent.Item.GeneratedNextItemId!)!;
        var nextIds = next.Steps.Skip(1).Select(s => s.Id).ToArray();
        await vm.PromoteStepAsync(parent.Id, middle.Id);
        await vm.DeleteStepAsync(parent.Id, left.Id);
        Assert.True(await vm.UndoLastActionAsync());
        Assert.Equal([middle.Id, right.Id], parent.Steps.Select(s => s.Id));
        Assert.Equal(nextIds, next.Steps.Select(s => s.Id));
    }

    [Fact]
    public async Task SameNamedReplacementInTheNextOccurrenceIsNotTheTransferredStep()
    {
        using var vm = Open();
        await vm.InitializeAsync();
        var parent = (await vm.AddItemAsync("daily", recurrenceMode: TodoRecurrenceMode.Daily))!;
        var source = (await vm.AddStepAsync(parent.Id, "same"))!;
        await vm.SetCompletedAsync(parent.Id, true);
        var next = vm.FindItem(parent.Item.GeneratedNextItemId!)!;
        var old = Assert.Single(next.Steps);
        await DuringBlockedWriteAsync(async (started, release) =>
        {
            var write = vm.PromoteStepAsync(parent.Id, source.Id);
            await started;
            var remove = vm.DeleteStepAsync(next.Id, old.Id);
            var add = vm.AddStepAsync(next.Id, "same");
            var flush = vm.FlushForEndSession(() => { });
            release.Set();
            await Task.WhenAll(write, remove, add, flush).WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Same(await add, Assert.Single(next.Steps));
        });
        string replacementId = Assert.Single(next.Steps).Id;
        Assert.NotEqual(old.Id, replacementId);
        Assert.True(await vm.UndoLastActionAsync());
        Assert.Equal(source.Id, Assert.Single(parent.Steps).Id);
        Assert.Equal(replacementId, Assert.Single(next.Steps).Id);
        using var cold = Open();
        await cold.InitializeAsync();
        Assert.Equal(replacementId, Assert.Single(cold.FindItem(next.Id)!.Steps).Id);
    }

    [Theory]
    [InlineData("complete")]
    [InlineData("repeat")]
    [InlineData("batch")]
    [InlineData("external")]
    [InlineData("clear")]
    public async Task NewOccurrenceKeepsAnIdenticalReplacementMadeAfterRollover(string operation)
    {
        var clock = Now;
        using var vm = new TodoWidgetViewModel(Store(), TestServices.CreateLocalizationService(), _config, clock: () => clock);
        await vm.InitializeAsync();
        var other = (await vm.AddItemAsync("other"))!;
        var parent = (await vm.AddItemAsync("daily", recurrenceMode: TodoRecurrenceMode.Daily))!;
        var sibling = (await vm.AddStepAsync(parent.Id, "same"))!;
        var source = (await vm.AddStepAsync(parent.Id, "same"))!;
        if (operation == "repeat") await vm.SetCompletedAsync(parent.Id, true);

        await DuringBlockedWriteAsync(async (started, release) =>
        {
            var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var move = PromoteWithPausedDispatcher(vm, parent.Id, source.Id, resume.Task);
            await started;
            Task reopen = operation == "repeat" ? vm.SetCompletedAsync(parent.Id, false) : Task.CompletedTask;
            Task complete = operation switch
            {
                "batch" => vm.SetCompletedBatchAsync([parent.Id, other.Id], true),
                "external" => vm.ToggleExternalItemAsync(parent.Id),
                _ => vm.SetCompletedAsync(parent.Id, true)
            };
            var next = vm.FindItem(parent.Item.GeneratedNextItemId!)!;
            clock = clock.AddDays(1);
            vm.RefreshIfDateChanged();
            var delete = vm.DeleteStepAsync(next.Id, next.Steps[1].Id);
            var add = vm.AddStepAsync(next.Id, "same");
            string[] keep = next.Steps.Select(s => s.Id).ToArray();
            Task clear = operation == "clear" ? vm.ClearCompletedAsync() : Task.CompletedTask;
            try
            {
                var flush = vm.FlushForEndSession(() => { });
                release.Set();
                await flush.WaitAsync(TimeSpan.FromSeconds(10));
                Assert.False(move.IsCompleted);
                await CheckSavedAsync();
            }
            finally
            {
                resume.SetResult();
                await Task.WhenAll(move, reopen, complete, delete, add, clear).WaitAsync(TimeSpan.FromSeconds(10));
            }
            Assert.Equal(keep, next.Steps.Select(s => s.Id));
            Assert.Same(await add, next.Steps[1]);
            await CheckSavedAsync();
            if (operation == "clear") Assert.True(await vm.UndoLastActionAsync());
            Assert.Equal(sibling.Id, Assert.Single(vm.FindItem(parent.Id)!.Steps).Id);
            Assert.Equal(keep, next.Steps.Select(s => s.Id));

            async Task CheckSavedAsync()
            {
                var rows = (await Store().LoadAsync()).Items;
                Assert.Equal(keep, Assert.Single(rows, row => row.Id == next.Id).Steps.Select(s => s.Id));
                Assert.Single(rows, row => !row.IsDeleted && row.Text == "same");
            }
        });
    }

    [Theory]
    [InlineData("ordinary")]
    [InlineData("recurring")]
    [InlineData("paired")]
    public async Task PersonalRestoreCannotResurrectAnAlreadyPromotedStep(string target)
    {
        using var vm = Open();
        await vm.InitializeAsync();
        var other = (await vm.AddItemAsync("other"))!;
        var parent = (await vm.AddItemAsync("parent", recurrenceMode: TodoRecurrenceMode.Daily))!;
        var source = (await vm.AddStepAsync(parent.Id, "move"))!;
        await vm.AddStepAsync(parent.Id, "keep");
        if (target != "ordinary") await vm.SetCompletedAsync(parent.Id, true);
        var nextId = parent.Item.GeneratedNextItemId;
        string id = target == "paired" ? nextId! : parent.Id;

        await DuringBlockedWriteAsync(async (started, release) =>
        {
            var move = vm.PromoteStepAsync(parent.Id, source.Id);
            await started;
            var conflict = Personal("remove", id).ApplyAsync(vm);
            var unrelated = Personal("remove", other.Id).ApplyAsync(vm);
            release.Set();
            await Task.WhenAll(move, conflict, unrelated).WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Contains("todo.edit_in_progress", await conflict);
            Assert.Contains("\"changed\":true", await unrelated);
            Assert.NotNull(await move);
        });

        Assert.Contains("\"changed\":true", await Personal("remove", id).ApplyAsync(vm));
        Assert.Contains("\"changed\":true", await Personal("restore", id).ApplyAsync(vm));
        using var cold = Open();
        await cold.InitializeAsync();
        Assert.Single(cold.Items, row => row.Text == "move");
        Assert.Equal("keep", Assert.Single(cold.FindItem(parent.Id)!.Steps).Text);
        if (nextId is not null) Assert.Equal("keep", Assert.Single(cold.FindItem(nextId)!.Steps).Text);
    }

    [Fact]
    public async Task PromotionQueuedBehindPersonalRemovalCannotClaimADeletedStep()
    {
        using var vm = Open();
        await vm.InitializeAsync();
        var parent = (await vm.AddItemAsync("parent"))!;
        var source = (await vm.AddStepAsync(parent.Id, "move"))!;
        await DuringBlockedWriteAsync(async (started, release) =>
        {
            var remove = Personal("remove", parent.Id).ApplyAsync(vm);
            await started;
            var move = vm.PromoteStepAsync(parent.Id, source.Id);
            release.Set();
            await Task.WhenAll(remove, move).WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Contains("\"changed\":true", await remove);
            Assert.Null(await move);
        });
        Assert.Contains("\"changed\":true", await Personal("restore", parent.Id).ApplyAsync(vm));
        Assert.Equal(source.Id, Assert.Single(Assert.Single(vm.Items).Steps).Id);
    }

    [Theory]
    [InlineData("parent")]
    [InlineData("next")]
    [InlineData("task")]
    public async Task PersonalRemovalDuringUndoWaitsForBothChecklistsToBeRestored(string target)
    {
        using var vm = Open();
        await vm.InitializeAsync();
        var parent = (await vm.AddItemAsync("daily", recurrenceMode: TodoRecurrenceMode.Daily))!;
        var source = (await vm.AddStepAsync(parent.Id, "move"))!;
        await vm.SetCompletedAsync(parent.Id, true);
        var next = vm.FindItem(parent.Item.GeneratedNextItemId!)!;
        string nextStepId = Assert.Single(next.Steps).Id;
        var task = (await vm.PromoteStepAsync(parent.Id, source.Id))!;
        string id = target switch { "parent" => parent.Id, "next" => next.Id, _ => task.Id };

        await DuringBlockedWriteAsync(async (started, release) =>
        {
            var undo = vm.UndoLastActionAsync();
            await started;
            var conflict = Personal("remove", id).ApplyAsync(vm);
            release.Set();
            await Task.WhenAll(undo, conflict).WaitAsync(TimeSpan.FromSeconds(10));
            Assert.True(await undo);
            Assert.Contains("todo.edit_in_progress", await conflict);
        });

        Assert.Contains("\"changed\":true", await Personal("remove", next.Id).ApplyAsync(vm));
        Assert.Contains("\"changed\":true", await Personal("restore", next.Id).ApplyAsync(vm));
        using var cold = Open();
        await cold.InitializeAsync();
        Assert.Null(cold.FindItem(task.Id));
        Assert.Equal(source.Id, Assert.Single(cold.FindItem(parent.Id)!.Steps).Id);
        Assert.Equal(nextStepId, Assert.Single(cold.FindItem(next.Id)!.Steps).Id);
    }

    private static TodoSyncCommand Personal(string action, string id) =>
        TodoSyncCommand.Parse("todo." + action, JsonSerializer.SerializeToElement(new { id }));

    [Fact]
    public async Task CompletionDuringPromotionInheritsThePostMoveChecklist()
    {
        using var vm = Open();
        await vm.InitializeAsync();
        var parent = (await vm.AddItemAsync("daily", recurrenceMode: TodoRecurrenceMode.Daily))!;
        var source = (await vm.AddStepAsync(parent.Id, "move"))!;
        await vm.AddStepAsync(parent.Id, "stay");
        await DuringBlockedWriteAsync(async (started, release) =>
        {
            var write = vm.PromoteStepAsync(parent.Id, source.Id);
            await started;
            var complete = vm.SetCompletedAsync(parent.Id, true);
            var flush = vm.FlushForEndSession(() => { });
            release.Set();
            await Task.WhenAll(write, complete, flush).WaitAsync(TimeSpan.FromSeconds(10));
            Assert.True(await complete);
        });
        using var cold = Open();
        await cold.InitializeAsync();
        Assert.Equal(3, cold.Items.Count);
        Assert.Equal("stay", Assert.Single(cold.FindItem(parent.Id)!.Steps).Text);
        Assert.Equal("stay", Assert.Single(cold.FindItem(parent.Item.GeneratedNextItemId!)!.Steps).Text);
        Assert.True(await vm.UndoLastActionAsync()); // Undo completion, not the earlier promotion.
        Assert.False(parent.IsCompleted);
        Assert.Equal("stay", Assert.Single(parent.Steps).Text);
        Assert.Single(vm.Items, item => item.Text == "move");
    }

    private async Task DuringBlockedWriteAsync(Func<Task, ManualResetEventSlim, Task> run)
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        void Written(string path, string id)
        {
            if (id == _config.Id && started.TrySetResult()) release.Wait(TimeSpan.FromSeconds(10));
        }
        TodoWidgetStore.StoreChanged += Written;
        try { await run(started.Task.WaitAsync(TimeSpan.FromSeconds(10)), release); }
        finally
        {
            release.Set();
            TodoWidgetStore.StoreChanged -= Written;
        }
    }
}
