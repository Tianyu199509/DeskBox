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
