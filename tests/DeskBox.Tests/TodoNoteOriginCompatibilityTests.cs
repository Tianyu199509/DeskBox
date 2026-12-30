using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Nodes;
using DeskBox.Models;
using DeskBox.Services;
using DeskBox.ViewModels;

namespace DeskBox.Tests;

public sealed class TodoNoteOriginCompatibilityTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "DeskBox.Tests", Guid.NewGuid().ToString("N"));
    private static readonly DateTimeOffset Created = DateTimeOffset.Parse("2026-06-30T10:23:45.1234567+08:00");

    private TodoWidgetStore Store(string id = "list") => new(Path.Combine(_root, "widgets"), id);

    private TodoWidgetViewModel Editor(string id = "list", Func<string, Task<bool>>? recycle = null) =>
        new(Store(id), TestServices.CreateLocalizationService(),
            new WidgetConfig { Id = id, Name = "Todo", WidgetKind = WidgetKind.Todo },
            settingsService: null, recycleAttachmentFileAsync: recycle);

    private static TodoItem Row(string id = "task", string? note = "source") => new()
    {
        Id = id, ConvertedFromNoteId = note, Text = "private task title",
        Notes = "private markdown", CreatedAt = Created, UpdatedAt = Created
    };

    // Both shipped v4 serializers use typed documents with no extension data.
    // Model the fields dropped by each and rotate .bak exactly as the store does.
    private static async Task RewriteAsLegacyAsync(
        TodoWidgetStore store, bool v165 = true, Action<JsonArray>? edit = null)
    {
        JsonObject doc = JsonNode.Parse(await File.ReadAllTextAsync(store.StorePath))!.AsObject();
        Assert.Equal(4, doc["version"]!.GetValue<int>());
        JsonArray rows = doc["items"]!.AsArray();
        foreach (JsonNode? item in rows)
        {
            item!.AsObject().Remove("convertedFromNoteId");
            if (v165) item.AsObject().Remove("checklistSourceFingerprint");
        }
        edit?.Invoke(rows);
        await ResilientJsonStore.SaveAsync(store.StorePath, doc.ToJsonString());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LiveEditor_RetriesLockedDefaultAndPreservesAdoptedTasksOnTheNextWrite(bool ordinary)
    {
        const string fallback = "todo-default";
        string widgets = Path.Combine(_root, "widgets");
        var claimed = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "list" };
        if (ordinary)
            await Store("other").SaveAsync(new TodoWidgetData { Items = [Row("restored", "restored-note")] });
        var headless = Store(fallback);
        await headless.SaveAsync(new TodoWidgetData { Items = [Row("local")] });
        File.SetLastWriteTimeUtc(headless.StorePath, DateTime.UtcNow.AddMinutes(1));
        using var editor = Editor();
        await editor.InitializeAsync();
        using (File.Open(headless.StorePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            await editor.TryAdoptListsAsync(widgets, claimed);
        Assert.Equal(ordinary ? 1 : 0, editor.Items.Count);
        await editor.TryAdoptListsAsync(widgets, claimed);
        Assert.Contains(editor.Items, item => item.Id == "local");
        Assert.Single((await editor.ImportNotesAsync([new QuickCaptureItem { Id = "source", Body = "old note" }])).Skipped);
        Assert.NotNull(await editor.AddItemAsync("next task"));
        var committed = (await Store().LoadAsync()).Items;
        Assert.Equal(ordinary ? 3 : 2, committed.Count);
        Assert.Contains(committed, item => item.Id == "local" && item.ConvertedFromNoteId == "source");
        if (ordinary) Assert.Contains(committed, item => item.Id == "restored");
    }

    [Fact]
    public async Task LiveEditor_ReloadsConfirmedMergeEvenIfSourceDirectoryCannotBeArchived()
    {
        var source = Store("todo-default");
        await source.SaveAsync(new TodoWidgetData { Items = [Row("old")] });
        await Store().SaveAsync(new TodoWidgetData { Items = [Row("native", "native-note")] });
        using var editor = Editor();
        await editor.InitializeAsync();
        using (DeskBox.Platform.ManagedPath.OpenDirectory(Path.GetDirectoryName(source.StorePath)!,
            follow: false, pinName: true))
            await editor.TryAdoptListsAsync(Path.Combine(_root, "widgets"), new HashSet<string> { "list" });
        Assert.True(File.Exists(source.StorePath));
        Assert.Contains(editor.Items, item => item.Id == "old");
        Assert.NotNull(await editor.AddItemAsync("added"));
        Assert.Equal(3, (await Store().LoadAsync()).Items.Count);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TwoLegacyCommits_KeepEditsAndChecklistOrigins_AllowCopiesAndUndo(bool v165)
    {
        var note = new QuickCaptureItem
        {
            Id = "source", Body = "- [ ] first\n- [x] second", ContentFormat = TextContentFormat.Markdown
        };
        using (var initial = Editor())
            Assert.Equal(2, await initial.ImportQuickCaptureItemsAsync([note]));
        var store = Store();
        var firstId = (await store.LoadAsync()).Items[0].Id;
        await RewriteAsLegacyAsync(store, v165, rows =>
        {
            rows[0]!["text"] = "convertedFromNoteId"; // a title cannot signal schema support
            rows[0]!["sortOrder"] = 1;
            rows[1]!["sortOrder"] = 0;
        });
        await RewriteAsLegacyAsync(store, v165, rows => rows[0]!["isImportant"] = true);
        Assert.DoesNotContain("\"convertedFromNoteId\":", await File.ReadAllTextAsync(
            ResilientJsonStore.GetBackupPath(store.StorePath)));
        string original = await File.ReadAllTextAsync(store.StorePath);
        using var reopened = Editor();
        await reopened.InitializeAsync();
        Assert.Equal(0, await reopened.ImportQuickCaptureItemsAsync([note]));
        Assert.Equal(original, await File.ReadAllTextAsync(store.StorePath));
        Assert.Equal(firstId, reopened.Items[1].Id);
        Assert.Equal("convertedFromNoteId", reopened.Items[1].Text);
        Assert.True(reopened.Items[1].Item.IsImportant);
        Assert.All(reopened.Items, row => Assert.Equal(note.Id, row.Item.ConvertedFromNoteId));
        Assert.Equal(2, (await reopened.ImportNotesAsync([note], allowCopies: true)).Created);
        Assert.True(await reopened.UndoLastActionAsync());
        await RewriteAsLegacyAsync(store, v165);
        var afterUndo = await Store().LoadAsync();
        Assert.Equal(2, afterUndo.Items.Count(i => !i.IsDeleted && i.ConvertedFromNoteId == "source"));
        Assert.All(afterUndo.Items.Where(i => i.IsDeleted), row => Assert.Null(row.ConvertedFromNoteId));
    }

    [Fact]
    public async Task ImportedCurrentFile_OnlyTheEditorSeedsOrigins_WithoutChangingThePrimary()
    {
        var store = Store();
        var row = Row();
        row.LinkedNoteIds = ["linked"];
        row.ChecklistSourceFingerprint = "private fingerprint";
        string raw = JsonSerializer.Serialize(new TodoWidgetData { Items = [row] }, TodoJsonContext.Default.StoreData);
        await File.WriteAllTextAsync(store.StorePath, raw);
        await store.LoadReadOnlySnapshotAsync();
        await Store().LoadAsync();
        Assert.False(File.Exists(store.NoteOriginsPath));

        using var editor = Editor();
        await editor.InitializeAsync();
        string companion = await File.ReadAllTextAsync(store.NoteOriginsPath);
        Assert.DoesNotContain("private", companion);
        Assert.DoesNotContain("linked", companion);
        Assert.Equal(raw, await File.ReadAllTextAsync(store.StorePath));
        await RewriteAsLegacyAsync(store);
        var recovered = Assert.Single((await Store().LoadAsync()).Items);
        Assert.Equal("source", recovered.ConvertedFromNoteId);
        Assert.Equal("linked", Assert.Single(recovered.LinkedNoteIds!));
        Assert.Null(recovered.ChecklistSourceFingerprint);
    }

    [Fact]
    public async Task ReplacementsTombstonesAndAmbiguousIds_NeverReceiveOrigins()
    {
        var store = Store();
        await store.SaveAsync(new TodoWidgetData
        {
            Items = [Row("deleted"), Row("reused"), Row("duplicate"), Row("external"), Row("same-title"), Row("keep")]
        });
        await RewriteAsLegacyAsync(store, edit: rows =>
        {
            rows[0]!["isDeleted"] = true;
            rows[1]!["createdAt"] = Created.AddTicks(1);
            rows.Add(rows[2]!.DeepClone());
            rows[3]!["externalSource"] = "new-provider";
            rows[3]!["externalId"] = "new-id";
            rows[4]!["id"] = "new-item";
            rows[5]!["deviceId"] = "another-writer";
            rows[5]!["updatedAt"] = Created.AddDays(1);
        });
        var data = await Store().LoadForEditingAsync();
        Assert.Equal("keep", Assert.Single(data.Items, i => i.ConvertedFromNoteId == "source").Id);
        Assert.All(data.Items.Where(i => i.Id != "keep"), i => Assert.Null(i.ConvertedFromNoteId));
        Assert.Equal("new-id", data.Items.Single(i => i.Id == "external").ExternalId);
        Assert.True(data.Items.Single(i => i.Id == "deleted").IsDeleted);
        Assert.DoesNotContain("deleted", await File.ReadAllTextAsync(store.NoteOriginsPath));
    }

    [Fact]
    public async Task IndependentListsAndDataRoots_CannotBorrowEachOthersIndex()
    {
        var store = Store();
        await store.SaveAsync(new TodoWidgetData { Items = [Row()] });
        await RewriteAsLegacyAsync(store);
        var otherList = Store("second");
        File.Copy(store.StorePath, otherList.StorePath);
        File.Copy(store.NoteOriginsPath, otherList.NoteOriginsPath);
        Assert.Null(Assert.Single((await otherList.LoadAsync()).Items).ConvertedFromNoteId);

        var moved = new TodoWidgetStore(Path.Combine(_root, "moved", "widgets"), "list");
        File.Copy(store.StorePath, moved.StorePath);
        Assert.Null(Assert.Single((await moved.LoadAsync()).Items).ConvertedFromNoteId);
        File.Copy(store.NoteOriginsPath, moved.NoteOriginsPath);
        Assert.Equal("source", Assert.Single((await moved.LoadAsync()).Items).ConvertedFromNoteId);
        File.Delete(moved.NoteOriginsPath);
        Assert.Null(Assert.Single((await moved.LoadAsync()).Items).ConvertedFromNoteId);
    }

    [Fact]
    public async Task CurrentPrimaryWins_AndExplicitRemovalClearsIndex()
    {
        var store = Store();
        await store.SaveAsync(new TodoWidgetData { Items = [Row()] });
        await File.WriteAllTextAsync(store.StorePath, JsonSerializer.Serialize(
            new TodoWidgetData { Items = [Row(note: "new-source")] }, TodoJsonContext.Default.StoreData));
        Assert.Equal("new-source", Assert.Single((await store.LoadForEditingAsync()).Items).ConvertedFromNoteId);
        await RewriteAsLegacyAsync(store);
        Assert.Equal("new-source", Assert.Single((await store.LoadAsync()).Items).ConvertedFromNoteId);
        await store.SaveAsync(new TodoWidgetData { Items = [Row(note: null)] });
        Assert.False(File.Exists(store.NoteOriginsPath));
        await RewriteAsLegacyAsync(store);
        Assert.Null(Assert.Single((await Store().LoadAsync()).Items).ConvertedFromNoteId);
        await store.SaveAsync(new TodoWidgetData { Items = [Row()] });
        await store.ClearAsync();
        Assert.False(File.Exists(store.NoteOriginsPath));
        Assert.Empty((await store.LoadAsync()).Items);
        await store.SaveAsync(new TodoWidgetData { Items = [Row()] });
        await TodoWidgetStore.DeleteForWidgetAsync(Path.Combine(_root, "widgets"), "list");
        Assert.False(Directory.Exists(Path.GetDirectoryName(store.StorePath)));
    }

    [Fact]
    public async Task OrphanAdoption_TransfersOnlyTheSelectedListsOrigins()
    {
        var store = Store();
        await store.SaveAsync(new TodoWidgetData { Items = [Row()] });
        await RewriteAsLegacyAsync(store);
        Assert.Equal("list", await TodoWidgetStore.TryAdoptOrphanedStoreAsync(
            Path.Combine(_root, "widgets"), "adopted", new HashSet<string>()));
        var target = Store("adopted");
        await RewriteAsLegacyAsync(target, edit: rows => rows[0]!["text"] = "after adoption");
        Assert.Equal("source", Assert.Single((await target.LoadAsync()).Items).ConvertedFromNoteId);
    }

    [Theory]
    [InlineData("broken-backup")]
    [InlineData("wrong-shape-backup")]
    [InlineData("broken-index")]
    [InlineData("foreign-index")]
    public async Task OrphanAdoption_ValidPrimarySurvivesUntrustedAuxiliaryFiles(string scenario)
    {
        var source = Store();
        await source.SaveAsync(new TodoWidgetData { Items = [Row()] });
        if (scenario != "broken-index") await RewriteAsLegacyAsync(source);
        string path = scenario.EndsWith("backup", StringComparison.Ordinal)
            ? ResilientJsonStore.GetBackupPath(source.StorePath) : source.NoteOriginsPath;
        string damaged = scenario == "wrong-shape-backup" ? """{"version":4,"items":false}""" : "{torn";
        if (scenario == "foreign-index")
        {
            // This unrelated index would start matching immediately after the rename.
            var foreign = JsonNode.Parse(await File.ReadAllTextAsync(path))!;
            foreign["widgetId"] = "adopted";
            damaged = foreign.ToJsonString();
        }
        await File.WriteAllTextAsync(path, damaged);
        string widgets = Path.Combine(_root, "widgets");
        Assert.Equal("list", await TodoWidgetStore.TryAdoptOrphanedStoreAsync(widgets, "adopted", new HashSet<string>()));
        var target = Store("adopted");
        var row = Assert.Single((await target.LoadForEditingAsync()).Items);
        Assert.Equal("private task title", row.Text);
        Assert.Equal(scenario == "foreign-index" ? null : "source", row.ConvertedFromNoteId);
        string kept = Assert.Single(Directory.GetFiles(Path.GetDirectoryName(target.StorePath)!,
            Path.GetFileName(path) + ".corrupt-*"));
        Assert.Equal(damaged, await File.ReadAllTextAsync(kept));
    }

    [Fact]
    public async Task OrphanAdoption_FailedPublicationRestoresOriginalAuxiliaryFiles()
    {
        var source = Store();
        await source.SaveAsync(new TodoWidgetData { Items = [Row()] });
        string folder = Path.GetDirectoryName(source.StorePath)!;
        string backup = ResilientJsonStore.GetBackupPath(source.StorePath);
        await File.WriteAllTextAsync(backup, "{broken backup");
        await File.WriteAllTextAsync(source.NoteOriginsPath, "{broken index");
        var original = Directory.GetFiles(folder).ToDictionary(path => path, File.ReadAllBytes);
        await Assert.ThrowsAsync<IOException>(() => TodoWidgetStore.AdoptUnderGatesAsync(
            folder, Path.Combine(_root, "widgets", "adopted"), CancellationToken.None,
            () => throw new IOException("rename failed")));
        Assert.Equal(original.Keys.Order(), Directory.GetFiles(folder).Order());
        foreach (var (path, bytes) in original)
            Assert.Equal(bytes, await File.ReadAllBytesAsync(path));
    }

    [Theory]
    [InlineData("broken-primary")]
    [InlineData("empty-primary")]
    [InlineData("future-primary")]
    [InlineData("future-backup")]
    [InlineData("future-index")]
    public async Task OrphanAdoption_SkipsIncompatibleNewestListWithoutPromotingItsBackup(string scenario)
    {
        string widgets = Path.Combine(_root, "widgets");
        var older = Store("older");
        await older.SaveAsync(new TodoWidgetData { Items = [Row("eligible")] });
        File.SetLastWriteTimeUtc(older.StorePath, DateTime.UtcNow.AddDays(-1));
        var newest = Store("newest");
        await newest.SaveAsync(new TodoWidgetData { Items = [Row("backup")] });
        await newest.SaveAsync(new TodoWidgetData { Items = [Row("latest")] });
        string path = scenario switch
        {
            "future-index" => newest.NoteOriginsPath,
            "future-backup" => ResilientJsonStore.GetBackupPath(newest.StorePath),
            _ => newest.StorePath
        };
        await File.WriteAllTextAsync(path, scenario switch
        {
            "broken-primary" => "{bad",
            "empty-primary" => """{"version":4,"items":[{"text":""}]}""",
            _ => """{"version":99,"items":[{"text":"future"}],"unknown":true}"""
        });
        string folder = Path.GetDirectoryName(newest.StorePath)!;
        var original = Directory.GetFiles(folder).ToDictionary(file => file, File.ReadAllBytes);

        Assert.Equal("older", await TodoWidgetStore.TryAdoptOrphanedStoreAsync(widgets, "adopted", new HashSet<string>()));
        Assert.Equal("eligible", Assert.Single((await Store("adopted").LoadAsync()).Items).Id);
        Assert.Equal(original.Keys.Order(), Directory.GetFiles(folder).Order());
        foreach (var (file, bytes) in original)
            Assert.Equal(bytes, await File.ReadAllBytesAsync(file));
    }

    [Theory]
    [InlineData("index")]
    [InlineData("backup")]
    [InlineData("directory")]
    public async Task BlockedAdoption_KeepsSourceIntact_ThenRebasesBothCopiesAndTheIndexOnRetry(string blocked)
    {
        string widgets = Path.Combine(_root, "widgets");
        var source = Store();
        string sourceDir = Path.GetDirectoryName(source.StorePath)!;
        string original = Path.Combine(Directory.CreateDirectory(
            Path.Combine(source.AttachmentDirectory, "task")).FullName, "keep.txt");
        await File.WriteAllTextAsync(original, "preserve this copy");
        var row = Row();
        row.Attachments =
        [
            new() { FilePath = original, StorageMode = TodoAttachment.ManagedStorageMode },
            new() { FilePath = original, StorageMode = TodoAttachment.LinkedStorageMode }
        ];
        await source.SaveAsync(new TodoWidgetData { Items = [row] });
        await RewriteAsLegacyAsync(source);
        await RewriteAsLegacyAsync(source, edit: items => items[0]!["text"] = "latest title");
        string backup = ResilientJsonStore.GetBackupPath(source.StorePath);
        string[] paths = [source.StorePath, backup, source.NoteOriginsPath, original];
        var before = paths.Select(File.ReadAllBytes).ToArray();
        Task<string?> Adopt() => TodoWidgetStore.TryAdoptOrphanedStoreAsync(widgets, "adopted", new HashSet<string>());
        using (IDisposable held = blocked == "directory"
            ? ManagedPath.OpenDirectory(sourceDir, follow: false, pinName: true)
            : File.Open(blocked == "index" ? source.NoteOriginsPath : backup, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            Assert.Null(await Adopt());
            Assert.False(Directory.Exists(Path.Combine(widgets, "adopted")));
        }
        for (int i = 0; i < paths.Length; i++)
            Assert.Equal(before[i], await File.ReadAllBytesAsync(paths[i]));

        Assert.Equal("list", await Adopt());
        Assert.False(Directory.Exists(sourceDir));
        var target = Store("adopted");
        string expected = Path.Combine(target.AttachmentDirectory, "task", "keep.txt");
        Assert.Equal("preserve this copy", await File.ReadAllTextAsync(expected));
        Assert.Equal("adopted", JsonNode.Parse(await File.ReadAllTextAsync(target.NoteOriginsPath))!["widgetId"]!.GetValue<string>());
        foreach (string title in new[] { "latest title", "private task title" })
        {
            if (title != "latest title") await File.WriteAllTextAsync(target.StorePath, "{corrupt");
            var recycled = new List<string>();
            using var editor = Editor("adopted", path => { recycled.Add(path); return Task.FromResult(true); });
            await editor.InitializeAsync();
            var adopted = Assert.Single(editor.Items).Item;
            Assert.Equal(title, adopted.Text);
            Assert.Equal("source", adopted.ConvertedFromNoteId);
            Assert.Equal(expected, adopted.Attachments[0].FilePath);
            Assert.Equal("widgets/adopted/attachments/task/keep.txt", adopted.Attachments[0].ManagedRelativePath);
            Assert.Equal(original, adopted.Attachments[1].FilePath);
            Assert.Empty(recycled);
        }
    }

    [Fact]
    public async Task InterruptedAdoption_OnlyTheRenamedDirectoryCanRecoverThePendingOrigin()
    {
        var source = Store();
        await source.SaveAsync(new TodoWidgetData { Items = [Row()] });
        await RewriteAsLegacyAsync(source);
        string target = Path.Combine(_root, "widgets", "adopted");
        await RestorePreparedFilesAsync(source, target);
        string folder = Path.GetDirectoryName(source.StorePath)!;
        Directory.Move(folder, target);
        var actual = Store("adopted");
        // A v4 legacy editor can rewrite the in-flight primary before a new
        // process resumes. Only the pending index then knows the source ID.
        await RewriteAsLegacyAsync(actual);
        var copy = new TodoWidgetStore(Path.Combine(_root, "copy", "widgets"), "adopted");
        File.Copy(actual.StorePath, copy.StorePath);
        File.Copy(actual.NoteOriginsPath, copy.NoteOriginsPath);
        Assert.Null(Assert.Single((await copy.LoadAsync()).Items).ConvertedFromNoteId);
        Assert.Equal("source", Assert.Single((await actual.LoadForEditingAsync()).Items).ConvertedFromNoteId);
        Assert.DoesNotContain("pendingWidgetId", await File.ReadAllTextAsync(actual.NoteOriginsPath));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InterruptedAdoption_UsesOnlyTheOwningFoldersAttachment_AndCanBeRetried(bool renamed)
    {
        var source = Store();
        string folder = Path.GetDirectoryName(source.StorePath)!;
        string target = Path.Combine(_root, "widgets", "adopted");
        string suffix = Path.Combine("attachments", "task", "keep.txt");
        string file = Path.Combine(folder, suffix);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        await File.WriteAllTextAsync(file, "the actual attachment");
        var row = Row();
        row.Attachments = [new() { FilePath = file, StorageMode = TodoAttachment.ManagedStorageMode }];
        await source.SaveAsync(new TodoWidgetData { Items = [row] });
        await RewriteAsLegacyAsync(source);
        await RewriteAsLegacyAsync(source);
        await RestorePreparedFilesAsync(source, target);
        if (renamed) Directory.Move(folder, target);

        string owner = renamed ? "adopted" : "list";
        string other = renamed ? folder : target;
        string unrelated = Path.Combine(other, suffix);
        Directory.CreateDirectory(Path.GetDirectoryName(unrelated)!);
        await File.WriteAllTextAsync(unrelated, "same name belonging to a different list");
        var current = Store(owner);
        foreach (bool recoverBackup in new[] { false, true })
        {
            if (recoverBackup) await File.WriteAllTextAsync(current.StorePath, "{bad");
            var recycled = new List<string>();
            using var editor = Editor(owner, path => { recycled.Add(path); return Task.FromResult(true); });
            await editor.InitializeAsync();
            var item = Assert.Single(editor.Items).Item;
            Assert.Equal("source", item.ConvertedFromNoteId);
            var attachment = Assert.Single(item.Attachments);
            Assert.Equal(Path.Combine(renamed ? target : folder, suffix), attachment.FilePath);
            Assert.Equal("the actual attachment", await File.ReadAllTextAsync(attachment.FilePath));
            Assert.Empty(recycled);
        }
        Assert.Equal(owner, await TodoWidgetStore.TryAdoptOrphanedStoreAsync(
            Path.Combine(_root, "widgets"), "retry", new HashSet<string>()));
        var retried = Assert.Single((await Store("retry").LoadAsync()).Items);
        Assert.Equal("source", retried.ConvertedFromNoteId);
        Assert.Equal("the actual attachment", await File.ReadAllTextAsync(Assert.Single(retried.Attachments).FilePath));
        Assert.Equal("same name belonging to a different list", await File.ReadAllTextAsync(unrelated));
    }

    private static async Task RestorePreparedFilesAsync(TodoWidgetStore source, string target)
    {
        // Capture the exact production state at the directory rename boundary,
        // then put those bytes back to simulate process death without rollback.
        string folder = Path.GetDirectoryName(source.StorePath)!;
        var prepared = new Dictionary<string, byte[]>();
        await Assert.ThrowsAsync<IOException>(() => TodoWidgetStore.AdoptUnderGatesAsync(
            folder, target, CancellationToken.None, () =>
            {
                foreach (string path in Directory.EnumerateFiles(folder, "todo*"))
                    prepared[path] = File.ReadAllBytes(path);
                throw new IOException("interrupted at publication");
            }));
        Assert.NotEmpty(prepared);
        foreach (var (path, bytes) in prepared) await File.WriteAllBytesAsync(path, bytes);
    }

    [Fact]
    public async Task CorruptAndDuplicateIndexes_AreIgnoredWithoutRollingBackThePrimary()
    {
        var store = Store();
        await store.SaveAsync(new TodoWidgetData { Items = [Row()] });
        var doc = JsonNode.Parse(await File.ReadAllTextAsync(store.NoteOriginsPath))!;
        var entries = doc["items"]!.AsArray();
        entries.Add(entries[0]!.DeepClone());
        await RewriteAsLegacyAsync(store, edit: rows => rows[0]!["text"] = "latest title");
        string primary = await File.ReadAllTextAsync(store.StorePath);
        foreach (string badIndex in new[] { doc.ToJsonString(), "{bad", "null", "{\"version\":999}" })
        {
            await File.WriteAllTextAsync(store.NoteOriginsPath, badIndex);
            var row = Assert.Single((await Store().LoadAsync()).Items);
            Assert.Null(row.ConvertedFromNoteId);
            Assert.Equal("latest title", row.Text);
            Assert.Equal(primary, await File.ReadAllTextAsync(store.StorePath));
            Assert.Equal(badIndex, await File.ReadAllTextAsync(store.NoteOriginsPath));
        }
    }

    [Fact]
    public async Task RestoredLegacyBackup_RecoversMatchingOriginsOnFirstLoad()
    {
        var store = Store();
        await store.SaveAsync(new TodoWidgetData { Items = [Row()] });
        await RewriteAsLegacyAsync(store, edit: items => items[0]!["text"] = "version in backup");
        await RewriteAsLegacyAsync(store, edit: items => items[0]!["text"] = "latest");
        await File.WriteAllTextAsync(store.StorePath, "{bad");
        var restored = Assert.Single((await Store().LoadForEditingAsync()).Items);
        Assert.Equal("version in backup", restored.Text);
        Assert.Equal("source", restored.ConvertedFromNoteId);
        Assert.DoesNotContain("convertedFromNoteId", await File.ReadAllTextAsync(store.StorePath));
    }

    [Theory]
    [InlineData("primary")]
    [InlineData("backup")]
    [InlineData("stale-tombstone")]
    [InlineData("backup-only")]
    [InlineData("no-list")]
    public async Task QuarantinedList_PreservesUncertainAttachmentsAcrossRestartButRecyclesNewDeletions(string scenario)
    {
        var store = Store();
        string path = Path.Combine(Directory.CreateDirectory(
            Path.Combine(store.AttachmentDirectory, "task")).FullName, "recover.txt");
        await File.WriteAllTextAsync(path, "recoverable original");
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddDays(-10));
        string backup = ResilientJsonStore.GetBackupPath(store.StorePath);
        if (scenario is "stale-tombstone" or "backup-only")
        {
            var deleted = Row();
            deleted.IsDeleted = true;
            await File.WriteAllTextAsync(backup, JsonSerializer.Serialize(
                new TodoWidgetData { Items = [deleted] }, TodoJsonContext.Default.StoreData));
        }
        if (scenario is not ("backup-only" or "no-list"))
            await File.WriteAllTextAsync(scenario == "backup" ? backup : store.StorePath, "{damaged");
        var recycled = new List<string>();
        Task<bool> Record(string file)
        {
            recycled.Add(file);
            return Task.FromResult(true);
        }

        using (var editor = Editor(recycle: Record))
        {
            await editor.InitializeAsync();
            Assert.Empty(recycled);
            var fresh = await editor.AddItemAsync("new task");
            Assert.NotNull(fresh);
            string file = Path.Combine(_root, "fresh.txt");
            await File.WriteAllTextAsync(file, "new attachment");
            var copy = await editor.AddAttachmentPathAsync(fresh.Id, file, copyToManagedStorageOverride: true);
            Assert.NotNull(copy);
            Assert.True(await editor.DeleteItemAsync(fresh.Id));
            Assert.Empty(recycled);
            await editor.DismissUndoAsync();
            Assert.Equal(copy.FilePath, Assert.Single(recycled));
        }
        recycled.Clear();
        using var reopened = Editor(recycle: Record);
        await reopened.InitializeAsync();
        Assert.Empty(recycled);
        Assert.NotNull(await reopened.AddItemAsync("another task"));
        await reopened.ReclaimUnreferencedAttachmentsAsync();
        Assert.Empty(recycled);
        Assert.Equal("recoverable original", await File.ReadAllTextAsync(path));
    }

    [Fact]
    public async Task OfflineCleanup_AfterQuarantineOnlyReleasesTheExactManagedCopy()
    {
        var store = Store();
        await File.WriteAllTextAsync(store.StorePath, "{bad");
        await store.LoadAsync();
        string folder = Directory.CreateDirectory(Path.Combine(store.AttachmentDirectory, "task")).FullName;
        string old = Path.Combine(folder, "old.txt");
        string released = Path.Combine(folder, "removed.txt");
        await File.WriteAllTextAsync(old, "uncertain");
        await File.WriteAllTextAsync(released, "explicitly removed");
        var deleted = Row();
        deleted.Attachments = [new() { StorageMode = TodoAttachment.ManagedStorageMode, FilePath = released }];
        deleted.IsDeleted = true;
        store.StripDeletedItem(deleted);
        var snapshot = new TodoWidgetData { Items = [deleted] };
        await store.SaveAsync(snapshot);
        var recycled = new List<string>();
        await store.RecycleUnreferencedAttachmentsAsync(new HashSet<string>(),
            file => { recycled.Add(file); return Task.FromResult(true); }, snapshot.Items, TimeSpan.FromMinutes(2));
        Assert.Equal(released, Assert.Single(recycled));
    }

    [Theory]
    [InlineData("""{"version":2,"items":{"unknown":"new shape"}}""")]
    [InlineData("""{"schemaVersion":99,"items":"unknown"}""")]
    public async Task FutureOriginFormat_IsNotReplacedEvenWhenItsPayloadCannotBeParsed(string future)
    {
        var store = Store();
        await store.SaveAsync(new TodoWidgetData { Items = [Row()] });
        await File.WriteAllTextAsync(store.NoteOriginsPath, future);
        var current = await store.LoadForEditingAsync();
        Assert.Equal("source", Assert.Single(current.Items).ConvertedFromNoteId);
        current.Items[0].Text = "current edit";
        await store.SaveAsync(current);
        Assert.Equal(future, await File.ReadAllTextAsync(store.NoteOriginsPath));
        Assert.Equal("current edit", Assert.Single((await Store().LoadAsync()).Items).Text);
    }

    [Fact]
    public async Task UnavailableIndex_DoesNotFailACommittedSave_OrPoisonLaterRefreshes()
    {
        var store = Store();
        Directory.CreateDirectory(store.NoteOriginsPath);
        await store.SaveAsync(new TodoWidgetData { Items = [Row()] });
        Assert.Contains("\"convertedFromNoteId\"", await File.ReadAllTextAsync(store.StorePath));
        Directory.Delete(store.NoteOriginsPath);
        await Store().LoadForEditingAsync();
        Assert.True(File.Exists(store.NoteOriginsPath));
        await RewriteAsLegacyAsync(store);
        var reader = Store();
        using var editor = Editor();
        var note = new QuickCaptureItem { Id = "source", Body = "same note" };
        string original = await File.ReadAllTextAsync(store.StorePath);
        string origins = await File.ReadAllTextAsync(store.NoteOriginsPath);
        using (File.Open(store.NoteOriginsPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.Null(Assert.Single((await reader.LoadReadOnlySnapshotAsync()).Items).ConvertedFromNoteId);
            await Assert.ThrowsAsync<IOException>(() => reader.LoadAsync());
            await Assert.ThrowsAsync<IOException>(() => editor.ImportNotesAsync([note]));
            Assert.False(editor.IsInitialized);
        }
        await Assert.ThrowsAsync<IOException>(() => reader.ClearAsync());
        await Assert.ThrowsAsync<InvalidOperationException>(() => editor.AddItemAsync("must not overwrite"));
        Assert.Equal(original, await File.ReadAllTextAsync(store.StorePath));
        Assert.Equal(origins, await File.ReadAllTextAsync(store.NoteOriginsPath));
        Assert.Equal(0, (await editor.ImportNotesAsync([note])).Created);
        Assert.Equal("source", Assert.Single(editor.Items).Item.ConvertedFromNoteId);
        Assert.NotNull(await editor.AddItemAsync("ordinary edit"));
        Assert.Equal("task", Assert.Single((await reader.LoadAsync()).Items, i => i.ConvertedFromNoteId == note.Id).Id);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LockedPrimary_OnlyReadOnlyConsumersCanUseFallback_ThenTheExistingEditorCanRetry(bool backup)
    {
        var store = Store();
        await store.SaveAsync(new TodoWidgetData { Items = [Row("previous", note: null)] });
        var reclaimed = new List<string>();
        using var editor = Editor(recycle: path => { reclaimed.Add(path); return Task.FromResult(true); });
        await editor.InitializeAsync();
        Assert.Equal("previous", Assert.Single(editor.Items).Id);
        string attachment = Path.Combine(Directory.CreateDirectory(
            Path.Combine(store.AttachmentDirectory, "latest")).FullName, "latest.txt");
        await File.WriteAllTextAsync(attachment, "live attachment");
        var latest = Row("latest");
        latest.Attachments.Add(new() { FilePath = attachment, StorageMode = TodoAttachment.ManagedStorageMode });
        string current = JsonSerializer.Serialize(new TodoWidgetData { Items = [latest] }, TodoJsonContext.Default.StoreData);
        if (backup) File.Copy(store.StorePath, ResilientJsonStore.GetBackupPath(store.StorePath));
        await File.WriteAllTextAsync(store.StorePath, current);
        var reader = Store();
        TodoWidgetData fallback;
        using (File.Open(store.StorePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            fallback = await reader.LoadReadOnlySnapshotAsync();
            if (backup) Assert.Equal("previous", Assert.Single(fallback.Items).Id);
            else Assert.Empty(fallback.Items);
            Assert.True(reader.IsReadOnly);
            await Assert.ThrowsAsync<IOException>(() => editor.InitializeAsync());
            Assert.Empty(reclaimed);
        }
        await Assert.ThrowsAsync<IOException>(() => reader.SaveAsync(TodoWidgetStore.CloneData(fallback)));
        await Assert.ThrowsAsync<InvalidOperationException>(() => editor.AddItemAsync("must not overwrite"));
        Assert.Equal(current, await File.ReadAllTextAsync(store.StorePath));
        var note = new QuickCaptureItem { Id = "source", Body = "same note" };
        Assert.Equal("source", Assert.Single((await editor.ImportNotesAsync([note])).Skipped).Id);
        Assert.Equal("latest", Assert.Single(editor.Items).Id);
        Assert.Empty(reclaimed);
        Assert.Equal("latest", Assert.Single((await reader.LoadAsync()).Items).Id);
        Assert.False(reader.IsReadOnly);
    }

    [Fact]
    public async Task LockedBackup_RequiresReload_ThenAdoptsTheRestoredFutureSchemaGuard()
    {
        var store = Store();
        string backup = ResilientJsonStore.GetBackupPath(store.StorePath);
        const string future = """{"version":99,"items":"unknown-format"}""";
        await File.WriteAllTextAsync(backup, future);
        using (File.Open(backup, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            await Assert.ThrowsAsync<IOException>(() => store.LoadForEditingAsync());
        await Assert.ThrowsAsync<IOException>(() => store.ClearAsync());
        Assert.False(File.Exists(store.StorePath));
        Assert.Equal(99, (await store.LoadForEditingAsync()).Version);
        Assert.True(store.IsReadOnly);
        Assert.False(store.RequiresReload);
        await store.ClearAsync();
        Assert.Equal(future, await File.ReadAllTextAsync(store.StorePath));
    }

    [Fact]
    public async Task LockedOptionalIndex_DoesNotBlockEditsWhenPrimaryHasTheOrigin()
    {
        var store = Store();
        await store.SaveAsync(new TodoWidgetData { Items = [Row()] });
        await File.AppendAllTextAsync(store.StorePath, " ");
        using var editor = Editor();
        using (File.Open(store.NoteOriginsPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            await editor.InitializeAsync();
            Assert.Equal("source", Assert.Single(editor.Items).Item.ConvertedFromNoteId);
            Assert.NotNull(await editor.AddItemAsync("ordinary edit"));
        }
        Assert.Equal(2, (await store.LoadAsync()).Items.Count);
    }

    [Fact]
    public async Task FullLocalBackups_PreserveOriginsEvenAfterBothV4PrimaryAndBackupLostTheField()
    {
        async Task<TodoWidgetStore> PrepareAsync(string profile, string note)
        {
            string data = Path.Combine(profile, "data");
            var store = new TodoWidgetStore(Path.Combine(data, "widgets"), "list");
            await File.WriteAllTextAsync(Path.Combine(data, "settings.json"), "{}");
            await store.SaveAsync(new TodoWidgetData { Items = [Row(note: note)] });
            await RewriteAsLegacyAsync(store);
            await RewriteAsLegacyAsync(store);
            return store;
        }

        string from = Path.Combine(_root, "from");
        string to = Path.Combine(_root, "to");
        await PrepareAsync(from, "source");
        var beforeRestore = await PrepareAsync(to, "prior-source");
        var source = new DeskBoxDataBackupService(from);
        var target = new DeskBoxDataBackupService(to);
        string manual = await source.ExportBackupAsync(Path.Combine(_root, "exports"));
        string automatic = Assert.IsType<string>((await source.CreateAutomaticSnapshotResultAsync(true)).ArchivePath);
        await target.PrepareRestoreAsync(manual);
        Assert.True(await target.ConfirmPendingFullRestoreAsync());
        await target.ApplyPendingRestoreAsync();
        Assert.Equal("source", Assert.Single((await beforeRestore.LoadForEditingAsync()).Items).ConvertedFromNoteId);
        string safety = Assert.Single(Directory.GetFiles(target.PreRestoreBackupDirectory, "*.zip"));
        foreach (string path in new[] { manual, automatic, safety })
        {
            using var archive = ZipFile.OpenRead(path);
            var entry = archive.GetEntry("data/widgets/list/" + TodoWidgetStore.NoteOriginsFileName);
            Assert.NotNull(entry);
            using var reader = new StreamReader(entry.Open());
            string note = JsonNode.Parse(await reader.ReadToEndAsync())!["items"]![0]!["noteId"]!.GetValue<string>();
            Assert.Equal(path == safety ? "prior-source" : "source", note);
        }
    }

    [Theory]
    [InlineData("""{"version":99,"items":"unknown-format"}""")]
    [InlineData("""{"version":99,"items":[],"futureAttachment":"attachments/unknown-task/keep.txt"}""")]
    public async Task FutureSchema_DoesNotReconcileOrReplaceTheCompanion(string future)
    {
        var store = Store();
        await store.SaveAsync(new TodoWidgetData { Items = [Row()] });
        string index = await File.ReadAllTextAsync(store.NoteOriginsPath);
        await File.WriteAllTextAsync(store.StorePath, future);
        string attachment = Path.Combine(Directory.CreateDirectory(
            Path.Combine(store.AttachmentDirectory, "unknown-task")).FullName, "keep.txt");
        await File.WriteAllTextAsync(attachment, "future");
        var reclaimed = new List<string>();
        using var editor = Editor(recycle: path => { reclaimed.Add(path); return Task.FromResult(true); });
        await editor.InitializeAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => editor.ImportNotesAsync(
            [new QuickCaptureItem { Id = "source", Body = "same note" }]));
        Assert.Empty(reclaimed);
        await store.LoadForEditingAsync();
        Assert.True(store.IsReadOnly);
        await store.ClearAsync();
        var cached = Store();
        Assert.Equal(99, (await cached.LoadAsync()).Version);
        Assert.True(cached.IsReadOnly);
        await cached.SaveAsync(new TodoWidgetData { Items = [Row()] });
        Assert.Equal("future", await File.ReadAllTextAsync(attachment));
        Assert.Equal(future, await File.ReadAllTextAsync(store.StorePath));
        Assert.Equal(index, await File.ReadAllTextAsync(store.NoteOriginsPath));
    }

    [Fact]
    public async Task ConcurrentStores_PublishAnIndexMatchingTheLastCommittedDocument()
    {
        await Task.WhenAll(Enumerable.Range(0, 12).Select(async i =>
        {
            var store = Store();
            await store.SaveAsync(new TodoWidgetData { Items = [Row(note: $"source-{i}")] });
            await Store().LoadForEditingAsync();
        }));
        var last = Store();
        var persisted = JsonNode.Parse(await File.ReadAllTextAsync(last.StorePath))!;
        string expected = persisted["items"]![0]!["convertedFromNoteId"]!.GetValue<string>();
        Assert.Equal(expected, Assert.Single((await last.LoadAsync()).Items).ConvertedFromNoteId);
        await RewriteAsLegacyAsync(last);
        Assert.Equal(expected, Assert.Single((await Store().LoadAsync()).Items).ConvertedFromNoteId);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }
}
