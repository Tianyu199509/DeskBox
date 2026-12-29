using DeskBox.Contracts;
using DeskBox.Models;
using DeskBox.Services;
using DeskBox.ViewModels;
using System.Xml.Linq;

namespace DeskBox.Tests;

public sealed class ContentWidgetFirstUseTests : IDisposable
{
    private readonly string _dataRoot = Path.Combine(
        Path.GetTempPath(), "DeskBoxTests", Guid.NewGuid().ToString("N"));
    private static LocalizationService Chinese() =>
        TestServices.CreateLocalizationService(SettingsService.LanguageChinese);

    [Fact]
    public async Task EmptyTasksExplainTheFirstActionWithoutAddingARecord()
    {
        var settings = new SettingsService(_dataRoot);
        var store = new TodoWidgetStore(_dataRoot, "todo");
        using var vm = new TodoWidgetViewModel(store, Chinese(),
            new WidgetConfig { Id = "todo", WidgetKind = WidgetKind.Todo }, settings);
        await vm.InitializeAsync();
        Assert.Empty(vm.Items);
        Assert.Contains("明天", vm.EmptyStateHint);
        settings.Settings.Todo.TodoRecognizeTime = false;
        vm.ApplySettings(updateFilter: false);
        Assert.DoesNotContain("明天", vm.EmptyStateHint);
        Assert.Contains("添加待办", vm.EmptyStateHint);
        vm.SetFilter(TodoFilter.Today);
        Assert.DoesNotContain("明天", vm.EmptyStateHint);
        vm.SetFilter(TodoFilter.Important);
        Assert.Contains("星标", vm.EmptyStateHint);
        vm.SearchQuery = "未命中的搜索";
        Assert.Contains("搜索", vm.EmptyStateHint);
        Assert.Empty((await store.LoadAsync()).Items);
    }

    [Fact]
    public async Task FinishingAStepIsNotFinishingItsParent()
    {
        var store = new TodoWidgetStore(_dataRoot, "task");
        await store.SaveAsync(new TodoWidgetData
        {
            Items = [new TodoItem { Id = "one", Text = "购买相纸",
                Steps = [new TodoStep { Id = "s", Text = "选好规格" }] }]
        });
        using var vm = new TodoWidgetViewModel(store, Chinese(),
            new WidgetConfig { Id = "task", WidgetKind = WidgetKind.Todo });
        await vm.InitializeAsync();
        Assert.True(await vm.SetStepCompletedAsync("one", "s", true));
        Assert.False(Assert.Single(vm.Items).IsCompleted);
        vm.SetFilter(TodoFilter.Completed);
        Assert.Contains("方框", vm.EmptyStateHint);
        Assert.Empty(vm.VisibleItems);
    }

    [Fact]
    public async Task ClearingNotesFromSettingsLeavesNoVisibleNoteAndKeepsDeletionMarkers()
    {
        var store = new QuickCaptureStore(_dataRoot);
        var service = new QuickCaptureService(store);
        var data = new InProcessSettingsDataActions(service, Chinese());
        var record = await service.AddItemAsync("我的随记");
        await service.SetPinnedAsync(record.Id, true);
        await data.ClearQuickCaptureDataAsync();
        Assert.Equal((0, 0), await data.GetQuickCaptureCountsAsync());
        var reloaded = await new QuickCaptureStore(_dataRoot).LoadAsync();
        var deleted = Assert.Single(reloaded.Items);
        Assert.True(deleted.IsDeleted);
        Assert.Equal(record.Id, deleted.Id);
        Assert.True(string.IsNullOrWhiteSpace(deleted.Body));
    }

    [Fact]
    public async Task ExistingGuideLikeContentIsUserDataEvenIfItUsesAnOldSampleTitle()
    {
        const string body = "# 原文  \r\n- [ ] 这是自己改写的内容";
        var service = new QuickCaptureService(new QuickCaptureStore(_dataRoot));
        var row = await service.AddDetailedItemAsync("从这里开始记录", body,
            QuickCaptureAppearancePreset.Default, TextContentFormat.Markdown);
        var reloaded = await new QuickCaptureStore(_dataRoot).LoadAsync();
        var note = Assert.Single(reloaded.Items);
        Assert.Equal(row.Id, note.Id);
        Assert.Equal("从这里开始记录", note.Title);
        Assert.Equal(body, note.Body);
    }

    [Fact]
    public void MarkdownTablesAndFencedExamplesStillRenderInUserNotes()
    {
        const string source = "| 项目 | 数量 |\n| --- | --- |\n| 画册 | 2 |\n\n```md\n- [ ] 拍照\n```";
        string html = new MarkdownDocumentService().ToSafeHtml(source);
        Assert.Contains("<table>", html, StringComparison.Ordinal);
        Assert.Contains("<pre><code", html, StringComparison.Ordinal);
    }

    [Fact]
    public void TodoAndQuickCapture_ReserveSpaceForTheVerticalScrollbarInsideTheList()
    {
        foreach (var (name, list) in new[] { ("TodoWidgetContent", "TodoListView"), ("QuickCaptureSurfaceContent", "ItemsList") })
        {
            var document = System.Xml.Linq.XDocument.Load(TestPaths.FromRepository(
                $"src/DeskBox/Controls/WidgetContents/{name}.xaml"));
            var element = document.Descendants().Single(e => e.Name.LocalName == "ListView" &&
                e.Attributes().Any(a => a.Name.LocalName == "Name" && a.Value == list));
            var right = int.Parse(element.Attribute("Padding")!.Value.Split(',')[2],
                System.Globalization.CultureInfo.InvariantCulture);
            Assert.True(right >= 14);
        }
    }

    [Fact]
    public void FirstUseAndClearPathsDoNotPersistTutorialItems()
    {
        foreach (string relative in new[] { "Services/WidgetManager.FeatureWidgets.cs",
            "Services/InProcessSettingsDataActions.cs", "ViewModels/QuickCaptureWidgetViewModel.Operations.cs" })
        {
            string code = File.ReadAllText(TestPaths.FromRepository("src/DeskBox/" + relative));
            Assert.DoesNotContain("SeedTodoGuideAsync", code);
            Assert.DoesNotContain("SeedQuickCaptureGuideAsync", code);
            Assert.DoesNotContain("WidgetFirstRunGuideFactory", code);
        }
        string manager = File.ReadAllText(TestPaths.FromRepository("src/DeskBox/Services/WidgetManager.FeatureWidgets.cs"));
        Assert.Contains("await TryAdoptOrphanedTodoStoreAsync(config)", manager);
        foreach (string control in new[] { "TodoWidgetContent", "QuickCaptureSurfaceContent" })
        {
            string xaml = File.ReadAllText(TestPaths.FromRepository($"src/DeskBox/Controls/WidgetContents/{control}.xaml"));
            Assert.Contains("Text=\"{Binding EmptyStateHint}\"", xaml);
            Assert.Contains("WidgetEmptyStateDescriptionTextStyle", xaml);
        }
    }

    [Fact]
    public void CollapsedDraftNamesMatchAndDoNotExposeDraftText()
    {
        var taskBar = File.ReadAllText(TestPaths.FromRepository("src/DeskBox/Controls/Todo/TodoQuickAddBar.xaml.cs"));
        var noteBar = File.ReadAllText(TestPaths.FromRepository(
            "src/DeskBox/Controls/WidgetContents/QuickCaptureSurfaceContent.InlineComposer.cs"));
        var taskList = File.ReadAllText(TestPaths.FromRepository("src/DeskBox/Controls/WidgetContents/TodoWidgetContent.xaml"));
        Assert.Contains("Search.Resume.Todo", taskBar);
        Assert.DoesNotContain("draft[..newlineIndex]", taskBar);
        Assert.Contains("QuickAddBar.EmptyHintVisibility", taskList);
        Assert.Contains("Search.Resume.Note", noteBar);
        Assert.Contains("_isInlineComposerOpen || resume", noteBar);
    }

    [Theory]
    [InlineData(0, "准时提醒")]
    [InlineData(5, "提前 5 分钟")]
    [InlineData(60, "提前 1 小时")]
    [InlineData(1440, "提前 1 天")]
    public void InlineTimeUsesCompactCaptionButPreservesTheFullDefaultName(int offset, string expected)
    {
        var now = new DateTimeOffset(2026, 12, 27, 10, 0, 0, TimeSpan.FromHours(8));
        var schedule = DeskBox.Helpers.TodoNaturalDateParser.Parse("明天 15:00 寄快递", now) with { Offset = null };
        var prefs = new TodoSettingsSlice { TodoDefaultReminderOffsetMinutes = offset };
        Assert.True(schedule.Timed);
        Assert.Equal(expected, DeskBox.Controls.Todo.TodoSchedulePresenter.ReminderLabel(
            schedule, prefs, "zh-CN", includeSource: false));
        Assert.Equal($"默认（{expected}）", DeskBox.Controls.Todo.TodoSchedulePresenter.ReminderLabel(
            schedule, prefs, "zh-CN"));
        Assert.Equal(expected, DeskBox.Controls.Todo.TodoSchedulePresenter.ReminderLabel(
            schedule with { Offset = offset }, prefs, "zh-CN"));
        prefs.TodoReminderEnabled = false;
        Assert.Equal("提醒已关闭", DeskBox.Controls.Todo.TodoSchedulePresenter.ReminderLabel(
            schedule, prefs, "zh-CN", includeSource: false));
    }

    [Fact]
    public void AnEditorHasOneMotionPolicyAndNoDelayBeforeClosing()
    {
        string path = "src/DeskBox/";
        string motion = File.ReadAllText(TestPaths.FromRepository(path + "Helpers/WidgetEditorMotion.cs"));
        Assert.Contains("WindowsCompatibilityService.ShouldAnimate", motion);
        Assert.Contains("StopAnimation(\"Translation\")", motion);
        Assert.DoesNotContain("Task.Delay", motion);
        string view = File.ReadAllText(TestPaths.FromRepository(path + "Controls/WidgetContents/TodoWidgetContent.xaml.cs"));
        Assert.Contains("ReferenceEquals(ViewModel?.SelectedDetailItem, expectedItem)", view);
        Assert.DoesNotContain("PlayExitAsync", view);
        string notes = File.ReadAllText(TestPaths.FromRepository(path + "Controls/WidgetContents/QuickCaptureSurfaceContent.PasteAndZoom.cs"));
        Assert.Contains("WidgetEditorMotion.Navigate", notes);
        Assert.Contains("_isDualPane", notes);
    }

    [Theory]
    [InlineData("回车保存", "Settings.ContentEditor.EnterBehavior.Title")]
    [InlineData("宽屏布局", "Settings.QuickCapture.WideLayout.Title")]
    [InlineData("镜像", "Settings.QuickCapture.MirrorFolder.Title")]
    [InlineData("时间识别", "Settings.Todo.Recognition")]
    [InlineData("全天提醒", "Settings.Todo.AllDayReminder.Title")]
    [InlineData("默认视图", "Settings.Todo.DefaultFilter.Title")]
    public void SettingsStillFindOldTerminology(string term, string key)
    {
        Assert.Contains(SettingsSearchCatalog.Entries, x => x.HeaderKey == key);
        Assert.NotEqual(SettingsSearchMatcher.NoMatch,
            SettingsSearchMatcher.GetSettingScore(term, key, "x", "y", "z"));
    }

    [Theory]
    [InlineData("Todo", "Settings.Todo.Reminder.Switch")]
    [InlineData("QuickCapture", "Settings.QuickCapture.Format.Title")]
    public void SettingsFindEveryLevelWithoutChangingTheUsersChoice(string feature, string entry)
    {
        var xaml = XDocument.Load(TestPaths.FromRepository("src/DeskBox/Views/SettingsWindow.xaml"));
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        XNamespace svc = "using:DeskBox.Services";
        var section = xaml.Descendants().Single(e => (string?)e.Attribute(x + "Name") == feature + "SettingsSection");
        var keys = section.Descendants().Attributes(svc + "Localized.HeaderKey").Select(a => a.Value).ToArray();
        Assert.Contains(entry, keys);
        Assert.Equal(keys, SettingsSearchCatalog.Entries.Where(e => e.SectionTag == feature + "Settings").Select(e => e.HeaderKey));
        var groups = section.Descendants().Where(e => e.Name.LocalName == "SettingsExpander");
        Assert.All(groups, group => Assert.DoesNotContain(group.Elements(), e => e.Name.LocalName == "ToggleSwitch"));
        var categoryBar = section.Descendants().Single(e => (string?)e.Attribute(svc + "Localized.HeaderKey") == "Settings.Tabs.VisibleCategories");
        Assert.Contains("ShowTabBar", (string?)categoryBar.Attribute("Visibility"));
        var reset = section.Descendants().Single(e => (string?)e.Attribute("Click") == "FeatureWidgetSubPageResetButton_Click");
        Assert.DoesNotContain("Danger", (string?)reset.Attribute("Style") ?? "");
        if (feature == "QuickCapture")
        {
            var clear = section.Descendants().Single(e => (string?)e.Attribute("Click") == "ClearQuickCaptureDataButton_Click");
            Assert.Contains("Danger", (string?)clear.Attribute("Style"));
            Assert.Contains("HasNotesToClear", (string?)clear.Parent!.Attribute("Visibility"));
        }
    }

    [Fact]
    public void ARecoveredSaveCanOnlyWithdrawItsOwnKeyedError()
    {
        var failure = new WidgetFeedbackRequestedEventArgs(
            new WidgetFeedbackRequest("写入失败", WidgetFeedbackSeverity.Error, "quick-inline-save-error"));
        var dismissed = failure.Dismiss();
        Assert.True(dismissed.IsDismissal);
        Assert.False(failure.IsDismissal);
        Assert.Same(failure.Request, dismissed.Request);
        Assert.Equal("quick-inline-save-error", dismissed.Request.DeduplicationKey);
        var unkeyed = new WidgetFeedbackRequestedEventArgs(new WidgetFeedbackRequest("保留撤销"));
        Assert.Throws<ArgumentNullException>(() => unkeyed.Dismiss());
        var empty = new WidgetFeedbackRequestedEventArgs(new WidgetFeedbackRequest(
            "保留撤销", DeduplicationKey: " "));
        Assert.Throws<ArgumentException>(() => empty.Dismiss());
    }

    public void Dispose()
    {
        if (Directory.Exists(_dataRoot)) Directory.Delete(_dataRoot, true);
    }
}
