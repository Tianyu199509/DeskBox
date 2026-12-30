using DeskBox.Controls.WidgetContents;
using DeskBox.Models;
using DeskBox.Services;
using DeskBox.ViewModels;

namespace DeskBox.Tests;

public sealed class EndSessionCommitTests : IDisposable
{
    private const uint Query = 0x11;
    private const uint End = 0x16;
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("DeskBox-EndSession-");
    private QuickCaptureService Open() => new(new QuickCaptureStore(Path.Combine(_root.FullName, "notes")));
    private static QuickCaptureEndSessionDraft Draft(string body, params DroppedFilePath[] files) =>
        new(body, QuickCaptureAppearancePreset.Default, TextContentFormat.Markdown, files);

    private static QuickCaptureSurfaceContent.QuickCaptureSurfaceSwitchState Inline(
        QuickCaptureDraftCommit owner, string text, DroppedFilePath file) =>
        new(new(new("", "", default, "InlineComposer")), true, text, [file], owner);

    public void Dispose() => _root.Delete(recursive: true);

    [Fact]
    public async Task QueryAndCancellationLeaveEditorAndAttachmentsUsableUntilConfirmation()
    {
        var session = new AppLifecycleRecoveryWatcher.SessionEnd();
        var store = Open();
        var photo = await QuickCapturePaste.StageImageAsync([1, 2, 3]);
        string editor = "before cancellation";
        int attempts = 0;
        Task? write = null;
        void Flush()
        {
            attempts++;
            write = Draft(editor, photo).PersistAsync(store, recoveryDirectory: _root.FullName);
            editor = string.Empty;
        }

        try
        {
            Assert.Equal((nint)1, session.Handle(Query, 0, Flush));
            Assert.Equal((nint)1, session.Handle(Query, 0, Flush));
            Assert.Equal((nint)0, session.Handle(End, 0, Flush));
            Assert.Null(write);
            Assert.Equal("before cancellation", editor);
            Assert.True(File.Exists(photo.Path));
            Assert.Empty((await store.GetDataAsync()).Items);

            editor = "continued typing";
            Assert.Equal((nint)1, session.Handle(Query, 0, Flush));
            Assert.Equal((nint)0, session.Handle(End, 1, Flush));
            Assert.Equal((nint)0, session.Handle(End, 1, Flush));
            Assert.Equal(1, attempts);
            await write!.WaitAsync(TimeSpan.FromSeconds(10));
            var item = Assert.Single((await Open().GetDataAsync()).Items);
            Assert.Equal("continued typing", item.Body);
            Assert.Equal(new byte[] { 1, 2, 3 }, await File.ReadAllBytesAsync(Assert.Single(item.Attachments).FilePath));
            Assert.False(File.Exists(photo.Path));
        }
        finally { QuickCapturePaste.Release([photo]); }
    }

    [Fact]
    public async Task ConfirmationWithoutQuerySavesCurrentEditWithoutNeedingDispatcher()
    {
        var store = Open();
        var created = await store.AddDetailedItemWithResultAsync(null, "one", QuickCaptureAppearancePreset.Default);
        var draft = Draft("two") with { ItemId = created.Item!.Id, ExpectedBody = "one" };
        var session = new AppLifecycleRecoveryWatcher.SessionEnd();
        var blocked = new BlockedDispatcher();
        var previous = SynchronizationContext.Current;
        Task? write = null;
        try
        {
            SynchronizationContext.SetSynchronizationContext(blocked);
            session.Handle(End, 1, () => write = draft.PersistAsync(store, recoveryDirectory: _root.FullName));
        }
        finally { SynchronizationContext.SetSynchronizationContext(previous); }
        await write!.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(0, blocked.Posts);
        Assert.Equal("two", Assert.Single((await Open().GetDataAsync()).Items).Body);
    }

    [Fact]
    public async Task ConfirmationJoinsEarlierSubmissionAndReusesHibernatingReceipt()
    {
        var store = Open();
        var owner = new QuickCaptureDraftCommit();
        var first = Draft("first") with { Creation = owner.Capture() };
        await first.PersistAsync(store, recoveryDirectory: _root.FullName);
        var latest = Draft("corrected") with { Creation = owner.Capture() };
        await latest.PersistAsync(store, recoveryDirectory: _root.FullName);
        var item = Assert.Single((await Open().GetDataAsync()).Items);
        await Draft(item.Body).PersistAsync(store,
            Task.FromResult(new QuickCaptureWriteResult(true, false, item)), _root.FullName);
        Assert.Equal("corrected", Assert.Single((await Open().GetDataAsync()).Items).Body);
    }

    [Fact]
    public async Task OnlyAnUnconfirmedDirtyHibernatedEditReceivesALocalCopy()
    {
        var store = Open();
        var original = (await store.AddDetailedItemWithResultAsync(null, "original",
            QuickCaptureAppearancePreset.Default)).Item!;
        var clean = new QuickCaptureSurfaceContent.QuickCaptureSurfaceSwitchState(
            new(new("", "", default, "Detail", original.Id, true, original.Body)));
        static QuickCaptureEndSessionDraft[] Pending(QuickCaptureSurfaceContent.QuickCaptureSurfaceSwitchState state) =>
            QuickCaptureWidgetContentAdapter.HibernatedDrafts(state, TextContentFormat.Markdown, false, false).ToArray();
        Assert.Empty(Pending(clean));
        var write = Draft("latest edit") with { ItemId = original.Id, ExpectedBody = original.Body, RecoveryOnly = true };
        var dirty = clean with { PendingExistingEdit = write };
        Assert.Same(dirty, dirty.AcknowledgeExisting(write with { }));
        var pending = Assert.Single(Pending(dirty));
        Assert.Equal("original", pending.ExpectedBody);
        await pending.PersistAsync(store, recoveryDirectory: _root.FullName);
        Assert.Equal("original", Assert.Single((await Open().GetDataAsync()).Items).Body);
        var folder = Assert.Single(_root.GetDirectories("quick-jot").Single().GetDirectories());
        Assert.Equal("latest edit", await File.ReadAllTextAsync(Path.Combine(folder.FullName, "note.md")));
        var acknowledged = dirty.AcknowledgeExisting(write);
        Assert.Null(acknowledged.ExtendedState.BaseState.DetailDraft);
        Assert.Empty(Pending(acknowledged));
    }

    [Fact]
    public async Task HibernationAndRestoreJoinAnInlineSubmissionAndClearOnlyItsOwnDraft()
    {
        var owner = new QuickCaptureDraftCommit();
        var file = await QuickCapturePaste.StageImageAsync([12, 34]);
        var state = Inline(owner, "saved", file);
        var store = Open();
        int imports = 0;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<QuickCaptureWriteResult> Create()
        {
            imports++;
            await release.Task;
            var result = await store.AddComposedItemAsync(null, "saved", QuickCaptureAppearancePreset.Default,
                TextContentFormat.Markdown, false, [file], false);
            if (result.Saved) QuickCapturePaste.Release([file]);
            return result;
        }
        Task<QuickCaptureWriteResult> Submit() => owner.SaveAsync(owner.Capture(), "saved",
            QuickCaptureAppearancePreset.Default, TextContentFormat.Markdown, Create,
            _ => throw new InvalidOperationException());
        try
        {
            var explicitSave = Submit();
            var hibernation = Submit();
            Assert.Same(state, state.ReconcileInline());
            Assert.True(File.Exists(file.Path));
            release.SetResult();
            await Task.WhenAll(explicitSave, hibernation);
            var restored = state.ReconcileInline();
            Assert.False(restored.IsInlineComposerOpen);
            Assert.Null(restored.InlineComposerDraft);
            Assert.Null(restored.PendingInlineAttachments);
            Assert.Empty(QuickCaptureWidgetContentAdapter.HibernatedDrafts(state, TextContentFormat.Markdown, false, false));
            var edited = (state with { InlineComposerDraft = "new typing" }).ReconcileInline();
            Assert.Equal("new typing", edited.InlineComposerDraft);
            Assert.Null(edited.PendingInlineAttachments);
            Assert.Null(edited.InlineCreation);
            Assert.Equal(1, imports);
            Assert.False(File.Exists(file.Path));
            var item = Assert.Single((await Open().GetDataAsync()).Items);
            Assert.Equal(new byte[] { 12, 34 }, await File.ReadAllBytesAsync(Assert.Single(item.Attachments).FilePath));
        }
        finally
        {
            release.TrySetResult();
            QuickCapturePaste.Release([file]);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task EndSessionRetainsUnmaterializedInlineDraftWithoutReplayingItsImport(bool stillWriting)
    {
        var owner = new QuickCaptureDraftCommit();
        var file = await QuickCapturePaste.StageImageAsync([23, 45]);
        var state = Inline(owner, "drawing", file);
        var store = Open();
        var pending = new TaskCompletionSource<QuickCaptureWriteResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = owner.SaveAsync(owner.Capture(), "drawing", QuickCaptureAppearancePreset.Default,
            TextContentFormat.Markdown, () => pending.Task, _ => throw new InvalidOperationException());
        try
        {
            if (!stillWriting)
            {
                pending.SetResult(new(false, false, null));
                Assert.False((await first).Saved);
                Assert.True(owner.LastWriteFailed);
            }
            var final = Assert.Single(QuickCaptureWidgetContentAdapter.HibernatedDrafts(
                state, TextContentFormat.Markdown, false, false));
            await final.PersistAsync(store, recoveryDirectory: _root.FullName);
            Assert.Empty((await store.GetDataAsync()).Items);
            Assert.Equal(stillWriting, File.Exists(file.Path));
            var copy = Assert.Single(_root.GetDirectories("quick-jot").Single().GetDirectories());
            Assert.Equal("drawing", await File.ReadAllTextAsync(Path.Combine(copy.FullName, "note.md")));
            Assert.Equal(new byte[] { 23, 45 }, await File.ReadAllBytesAsync(Assert.Single(copy.GetFiles("*.png")).FullName));
        }
        finally
        {
            pending.TrySetResult(new(false, false, null));
            await first;
            QuickCapturePaste.Release([file]);
        }
    }

    [Fact]
    public async Task UnfinishedSubmissionIsNotReplayedOrStrippedOfItsStagingFiles()
    {
        var store = Open();
        var pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var photo = await QuickCapturePaste.StageImageAsync([7, 8]);
        try
        {
            await Draft("still saving", photo).PersistAsync(store, pending.Task, _root.FullName)
                .WaitAsync(TimeSpan.FromSeconds(8));
            Assert.Empty((await store.GetDataAsync()).Items);
            Assert.True(File.Exists(photo.Path));
            var recovery = Assert.Single(_root.GetDirectories("quick-jot").Single().GetDirectories());
            Assert.Equal("still saving", await File.ReadAllTextAsync(Path.Combine(recovery.FullName, "note.md")));
            Assert.Equal(new byte[] { 7, 8 }, await File.ReadAllBytesAsync(Assert.Single(recovery.GetFiles("*.png")).FullName));
        }
        finally
        {
            pending.TrySetResult();
            QuickCapturePaste.Release([photo]);
        }
    }

    [Fact]
    public async Task FailedAttachmentImportRetainsTextAndOrdinaryFileReferenceWithoutAnEmptyRecord()
    {
        var store = Open();
        string missing = Path.Combine(_root.FullName, "gone.txt");
        await Draft("unsaved", new DroppedFilePath(missing, "gone.txt", true))
            .PersistAsync(store, recoveryDirectory: _root.FullName);
        Assert.Empty((await store.GetDataAsync()).Items);
        var preserved = Assert.Single(_root.GetDirectories("quick-jot").Single().GetDirectories());
        Assert.Equal("unsaved", await File.ReadAllTextAsync(Path.Combine(preserved.FullName, "note.md")));
        Assert.Equal(missing, await File.ReadAllTextAsync(Path.Combine(preserved.FullName, "links.txt")));
    }

    [Fact]
    public async Task TodoConfirmationCapturesTitleAndNotesInOneOwnedSnapshot()
    {
        var config = new WidgetConfig { Id = Guid.NewGuid().ToString("N"), WidgetKind = WidgetKind.Todo };
        var store = new TodoWidgetStore(_root.FullName, config.Id);
        using var model = new TodoWidgetViewModel(store, TestServices.CreateLocalizationService(), config);
        await model.InitializeAsync();
        var item = await model.AddItemAsync("original");
        int saves = 0;
        void Saved(string path, string id) { if (id == config.Id) Interlocked.Increment(ref saves); }
        TodoWidgetStore.StoreChanged += Saved;
        try
        {
            var receipt = model.FlushForEndSession(() =>
            {
                _ = model.UpdateItemTextAsync(item!.Id, "updated");
                _ = model.UpdateNotesAsync(item.Id, "notes");
            });
            await receipt.WaitAsync(TimeSpan.FromSeconds(10));
            var restored = Assert.Single((await new TodoWidgetStore(_root.FullName, config.Id).LoadAsync()).Items);
            Assert.Equal("updated", restored.Text);
            Assert.Equal("notes", restored.Notes);
            Assert.Equal(1, saves);
            await model.FlushForEndSession(() => { });
            Assert.Equal(1, saves);
        }
        finally { TodoWidgetStore.StoreChanged -= Saved; }
    }

    [Fact]
    public async Task TodoFinalSnapshotTakesLatestNotesWhileTheEarlierAutosaveOwnsItsReceipt()
    {
        var config = new WidgetConfig { Id = Guid.NewGuid().ToString("N"), WidgetKind = WidgetKind.Todo };
        var store = new TodoWidgetStore(_root.FullName, config.Id);
        using var model = new TodoWidgetViewModel(store, TestServices.CreateLocalizationService(), config);
        await model.InitializeAsync();
        string itemId = (await model.AddItemAsync("title"))!.Id;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        void Written(string path, string id)
        {
            if (id == config.Id && started.TrySetResult()) release.Wait(TimeSpan.FromSeconds(10));
        }
        TodoWidgetStore.StoreChanged += Written;
        try
        {
            var first = model.UpdateNotesAsync(itemId, "first notes");
            await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            const string latest = "  latest notes\r\n";
            var final = model.FlushForEndSession(() => _ = model.UpdateItemTextAsync(itemId, "last title"),
                (itemId, latest));
            Assert.False(final.IsCompleted);
            release.Set();
            await Task.WhenAll(final, first).WaitAsync(TimeSpan.FromSeconds(10));
            var row = Assert.Single((await new TodoWidgetStore(_root.FullName, config.Id).LoadAsync()).Items);
            Assert.Equal("last title", row.Text);
            Assert.Equal(latest, row.Notes);
        }
        finally
        {
            release.Set();
            TodoWidgetStore.StoreChanged -= Written;
        }
    }

    [Fact]
    public async Task TodoCanCheckpointEditsBeforeNoteAttachmentImportPublishesItsBatch()
    {
        var config = new WidgetConfig { Id = Guid.NewGuid().ToString("N"), WidgetKind = WidgetKind.Todo };
        var store = new TodoWidgetStore(_root.FullName, config.Id);
        using var model = new TodoWidgetViewModel(store, TestServices.CreateLocalizationService(), config);
        await model.InitializeAsync();
        string id = (await model.AddItemAsync("before"))!.Id;
        string source = Path.Combine(_root.FullName, "source.dat");
        await File.WriteAllBytesAsync(source, new byte[1024 * 128]);
        var note = new QuickCaptureItem
        {
            Id = "source-note", Body = "imported",
            Attachments = [new() { FilePath = source, StorageMode = TodoAttachment.ManagedStorageMode }]
        };
        var paused = new PausedDispatcher();
        var original = SynchronizationContext.Current;
        Task<TodoNoteImportResult> importing;
        Task<bool> queuedEdit;
        try
        {
            SynchronizationContext.SetSynchronizationContext(paused);
            importing = model.ImportNotesAsync([note]);
        }
        finally { SynchronizationContext.SetSynchronizationContext(original); }
        try
        {
            await paused.Posted.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.False(importing.IsCompleted);
            queuedEdit = model.UpdateNotesAsync(id, "last notes");
            Assert.False(queuedEdit.IsCompleted);
            await model.FlushForEndSession(static () => { },
                (id, "last notes")).WaitAsync(TimeSpan.FromSeconds(10));
            var current = await new TodoWidgetStore(_root.FullName, config.Id).LoadAsync();
            Assert.Equal("last notes", Assert.Single(current.Items, row => row.Id == id).Notes);
            Assert.False(queuedEdit.IsCompleted);
        }
        finally { paused.Resume.SetResult(); }
        Assert.Equal(1, (await importing.WaitAsync(TimeSpan.FromSeconds(10))).Created);
        Assert.True(await queuedEdit.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal(0, (await model.ImportNotesAsync([note])).Created);
        var rows = (await new TodoWidgetStore(_root.FullName, config.Id).LoadAsync()).Items;
        Assert.Equal("before", Assert.Single(rows, row => row.Id == id).Text);
        Assert.Equal("last notes", Assert.Single(rows, row => row.Id == id).Notes);
        var imported = Assert.Single(rows, row => row.ConvertedFromNoteId == note.Id);
        Assert.True(File.Exists(Assert.Single(imported.Attachments).FilePath));
        Assert.True(File.Exists(source));
    }

    [Fact]
    public async Task TodoFinalEditCannotOverwriteAnAddWhoseRowHasNotBeenPublishedYet()
    {
        var config = new WidgetConfig { Id = Guid.NewGuid().ToString("N"), WidgetKind = WidgetKind.Todo };
        var store = new TodoWidgetStore(_root.FullName, config.Id);
        using var model = new TodoWidgetViewModel(store, TestServices.CreateLocalizationService(), config);
        await model.InitializeAsync();
        var original = await model.AddItemAsync("before");
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        void Written(string path, string id)
        {
            if (id == config.Id && started.TrySetResult()) release.Wait(TimeSpan.FromSeconds(10));
        }
        TodoWidgetStore.StoreChanged += Written;
        try
        {
            var adding = model.AddItemAsync("pending");
            await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Single(model.Items);
            var final = model.FlushForEndSession(() => _ = model.UpdateItemTextAsync(original!.Id, "latest edit"));
            Assert.False(final.IsCompleted);
            release.Set();
            await Task.WhenAll(final, adding).WaitAsync(TimeSpan.FromSeconds(10));
            var rows = (await new TodoWidgetStore(_root.FullName, config.Id).LoadAsync()).Items;
            Assert.Equal(["pending", "latest edit"], rows.Select(row => row.Text));
        }
        finally
        {
            release.Set();
            TodoWidgetStore.StoreChanged -= Written;
        }
    }

    private sealed class BlockedDispatcher : SynchronizationContext
    {
        internal int Posts;
        public override void Post(SendOrPostCallback callback, object? state) => Interlocked.Increment(ref Posts);
    }

    private sealed class PausedDispatcher : SynchronizationContext
    {
        internal TaskCompletionSource Posted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Resume { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override void Post(SendOrPostCallback callback, object? state)
        {
            Posted.TrySetResult();
            _ = Resume.Task.ContinueWith(_ => callback(state), TaskScheduler.Default);
        }
    }
}
