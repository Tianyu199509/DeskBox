using DeskBox.Models;
using Xunit;

namespace DeskBox.Tests;

/// <summary>
/// Regression coverage for locale-catalog loading: one unreadable or syntactically broken
/// <c>locales/&lt;culture&gt;.json</c> file must be skipped instead of collapsing the whole catalog to
/// <see cref="CustomWidgetLocaleCatalog.Empty"/> (which hid every other translation and made Studio treat
/// the widget as unlocalized).
/// </summary>
public sealed class CustomWidgetLocaleCatalogResilienceRegressionTests
{
    private const string ZhCnJson = "{\n  \"meta.name\": \"\u65F6\u949F\",\n  \"a\": \"\u7532\"\n}\n";
    private const string EnUsJson = "{\n  \"meta.name\": \"Clock\",\n  \"a\": \"A\"\n}\n";
    private const string DeDeJson = "{\n  \"meta.name\": \"Uhr\",\n  \"a\": \"Ah\"\n}\n";
    private const string TruncatedJson = "{\n  \"meta.name\": \"\u6642\u8A08\",\n  \"a\": ";

    [Fact]
    public void LoadFromDirectory_SkipsCorruptLocaleFile_AndKeepsHealthyLocalesAndMeta()
    {
        WithLocaleDirectory(static localesDir =>
        {
            File.WriteAllText(Path.Combine(localesDir, "zh-CN.json"), ZhCnJson);
            File.WriteAllText(Path.Combine(localesDir, "en-US.json"), EnUsJson);
            File.WriteAllText(Path.Combine(localesDir, "ja-JP.json"), TruncatedJson);
            File.WriteAllText(
                Path.Combine(localesDir, CustomWidgetLocaleCatalog.MetaFileName),
                "{\"schemaVersion\":1,\"baseLocale\":\"zh-CN\",\"hashes\":{\"a\":\"00\"}}");

            CustomWidgetLocaleCatalog catalog = CustomWidgetLocaleCatalog.LoadFromDirectory(localesDir);

            Assert.True(catalog.HasAnyLocale);
            Assert.Equal(2, catalog.Count);
            Assert.Contains("zh-CN", catalog.Locales.Keys);
            Assert.Contains("en-US", catalog.Locales.Keys);
            Assert.DoesNotContain("ja-JP", catalog.Locales.Keys);
            Assert.Equal("\u65F6\u949F", catalog.Locales["zh-CN"]["meta.name"]);
            Assert.Equal("Clock", catalog.Locales["en-US"]["meta.name"]);
            CustomWidgetLocaleMeta meta = Assert.IsType<CustomWidgetLocaleMeta>(catalog.Meta);
            Assert.Equal("zh-CN", meta.BaseLocale);
            Assert.True(meta.Hashes.ContainsKey("a"));
        });
    }

    [Fact]
    public void LoadFromDirectory_SkipsLocaleFileWhoseRootIsNotAnObject()
    {
        WithLocaleDirectory(static localesDir =>
        {
            File.WriteAllText(Path.Combine(localesDir, "zh-CN.json"), ZhCnJson);
            // de-DE.json enumerates before zh-CN.json on NTFS; the old loader aborted on it and lost everything.
            File.WriteAllText(Path.Combine(localesDir, "de-DE.json"), "[]\n");
            File.WriteAllText(Path.Combine(localesDir, "en-US.json"), EnUsJson);

            CustomWidgetLocaleCatalog catalog = CustomWidgetLocaleCatalog.LoadFromDirectory(localesDir);

            Assert.True(catalog.HasAnyLocale);
            Assert.Equal(2, catalog.Count);
            Assert.Contains("zh-CN", catalog.Locales.Keys);
            Assert.Contains("en-US", catalog.Locales.Keys);
            Assert.DoesNotContain("de-DE", catalog.Locales.Keys);
        });
    }

    [Fact]
    public void LoadFromDirectory_StillLoadsEveryHealthyFile_Unchanged()
    {
        WithLocaleDirectory(static localesDir =>
        {
            File.WriteAllText(Path.Combine(localesDir, "zh-CN.json"), ZhCnJson);
            File.WriteAllText(Path.Combine(localesDir, "en-US.json"), EnUsJson);
            File.WriteAllText(Path.Combine(localesDir, "de-DE.json"), DeDeJson);

            CustomWidgetLocaleCatalog catalog = CustomWidgetLocaleCatalog.LoadFromDirectory(localesDir);

            Assert.Equal(3, catalog.Count);
            Assert.Equal("Uhr", catalog.Locales["de-DE"]["meta.name"]);
            Assert.Null(catalog.Meta);
        });
    }

    [Fact]
    public void LoadLazyForRuntimeCulture_CorruptActiveCultureFile_FallsBackToRemainingCandidates()
    {
        WithLocaleDirectory(static localesDir =>
        {
            File.WriteAllText(Path.Combine(localesDir, "zh-CN.json"), ZhCnJson);
            File.WriteAllText(Path.Combine(localesDir, "en-US.json"), EnUsJson);
            File.WriteAllText(Path.Combine(localesDir, "ja-JP.json"), TruncatedJson);

            CustomWidgetLocaleCatalog catalog = CustomWidgetLocaleCatalog.LoadLazyForRuntimeCulture(localesDir, "ja-JP");

            Assert.True(catalog.HasAnyLocale);
            Assert.Contains("en-US", catalog.Locales.Keys);
            Assert.Contains("zh-CN", catalog.Locales.Keys);
            Assert.DoesNotContain("ja-JP", catalog.Locales.Keys);
        });
    }

    [Fact]
    public void LoadLazyForRuntimeCulture_CorruptLanguagePrefixMatchFile_IsSkipped()
    {
        WithLocaleDirectory(static localesDir =>
        {
            File.WriteAllText(Path.Combine(localesDir, "en-US.json"), EnUsJson);
            // fr-CA has no exact file; the loader probes the "fr-" prefix and hits a broken file.
            File.WriteAllText(Path.Combine(localesDir, "fr-FR.json"), TruncatedJson);

            CustomWidgetLocaleCatalog catalog = CustomWidgetLocaleCatalog.LoadLazyForRuntimeCulture(localesDir, "fr-CA");

            Assert.True(catalog.HasAnyLocale);
            Assert.Single(catalog.Locales);
            Assert.Contains("en-US", catalog.Locales.Keys);
        });
    }

    [Fact]
    public void LazyCatalogWithSkippedFile_StillResolvesNameThroughManifestFallbackChain()
    {
        WithLocaleDirectory(static localesDir =>
        {
            File.WriteAllText(Path.Combine(localesDir, "zh-CN.json"), ZhCnJson);
            File.WriteAllText(Path.Combine(localesDir, "en-US.json"), EnUsJson);
            File.WriteAllText(Path.Combine(localesDir, "ja-JP.json"), TruncatedJson);

            CustomWidgetLocaleCatalog catalog = CustomWidgetLocaleCatalog.LoadLazyForRuntimeCulture(localesDir, "ja-JP");
            CustomWidgetParseResult parsed = CustomWidgetManifestParser.Parse(
                "{\"schemaVersion\":1,\"id\":\"custom.lazy-corrupt\",\"name\":\"Fallback Clock\"}");
            Assert.NotNull(parsed.Manifest);

            CustomWidgetManifest localized = parsed.Manifest!.WithLocales(catalog);

            // ja-JP is missing entirely: the English name wins, and never the raw manifest name.
            Assert.Equal("Clock", localized.ResolveLocalizedName("ja-JP"));
            Assert.Equal("\u65F6\u949F", localized.ResolveLocalizedName("zh-CN"));
        });
    }

    private static void WithLocaleDirectory(Action<string> body)
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"deskbox-cw3-locales-{Guid.NewGuid():N}");
        string localesDir = Path.Combine(tempDir, "locales");
        Directory.CreateDirectory(localesDir);
        try
        {
            body(localesDir);
        }
        finally
        {
            try
            {
                Directory.Delete(tempDir, recursive: true);
            }
            catch
            {
            }
        }
    }
}
