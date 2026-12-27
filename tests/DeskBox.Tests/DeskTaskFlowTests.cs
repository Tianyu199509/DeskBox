using System.Collections.Concurrent;
using DeskBox.Helpers;
using DeskBox.Models;
using DeskBox.Services;
using DeskBox.ViewModels;
namespace DeskBox.Tests;

public sealed class DeskTaskFlowTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "DeskBoxStudyTests", Guid.NewGuid().ToString("N"));
    private static readonly DateTimeOffset Now = new(2026, 12, 26, 10, 0, 0, TimeSpan.FromHours(8));
    private TodoWidgetStore Store => new(_root, "todo");

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }

    private async Task<TodoWidgetViewModel> CreateAsync(int count = 0)
    {
        var settings = new SettingsService();
        var store = Store;
        if (count > 0)
            await store.SaveAsync(new TodoWidgetData { Items = Enumerable.Range(0, count)
                .Select(i => new TodoItem { Text = "item " + i, SortOrder = i, IsImportant = i % 5 == 0 }).ToList() });
        var vm = new TodoWidgetViewModel(store, new LocalizationService(settings),
            new WidgetConfig { Id = "todo", Name = "Study", WidgetKind = WidgetKind.Todo }, settings, clock: () => Now);
        await vm.InitializeAsync();
        return vm;
    }

    // Hold dispatcher continuations until both input events have arrived.
    private sealed class Dispatcher : SynchronizationContext, IDisposable
    {
        private readonly BlockingCollection<(SendOrPostCallback Action, object? State)> _pending = new();
        public override void Post(SendOrPostCallback d, object? state) => _pending.Add((d, state));
        public void Pump(Task job)
        {
            while (!job.IsCompleted)
            {
                if (_pending.TryTake(out var part, 10)) part.Action(part.State);
            }
        }
        public void Dispose() => _pending.Dispose();
    }

    [Fact]
    public async Task SameRevisionCommitsOnceAndDoesNotEraseNewDraft()
    {
        using var vm = await CreateAsync(300);
        using var queue = new Dispatcher();
        var prior = SynchronizationContext.Current;
        Task<TodoItemViewModel?> first;
        Task<TodoItemViewModel?> repeated;
        try
        {
            SynchronizationContext.SetSynchronizationContext(queue);
            vm.InputText = "核对报价";
            first = vm.AddInputAsync();
            repeated = vm.AddInputAsync();
            vm.InputText = "下一条新草稿";
            queue.Pump(Task.WhenAll(first, repeated));
        }
        finally { SynchronizationContext.SetSynchronizationContext(prior); }
        Assert.Same(await first, await repeated);
        Assert.Equal("下一条新草稿", vm.InputText);
        Assert.Single((await Store.LoadAsync()).Items, x => x.Text == "核对报价");
        vm.InputText = "核对报价";
        Assert.NotNull(await vm.AddInputAsync());
        Assert.Equal(2,(await Store.LoadAsync()).Items.Count(x => x.Text == "核对报价"));
    }

    [Fact]
    public async Task BulkScopeUsesVisibleQueryColorAndVersion()
    {
        using var vm = await CreateAsync();
        var day = Now.AddDays(-2);
        var a = await vm.AddItemAsync("Alpha", dueDate: day);
        var b = await vm.AddItemAsync("Beta", dueDate: day);
        vm.SetFilter(TodoFilter.Today);
        vm.SearchQuery = "Alpha";
        Assert.Equal(1,vm.TodayOverdueCount);
        var old = vm.PreviewOverdue();
        vm.SearchQuery = "Beta";
        Assert.Equal(0, await vm.RescheduleOverdueAsync(old, null));
        Assert.Equal(1, await vm.RescheduleOverdueAsync(vm.PreviewOverdue(), Now.AddDays(1).Date));
        Assert.Equal(day, a!.DueDate);
        Assert.Equal(Now.AddDays(1).Date, b!.DueDate!.Value.LocalDateTime.Date);
        Assert.True(await vm.UndoLastActionAsync());
        Assert.Equal(day, b.DueDate);
    }

    [Theory]
    [InlineData("整理《明天》影评")]
    [InlineData("review `tomorrow`")]
    [InlineData("搜索“周五 15:45”")]
    [InlineData("检查订单号 2026-12-28")]
    public void QuotedTermsRemainLiteral(string text)
    {
        var parsed = TodoNaturalDateParser.Parse(text, Now);
        Assert.Equal(text, parsed.Title);
        Assert.Null(parsed.Due);
    }

    [Fact]
    public void ProtectedAndUnprotectedDatesCanCoexist()
    {
        var parsed = TodoNaturalDateParser.Parse("明天 15:30 整理《明天》影评", Now);
        Assert.Equal("整理《明天》影评", parsed.Title);
        Assert.Equal(Now.AddDays(1).Date, parsed.Due!.Value.LocalDateTime.Date);
    }

    [Fact]
    public async Task SameNoteConvertsOnceAcrossReloadAndPinDoesNotPromote()
    {
        var n = new QuickCaptureItem { Body = "- [ ] Compare\n- [ ] Send", IsPinned = true };
        using(var vm = await CreateAsync())
        {
            var calls = await Task.WhenAll(vm.ImportQuickCaptureItemsAsync([n]), vm.ImportQuickCaptureItemsAsync([n]));
            Assert.Equal(2,calls.Sum());
        }
        using var again = await CreateAsync();
        n.Body = "- [ ] Send\n- [ ] Compare";
        Assert.Equal(0,await again.ImportQuickCaptureItemsAsync([n]));
        Assert.Equal(2,again.Items.Count);
        Assert.All(again.Items, t =>
        {
            Assert.False(t.IsImportant);
            Assert.Contains(n.Id,t.Item.LinkedNoteIds!);
        });
        n.Body += "\n- [ ] Proofread";
        Assert.Equal(1,await again.ImportQuickCaptureItemsAsync([n]));
        Assert.Equal(3,again.Items.Count);
    }

    [Fact]
    public async Task NativeNoteActionsKeepDuplicateLinesDistinctAndIgnoreFences()
    {
        var n = new QuickCaptureItem { Title="Notes", Body="- [ ] Call\n- [ ] Call\n```text\n- [ ] Example\n```\n- [x] Done" };
        var choices = NoteActions.Propose(n,"Untitled");
        Assert.Equal(3,choices.Count);
        Assert.Equal(3,choices.Select(c => c.Origin).Distinct().Count());
        using var vm = await CreateAsync();
        var created = await vm.CreateLinkedTasksAsync(choices.Where(c => !c.Completed).ToArray(),false);
        Assert.Equal(2,created.Created.Count);
        await vm.UpdateItemTextAsync(created.Created[0].Id,"Changed after creation");
        Assert.Equal(1,await vm.UndoCreatedLinksAsync(created.Created));
        Assert.Equal("Changed after creation",Assert.Single(vm.Items).Text);
    }

    [Fact]
    public async Task MergedActionsKeepStepProgressAndAvoidDuplicateGroups()
    {
        var n = new QuickCaptureItem { Title="Meet", Body="Meeting\n- [ ] One\n- [ ] Two" };
        var choices = NoteActions.Propose(n,"Untitled");
        using var vm=await CreateAsync();
        var group = NoteActions.Group(choices,"Parent");
        var result=await vm.CreateLinkedTasksAsync([group],false,Now.AddDays(1));
        Assert.Equal(2,Assert.Single(result.Created).Steps.Count);
        Assert.Empty((await vm.CreateLinkedTasksAsync([group],false)).Created);
        Assert.Empty((await vm.CreateLinkedTasksAsync(choices,false)).Created);
        Assert.NotNull(Assert.Single(vm.Items).DueDate);
    }

    [Fact]
    public async Task ReorderPromoteCompleteAndReopenUseTheOriginalStep()
    {
        using var vm = await CreateAsync();
        var n = new QuickCaptureItem { Title="Meet", Body="- [ ] One\n- [ ] Two" };
        Assert.Equal(1,await vm.ImportQuickCaptureItemsAsync([n]));
        var parent=Assert.Single(vm.Items);
        var last=parent.Steps[1];
        Assert.True(await vm.MoveStepAsync(parent.Id,last.Id,-1));
        Assert.Same(last,parent.Steps[0]);
        var child=await vm.PromoteStepAsync(parent.Id,last.Id,Now.AddDays(2));
        Assert.NotNull(child);
        Assert.Same(child,await vm.PromoteStepAsync(parent.Id,last.Id));
        await vm.SetCompletedAsync(child!.Id,true);
        Assert.True(last.IsCompleted);
        Assert.False(parent.IsCompleted);
        using var reopened=await CreateAsync();
        var saved=reopened.FindItem(parent.Id)!;
        Assert.Equal(last.Id,saved.Steps[0].Id);
        Assert.True(saved.Steps[0].IsCompleted);
        Assert.True(await reopened.ToggleStepCompletedAsync(saved.Id,last.Id));
        Assert.False(reopened.FindItem(child.Id)!.IsCompleted);
    }

    [Fact]
    public async Task DeadlineViewLeavesPersistedManualOrderUnchangedAndKeepsAllDayAfterTimed()
    {
        using var vm=await CreateAsync();
        var later=await vm.AddItemAsync("next",dueDate:Now.AddDays(1));
        var undated=await vm.AddItemAsync("anytime");
        var timed=await vm.AddItemAsync("time",dueDate:Now);
        var day=await vm.AddItemAsync("day",dueDate:Now,hasDueTime:false);
        var original=vm.Items.Select(t=>t.Id).ToArray();
        vm.SetListOrder(true);
        Assert.Equal([timed!,day!,later!,undated!],vm.VisibleItems.ToArray());
        Assert.False(await vm.MoveItemAsync(timed!.Id,2));
        vm.SetFilter(TodoFilter.Undated);
        Assert.Same(undated,Assert.Single(vm.VisibleItems));
        vm.SetFilter(TodoFilter.NextSevenDays);
        Assert.Same(later,Assert.Single(vm.VisibleItems));
        vm.SetFilter(TodoFilter.All);
        vm.SetListOrder(false);
        Assert.Equal(original,vm.VisibleItems.Select(t=>t.Id).ToArray());
        Assert.Equal(original,(await Store.LoadAsync()).Items.Select(t=>t.Id).ToArray());
    }

    [Fact]
    public async Task LargeSwitchPublishesOnceAndOneRowEditKeepsTheArray()
    {
        using var vm=await CreateAsync(2000);
        int resets=0;
        vm.VisibleItems.CollectionChanged+=(_,_)=>resets++;
        vm.SetFilter(TodoFilter.Important);
        Assert.Equal(1,resets);
        vm.SetFilter(TodoFilter.All);
        Assert.Equal(2,resets);
        var snap=vm.VisibleItemsSource;
        await vm.UpdateItemTextAsync(vm.Items[0].Id,"Review");
        Assert.Same(snap,vm.VisibleItemsSource);
    }

    [Fact]
    public void NoteSummaryKeepsLineBoundaries()
    {
        var row=new QuickCaptureItemViewModel(new QuickCaptureItem{Body="Title\r\nOne\r\nTwo\nThree"},
            new LocalizationService(new SettingsService()),14,16,null);
        Assert.Equal("Title",row.DisplayTitleLine);
        Assert.Equal("One\nTwo\nThree",row.DisplaySummaryText);
    }

    [Fact]
    public void ContentRowPaletteKeepsContrastAgainstLightAndDarkWalls()
    {
        for (int gray = 0; gray <= 255; gray += 5)
        {
            var ink = Windows.UI.Color.FromArgb(255,(byte)gray,(byte)gray,(byte)gray);
            var plate = DeskBox.Views.WidgetWindowBase.ResolveContentRowColor(ink);
            foreach (int wall in new[] { 0,255 })
            {
                byte Channel(byte c) => (byte)((c * plate.A + wall * (255 - plate.A) + 127)/255);
                var visible = Windows.UI.Color.FromArgb(255, Channel(plate.R), Channel(plate.G), Channel(plate.B));
                Assert.True(DeskBox.Views.WidgetWindowBase.ComputeContrastRatio(ink,visible)>=4.5);
            }
        }
    }

    [Fact]
    public async Task StaleEditorsCannotOverwriteARevisionAndOversizeKeepsOldBody()
    {
        var svc = new QuickCaptureService(new QuickCaptureStore(_root));
        var first = await svc.AddDetailedItemAsync(null, "First", QuickCaptureAppearancePreset.Default);
        var a = await svc.UpdateItemDetailsWithResultAsync(first.Id,null,"Changed",
            QuickCaptureAppearancePreset.Default,expectedBody:"First");
        Assert.True(a.Saved);
        var b = await svc.UpdateItemDetailsWithResultAsync(first.Id,null,"Unsaved",
            QuickCaptureAppearancePreset.Default,expectedBody:"First");
        Assert.True(b.Conflict);
        Assert.False(b.Saved);
        var c = await svc.UpdateItemDetailsWithResultAsync(first.Id,null,
            new string('深',QuickCaptureService.MaxItemBodyCharacters+5),
            QuickCaptureAppearancePreset.Default,expectedBody:"Changed");
        Assert.False(c.Saved);
        Assert.True(c.WasTruncated);
        Assert.Equal("Changed",Assert.Single((await new QuickCaptureStore(_root).LoadAsync()).Items).Body);
    }

    [Fact]
    public async Task LegacyTitleFilterRetainsOnlyAContentFreeDeletionMarker()
    {
        var store=Store;
        await store.SaveAsync(new TodoWidgetData{Items=[
            new TodoItem{Id="removed", Text="sensitive_deleted_content",Notes="private-note", IsDeleted=true},
            new TodoItem{Id="live", Text="[deleted]"}]});
        var document=await File.ReadAllTextAsync(Path.Combine(_root,"todo","todo.json"));
        Assert.DoesNotContain("sensitive_deleted_content",document);
        Assert.DoesNotContain("private-note",document);
        var oldShape=System.Text.Json.JsonSerializer.Deserialize(document,TodoJsonContext.Default.StoreData)!;
        var v3VisibleToStore=oldShape.Items.Where(t=>!string.IsNullOrWhiteSpace(t.Text));
        Assert.True(v3VisibleToStore.Single(t=>t.Id=="removed").IsDeleted);
        Assert.False(v3VisibleToStore.Single(t=>t.Id=="live").IsDeleted);
        var normalized=await store.LoadAsync();
        Assert.Empty(normalized.Items.Single(t=>t.IsDeleted).Text);
    }

    [Fact]
    public async Task PasteGroupsProtectCodeAndDraftRestoresSchedule()
    {
        using var vm=await CreateAsync();
        string raw="* [x] Sent\n```text\n- [ ] sample\n```\n2. Prepare";
        var item=await vm.AddPastedGroupAsync(raw,"Review");
        Assert.NotNull(item);
        Assert.Equal(2,item!.Steps.Count);
        Assert.True(item.Steps[0].IsCompleted);
        Assert.Equal(raw,item.Notes);
        vm.InputText="明天 15:30 交稿";
        vm.DraftImportant=true;
        var draft=vm.CaptureDraft();
        using var other=await CreateAsync();
        other.RestoreDraft(draft);
        var created=await other.AddInputAsync();
        Assert.True(created!.IsImportant);
        Assert.Equal(15,created.DueDate!.Value.LocalDateTime.Hour);
        Assert.Equal(30,created.DueDate!.Value.LocalDateTime.Minute);
    }

    [Fact]
    public void CalendarOptionsClampShortMonthsAndPreserveWeeklySpacing()
    {
        var start = new DateTimeOffset(2027,1,31,15,0,0,TimeSpan.FromHours(8));
        var row = new TodoItem{Text="Bill", DueDate=start, HasDueTime=true, Recurrence=new TodoRecurrence{
            Mode=TodoRecurrenceMode.Monthly,MonthDays=(1<<29)|(1<<30),AnchorDueDate=start}};
        Assert.True(TodoRecurrenceService.TryGetNextDueDate(row,start,out var feb));
        Assert.Equal(new DateTime(2027,2,28),feb.Date);
        row.DueDate=feb;
        Assert.True(TodoRecurrenceService.TryGetNextDueDate(row,feb,out var march));
        Assert.Equal(new DateTime(2027,3,30),march.Date);
        Assert.Equal(15,march.Hour);
        row.DueDate=start;
        row.Recurrence=new TodoRecurrence {Mode=TodoRecurrenceMode.Monthly,Period=3,AnchorDueDate=start};
        Assert.True(TodoRecurrenceService.TryGetNextDueDate(row,start,out var quarter));
        Assert.Equal(new DateTime(2027,4,30),quarter.Date);
        row.Recurrence=new TodoRecurrence {Mode=TodoRecurrenceMode.Weekly,Period=2,AnchorDueDate=start};
        Assert.True(TodoRecurrenceService.TryGetNextDueDate(row,start,out var weekly));
        Assert.Equal(start.AddDays(14),weekly);
    }

    [Fact]
    public void OptInRegionalCalendarSkipsHolidaysAndIncludesWorkingWeekends()
    {
        var first=new DateOnly(2026,1,1);
        var weekend=Enumerable.Range(0,365).Select(first.AddDays)
            .First(day=>CustomWidgetHolidaySchedule.GetDayType(day)==CustomWidgetHolidayDayType.SwapWorkday);
        var due=new DateTimeOffset(weekend.AddDays(-1).ToDateTime(new TimeOnly(9,30)),TimeSpan.FromHours(8));
        var row = new TodoItem { Text="Schedule", DueDate=due, HasDueTime=true,
            Recurrence=new TodoRecurrence { Mode=TodoRecurrenceMode.Weekdays, ChinaWorkdays=true } };
        Assert.True(TodoRecurrenceService.TryGetNextDueDate(row,due,out var next));
        Assert.Equal(weekend, DateOnly.FromDateTime(next.LocalDateTime));
        row.Recurrence.ChinaWorkdays=false;
        Assert.True(TodoRecurrenceService.TryGetNextDueDate(row,due,out var ordinary));
        Assert.NotEqual(next,ordinary);
    }

    [Fact]
    public void ProposalsRequireSourceEvidenceAndNeverRunCommands()
    {
        var source=new QuickCaptureItem {Body="Remember to call the editor."};
        var parsed=NoteSuggestionParser.Parse(source,source.Body,
            """{"actions":[{"task":"Call","quote":"call the editor"},{"task":"unknown","quote":"invented"},{"task":"Call","quote":"call the editor"},{"task":"ignored"}]}""");
        Assert.Equal("Call",Assert.Single(parsed).Text);
        Assert.Empty(NoteSuggestionParser.Parse(source,source.Body,"{}"));
        Assert.Empty(NoteSuggestionParser.Parse(source,source.Body,"not JSON"));
    }

    [Fact]
    public void ShortcutConfigurationIsOptInAndRejectsGlobalEditingKeys()
    {
        var cfg=new WidgetConfig{WidgetKind=WidgetKind.QuickCapture};
        Assert.Null(GlobalHotkeyService.ReadCaptureKey(cfg));
        cfg.Metadata["Content.QuickAddKey"]="2/67";
        Assert.Null(GlobalHotkeyService.ReadCaptureKey(cfg));
        cfg.Metadata["Content.QuickAddKey"]="6/84";
        Assert.NotNull(GlobalHotkeyService.ReadCaptureKey(cfg));
    }

    [Fact]
    public void MarkdownNestedTasksDoNotMoveParentOrCode()
    {
        const string source="- Parent\n  - [ ] Child\n  - [x] Done\n\n```text\n- [ ] Example\n```\n\n- [ ] Last";
        var service=new MarkdownDocumentService();
        Assert.True(service.TryToggleTask(source,0,out var child));
        Assert.Equal(source.Replace("[ ] Child","[x] Child"),child);
        Assert.True(service.TryToggleTask(source,2,out var last));
        Assert.Equal(source.Replace("[ ] Last","[x] Last"),last);
    }

    [Fact]
    public async Task LockedDocumentKeepsDraftAndRetriesExactlyOnce()
    {
        using var vm = await CreateAsync(1);
        var store = Store;
        vm.InputText = "retry me";
        using (var hold = new FileStream(store.StorePath, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var error = await Record.ExceptionAsync(() => vm.AddInputAsync());
            Assert.NotNull(error);
            Assert.Equal("retry me", vm.InputText);
            Assert.Single(vm.Items);
        }
        Assert.Single((await store.LoadAsync()).Items);
        var added = await vm.AddInputAsync();
        Assert.NotNull(added);
        Assert.Empty(vm.InputText);
        var disk = (await store.LoadAsync()).Items;
        Assert.Equal(2, disk.Count);
        Assert.Equal(added.Id, Assert.Single(disk, row => row.Text == "retry me").Id);
    }

    [Fact]
    public async Task ViewFaultAfterCommitCanOnlyRefreshTheDurableId()
    {
        using var vm = await CreateAsync();
        _ = vm.PresentedRows;
        vm.InputText = "one";
        bool trip = true;
        vm.VisibleItems.CollectionChanged += (_, _) =>
        {
            if (!trip) return;
            trip = false;
            throw new InvalidOperationException("simulated presentation failure");
        };
        var added = await vm.AddInputAsync();
        Assert.True(vm.NeedsPresentationRefresh);
        Assert.Empty(vm.InputText);
        Assert.True(vm.RetryPresentation());
        Assert.False(vm.NeedsPresentationRefresh);
        Assert.Same(added, Assert.Single((IReadOnlyList<object>)vm.PresentedRows));
        Assert.Null(await vm.AddInputAsync());
        Assert.Equal(added!.Id, Assert.Single((await Store.LoadAsync()).Items).Id);
    }

    [Fact]
    public async Task StablePresentationMatchesModelForFilterMoveInsertAndDelete()
    {
        using var vm = await CreateAsync(100);
        object initial = vm.PresentedRows;
        void Matches()
        {
            Assert.Same(initial, vm.PresentedRows);
            Assert.Equal(vm.VisibleItems.ToArray(), ((IReadOnlyList<object>)initial).Cast<TodoItemViewModel>().ToArray());
        }
        Matches();
        vm.SetFilter(TodoFilter.Important);
        Matches();
        vm.SetFilter(TodoFilter.All);
        var first = await vm.AddItemAsync("Present");
        Matches();
        await vm.MoveItemAsync(first!.Id, 44);
        Matches();
        await vm.DeleteItemAsync(first.Id);
        Matches();
        vm.SearchQuery = "no matching item";
        Matches();
        vm.SearchQuery = "";
        Matches();
    }

    [Fact]
    public async Task ArchiveUndoRestoresPinOrderButNeverOverwritesLaterEdits()
    {
        var notes = new QuickCaptureService(new QuickCaptureStore(_root));
        var older = await notes.AddDetailedItemAsync(null, "A", QuickCaptureAppearancePreset.Default, pin: true);
        var middle = await notes.AddDetailedItemAsync(null, "B", QuickCaptureAppearancePreset.Default, pin: true);
        var newer = await notes.AddDetailedItemAsync(null, "C", QuickCaptureAppearancePreset.Default, pin: true);
        var changes = await notes.ChangeArchiveAsync([middle.Id], true);
        Assert.False(await notes.SetPinnedAsync(middle.Id, true));
        Assert.Equal(1, await notes.UndoArchiveAsync(changes));
        string[] pinned = (await notes.GetDataAsync()).Items.Where(n => n.IsPinned)
            .OrderBy(n => n.PinnedSortOrder).Select(n => n.Id).ToArray();
        Assert.Equal([newer.Id, middle.Id, older.Id], pinned);
        var next = await notes.ChangeArchiveAsync([middle.Id], true);
        await notes.UpdateItemDetailsWithResultAsync(middle.Id, null, "B2", QuickCaptureAppearancePreset.Default);
        Assert.Equal(0, await notes.UndoArchiveAsync(next));
        var saved = (await notes.GetLinkedNotesAsync([middle.Id]))[middle.Id];
        Assert.NotNull(saved.ArchivedAt);
        Assert.Equal("B2", saved.Body);
    }

    [Fact]
    public async Task NotesLockedDuringSaveOrMissingFileNeverExposePhantomRows()
    {
        var store = new QuickCaptureStore(_root);
        var notes = new QuickCaptureService(store);
        var original = await notes.AddDetailedItemAsync(null, "Keep", QuickCaptureAppearancePreset.Default);
        using (var hold = new FileStream(store.StorePath, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            Assert.NotNull(await Record.ExceptionAsync(() => notes.SetPinnedAsync(original.Id, true)));
        }
        Assert.False(Assert.Single((await notes.GetDataAsync()).Items).IsPinned);
        var result = await Record.ExceptionAsync(() => notes.AddComposedItemAsync(null, "With file",
            QuickCaptureAppearancePreset.Default, TextContentFormat.Markdown, false,
            [new DroppedFilePath(Path.Combine(_root, "missing.png"), "missing.png", true)], true));
        Assert.NotNull(result);
        Assert.Equal("Keep", Assert.Single((await notes.GetDataAsync()).Items).Body);
    }

    [Fact]
    public async Task UpcomingViewGroupsCalendarDatesWithoutAffectingManualOrder()
    {
        using var vm = await CreateAsync();
        await vm.AddItemAsync("B", dueDate: Now.AddDays(2));
        await vm.AddItemAsync("A", dueDate: Now.AddDays(1));
        await vm.AddItemAsync("AA", dueDate: Now.AddDays(1).AddHours(2));
        var manual = vm.Items.Select(t => t.Id).ToArray();
        vm.SetFilter(TodoFilter.NextSevenDays);
        Assert.Equal(["A","AA","B"], vm.VisibleItems.Select(t => t.Text));
        Assert.Equal([true,false,true], vm.VisibleItems.Select(t => t.DayQuickAddVisibility == Microsoft.UI.Xaml.Visibility.Visible));
        vm.SetFilter(TodoFilter.All);
        Assert.Equal(manual,vm.Items.Select(t => t.Id));
        Assert.All(vm.Items, t => Assert.Equal(Microsoft.UI.Xaml.Visibility.Collapsed, t.DayQuickAddVisibility));
    }

    [Fact]
    public void SearchInsideClippedSummaryReturnsContextNotHiddenText()
    {
        var body = "Title\nfirst\nsecond\nthird\nfourth\nfifth\nFind me on line seven";
        var note = new QuickCaptureItemViewModel(new QuickCaptureItem { Body = body },
            new LocalizationService(new SettingsService()), 14, 16, "Find me");
        Assert.Contains("Find me", note.PreviewSnippet());
        Assert.DoesNotContain('\n', note.PreviewSnippet());
        Assert.Equal(body, note.Body);
    }

    [Fact]
    public async Task ReviewUsesSourceSpansPreservesCodeAndRejectsStaleOrAmbiguousWrites()
    {
        var notes = new QuickCaptureService(new QuickCaptureStore(_root));
        const string text = "## Plan\n- [ ] First\n- [x] Second\n~~~\n- [ ] First\n~~~";
        var note = await notes.AddDetailedItemAsync(null, text, QuickCaptureAppearancePreset.Default, TextContentFormat.Markdown);
        using var vm = await CreateAsync();
        var picks = NoteActions.Propose(note, "fallback");
        Assert.Equal(2, picks.Count);
        var task = Assert.Single((await vm.CreateLinkedTasksAsync([picks[0]], false)).Created);
        Assert.NotNull(task.ChecklistSourceFingerprint);
        task.IsCompleted = true;
        var review = ChecklistReview.Prepare(note, [task]);
        Assert.False(review.Conflict);
        Assert.Single(review.Edits);
        Assert.Equal("## Plan\n- [x] First\n- [x] Second\n~~~\n- [ ] First\n~~~",review.Apply());
        var updated = await notes.ApplyChecklistReviewAsync(note, review.Apply());
        Assert.NotNull(updated);
        Assert.Null(await notes.ApplyChecklistReviewAsync(note, review.Apply()));
        Assert.Null(await notes.ApplyChecklistReviewAsync(updated, updated.Body.Replace("First","Frost")));
        Assert.NotNull(await notes.ApplyChecklistReviewAsync(updated, note.Body));
        var renamed = note.CloneForStorage();
        renamed.Body += "\nEdited";
        Assert.True(ChecklistReview.Prepare(renamed, [task]).Conflict);
        var duplicate = new QuickCaptureItem { Body = "- [ ] T\n- [ ] T", ContentFormat = TextContentFormat.Markdown };
        var duplicateRows = await vm.CreateLinkedTasksAsync(NoteActions.Propose(duplicate, "note"),false);
        Assert.Equal(2, duplicateRows.Created.Count);
        Assert.True(ChecklistReview.Prepare(duplicate, duplicateRows.Created).Conflict);
    }

    [Fact]
    public async Task UnlinkKeepsTaskAndOriginalStepIndependent()
    {
        using var vm = await CreateAsync();
        var parent = (await vm.AddPastedGroupAsync("- [ ] A\n- [ ] B", "Parent"))!;
        var step = parent.Steps[0];
        var child = (await vm.PromoteStepAsync(parent.Id, step.Id))!;
        Assert.Same(child, Assert.Single(vm.PendingStepTasks(parent)));
        Assert.True(await vm.DisconnectStepAsync(parent.Id, step.Id, child.Id));
        Assert.Empty(vm.PendingStepTasks(parent));
        await vm.SetCompletedAsync(child.Id, true);
        Assert.False(step.IsCompleted);
        var saved = (await Store.LoadAsync()).Items;
        Assert.Equal(2, saved.Count);
        Assert.Null(saved.Single(t => t.Id == child.Id).ExternalSource);
    }

    [Fact]
    public async Task ExplicitReminderDecisionIsWrittenWithoutChangingTheSeriesDefault()
    {
        using var vm = await CreateAsync();
        vm.InputText = "Invoice";
        vm.SetDraftDueDate(Now.AddDays(-1), true);
        var schedule = vm.ScheduleDraft.Current;
        Assert.Equal(Now.AddDays(-1).AddMinutes(-5), schedule.ReminderInstant(new TodoSettingsSlice()));
        Assert.Null(schedule.ReminderInstant(new TodoSettingsSlice { TodoReminderEnabled = false }));
        var created = await vm.AddInputAsync(TodoWidgetViewModel.FirstReminder.Later);
        Assert.NotNull(created);
        var result = Assert.Single((await Store.LoadAsync()).Items);
        Assert.Equal(result.DueDate, result.ReminderDismissedForDueDate);
        Assert.Equal(Now.AddMinutes(10), result.SnoozedUntil);
        Assert.Null(result.ReminderOffsetMinutes);
    }

    [Fact]
    public async Task TimedMoveAndSkipHaveSeparateUndoAndDoNotFinishTheTask()
    {
        using var vm = await CreateAsync();
        var row = (await vm.AddItemAsync("every day", dueDate: Now, recurrenceMode: TodoRecurrenceMode.Daily))!;
        var anchor = row.Recurrence?.AnchorDueDate;
        Assert.True(await vm.MoveToDayAsync(row.Id, row.UpdatedAt, Now.LocalDateTime.Date.AddDays(1), skip:true));
        Assert.False(row.IsCompleted);
        Assert.Equal(anchor,row.Recurrence?.AnchorDueDate);
        Assert.True(await vm.UndoLastActionAsync());
        Assert.Equal(Now, row.DueDate);
        Assert.True(await vm.MoveToDayAsync(row.Id, row.UpdatedAt, Now.LocalDateTime.Date.AddDays(5)));
        Assert.Equal(Now.LocalDateTime.TimeOfDay,row.DueDate!.Value.LocalDateTime.TimeOfDay);
        Assert.Equal(Now.LocalDateTime.Date.AddDays(5),row.DueDate.Value.LocalDateTime.Date);
        Assert.True(await vm.UndoLastActionAsync());
        Assert.Equal(Now,row.DueDate);
    }

    [Fact]
    public async Task RecoverMissingFilesPreservesIdsPathsAndExternalOriginals()
    {
        using var vm = await CreateAsync();
        string a = Path.Combine(_root,"a.txt"), b = Path.Combine(_root,"b.txt");
        await File.WriteAllTextAsync(a, "original");
        var notes = new QuickCaptureService(new QuickCaptureStore(_root));
        var note = (await notes.AddComposedItemAsync(null, "body", QuickCaptureAppearancePreset.Default,
            TextContentFormat.Markdown, false, [new DroppedFilePath(a, "a.txt", false)], false)).Item!;
        var linked = Assert.Single(note.Attachments);
        var task = (await vm.AddItemAsync("document"))!;
        var reference = (await vm.AddAttachmentPathAsync(task.Id, a, copyToManagedStorageOverride: false))!.Attachment;
        Assert.NotNull(reference);
        File.Move(a, b);
        Assert.True(await vm.RepairAttachmentAsync(task.Id, reference, b));
        Assert.True(await notes.RepairAttachmentAsync(note.Id, linked, b));
        var repaired = Assert.Single(Assert.Single((await Store.LoadAsync()).Items).Attachments);
        Assert.Equal(reference.Id, repaired.Id);
        Assert.Equal(b, repaired.FilePath);
        Assert.False(repaired.IsManagedCopy);
        var updated = Assert.Single(Assert.Single((await notes.GetDataAsync()).Items).Attachments);
        Assert.Equal(linked.Id, updated.Id);
        Assert.Equal(b, updated.FilePath);
        Assert.Equal("original", await File.ReadAllTextAsync(b));
    }

    [Fact]
    public async Task EveryOtherWeekSelectionKeepsBothWeekdaysAfterSaveAndReopen()
    {
        using var vm = await CreateAsync();
        var row = (await vm.AddItemAsync("biweekly", dueDate: Now))!;
        var rule = new TodoRecurrence
        {
            Mode = TodoRecurrenceMode.Weekly,
            Period = 2,
            WeekdayMask = (1 << (int)DayOfWeek.Tuesday) | (1 << (int)DayOfWeek.Friday)
        };
        Assert.True(await vm.ApplyRecurrenceAsync(row.Id, rule.Mode, rule));
        using var reopened = await CreateAsync();
        var saved = reopened.FindItem(row.Id)!.Item;
        Assert.Equal(2, saved.Recurrence!.Period);
        Assert.Equal(rule.WeekdayMask, saved.Recurrence.WeekdayMask);
        Assert.True(TodoRecurrenceService.TryGetNextDueDate(saved, Now, out var next));
        Assert.Equal(DayOfWeek.Tuesday, next.LocalDateTime.DayOfWeek);
        Assert.Equal(Now.LocalDateTime.TimeOfDay, next.LocalDateTime.TimeOfDay);
    }

    [Fact]
    public async Task QuickInputKeepsOverdueScopeWhileDirectCallersCanRevealTheNewTask()
    {
        using var vm = await CreateAsync();
        await vm.AddItemAsync("late", dueDate: Now.AddDays(-1));
        vm.SetFilter(TodoFilter.Overdue);
        vm.InputText = "new";
        var created = await vm.AddInputAsync(TodoWidgetViewModel.FirstReminder.Normal);
        Assert.NotNull(created);
        Assert.Equal(TodoFilter.Overdue, vm.SelectedFilter);
        Assert.DoesNotContain(created, vm.VisibleItems);
        Assert.Equal("late", Assert.Single(vm.VisibleItems).Text);
        vm.InputText = "legacy";
        await vm.AddInputAsync();
        Assert.Equal(TodoFilter.All, vm.SelectedFilter);
    }

    [Theory]
    [InlineData("\r")]
    [InlineData("\n")]
    [InlineData("\r\n")]
    public async Task NativeEditorNewlinesRenderWithoutChangingTheOriginalMarkdown(string ending)
    {
        var service = new QuickCaptureService(new QuickCaptureStore(_root));
        string body = string.Join(ending, "拍摄策划 02", "街头光线 #项目/冬季", "- [ ] 确认印刷", "- [x] 核对文字");
        var note = await service.AddDetailedItemAsync(null, body, QuickCaptureAppearancePreset.Default, TextContentFormat.Markdown);
        var reopened = Assert.Single((await new QuickCaptureStore(_root).LoadAsync()).Items);
        Assert.Equal(body, reopened.Body);
        var row = new QuickCaptureItemViewModel(reopened, new LocalizationService(new SettingsService()), 14, 16, null);
        Assert.Equal("拍摄策划 02", row.DisplayTitleLine);
        Assert.StartsWith("街头光线 #项目/冬季\n", row.DisplaySummaryText);
        Assert.Contains("☐ 确认印刷\n☑ 核对文字", row.DisplaySummaryText);
        Assert.Equal(body, row.CopyText);
        var choices = NoteActions.Propose(note, "note");
        Assert.Equal(2, choices.Count);
        using var vm = await CreateAsync();
        var linked = Assert.Single((await vm.CreateLinkedTasksAsync([choices[0]], false)).Created);
        linked.IsCompleted = true;
        var review = ChecklistReview.Prepare(note, [linked]);
        Assert.False(review.Conflict);
        Assert.Equal(body.Replace("[ ]", "[x]"), review.Apply());
    }

    [Fact]
    public void MixedImportAndFencedExampleKeepIndependentLines()
    {
        const string body = "# 标题\r下一行\n~~~md\r\n- [ ] 示例\r~~~\n- [ ] 真正的任务";
        var note = new QuickCaptureItem { Body = body, ContentFormat = TextContentFormat.Markdown };
        var row = new QuickCaptureItemViewModel(note, new LocalizationService(new SettingsService()), 14, 16, null);
        Assert.Equal("标题", row.DisplayTitleLine);
        Assert.Equal("下一行\n- [ ] 示例\n☐ 真正的任务", row.DisplaySummaryText);
        Assert.Equal("真正的任务", Assert.Single(NoteActions.Propose(note, "note")).Text);
        Assert.Equal(body, row.CopyText);
    }

    [Theory]
    [InlineData("Line A\nLine B  \n\nTail\n")]
    [InlineData("Line A\r\nLine B  \r\n\r\nTail\r\n")]
    [InlineData("Line A\rLine B  \r\rTail\r")]
    [InlineData("Line A\r\nLine B  \n\rTail\r\n")]
    public async Task SavingAnUneditedNativeTextBoxPreservesSourceBytesAndRevision(string original)
    {
        var notes = new QuickCaptureService(new QuickCaptureStore(_root));
        var source = await notes.AddDetailedItemAsync(null, original,
            QuickCaptureAppearancePreset.Default, TextContentFormat.Markdown);
        string exposed = original.ReplaceLineEndings("\r");
        var restored = EditorLineBreaks.Restore(exposed, source.Body);
        Assert.Equal(original, restored);
        var result = await notes.UpdateItemDetailsWithResultAsync(source.Id, null, restored,
            source.AppearancePreset, source.ContentFormat, source.Body);
        Assert.True(result.Saved);
        Assert.Equal(source.UpdatedAt, result.Item!.UpdatedAt);
        Assert.Equal(original, result.Item.Body);
        Assert.Equal(original.Replace("Tail", "End"), EditorLineBreaks.Restore(exposed.Replace("Tail", "End"), original));
    }

    [Theory]
    [InlineData("Saved", "Saved", true)]
    [InlineData("A\rB\r\rC", "A\r\nB\n\r\nC", true)]
    [InlineData("第一段\r第二段", "第一段\n第二段", true)]
    [InlineData("A ", "A", false)]
    [InlineData("A\r", "A", false)]
    [InlineData("A\rB", "A\nC", false)]
    [InlineData("A\r\rB", "A\r\nB", false)]
    [InlineData("", "Saved", false)]
    [InlineData("Typed", "", false)]
    public void DeferredEditorNotificationsOnlyIgnoreTheAssignedText(
        string displayed, string assigned, bool echo) =>
        Assert.Equal(echo, EditorLineBreaks.MatchesProjection(displayed, assigned));

    [Fact]
    public void NativeEditorNewTextUsesPortableBreaksWithoutTrimmingMarkdown()
    {
        Assert.Equal("  First  \n\nFinal  \n", EditorLineBreaks.Restore("  First  \r\rFinal  \r"));
        Assert.Equal("a\r\nb\r\nc", EditorLineBreaks.Restore("a\rb\rc", "a\r\nb"));
        Assert.Equal("a\nb", EditorLineBreaks.Restore("a\rb", "a"));
        Assert.Equal("a\nb\nc", EditorLineBreaks.Restore("a\r\nb\rc"));
    }

    [Fact]
    public async Task TemplatesOnlyReceiveAppearanceChangesUnlessUsingArrayFallback()
    {
        using var vm = await CreateAsync(100);
        var presentation = vm.ListPresentation;
        var rows = (IReadOnlyList<object>)presentation.PresentedRows;
        var notices = new List<string?>();
        presentation.PropertyChanged += (_, e) => notices.Add(e.PropertyName);
        vm.SetFilter(TodoFilter.Important);
        Assert.Equal(20, rows.Count);
        Assert.Empty(notices);
        vm.ToggleListDensity();
        Assert.Contains(nameof(presentation.RowSpacing), notices);
        Assert.Equal(vm.RowHeight, presentation.RowHeight);
        Assert.Equal(vm.RowSpacing, presentation.RowSpacing);
        Assert.Equal(vm.RowBleed, presentation.RowBleed);
        Assert.Equal(vm.SmallIconSize, presentation.SmallIconSize);
        _ = presentation.VisibleItemsSource;
        notices.Clear();
        vm.SetFilter(TodoFilter.All);
        Assert.Same(rows, presentation.PresentedRows);
        Assert.Contains(nameof(presentation.VisibleItemsSource), notices);
        Assert.Equal(100, presentation.VisibleItemsSource.Length);
    }

    [Fact]
    public async Task DayJumpMatchesAgendaAndUsesASeparateCompletionDateBasis()
    {
        using var vm = await CreateAsync();
        var due = Now.AddDays(3);
        var day = DateOnly.FromDateTime(due.LocalDateTime);
        var a = await vm.AddItemAsync("all day",dueDate: due,hasDueTime:false);
        var b = await vm.AddItemAsync("timed",dueDate:due);
        var c = await vm.AddItemAsync("next week",dueDate:due.AddDays(7));
        await vm.SetCompletedAsync(c!.Id,true);
        var original = vm.Items.Select(t => t.Id).ToArray();
        vm.ShowCalendarDay(day,false);
        var agenda = GlanceTodoAgendaSource.Sort(GlanceTodoAgendaSource.Project(
            vm.Items.Select(t => t.Item),vm.WidgetId,day,day,null));
        Assert.Equal(agenda.Select(t => t.Id),vm.VisibleItems.Select(t => t.Id));
        Assert.Equal([b!,a!],vm.VisibleItems.ToArray());
        vm.InputText = "new";
        Assert.Equal(day, DateOnly.FromDateTime((await vm.AddInputAsync())!.DueDate!.Value.LocalDateTime));
        vm.ShowCalendarDay(DateOnly.FromDateTime(Now.LocalDateTime), true);
        Assert.Same(c,Assert.Single(vm.VisibleItems));
        vm.SetFilter(TodoFilter.All);
        Assert.Equal(original, vm.Items.Where(t => t.Text != "new").Select(t => t.Id));
    }

    [Fact]
    public async Task MarkdownExportUsesCurrentDateSelectionAndIncludesNoPrivateAttachments()
    {
        Directory.CreateDirectory(_root);
        var path = Path.Combine(_root, "snapshot.md");
        var now = Now.ToLocalTime();
        var date = DateOnly.FromDateTime(now.Date);
        var options = new TodoExportOptions
        {
            DateBasis = TodoExportDateBasis.DueDate, DatePreset = TodoExportDatePreset.CustomRange,
            CustomStartDate = date, CustomEndDate = date, Format = TodoExportFormat.Markdown
        };
        var source = new TodoItem
        {
            Text = "Quote <tag>\r- [ ] Fake", DueDate = now, HasDueTime = true, IsImportant = true,
            Steps = [new TodoStep { Text = "Proof", IsCompleted = true }], Notes = "secret note",
            Attachments = [new TodoAttachment { FilePath = @"C:\private.txt" }]
        };
        var items = TodoExportService.BuildPreview([source, new TodoItem { Text = "exclude", DueDate = now.AddDays(1) }], options, now);
        Assert.Single(items.Items);
        await TodoExportService.ExportToFileAsync(path, items.Items, options, new LocalizationService(new SettingsService()), now);
        string markdown = await File.ReadAllTextAsync(path);
        Assert.Contains("## " + now.ToString("yyyy-MM-dd"), markdown);
        Assert.Contains("★ Quote &lt;tag&gt;", markdown);
        Assert.Contains("  - [x] Proof", markdown);
        Assert.DoesNotContain("exclude", markdown);
        Assert.DoesNotContain("private.txt", markdown);
        Assert.DoesNotContain("secret note", markdown);
        Assert.DoesNotContain("\n- [ ] Fake", markdown);
        Assert.Equal("Quote <tag>\r- [ ] Fake",source.Text);
    }

    [Fact]
    public async Task InactiveMarkdownFolderDoesNotCloneAndManualExportReportsTheActualFile()
    {
        var service = new QuickCaptureService(new QuickCaptureStore(_root));
        var note = await service.AddDetailedItemAsync(null,"A meeting\nline 2", QuickCaptureAppearancePreset.Default,
            TextContentFormat.Markdown);
        Assert.Null(await service.GetLocalMirrorSnapshotAsync());
        string path = Path.Combine(_root, "markdown");
        await service.SetMirrorFolderPathAsync(path);
        using var exporter = new QuickCaptureMarkdownMirrorService(service);
        Assert.Equal(1, await exporter.SyncNowAsync());
        Assert.True(exporter.LastExport!.Succeeded);
        Assert.Equal(path,exporter.LastExport.Folder);
        Assert.True(File.Exists(QuickCaptureMarkdownMirrorService.LocalFilePath(path,note)));
        Assert.Equal(0,await exporter.SyncNowAsync());
        Assert.True(exporter.LastExport.Succeeded);
    }
}
