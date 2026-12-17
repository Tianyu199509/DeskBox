using DeskBox.Models;
using DeskBox.Services;

namespace DeskBox.Tests;

public sealed class SearchResultRankerTests
{
    [Fact]
    public void MergeAndRank_DeduplicatesCanonicalPathsAndKeepsBestResult()
    {
        const string path = @"C:\Users\test\Documents\report.pdf";
        var results = new[]
        {
            new SearchResultItem
            {
                Kind = SearchResultKind.File,
                Title = "report",
                DetailPath = path.ToUpperInvariant(),
                RelevanceScore = 75
            },
            new SearchResultItem
            {
                Kind = SearchResultKind.File,
                Title = "report.pdf",
                DetailPath = path,
                RelevanceScore = 95
            },
            new SearchResultItem
            {
                Kind = SearchResultKind.QuickCapture,
                Title = "report notes",
                QuickCaptureItemId = "note-1",
                RelevanceScore = 70
            }
        };

        var ranked = SearchResultRanker.MergeAndRank(results, "report", 20);

        Assert.Equal(2, ranked.Count);
        Assert.Equal("report.pdf", ranked[0].Title);
        Assert.Equal("note-1", ranked[1].QuickCaptureItemId);
    }

    [Fact]
    public void MergeAndRank_DeprioritizesCacheAndPartialFiles()
    {
        var results = new[]
        {
            new SearchResultItem
            {
                Kind = SearchResultKind.File,
                Title = "report.pdf",
                DetailPath = @"C:\Users\test\Documents\report.pdf",
                RelevanceScore = 80
            },
            new SearchResultItem
            {
                Kind = SearchResultKind.File,
                Title = "report.crdownload",
                DetailPath = @"C:\Users\test\Downloads\report.crdownload",
                RelevanceScore = 100
            },
            new SearchResultItem
            {
                Kind = SearchResultKind.File,
                Title = "report.json",
                DetailPath = @"C:\Users\test\AppData\Local\Temp\Cache\report.json",
                RelevanceScore = 100
            }
        };

        var ranked = SearchResultRanker.MergeAndRank(results, "rep", 20);

        Assert.Equal("report.pdf", ranked[0].Title);
        Assert.All(ranked.Skip(1), item => Assert.True(item.RelevanceScore < ranked[0].RelevanceScore));
    }

    [Fact]
    public void MergeAndRank_IndexedShortcutBeatsExactEverythingStemsAndKeepsOneLaunchTarget()
    {
        const string path = @"C:\ProgramData\Start Menu\Tailscale.lnk";
        SearchResultItem[] files = new[] { "tail.exe", "tail.cmd", "tail.m", "tail.cs" }
            .Select(name => EverythingFile(name, "tail")).ToArray();
        var indexed = new SearchResultItem
        {
            Kind = SearchResultKind.File, Title = "Tailscale.lnk", DetailPath = path,
            IsIndexedAppNameMatch = true, RelevanceScore = 88
        };
        SearchResultItem[] results =
        [
            .. files,
            EverythingFile("Tailscale.lnk", "tail", path.ToUpperInvariant()),
            EverythingFile("Tailscale Uninstall.lnk", "tail"),
            indexed
        ];
        var ranked = SearchResultRanker.MergeAndRank(results, "tail", 20, id => id.EndsWith(".exe") ? 32 : 0);
        Assert.Same(indexed, ranked[0]);
        Assert.Equal(results.Length - 1, ranked.Count);
        Assert.All(files, file => Assert.Contains(file, ranked));
    }

    [Theory]
    [InlineData("lnk")]
    [InlineData("LNK")]
    [InlineData("url")]
    public void MergeAndRank_ExternalShortcutsPinByNameMatchButNeverByParentFolder(string extension)
    {
        var ranked = SearchResultRanker.MergeAndRank(
        [
            EverythingFile("tail.exe", "tail"),
            EverythingFile($"A tail tool.{extension}", "tail"),
            EverythingFile($"Tailscale.{extension}", "tail"),
            EverythingFile($"Other.{extension}", "tail", $@"C:\tail\Other.{extension}"),
            EverythingFile($"tail.{extension}", "tail")
        ], "tail", 20);

        Assert.Equal(new[] { $"tail.{extension}", $"Tailscale.{extension}", $"A tail tool.{extension}",
            "tail.exe", $"Other.{extension}" }, ranked.Select(item => item.Title));
    }

    [Theory]
    [InlineData("goo chr", "Google Chrome.lnk")]
    [InlineData("jsq", "计算器.lnk")]
    public void MergeAndRank_MultiWordAndPinyinShortcutsBeatFiles(string query, string shortcut)
    {
        var ranked = SearchResultRanker.MergeAndRank(
            [EverythingFile(query + ".exe", query), EverythingFile(shortcut, query)], query, 20);
        Assert.Equal(shortcut, ranked[0].Title);
    }

    [Fact]
    public void MergeAndRank_PreservesExplicitActionsAndDoesNotPinUninstallers()
    {
        var action = new SearchResultItem
        {
            Kind = SearchResultKind.Action, ActionId = "copy-calc:42", Title = "42", RelevanceScore = 12000
        };
        var ranked = SearchResultRanker.MergeAndRank(
        [
            EverythingFile("42.m", "42"),
            EverythingFile("42 Uninstall.lnk", "42"),
            EverythingFile("卸载42.lnk", "42"),
            EverythingFile("42.lnk", "42"),
            action
        ], "42", 20);
        Assert.Same(action, ranked[0]);
        Assert.Equal("42.lnk", ranked[1].Title);
        Assert.Equal("42.m", ranked[2].Title);
    }

    private static SearchResultItem EverythingFile(string name, string query, string? path = null) =>
        new()
        {
            Kind = SearchResultKind.File,
            Title = name,
            DetailPath = path ?? $@"C:\Tools\{name}",
            RelevanceScore = EverythingSearchService.ComputeRelevance(name, query)
        };

    [Fact]
    public void History_StoresOnlyOneRecentResultPerIdentity()
    {
        string root = Path.Combine(Path.GetTempPath(), "DeskBox.Tests", Guid.NewGuid().ToString("N"));
        string storePath = Path.Combine(root, "search-history.json");

        try
        {
            var history = new SearchHistoryService(storePath);
            string path = Path.Combine(root, "sample.txt");
            history.RecordResult(new SearchResultItem
            {
                Kind = SearchResultKind.File,
                Title = "sample.txt",
                DetailPath = path,
                RelevanceScore = 80
            });
            history.RecordResult(new SearchResultItem
            {
                Kind = SearchResultKind.File,
                Title = "sample renamed display.txt",
                DetailPath = path,
                RelevanceScore = 90
            });

            var reloaded = new SearchHistoryService(storePath);
            var recent = Assert.Single(reloaded.RecentResults);
            Assert.Equal("sample renamed display.txt", recent.Title);

            reloaded.ClearAllHistory();
            Assert.Empty(reloaded.RecentResults);
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [Fact]
    public void History_RemovesOneRecentQueryWithoutClearingOtherActivity()
    {
        string root = Path.Combine(Path.GetTempPath(), "DeskBox.Tests", Guid.NewGuid().ToString("N"));
        string storePath = Path.Combine(root, "search-history.json");

        try
        {
            var history = new SearchHistoryService(storePath);
            history.RecordQuery("weather");
            history.RecordQuery("DeskBox");
            history.ToggleFavorite("weather");
            history.RecordResult(new SearchResultItem
            {
                Kind = SearchResultKind.File,
                Title = "sample.txt",
                DetailPath = Path.Combine(root, "sample.txt"),
                RelevanceScore = 80
            });

            Assert.True(history.RemoveRecentQuery("deskbox"));
            Assert.False(history.RemoveRecentQuery("missing"));

            var reloaded = new SearchHistoryService(storePath);
            Assert.Equal(new[] { "weather" }, reloaded.RecentQueries);
            Assert.Equal(new[] { "weather" }, reloaded.FavoriteQueries);
            Assert.Single(reloaded.RecentResults);
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }
}
