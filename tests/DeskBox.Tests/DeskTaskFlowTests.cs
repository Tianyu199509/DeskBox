using System.Collections.Concurrent;
using DeskBox.Helpers;
using DeskBox.Models;
using DeskBox.Services;
using DeskBox.ViewModels;
namespace DeskBox.Tests;

public sealed class DeskTaskFlowTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "DeskBoxTodoNotes", Guid.NewGuid().ToString("N"));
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
            new WidgetConfig { Id = "todo", Name = "Tasks", WidgetKind = WidgetKind.Todo }, settings, clock: () => Now);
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
        vm.RefreshAfterWrite();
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
    public void SearchInsideClippedSummaryReturnsContextNotHiddenText()
    {
        var body = "Title\nfirst\nsecond\nthird\nfourth\nfifth\nFind me on line seven";
        var note = new QuickCaptureItemViewModel(new QuickCaptureItem { Body = body },
            new LocalizationService(new SettingsService()), 14, 16, "Find me");
        Assert.Contains("Find me", note.PreviewSnippet());
        Assert.DoesNotContain('\n', note.PreviewSnippet());
        Assert.Equal(body, note.Body);
    }

    [Theory]
    [InlineData("\r")]
    [InlineData("\n")]
    [InlineData("\r\n")]
    public async Task NativeEditorNewlinesRenderWithoutChangingTheOriginalMarkdown(string ending)
    {
        var service = new QuickCaptureService(new QuickCaptureStore(_root));
        string body = string.Join(ending, "拍摄策划 02", "街头光线 #项目/冬季", "- [ ] 确认印刷", "- [x] 核对文字");
        _ = await service.AddDetailedItemAsync(null, body, QuickCaptureAppearancePreset.Default, TextContentFormat.Markdown);
        var reopened = Assert.Single((await new QuickCaptureStore(_root).LoadAsync()).Items);
        Assert.Equal(body, reopened.Body);
        var row = new QuickCaptureItemViewModel(reopened, new LocalizationService(new SettingsService()), 14, 16, null);
        Assert.Equal("拍摄策划 02", row.DisplayTitleLine);
        Assert.StartsWith("街头光线 #项目/冬季\n", row.DisplaySummaryText);
        Assert.Contains("☐ 确认印刷\n☑ 核对文字", row.DisplaySummaryText);
        Assert.Equal(body, row.CopyText);
    }

    [Fact]
    public void MixedImportAndFencedExampleKeepIndependentLines()
    {
        const string body = "# 标题\r下一行\n~~~md\r\n- [ ] 示例\r~~~\n- [ ] 真正的任务";
        var note = new QuickCaptureItem { Body = body, ContentFormat = TextContentFormat.Markdown };
        var row = new QuickCaptureItemViewModel(note, new LocalizationService(new SettingsService()), 14, 16, null);
        Assert.Equal("标题", row.DisplayTitleLine);
        Assert.Equal("下一行\n- [ ] 示例\n☐ 真正的任务", row.DisplaySummaryText);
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
        Assert.Equal(vm.SmallIconSize, presentation.SmallIconSize);
        _ = presentation.VisibleItemsSource;
        notices.Clear();
        vm.SetFilter(TodoFilter.All);
        Assert.Same(rows, presentation.PresentedRows);
        Assert.Contains(nameof(presentation.VisibleItemsSource), notices);
        Assert.Equal(100, presentation.VisibleItemsSource.Length);
    }

    [Fact]
    public async Task PostponeUpdatesExactlyTheOverdueRowsDescribedByTheSearchHeader()
    {
        using var vm = await CreateAsync();
        var match = await vm.AddItemAsync("print cover", dueDate: Now.AddDays(-2));
        var other = await vm.AddItemAsync("send samples", dueDate: Now.AddDays(-1));
        var original = other!.DueDate;
        Assert.Equal(2, vm.TodayOverdueCount);
        vm.SearchQuery = "no result";
        Assert.Equal(0, vm.TodayOverdueCount);
        Assert.Equal(0, await vm.RescheduleOverdueToTodayAsync());
        vm.SearchQuery = "print";
        Assert.Equal(1, vm.TodayOverdueCount);
        Assert.Equal(1, await vm.RescheduleOverdueToTodayAsync());
        Assert.Equal(0, vm.TodayOverdueCount);
        Assert.Equal(original, other.DueDate);
        Assert.Equal(Now.LocalDateTime.Date, match!.DueDate!.Value.LocalDateTime.Date);
        vm.SearchQuery = "";
        Assert.Equal(1, vm.TodayOverdueCount);
        Assert.Equal(original, (await Store.LoadAsync()).Items.Single(x => x.Id == other.Id).DueDate);
    }

    [Fact]
    public async Task ShortDateKeepsDifferentYearsAndPreciseTimeAndLeavesFullTooltip()
    {
        using var vm = await CreateAsync();
        var date = Now.ToLocalTime().AddDays(-3).AddSeconds(17);
        var row = await vm.AddItemAsync("a", dueDate: date);
        Assert.Contains(date.ToString("HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture), row!.CardDueText);
        Assert.DoesNotContain("2026/", row.CardDueText);
        Assert.Contains("2026/", row.DueStatusText);
        row.DueDate = date.AddYears(-1);
        Assert.Contains("2025/", row.CardDueText);
        row.HasDueTime = false;
        Assert.DoesNotContain(":", row.CardDueText);
        row.DueDate = null;
        Assert.Empty(row.CardDueText);
    }

    [Fact]
    public void MatchesUseTheRenderedLineAndChecklistStatsUpdateAfterEdits()
    {
        const string body = "周会纪要\n周五确认封面。\n- [x] 预览图\n- [ ] 确认数量\n\n#工作";
        var note = new QuickCaptureItemViewModel(
            new QuickCaptureItem { Id = "n", Body = body, ContentFormat = TextContentFormat.Markdown },
            new LocalizationService(new SettingsService()), 14, 16, "确认数量");
        Assert.Equal("☐ 确认数量", note.PreviewSnippet());
        Assert.Equal("1/2", note.ChecklistBadgeText);
        note.Update(new QuickCaptureItem
        {
            Id = "n",
            Body = body.Replace("[ ]", "[x]"),
            ContentFormat = TextContentFormat.Markdown
        });
        Assert.Equal("2/2", note.ChecklistBadgeText);
        Assert.Equal("☑ 确认数量", note.PreviewSnippet());
    }

    [Fact]
    public async Task DestructiveFooterDoesNotTargetHiddenSearchOrColorResults()
    {
        using var vm = await CreateAsync();
        Assert.Equal(Microsoft.UI.Xaml.Visibility.Collapsed, vm.ClearCompletedButtonVisibility);
        var row = await vm.AddItemAsync("sample");
        row!.IsCompleted = true;
        Assert.Equal(Microsoft.UI.Xaml.Visibility.Visible, vm.ClearCompletedButtonVisibility);
        vm.SearchQuery = "missing";
        Assert.Equal(Microsoft.UI.Xaml.Visibility.Collapsed, vm.ClearCompletedButtonVisibility);
        vm.SearchQuery = "";
        vm.SelectedColorFilter = TodoColorFilter.Red;
        Assert.Equal(Microsoft.UI.Xaml.Visibility.Collapsed, vm.ClearCompletedButtonVisibility);
        vm.SelectedColorFilter = TodoColorFilter.All;
        Assert.Equal(Microsoft.UI.Xaml.Visibility.Visible, vm.ClearCompletedButtonVisibility);
    }

    [Fact]
    public async Task FilteringPreservesManualOrderAndSeparatesTodaysOverdueRows()
    {
        using var vm = await CreateAsync();
        var today = await vm.AddItemAsync("today", dueDate: Now);
        var yesterday = await vm.AddItemAsync("older", dueDate: Now.AddDays(-1));
        var unplanned = await vm.AddItemAsync("other");
        today!.SortOrder = 0;
        unplanned!.SortOrder = 1;
        yesterday!.SortOrder = 2;
        vm.SearchQuery = "o";
        Assert.Equal(new[] { "today", "other", "older" }, vm.VisibleItems.Select(x => x.Text));
        vm.SetFilter(TodoFilter.Today);
        Assert.Equal("today", vm.VisibleItems.Last().Text);
        if (vm.IsTodayOverdueExpanded) Assert.Equal("older", vm.VisibleItems.First().Text);
    }

    [Theory]
    [InlineData("TodoWidgetContent.xaml", "TodoListView")]
    [InlineData("QuickCaptureSurfaceContent.xaml", "ItemsList")]
    public void SwitchingLargeListsDoesNotGrowAnOffscreenCache(string file, string listName)
    {
        var document = System.Xml.Linq.XDocument.Load(TestPaths.FromRepository(
            "src/DeskBox/Controls/WidgetContents/" + file));
        System.Xml.Linq.XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        var list = document.Descendants().Single(node => (string?)node.Attribute(x + "Name") == listName);
        var panel = list.Descendants().Single(node => node.Name.LocalName == "ItemsStackPanel");
        // 5,000 tasks, 160 switches between All and Important. A fractional
        // cache grew from 7 to 167 containers even after a full collection.
        Assert.Equal("0", (string?)panel.Attribute("CacheLength"));
        Assert.Equal("{Binding PresentedRows}", (string?)list.Attribute("ItemsSource"));
    }
}
