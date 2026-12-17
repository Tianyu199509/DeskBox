using DeskBox.Models;
using DeskBox.Services;

namespace DeskBox.Tests;

public sealed class WeatherPlacesTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "DeskBox.Tests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    [Theory]
    [InlineData("武漢", "en-US", "Wuhan")]
    [InlineData("武汉市", "zh-TW", "武漢")]
    [InlineData("湖北武汉", "en-US", "Wuhan")]
    [InlineData("武汉，湖北", "zh-CN", "武汉")]
    [InlineData("ｗǔ ｈàｎ", "en-US", "Wuhan")]
    [InlineData("武汉市江夏区", "zh-CN", "江夏区")]
    [InlineData("江夏区", "en-US", "Jiangxia District")]
    [InlineData("東京", "ja-JP", "東京")]
    [InlineData("とうきょう", "zh-CN", "东京")]
    [InlineData("서울", "ko-KR", "서울")]
    [InlineData("München", "zh-CN", "慕尼黑")]
    [InlineData("Munich", "de-DE", "München")]
    [InlineData("ঢাকা", "bn-BD", "ঢাকা")]
    [InlineData("नई दिल्ली", "hi-IN", "नई दिल्ली")]
    [InlineData("القاهرة", "ar-SA", "القاهرة")]
    [InlineData("ニューヨーク", "en-US", "New York")]
    public void InputLanguageIsIndependentOfDisplayLanguage(string query, string language, string expected)
    {
        var places = CitySearchService.LocalSuggestions(query, language);
        Assert.NotEmpty(places);
        Assert.Equal(expected, places[0].Name);
        Assert.True(places[0].ExactMatch);
        Assert.NotEmpty(places[0].Timezone);
    }

    [Theory]
    [InlineData("朝阳区", "北京", "长春")]
    [InlineData("南山区", "深圳", "鹤岗")]
    public void AmbiguityRequiresExplicitSelection(string query, string first, string second)
    {
        var rows = CitySearchService.LocalSuggestions(query, "zh-CN");
        Assert.Null(CitySearchService.UniqueExact(rows));
        foreach (string parent in new[] { first, second })
        {
            var qualified = CitySearchService.LocalSuggestions(parent + "市" + query, "zh-CN");
            var chosen = CitySearchService.UniqueExact(qualified);
            Assert.NotNull(chosen);
            Assert.Contains(parent, chosen.RegionDisplay);
            Assert.Contains(rows, r => r.GeoId == chosen.GeoId);
        }
    }

    [Fact]
    public void ForeignAliasBeatsUnrelatedVillageAndProviderDuplicateIsMerged()
    {
        var local = CitySearchService.LocalSuggestions("München", "zh-CN");
        var merged = CitySearchService.Merge("München", "zh-CN", local,
        [
            new() { Name = "慕尼黑", Id = 2867714, FeatureCode = "PPLA", Latitude = 48.13, Longitude = 11.57 },
            new() { Name = "München", Id = 9999, FeatureCode = "PPL", Latitude = 51.2, Longitude = 13.4 }
        ]);
        Assert.Equal(2867714, merged[0].GeoId);
        Assert.Single(merged, item => item.GeoId == 2867714);
        Assert.Null(CitySearchService.UniqueExact(merged));
        Assert.Null(CitySearchService.UniqueExact(CitySearchService.LocalSuggestions("wuh", "en-US")));
    }

    [Fact]
    public async Task LegacyMigrationSelectionAndRoundTripAreIndependent()
    {
        var settings = new SettingsService(_root);
        var prefs = settings.Settings.Weather;
        prefs.WeatherAutoLocation = false;
        prefs.WeatherCityName = "武汉, 湖北";
        prefs.WeatherLatitude = 30.6;
        prefs.WeatherLongitude = 114.3;
        Assert.True(WeatherPlaceBook.Normalize(prefs));
        Assert.False(WeatherPlaceBook.Normalize(prefs));
        var book = new WeatherPlaceBook(settings);
        var legacy = Assert.Single(book.Items);
        Assert.Same(legacy, book.Save(CitySearchService.LocalSuggestions("Wuhan", "en-US")[0]));
        Assert.Equal("Wuhan", book.DefaultName("en-US"));
        var widget = new WidgetConfig();
        Assert.Equal(legacy.Id, book.CurrentId(widget));
        var saved = book.Save(CitySearchService.LocalSuggestions("東京", "ja-JP")[0])!;
        Assert.Same(saved, book.Save(CitySearchService.LocalSuggestions("Tokyo", "en-US")[0]));
        book.Rename(saved.Id, "出差");
        book.Move(saved.Id, -1);
        widget.Metadata = new() { [WeatherPlaceBook.SelectionKey] = saved.Id };
        Assert.Equal(saved.Id, book.CurrentId(widget));
        Assert.Equal(legacy.Id, book.DefaultId);
        Assert.Equal(30.6, prefs.WeatherLatitude);
        await settings.SaveAsync();
        var restored = new SettingsService(_root);
        await restored.LoadAsync();
        book = new WeatherPlaceBook(restored);
        Assert.Equal(2, book.Items.Count);
        Assert.Equal(saved.Id, book.Items[0].Id);
        Assert.Equal("出差", WeatherPlaceBook.Name(book.Items[0], "zh-CN"));
        Assert.Equal("东京", WeatherPlaceBook.Name(book.Items[0], "zh-CN", false));
        Assert.Equal("東京", WeatherPlaceBook.Name(book.Items[0], "ja-JP", false));
        book.Remove(saved.Id);
        Assert.Equal(legacy.Id, book.CurrentId(widget));
        book.Remove(legacy.Id);
        Assert.Equal("auto", book.CurrentId(widget));
        Assert.Empty(book.Items);
        Assert.False(WeatherPlaceBook.Normalize(restored.Settings.Weather));
        await restored.FlushPendingSaveAsync();
    }

    [Fact]
    public async Task SavedAliasesAreLocalAndLimitNeverChangesDefault()
    {
        var settings = new SettingsService(_root);
        var book = new WeatherPlaceBook(settings);
        for (int n = 0; n < WeatherPlaceBook.Limit; n++)
            Assert.NotNull(book.Save(new() { Name = "Port", GeoId = n + 1, Latitude = n, Longitude = 50 }));
        book.Rename(book.Items[0].Id, "家");
        using var search = new CitySearchService();
        var results = await search.SuggestAsync("家", "en-US", book, _ => Assert.Fail("Preview"),
            CancellationToken.None);
        Assert.Equal(1, Assert.Single(results.Items).GeoId);
        Assert.Null(book.Save(new() { Name = "Port", GeoId = 100, Latitude = 12 }, true));
        Assert.Equal("auto", book.DefaultId);
        var existing = book.Save(results.Items[0], true);
        Assert.Equal(book.Items[0], existing);
        Assert.Equal(existing!.Id, book.DefaultId);
        Assert.Equal(WeatherPlaceBook.Limit, book.Items.Count);
        await settings.FlushPendingSaveAsync();
    }
}
