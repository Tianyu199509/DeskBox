using System.Net;
using System.Text;
using DeskBox.Models;
using DeskBox.Services;

namespace DeskBox.Tests;

/// <summary>
/// Bug review PR-2 (update / distribution / channel coexistence): a feed or
/// API response that carries an explicit JSON <c>null</c> for a collection
/// field must degrade to "empty", never to a NullReferenceException or
/// ArgumentNullException escaping the update check, the release-notes
/// window, or the notes loader.
/// </summary>
public sealed class AppUpdateManifestMalformedFeedTests : IDisposable
{
    private const string ManifestUrl = "https://deskbox.fun/update/pr-2-malformed-feed.json";
    private const string ReleaseNotesUrl =
        "https://github.com/Tianyu199509/DeskBox/releases/tag/v1.7.0";

    private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), "DeskBox.Tests", Guid.NewGuid().ToString("N"));

    [Fact]
    public void ManifestCollections_AssignedNull_StayEmpty()
    {
        var manifest = new AppUpdateManifest
        {
            Version = "1.7.0",
            BlockedVersions = null!,
            Summary = null!,
            ReleaseNotes = null!
        };

        Assert.NotNull(manifest.BlockedVersions);
        Assert.Empty(manifest.BlockedVersions);
        Assert.NotNull(manifest.Summary);
        Assert.Empty(manifest.Summary);
        Assert.NotNull(manifest.ReleaseNotes);
        Assert.Empty(manifest.ReleaseNotes);
        Assert.False(manifest.IsVersionBlocked("1.7.0"));
        Assert.False(manifest.HasReleaseNotes);
    }

    [Theory]
    [InlineData("blockedVersions")]
    [InlineData("summary")]
    [InlineData("releaseNotes")]
    public async Task CheckForUpdatesAsync_TreatsExplicitNullCollectionAsEmpty(string nullField)
    {
        // Before the fix a null blockedVersions made IsVersionBlocked throw
        // NullReferenceException out of the check (the catch filter there
        // only knows HTTP / JSON / IO exceptions), so the background loop
        // logged "crashed" every retry and the About page showed a failed
        // check for as long as the feed carried the null.
        string arch = AppUpdateService.CurrentInstallerArchitectureSuffix;
        string blockedJson = nullField == "blockedVersions" ? "null" : "[]";
        string summaryJson = nullField == "summary" ? "null" : "{}";
        string releaseNotesJson = nullField == "releaseNotes" ? "null" : "{}";
        string sha256 = new string('a', 64);
        string json = $$"""
            {
              "schemaVersion": 1,
              "version": "1.7.0",
              "downloadUrl": "https://deskbox.fun/DeskBox_Setup_1.7.0_{{arch}}.exe",
              "sha256": "{{sha256}}",
              "blockedVersions": {{blockedJson}},
              "summary": {{summaryJson}},
              "releaseNotes": {{releaseNotesJson}}
            }
            """;
        using var httpClient = new HttpClient(new StubHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        }));
        var service = new AppUpdateService(httpClient, ManifestUrl, _tempRoot);

        AppUpdateCheckResult result = await service.CheckForUpdatesAsync("1.6.9");

        Assert.Equal(AppUpdateCheckStatus.UpdateAvailable, result.Status);
        Assert.NotNull(result.Manifest);
        Assert.Equal("1.7.0", result.Manifest!.Version);
        Assert.Empty(result.Manifest.BlockedVersions);
        Assert.Empty(result.Manifest.Summary);
        Assert.Empty(result.Manifest.ReleaseNotes);
    }

    [Fact]
    public async Task ContentManifestWithNullCollections_ResolvesAndLoadsNotesWithoutThrowing()
    {
        // releaseNotes: null used to make HasReleaseNotes throw inside the
        // content-manifest fetch; blockedVersions: null / summary: null made
        // NormalizeManifestForReleaseNotes throw (NRE / ArgumentNullException)
        // from the release-notes window constructor, which swallows the
        // failure and simply never opens the window.
        const string manifestJson =
            $$"""{"schemaVersion":1,"channel":"stable","version":"1.0.0","pushPaused":true,"publicVersion":"1.7.0","releaseNotesUrl":"{{ReleaseNotesUrl}}","summary":null,"releaseNotes":null,"blockedVersions":null}""";
        const string releaseJson = """{"tag_name":"v1.7.0","body":"## Notes for 1.7.0"}""";
        using var httpClient = new HttpClient(new StubHttpMessageHandler(request =>
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    request.RequestUri!.Host.Contains("api.github.com", StringComparison.OrdinalIgnoreCase)
                        ? releaseJson
                        : manifestJson,
                    Encoding.UTF8,
                    "application/json")
            }));

        AppUpdateManifest? fetched = await AppUpdateService.FetchContentManifestAsync(
            ManifestUrl,
            httpClient,
            CancellationToken.None);

        Assert.NotNull(fetched);
        Assert.Empty(fetched!.BlockedVersions);
        Assert.Empty(fetched.Summary);
        Assert.Empty(fetched.ReleaseNotes);
        Assert.True(fetched.HasReleaseNotesOrUrl);

        AppUpdateManifest normalized = AppUpdateService.NormalizeManifestForReleaseNotes(fetched!, "1.7.0");

        Assert.Equal("1.7.0", normalized.Version);
        Assert.NotNull(normalized.Summary);
        Assert.Empty(normalized.BlockedVersions);

        var notesService = new ReleaseNotesService(Path.Combine(_tempRoot, "release-notes"), httpClient);
        ReleaseNotesLoadResult notes = await notesService.LoadAsync(fetched!);

        Assert.True(notes.HasContent);
        Assert.Equal("## Notes for 1.7.0", notes.Content);
    }

    [Theory]
    [InlineData("""{"tag_name":"v1.2.4","html_url":"https://github.com/Tianyu199509/DeskBox/releases/tag/v1.2.4","assets":null}""")]
    [InlineData("""{"tag_name":"v1.2.4","html_url":"https://github.com/Tianyu199509/DeskBox/releases/tag/v1.2.4","assets":[{"name":null,"browser_download_url":"https://github.com/Tianyu199509/DeskBox/releases/download/v1.2.4/DeskBox_Setup_1.2.4_x64.exe","size":10}]}""")]
    public async Task CheckForUpdatesAsync_WhenGitHubReleaseLacksUsableAssets_ReportsFailureInsteadOfThrowing(string releaseJson)
    {
        // The GitHub fallback runs when the manifest is unreachable. A
        // release object without a usable assets array must fall back to the
        // manifest's own Failed result, not surface a NullReferenceException.
        using var httpClient = new HttpClient(new StubHttpMessageHandler(request =>
            request.RequestUri!.Host.Contains("api.github.com", StringComparison.OrdinalIgnoreCase)
                ? new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(releaseJson, Encoding.UTF8, "application/json")
                }
                : new HttpResponseMessage(HttpStatusCode.NotFound)));
        var service = new AppUpdateService(
            httpClient,
            ManifestUrl,
            _tempRoot,
            AppUpdateService.DefaultGitHubLatestReleaseApiUrl);

        AppUpdateCheckResult? result = null;
        Exception? thrown = await Record.ExceptionAsync(async () =>
            result = await service.CheckForUpdatesAsync("1.2.3"));

        Assert.Null(thrown);
        Assert.NotNull(result);
        Assert.Equal(AppUpdateCheckStatus.Failed, result!.Status);
    }

    [Fact]
    public void InstallerAssetName_NullOrEmpty_IsRejectedWithoutThrowing()
    {
        Assert.False(AppUpdateService.IsInstallerAssetName(null!, "x64"));
        Assert.False(AppUpdateService.IsInstallerAssetName(string.Empty, "x64"));
        Assert.True(AppUpdateService.IsInstallerAssetName("DeskBox_Setup_1.2.4_x64.exe", "x64"));
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
        {
            Directory.Delete(_tempRoot, recursive: true);
        }
    }

    private sealed class StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> handler)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) => Task.FromResult(handler(request));
    }
}
