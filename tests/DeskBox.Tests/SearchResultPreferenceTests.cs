using DeskBox.Models;
using DeskBox.Services;
using DeskBox.ViewModels;
using System.Reflection;
using System.Text.Json;

namespace DeskBox.Tests;

public sealed class SearchResultPreferenceTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("DeskBoxSearchPreferences-");
    private string Store => Path.Combine(_root.FullName, "history.json");
    private string Pins => Path.ChangeExtension(Store, ".pins.json");
    private static SearchResultItem FileHit(string path) =>
        new() { Kind = SearchResultKind.File, Title = Path.GetFileName(path), DetailPath = path, RelevanceScore = 80 };

    [Fact]
    public async Task RemovingFromTwoMaskedWidgetsUsesTheExactRowAndPreservesQueriesAndDrafts()
    {
        var settings = new SettingsService(Path.Combine(_root.FullName, "settings"));
        settings.Settings.Search.SearchDesktopPrivacyMask = true;
        var history = new SearchHistoryService(Store);
        SearchWidgetViewModel Widget() => new(
            new WidgetConfig { Id = Guid.NewGuid().ToString(), WidgetKind = WidgetKind.Search, Name = "Search" },
            new LocalizationService(settings), settings, history);
        using var first = Widget();
        using var second = Widget();
        history.ToggleFavorite("pinned");
        history.RecordQuery("query");
        history.Session.RememberDraft(WidgetKind.QuickCapture, "keep me", 7);
        var a = FileHit(Path.Combine(_root.FullName, "a", "same.txt"));
        var b = FileHit(Path.Combine(_root.FullName, "b", "same.txt"));
        Directory.CreateDirectory(Path.GetDirectoryName(a.DetailPath!)!);
        File.WriteAllText(a.DetailPath!, "original");
        history.RecordResult(a);
        history.RecordResult(b);
        Assert.Equal(2, first.RecentOpenedItems.Count);
        var masked = first.RecentOpenedItems[1];
        Assert.All(masked.DisplayTitle, ch => Assert.Equal('•', ch));
        await first.RemoveRecentOpenedAsync(masked.Source);
        Assert.Equal(b.DetailPath, Assert.Single(second.RecentOpenedItems).Source.DetailPath);
        Assert.Equal("original", File.ReadAllText(a.DetailPath!));
        Assert.Equal(0, history.GetFrecencyBoost(SearchResultRanker.GetIdentityKey(a)));
        Assert.True(history.GetFrecencyBoost(SearchResultRanker.GetIdentityKey(b)) > 0);
        await second.ClearRecentOpenedAsync();
        Assert.Empty(first.RecentOpenedItems);
        Assert.Empty(second.RecentOpenedItems);
        Assert.Equal("keep me", history.Session.Draft!.Body);
        var saved = new SearchHistoryService(Store);
        Assert.Empty(saved.RecentResults);
        Assert.Equal("query", Assert.Single(saved.RecentQueries));
        Assert.Equal("pinned", Assert.Single(saved.FavoriteQueries));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailedRemovalKeepsTheRowForRetryAndReportsFailureWithoutLosingLaterOpens(bool clearAll)
    {
        var settings = new SettingsService(Path.Combine(_root.FullName, "settings"));
        var history = new SearchHistoryService(Store);
        var localization = new LocalizationService(settings);
        using var vm = new SearchWidgetViewModel(
            new WidgetConfig { Id = "search", WidgetKind = WidgetKind.Search, Name = "Search" },
            localization, settings, history);
        var file = FileHit(@"C:\docs\report.txt");
        history.RecordResult(file);
        var original = Assert.Single(vm.RecentOpenedItems).Source;
        var failures = new List<WidgetFeedbackRequest>();
        vm.FeedbackRequested += (_, e) => failures.Add(e.Request);
        int removed = 0;
        history.RecentResultsForgotten += () => removed++;
        using (File.Open(Store, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            if (clearAll) await vm.ClearRecentOpenedAsync();
            else await vm.RemoveRecentOpenedAsync(original);
            Assert.Equal(WidgetFeedbackSeverity.Error, Assert.Single(failures).Severity);
            Assert.Same(original, Assert.Single(vm.RecentOpenedItems).Source);
            Assert.Equal(0, removed);
            Assert.Empty(Directory.GetFiles(_root.FullName, "*.tmp"));
        }
        Assert.Equal(file.DetailPath, Assert.Single(new SearchHistoryService(Store).RecentResults).DetailPath);
        var newer = FileHit(@"C:\docs\later.txt");
        history.RecordResult(newer);
        await vm.RemoveRecentOpenedAsync(original);
        Assert.Single(failures);
        Assert.Equal(1, removed);
        Assert.Equal(newer.DetailPath, Assert.Single(new SearchHistoryService(Store).RecentResults).DetailPath);
    }

    [Fact]
    public async Task ConsecutiveForgetsFilterEachPendingConfirmationByScopeAndStart()
    {
        var history = new SearchHistoryService(Store);
        var first = FileHit(@"C:\a\report.txt");
        var other = FileHit(@"C:\b\report.txt");
        var last = FileHit(@"C:\c\report.txt");
        history.RecordResult(first);
        history.RecordResult(other);
        history.RecordQuery("old");
        var recent = history.RecentResults;
        var before = history.ResultGeneration;
        var opening = history.PrepareResultChoice("report", last, before)!.Value;

        var forgetFirst = history.RemoveRecentResultAsync(recent[1]);
        var between = history.ResultGeneration;
        var forgetOther = history.RemoveRecentResultAsync(recent[0]);
        var forgetKeyword = history.RemoveRecentQueryAsync("OLD");
        Assert.All(await Task.WhenAll(forgetFirst, forgetOther, forgetKeyword),
            result => Assert.Equal(SearchHistoryService.RecentChange.Saved, result));

        history.RecordResult(first, before);
        history.RecordResult(other, before);
        history.RecordResult(other, between);
        history.RecordQuery("old", between);
        history.RecordResult(last, before);
        history.RecordQuery("report", before);
        history.ConfirmApplicationChoice(opening);
        history.RecordResult(first, between);
        var reloaded = new SearchHistoryService(Store);
        Assert.Equal(new[] { first.DetailPath, last.DetailPath }, reloaded.RecentResults.Select(i => i.DetailPath));
        Assert.Equal("report", Assert.Single(reloaded.RecentQueries));
        Assert.True(reloaded.HasApplicationChoices);
        string json = File.ReadAllText(Store);
        Assert.DoesNotContain("recordedAt", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("generation", json, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task FailedTermClearPreservesSessionAndPendingConfirmations()
    {
        var history = new SearchHistoryService(Store);
        history.RecordQuery("original");
        history.Session.RememberDraft(WidgetKind.Todo, "work in progress", 2);
        var pending = history.ResultGeneration;
        using (File.Open(Store, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.Equal(SearchHistoryService.RecentChange.WriteFailed, await history.ClearRecentHistoryAsync());
            Assert.Equal("work in progress", history.Session.Draft!.Body);
        }
        history.RecordQuery("new", pending);
        Assert.Equal(new[] { "new", "original" }, new SearchHistoryService(Store).RecentQueries);
    }

    [Theory]
    [InlineData("one", 1, 1)]
    [InlineData("all", 1, 1)]
    [InlineData("choices", 2, 1)]
    [InlineData("query", 2, 1)]
    [InlineData("failed", 4, 4)]
    [InlineData("twice", 2, 2)]
    public async Task ReopeningDuringRemovalAccumulatesOnlySurvivingConfirmations(
        string mode, int expectedCount, int expectedWeight)
    {
        var history = new SearchHistoryService(Store);
        var file = FileHit(@"C:\docs\report.txt");
        var now = DateTimeOffset.UtcNow;
        var before = history.ResultGeneration;
        void Confirm(SearchHistoryService.HistoryWrite start, bool recordResult = true)
        {
            if (recordResult) history.RecordResult(file, start);
            history.ConfirmApplicationChoice(history.PrepareResultChoice("report", file, start)!.Value, now);
        }
        history.RecordQuery("report");
        Confirm(before);
        Confirm(before);

        // Hold a preceding disk write open while the removal and Shell
        // confirmations enter the service. No sleeps or thread races.
        var gate = Assert.IsType<SemaphoreSlim>(typeof(SearchHistoryService)
            .GetField("_writeGate", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(history));
        var operations = new List<Task<SearchHistoryService.RecentChange>>();
        using (var locked = mode == "failed" ? File.Open(Store, FileMode.Open, FileAccess.Read, FileShare.None) : null)
        {
            await gate.WaitAsync();
            try
            {
                operations.Add(mode switch
                {
                    "query" => history.RemoveRecentQueryAsync("report"),
                    "choices" => history.ClearApplicationChoicesAsync(),
                    "all" => history.ClearRecentResultsAsync(),
                    _ => history.RemoveRecentResultAsync(Assert.Single(history.RecentResults))
                });
                var between = history.ResultGeneration;
                if (mode == "twice") operations.Add(history.ClearRecentResultsAsync());
                await Task.Run(() =>
                {
                    // Old confirmation arrives after the newer one. If the
                    // deletion failed, both must contribute to the old count.
                    bool includeResult = mode is not ("choices" or "query");
                    Confirm(between, includeResult);
                    Confirm(before, includeResult);
                    if (mode == "twice")
                    {
                        Confirm(history.ResultGeneration);
                        Confirm(history.ResultGeneration);
                    }
                }).WaitAsync(TimeSpan.FromSeconds(5));
            }
            finally { gate.Release(); }
            Assert.All(await Task.WhenAll(operations), result => Assert.Equal(
                locked is null ? SearchHistoryService.RecentChange.Saved : SearchHistoryService.RecentChange.WriteFailed,
                result));
        }
        if (mode == "failed") history.RecordQuery("retry");
        using var saved = JsonDocument.Parse(File.ReadAllText(Store));
        Assert.Equal(expectedCount, saved.RootElement.GetProperty("recentResults")[0].GetProperty("useCount").GetInt32());
        Assert.Equal(expectedWeight, saved.RootElement.GetProperty("applicationChoices")[0].GetProperty("weight").GetDouble());
        Assert.DoesNotContain("\"order\"", File.ReadAllText(Store), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ClearIncludesItemsOutsideTheVisibleListAndRejectsLateNotifications()
    {
        var history = new SearchHistoryService(Store);
        var file = FileHit(@"C:\docs\report.docx");
        for (int i = 0; i < 25; i++) history.RecordResult(FileHit($@"C:\docs\{i}.txt"));
        history.RecordResult(file);
        var stale = history.RecentResults[0];
        history.RecordResult(file);
        Assert.Equal(SearchHistoryService.RecentChange.Stale, await history.RemoveRecentResultAsync(stale));
        Assert.Equal(SearchHistoryService.RecentChange.Stale, await history.RemoveRecentResultAsync(null));
        var pending = history.PrepareResultChoice("report", file)!.Value;
        var generation = history.ResultGeneration;
        int notifications = 0;
        history.HistoryChanged += () => notifications++;
        Assert.Equal(SearchHistoryService.RecentChange.Saved, await history.ClearRecentResultsAsync());
        history.RecordResult(file, generation);
        history.ConfirmApplicationChoice(pending);
        Assert.Equal(1, notifications);
        Assert.False(history.HasApplicationChoices);
        Assert.Equal(0, history.GetFrecencyBoost(SearchResultRanker.GetIdentityKey(FileHit(@"C:\docs\0.txt"))));
        Assert.Empty(new SearchHistoryService(Store).RecentResults);
    }

    [Theory]
    [InlineData(SearchResultKind.Todo)]
    [InlineData(SearchResultKind.QuickCapture)]
    public async Task ClearRecentOpenedRejectsLateQuickCreationButAllowsANewSave(SearchResultKind kind)
    {
        var history = new SearchHistoryService(Store);
        var item = new SearchResultItem
        {
            Kind = kind, Title = "review",
            TodoWidgetId = "widget", TodoItemId = "task", QuickCaptureItemId = "note"
        };
        var generation = history.ResultGeneration;
        await history.ClearRecentResultsAsync();
        history.RecordResult(item, generation);
        Assert.Empty(new SearchHistoryService(Store).RecentResults);
        history.RecordResult(item, history.ResultGeneration);
        Assert.Equal(kind, Assert.Single(new SearchHistoryService(Store).RecentResults).Kind);
    }

    [Fact]
    public async Task LegacyHistoryCanRemoveOneEntryEvenWhenIdentityAndTimestampsAreAbsent()
    {
        File.WriteAllText(Store, """
            {"recent":["find"],"favorites":["keep"],"recentResults":[
              {"title":"name","detailPath":"A"},
              {"title":"name","detailPath":"B"}]}
            """);
        var history = new SearchHistoryService(Store);
        Assert.Equal(SearchHistoryService.RecentChange.Saved, await history.RemoveRecentResultAsync(history.RecentResults[1]));
        var saved = new SearchHistoryService(Store);
        Assert.Equal("A", Assert.Single(saved.RecentResults).DetailPath);
        Assert.True(saved.IsFavorite("keep"));
        Assert.Equal("find", Assert.Single(saved.RecentQueries));
    }

    [Fact]
    public async Task PinOnlyOrdersLiveHitsAndSurvivesHistoryClearsAndLegacyRewrites()
    {
        var history = new SearchHistoryService(Store);
        var file = FileHit(@"C:\work\private.pdf");
        var other = FileHit(@"D:\other\private.pdf");
        var app = new SearchResultItem { Title = "Calculator", Kind = SearchResultKind.PackagedApp,
            AppUserModelId = "Example.Calculator_12345!App" };
        var command = new SearchResultItem { Title = "Calculate", Kind = SearchResultKind.Action,
            RelevanceScore = 10000 };
        Assert.False(await history.ResultPins.SetAsync(command, true));
        Assert.False(await history.ResultPins.SetAsync(new() { Title = "Copy", Kind = SearchResultKind.Clipboard }, true));
        Assert.True(await history.ResultPins.SetAsync(file, true));
        Assert.True(await history.ResultPins.SetAsync(app, true));
        Assert.False(history.ResultPins.IsPinned(other));
        Assert.True(history.ResultPins.IsPinned(FileHit(@"c:\WORK\PRIVATE.PDF")));
        Assert.DoesNotContain("private", File.ReadAllText(Pins), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Calculator", File.ReadAllText(Pins), StringComparison.OrdinalIgnoreCase);
        history.RecordResult(file);
        await history.ClearRecentResultsAsync();
        history.ClearRecentHistory();
        File.WriteAllText(Store, """{"recent":["legacy"],"favorites":[]}""");
        var saved = new SearchHistoryService(Store);
        Assert.True(saved.ResultPins.IsPinned(app));
        Assert.Equal(new[] { command, file, other }, saved.OrderResults([command, other, file], "p", false));
        Assert.Same(other, Assert.Single(saved.OrderResults([other], "p", false)));
        Assert.True(await saved.ResultPins.SetAsync(file, false));
        var reloaded = new SearchHistoryService(Store);
        Assert.False(reloaded.ResultPins.IsPinned(file));
        Assert.True(reloaded.ResultPins.IsPinned(app));
        Assert.Equal("legacy", Assert.Single(reloaded.RecentQueries));
    }

    [Fact]
    public async Task ConcurrentPinChangesMergeAndUnreadablePinsAreNotReplaced()
    {
        var a = new SearchHistoryService(Store);
        var b = new SearchHistoryService(Store);
        var file1 = FileHit(@"C:\docs\one.txt");
        var file2 = FileHit(@"C:\docs\two.txt");
        await Task.WhenAll(a.ResultPins.SetAsync(file1, true), b.ResultPins.SetAsync(file2, true));
        var pins = new SearchHistoryService(Store).ResultPins;
        Assert.True(pins.IsPinned(file1));
        Assert.True(pins.IsPinned(file2));
        using (var locked = File.Open(Pins, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            Assert.False(await pins.SetAsync(file2, false));
        Assert.True(pins.IsPinned(file2));
        File.WriteAllText(Pins, """{"version":77}""");
        Assert.False(await pins.SetAsync(file1, false));
        Assert.True(pins.IsPinned(file1));
        Assert.Equal("""{"version":77}""", File.ReadAllText(Pins));
        Assert.Empty(Directory.GetFiles(_root.FullName, "*.tmp"));
    }

    [Fact]
    public async Task LearnedDocumentOnlyMovesOnRepeatedMatchingQueriesAndCannotDisplaceExactOrExplicitMatches()
    {
        var history = new SearchHistoryService(Store);
        var weak = FileHit(@"C:\docs\report.pdf");
        var exact = FileHit(@"C:\docs\rep.txt");
        var alt = FileHit(@"C:\docs\request.htm");
        var choice = history.PrepareResultChoice("rep", weak)!.Value;
        history.ConfirmApplicationChoice(choice);
        Assert.Same(alt, history.OrderResults([alt, weak], "rep", true)[0]);
        history.ConfirmApplicationChoice(choice);
        var reloaded = new SearchHistoryService(Store);
        Assert.Same(weak, reloaded.OrderResults([alt, weak], "REP", true)[0]);
        Assert.Same(weak, reloaded.OrderResults([alt, weak], "file:rep", true)[0]);
        Assert.Same(alt, reloaded.OrderResults([alt, weak], "re", true)[0]);
        Assert.Same(alt, reloaded.OrderResults([alt, weak], "rep", false)[0]);
        Assert.Same(exact, reloaded.OrderResults([exact, weak], "rep", true)[0]);
        Assert.Null(reloaded.PreferredApplication("rep"));
        Assert.DoesNotContain("report.pdf", File.ReadAllText(Store), StringComparison.OrdinalIgnoreCase);
        reloaded.RecordResult(weak);
        Assert.Equal(SearchHistoryService.RecentChange.Saved, await reloaded.RemoveRecentResultAsync(Assert.Single(reloaded.RecentResults)));
        Assert.Same(alt, reloaded.OrderResults([alt, weak], "rep", true)[0]);
    }

    [Theory]
    [InlineData("clip:private")]
    [InlineData("passcode")]
    [InlineData("123456")]
    [InlineData("+ draft")]
    [InlineData("note draft")]
    [InlineData("app:word")]
    public void PrivateOrUnrelatedQueriesDoNotTrainFiles(string query)
    {
        var history = new SearchHistoryService(Store);
        Assert.Null(history.PrepareResultChoice(query, FileHit(@"C:\docs\word.txt")));
        Assert.Null(history.PrepareResultChoice("word", FileHit(@"C:\docs\password.txt")));
    }

    public void Dispose() => _root.Delete(recursive: true);
}
