using System.Net;
using System.Security.Cryptography;
using System.Runtime.InteropServices;
using System.Text;
using DeskBox.Models;
using DeskBox.Platform;
using DeskBox.Services;
using DeskBox.ViewModels;

namespace DeskBox.Tests;

public sealed class AppUpdateServiceTests : IDisposable
{
    private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), "DeskBox.Tests", Guid.NewGuid().ToString("N"));

    private static AuthenticodeVerificationResult TrustedSyntheticSignatureVerifier(string _) =>
        new(
            IsTrustedOfficialRelease: true,
            HasAnyValidAuthenticodeSignature: true,
            WinTrustStatus: 0,
            SignerCommonName: AuthenticodeTrustVerifier.ExpectedSignerCommonName,
            RootThumbprint: "D3DD483E2BBF4C05E8AF10F5FA7626CFD3DC3092",
            FailureReason: string.Empty);

    [Fact]
    public void InstallerAssetSelection_UsesTheCurrentProcessArchitecture()
    {
        Assert.Equal("x64", AppUpdateService.GetInstallerArchitectureSuffix(Architecture.X64));
        Assert.Equal("arm64", AppUpdateService.GetInstallerArchitectureSuffix(Architecture.Arm64));
        Assert.True(AppUpdateService.IsInstallerAssetName("DeskBox_Setup_1.2.4_x64.exe", "x64"));
        Assert.False(AppUpdateService.IsInstallerAssetName("DeskBox_Setup_1.2.4_arm64.exe", "x64"));
        Assert.True(AppUpdateService.IsInstallerAssetName("DeskBox_Setup_1.2.4_arm64.exe", "arm64"));
        Assert.True(AppUpdateService.IsInstallerAssetName("DeskBox_Setup_1.4.8_x64.exe", "x64"));
        Assert.True(AppUpdateService.IsInstallerAssetName("DeskBox_Setup_1.4.8_arm64.exe", "arm64"));
        Assert.False(AppUpdateService.IsInstallerAssetName("DeskBox_Setup_1.4.3_x64_Full.exe", "x64"));
        Assert.False(AppUpdateService.IsInstallerAssetName("DeskBox_Setup_1.4.3_arm64_Full.exe", "arm64"));
        Assert.True(AppUpdateService.IsInstallerDownloadCompatibleWithArchitecture(
            "https://deskbox.fun/DeskBox_Setup_1.2.4_arm64.exe",
            "arm64"));
        Assert.False(AppUpdateService.IsInstallerDownloadCompatibleWithArchitecture(
            "https://deskbox.fun/DeskBox_Setup_1.2.4_x64.exe",
            "arm64"));
        Assert.True(AppUpdateService.IsInstallerDownloadCompatibleWithArchitecture(
            "https://example.com/download/latest",
            "arm64"));
        Assert.Equal(
            $"DeskBox_Setup_1.2.4_{AppUpdateService.CurrentInstallerArchitectureSuffix}.exe",
            AppUpdateService.GetInstallerFileName(new Uri("https://example.com/download/latest"), "1.2.4"));
    }

    [Fact]
    public void ManifestInstallerSelection_UsesIndependentArm64Metadata()
    {
        var manifest = new AppUpdateManifest
        {
            Version = "1.3.8",
            DownloadUrl = "https://deskbox.fun/DeskBox_Setup_1.3.8_x64.exe",
            Sha256 = new string('A', 64),
            Size = 101,
            Arm64DownloadUrl = "https://deskbox.fun/DeskBox_Setup_1.3.8_arm64.exe",
            Arm64Sha256 = new string('B', 64),
            Arm64Size = 202
        };

        Assert.True(AppUpdateService.TrySelectInstallerForArchitecture(manifest, "arm64"));
        Assert.EndsWith("_arm64.exe", manifest.DownloadUrl, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(new string('B', 64), manifest.Sha256);
        Assert.Equal(202, manifest.Size);
    }

    [Fact]
    public void ManifestInstallerSelection_LeavesPrimaryMetadataForX64()
    {
        var manifest = new AppUpdateManifest
        {
            Version = "1.3.8",
            DownloadUrl = "https://deskbox.fun/DeskBox_Setup_1.3.8_x64.exe",
            Sha256 = new string('A', 64),
            Size = 101,
            Arm64DownloadUrl = "https://deskbox.fun/DeskBox_Setup_1.3.8_arm64.exe",
            Arm64Sha256 = new string('B', 64),
            Arm64Size = 202
        };

        Assert.True(AppUpdateService.TrySelectInstallerForArchitecture(manifest, "x64"));
        Assert.EndsWith("_x64.exe", manifest.DownloadUrl, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(new string('A', 64), manifest.Sha256);
        Assert.Equal(101, manifest.Size);
    }

    [Fact]
    public void LocalizedSummary_PrefersEnglishWhenLocaleIsMissing()
    {
        var manifest = new AppUpdateManifest
        {
            Summary =
            {
                ["zh-CN"] = "中文摘要",
                ["zh-TW"] = "繁體摘要",
                ["en-US"] = "English summary"
            }
        };

        Assert.Equal("English summary", manifest.GetLocalizedSummary("de-DE"));
        Assert.Equal("中文摘要", manifest.GetLocalizedSummary("zh-CN"));
        Assert.Equal("繁體摘要", manifest.GetLocalizedSummary("zh-TW"));
        Assert.Equal("繁體摘要", manifest.GetLocalizedSummary("zh-MO"));
    }

    [Theory]
    [InlineData("https://pan.quark.cn/s/version-specific", "https://mirror.example.com/deskbox")]
    [InlineData("javascript:alert('unsafe')", "http://mirror.example.com/deskbox")]
    [InlineData("", "")]
    public void ManualUpdateDownloadUrl_AlwaysOpensOfficialDownloadPage(string manualUrl, string mirrorUrl)
    {
        var manifest = new AppUpdateManifest
        {
            ManualDownloadUrl = manualUrl,
            MirrorUrl = mirrorUrl
        };

        Assert.Equal(
            "https://deskbox.fun/download/",
            SettingsViewModel.GetManualUpdateDownloadUrl(manifest));
        Assert.Equal("https://deskbox.fun/download/", SettingsViewModel.GetManualUpdateDownloadUrl(null));
    }

    [Theory]
    [InlineData("1.2.1", "1.2.2", true)]
    [InlineData("1.2.1", "v1.2.2", true)]
    [InlineData("1.2.1", "1.2.2-beta.1", true)]
    [InlineData("1.2.1", "1.2.1", false)]
    [InlineData("1.6.3", "1.6.3.0", false)]
    [InlineData("1.6.3.1", "1.6.3", false)]
    [InlineData("1.6.3", "1.6.3.1", true)]
    [InlineData("1.2.1", "1.2.0", false)]
    [InlineData("1.2.1", "not-a-version", false)]
    public void IsRemoteVersionNewer_ComparesSemanticVersionPrefix(string currentVersion, string remoteVersion, bool expected)
    {
        Assert.Equal(expected, AppUpdateService.IsRemoteVersionNewer(currentVersion, remoteVersion));
    }

    [Fact]
    public async Task CheckForUpdatesAsync_ReadsManifestAndDetectsUpdate()
    {
        using var httpClient = CreateHttpClient(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                """
                {
                  "ScHeMaVeRsIoN": "1",
                  "version": "1.2.2",
                  "downloadUrl": "https://github.com/Tianyu199509/DeskBox/releases/download/v1.2.2/DeskBox_Setup_1.2.2_x64.exe",
                  "manualDownloadUrl": "https://pan.quark.cn/s/version-specific",
                  "sha256": "abc",
                  "SiZe": "1234",
                  "summary": {
                    "zh-CN": "修复多屏定位"
                  },
                  "futureManifestField": { "ignored": true }
                }
                """,
                Encoding.UTF8,
                "application/json")
        });

        var service = new AppUpdateService(httpClient, "https://deskbox.fun/update/stable.json", _tempRoot);

        var result = await service.CheckForUpdatesAsync("1.2.1");

        Assert.Equal(AppUpdateCheckStatus.UpdateAvailable, result.Status);
        Assert.NotNull(result.Manifest);
        Assert.Equal(1, result.Manifest.SchemaVersion);
        Assert.Equal("1.2.2", result.Manifest.Version);
        Assert.Equal(1234, result.Manifest.Size);
        Assert.Equal("https://pan.quark.cn/s/version-specific", result.Manifest.ManualDownloadUrl);
        Assert.Same(result, service.LastCheckResult);
    }

    [Fact]
    public async Task CheckForUpdatesAsync_FallsBackToGitHubReleaseWhenManifestUnavailable()
    {
        using var httpClient = CreateHttpClient(request =>
        {
            string url = request.RequestUri!.ToString();
            if (url.Contains("stable.json", StringComparison.OrdinalIgnoreCase))
            {
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """
                    {
                      "tag_name": "v1.2.4",
                      "html_url": "https://github.com/Tianyu199509/DeskBox/releases/tag/v1.2.4",
                      "body": "## Highlights\n- Improved update flow",
                      "assets": [
                        {
                          "name": "DeskBox_Setup_1.2.4_x64.exe",
                          "browser_download_url": "https://github.com/Tianyu199509/DeskBox/releases/download/v1.2.4/DeskBox_Setup_1.2.4_x64.exe",
                          "size": 23423211,
                          "digest": "sha256:8ecb3092ae5bd6883f8a75bbea03d9800251e0c23fdbe1bf4d91fd3a62565561"
                        }
                      ]
                    }
                    """,
                    Encoding.UTF8,
                    "application/json")
            };
        });

        var service = new AppUpdateService(
            httpClient,
            "https://deskbox.fun/update/stable.json",
            _tempRoot,
            AppUpdateService.DefaultGitHubLatestReleaseApiUrl);

        var result = await service.CheckForUpdatesAsync("1.2.3");

        Assert.Equal(AppUpdateCheckStatus.UpdateAvailable, result.Status);
        Assert.NotNull(result.Manifest);
        Assert.Equal("1.2.4", result.Manifest.Version);
        Assert.Equal("https://github.com/Tianyu199509/DeskBox/releases/download/v1.2.4/DeskBox_Setup_1.2.4_x64.exe", result.Manifest.DownloadUrl);
        Assert.Equal("8ECB3092AE5BD6883F8A75BBEA03D9800251E0C23FDBE1BF4D91FD3A62565561", result.Manifest.Sha256);
        Assert.Equal(23423211, result.Manifest.Size);
        Assert.Equal("https://github.com/Tianyu199509/DeskBox/releases/tag/v1.2.4", result.Manifest.ReleaseNotesUrl);
        Assert.Equal("## Highlights\n- Improved update flow", result.Manifest.GetReleaseNotesForLocale("en-US"));
    }

    [Fact]
    public async Task CheckForUpdatesAsync_FallsBackToGitHubShaAssetWhenDigestMissing()
    {
        using var httpClient = CreateHttpClient(request =>
        {
            string url = request.RequestUri!.ToString();
            if (url.Contains("stable.json", StringComparison.OrdinalIgnoreCase))
            {
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }

            if (url.EndsWith(".sha256", StringComparison.OrdinalIgnoreCase))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        "8ECB3092AE5BD6883F8A75BBEA03D9800251E0C23FDBE1BF4D91FD3A62565561  DeskBox_Setup_1.2.4_x64.exe",
                        Encoding.UTF8,
                        "text/plain")
                };
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """
                    {
                      "tag_name": "v1.2.4",
                      "html_url": "https://github.com/Tianyu199509/DeskBox/releases/tag/v1.2.4",
                      "assets": [
                        {
                          "name": "DeskBox_Setup_1.2.4_x64.exe",
                          "browser_download_url": "https://github.com/Tianyu199509/DeskBox/releases/download/v1.2.4/DeskBox_Setup_1.2.4_x64.exe",
                          "size": 23423211
                        },
                        {
                          "name": "DeskBox_Setup_1.2.4_x64.exe.sha256",
                          "browser_download_url": "https://github.com/Tianyu199509/DeskBox/releases/download/v1.2.4/DeskBox_Setup_1.2.4_x64.exe.sha256",
                          "size": 95
                        }
                      ]
                    }
                    """,
                    Encoding.UTF8,
                    "application/json")
            };
        });

        var service = new AppUpdateService(
            httpClient,
            "https://deskbox.fun/update/stable.json",
            _tempRoot,
            AppUpdateService.DefaultGitHubLatestReleaseApiUrl);

        var result = await service.CheckForUpdatesAsync("1.2.3");

        Assert.Equal(AppUpdateCheckStatus.UpdateAvailable, result.Status);
        Assert.NotNull(result.Manifest);
        Assert.Equal("8ECB3092AE5BD6883F8A75BBEA03D9800251E0C23FDBE1BF4D91FD3A62565561", result.Manifest.Sha256);
    }

    [Fact]
    public async Task DownloadUpdateAsync_RejectsInstallerWithoutHash()
    {
        using var httpClient = CreateHttpClient(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent([1, 2, 3])
        });
        var service = new AppUpdateService(httpClient, updateRootPath: _tempRoot);

        var result = await service.DownloadUpdateAsync(new AppUpdateManifest
        {
            Version = "1.2.2",
            DownloadUrl = "https://deskbox.fun/DeskBox_Setup_1.2.2_x64.exe"
        });

        Assert.False(result.Success);
        Assert.Equal(AppUpdateDownloadFailureKind.HashMissing, result.FailureKind);
    }

    [Fact]
    public async Task DownloadUpdateAsync_VerifiesSha256AndWritesInstaller()
    {
        byte[] payload = Encoding.UTF8.GetBytes("deskbox-installer");
        string sha256 = Convert.ToHexString(SHA256.HashData(payload));
        using var httpClient = CreateHttpClient(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(payload)
        });
        var service = new AppUpdateService(
            httpClient,
            manifestUrl: null,
            updateRootPath: _tempRoot,
            githubLatestReleaseApiUrl: null,
            installerSignatureVerifier: TrustedSyntheticSignatureVerifier);

        var result = await service.DownloadUpdateAsync(new AppUpdateManifest
        {
            Version = "1.2.2",
            DownloadUrl = $"https://deskbox.fun/DeskBox_Setup_1.2.2_{AppUpdateService.CurrentInstallerArchitectureSuffix}.exe",
            Sha256 = sha256,
            Size = payload.Length
        });

        Assert.True(result.Success, $"{result.FailureKind}: {result.ErrorMessage}");
        Assert.True(File.Exists(result.FilePath));
        Assert.Equal(payload, await File.ReadAllBytesAsync(result.FilePath!));
    }

    [Fact]
    public async Task DownloadUpdateAsync_RejectsInstallerForAnotherArchitecture()
    {
        byte[] payload = Encoding.UTF8.GetBytes("deskbox-installer");
        string sha256 = Convert.ToHexString(SHA256.HashData(payload));
        string otherArchitecture = AppUpdateService.CurrentInstallerArchitectureSuffix == "arm64"
            ? "x64"
            : "arm64";
        using var httpClient = CreateHttpClient(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(payload)
        });
        var service = new AppUpdateService(httpClient, updateRootPath: _tempRoot);

        var result = await service.DownloadUpdateAsync(new AppUpdateManifest
        {
            Version = "1.2.2",
            DownloadUrl = $"https://deskbox.fun/DeskBox_Setup_1.2.2_{otherArchitecture}.exe",
            Sha256 = sha256,
            Size = payload.Length
        });

        Assert.False(result.Success);
        Assert.Equal(AppUpdateDownloadFailureKind.InvalidManifest, result.FailureKind);
    }

    [Fact]
    public async Task DownloadUpdateAsync_ReportsCallerCancellationSeparately()
    {
        using var httpClient = CreateHttpClient(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent([1, 2, 3])
        });
        var service = new AppUpdateService(httpClient, updateRootPath: _tempRoot);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        var result = await service.DownloadUpdateAsync(new AppUpdateManifest
        {
            Version = "1.2.2",
            DownloadUrl = $"https://deskbox.fun/DeskBox_Setup_1.2.2_{AppUpdateService.CurrentInstallerArchitectureSuffix}.exe",
            Sha256 = "00"
        }, cancellationToken: cancellation.Token);

        Assert.False(result.Success);
        Assert.Equal(AppUpdateDownloadFailureKind.Cancelled, result.FailureKind);
    }

    [Fact]
    public async Task PrepareDetachedUpdaterHelper_CopiesUpdaterOutsideAppDirectory()
    {
        string appDirectory = Path.Combine(_tempRoot, "app");
        string updateRoot = Path.Combine(_tempRoot, "updates");
        Directory.CreateDirectory(appDirectory);

        string sourceExe = Path.Combine(appDirectory, "DeskBox.Updater.exe");
        string sourceRuntimeConfig = Path.Combine(appDirectory, "DeskBox.Updater.runtimeconfig.json");
        string nativeModule = Path.Combine(appDirectory, "deskbox_native.dll");
        await File.WriteAllTextAsync(sourceExe, "exe");
        await File.WriteAllTextAsync(sourceRuntimeConfig, "{}");
        await File.WriteAllTextAsync(nativeModule, "native");

        string detachedExe = AppUpdateService.PrepareDetachedUpdaterHelper(appDirectory, updateRoot);

        Assert.True(File.Exists(detachedExe));
        Assert.NotEqual(sourceExe, detachedExe);
        Assert.StartsWith(Path.Combine(updateRoot, "helper"), detachedExe, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("exe", await File.ReadAllTextAsync(detachedExe));
        Assert.True(File.Exists(Path.Combine(Path.GetDirectoryName(detachedExe)!, "DeskBox.Updater.runtimeconfig.json")));
        Assert.False(File.Exists(Path.Combine(Path.GetDirectoryName(detachedExe)!, "deskbox_native.dll")));
    }

    [Fact]
    public void TryGetInstallDirectory_ReturnsCurrentDeskBoxExecutableDirectory()
    {
        string installDirectory = Directory.CreateDirectory(Path.Combine(_tempRoot, "D-drive", "DeskBox")).FullName;
        string appPath = Path.Combine(installDirectory, "DeskBox.exe");
        File.WriteAllText(appPath, "exe");

        bool resolved = AppUpdateService.TryGetInstallDirectory(appPath, out string actualDirectory);

        Assert.True(resolved);
        Assert.Equal(installDirectory, actualDirectory, ignoreCase: true);
        Assert.False(AppUpdateService.TryGetInstallDirectory(
            Path.Combine(installDirectory, "OtherApp.exe"),
            out _));
    }

    [Fact]
    public async Task ContentManifestFetch_AcceptsNotesOnlyManifest_AndRejectsInstallerOnlyManifest()
    {
        // The Store channel's synthesized manifest carries a
        // ms-windowsstore:// download target; the display path must accept a
        // manifest that has notes but no installer link at all.
        string notesOnlyJson =
            """{"schemaVersion":1,"channel":"stable","version":"1.5.9","releaseNotesUrl":"https://github.com/Tianyu199509/DeskBox/releases/tag/v1.5.9"}""";
        string installerOnlyJson =
            """{"schemaVersion":1,"channel":"stable","version":"1.5.9","downloadUrl":"https://deskbox.fun/DeskBox_Setup.exe","sha256":"aa"}""";

        var notesClient = CreateHttpClient(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(notesOnlyJson, Encoding.UTF8, "application/json")
        });
        AppUpdateManifest? accepted = await AppUpdateService.FetchContentManifestAsync(
            "https://deskbox.fun/update/stable.json", notesClient, CancellationToken.None);
        Assert.NotNull(accepted);
        Assert.Equal("1.5.9", accepted!.Version);
        Assert.True(AppUpdateManifest.IsSafeReleaseNotesUrl(accepted.ReleaseNotesUrl));

        var installerClient = CreateHttpClient(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(installerOnlyJson, Encoding.UTF8, "application/json")
        });
        AppUpdateManifest? rejected = await AppUpdateService.FetchContentManifestAsync(
            "https://deskbox.fun/update/stable.json", installerClient, CancellationToken.None);
        Assert.Null(rejected);
    }

    [Fact]
    public void ReleaseNotesOnlyManifest_PointsAtGitHubTagForExactVersion()
    {
        var direct = new AppDistributionService(AppDistributionChannel.Direct, false, null);
        AppUpdateManifest manifest = AppUpdateService.CreateReleaseNotesOnlyManifest("1.5.9", direct);

        Assert.Equal("1.5.9", manifest.Version);
        Assert.Equal(
            "https://github.com/Tianyu199509/DeskBox/releases/tag/v1.5.9",
            manifest.ReleaseNotesUrl);
        Assert.True(AppUpdateManifest.IsSafeReleaseNotesUrl(manifest.ReleaseNotesUrl));
        Assert.True(manifest.HasReleaseNotesOrUrl);
        Assert.False(AppUpdateService.IsManifestUsable(manifest));
    }

    [Theory]
    [InlineData(AppDistributionChannel.Direct, "Other.Package_1.0.0.0_x64__example", false)]
    [InlineData(AppDistributionChannel.Direct, "D1FC332A.DeskBoxWidgets_1.0.0.0_x64__example", true)]
    [InlineData(AppDistributionChannel.MicrosoftStore, null, true)]
    public void ReleaseNotesFallbackRespectsDeskBoxDeliveryChannel(
        AppDistributionChannel channel, string? packageName, bool store)
    {
        var distribution = new AppDistributionService(channel, packageName is not null, packageName);
        var manifest = AppUpdateService.CreateReleaseNotesOnlyManifest("1.6.3", distribution);
        Assert.Equal(store ? "store" : "direct", manifest.Channel);
        Assert.Equal(store ? "" : "https://github.com/Tianyu199509/DeskBox/releases/tag/v1.6.3", manifest.ReleaseNotesUrl);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
        {
            Directory.Delete(_tempRoot, recursive: true);
        }
    }

    private static HttpClient CreateHttpClient(Func<HttpRequestMessage, HttpResponseMessage> handler)
    {
        return new HttpClient(new StubHttpMessageHandler(handler));
    }

    private sealed class StubHttpMessageHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _handler;

        public StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> handler)
        {
            _handler = handler;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            return Task.FromResult(_handler(request));
        }
    }

    [Theory]
    [InlineData("https://deskbox.fun/update/DeskBox_Setup.exe", true)]
    [InlineData("https://cdn.deskbox.fun/DeskBox_Setup.exe", true)]
    [InlineData("https://github.com/Tianyu199509/DeskBox/releases/download/v1.5.2/DeskBox_Setup.exe", true)]
    [InlineData("http://deskbox.fun/update/DeskBox_Setup.exe", false)]
    [InlineData("https://evil.example.com/DeskBox_Setup.exe", false)]
    [InlineData("https://deskbox.fun.evil.example.com/DeskBox_Setup.exe", false)]
    [InlineData("https://github.evil.example.com/DeskBox_Setup.exe", false)]
    [InlineData("https://github.com/attacker/evil/releases/download/v1.0.0/DeskBox_Setup.exe", false)]
    [InlineData("https://github.com/Tianyu199509/DeskBox/blob/main/DeskBox_Setup.exe", false)]
    [InlineData("https://objects.githubusercontent.com/some-asset-path", false)]
    public void IsManifestUsable_PinsTheInstallerOriginToTrustedHttpsHosts(
        string downloadUrl,
        bool expected)
    {
        var manifest = new AppUpdateManifest
        {
            Version = "1.5.2.0",
            DownloadUrl = downloadUrl
        };

        Assert.Equal(expected, AppUpdateService.IsManifestUsable(manifest));
    }

    [Fact]
    public void IsManifestUsable_RejectsAnUntrustedArm64DownloadUrl()
    {
        var manifest = new AppUpdateManifest
        {
            Version = "1.5.2.0",
            DownloadUrl = "https://deskbox.fun/update/DeskBox_Setup_x64.exe",
            Arm64DownloadUrl = "http://evil.example.com/DeskBox_Setup_arm64.exe"
        };

        Assert.False(AppUpdateService.IsManifestUsable(manifest));
    }

    public static TheoryData<string, string> AppCultureToInstallerLanguageCases => new()
    {
        { LocalizationService.LanguageChinese, "chinesesimplified" },
        { LocalizationService.LanguageChineseTraditional, "chinesetraditional" },
        { LocalizationService.LanguageEnglish, "english" },
        { LocalizationService.LanguageJapanese, "japanese" },
        { LocalizationService.LanguageGerman, "german" },
        { LocalizationService.LanguagePortuguese, "brazilianportuguese" },
        { LocalizationService.LanguageHindi, "hindi" },
        { LocalizationService.LanguageSpanish, "spanish" },
        { LocalizationService.LanguageFrench, "french" },
        { LocalizationService.LanguageArabic, "arabic" },
        { LocalizationService.LanguageBengali, "bengali" },
        { LocalizationService.LanguageRussian, "russian" },
        { LocalizationService.LanguageKorean, "korean" },
        { LocalizationService.LanguageTurkish, "turkish" },
    };

    [Theory]
    [MemberData(nameof(AppCultureToInstallerLanguageCases))]
    public void InstallerLanguageMapping_CoversEveryAppLanguage(
        string appCultureName,
        string installerLanguage)
    {
        // Reverse of InstallLanguageCode in installer/DeskBox.iss (identical
        // [Languages] in DeskBox.arm64.iss) — extend both sides together.
        Assert.Equal(installerLanguage, AppUpdateService.MapAppCultureToInstallerLanguage(appCultureName));
    }

    [Fact]
    public void InstallerLanguageMapping_RejectsValuesOutsideTheAppLanguageDomain()
    {
        Assert.Null(AppUpdateService.MapAppCultureToInstallerLanguage(null));
        Assert.Null(AppUpdateService.MapAppCultureToInstallerLanguage(string.Empty));
        Assert.Null(AppUpdateService.MapAppCultureToInstallerLanguage(LocalizationService.LanguageSystem));
        Assert.Null(AppUpdateService.MapAppCultureToInstallerLanguage("zh-HK"));
        Assert.Null(AppUpdateService.MapAppCultureToInstallerLanguage("fr-CA"));
    }

    [Fact]
    public void InstallerLanguageMapping_AgreesWithTheUpdaterWhitelist()
    {
        // The app-side mapping and the updater-side whitelist are two halves
        // of one contract; every mapped name must survive the whitelist so
        // the /LANG pin can never be silently dropped for a shipped language.
        foreach (object?[] row in AppCultureToInstallerLanguageCases)
        {
            string installerLanguage = (string)row[1]!;
            Assert.Equal(
                installerLanguage,
                DeskBox.Updater.Program.ResolveInstallerLanguage(installerLanguage));
        }
    }

    [Fact]
    public void ManifestNotificationPolicy_HonorsSilentNormalAndLightMandatory()
    {
        var silentByFlag = new AppUpdateManifest { Version = "1.6.0", Notify = false, NotifyMode = "normal" };
        Assert.True(silentByFlag.ShouldSuppressToastNotification("1.5.2"));
        Assert.False(silentByFlag.IsMandatoryForVersion("1.5.2"));

        var silentByMode = new AppUpdateManifest { Version = "1.6.0", Notify = true, NotifyMode = "silent" };
        Assert.True(silentByMode.ShouldSuppressToastNotification("1.5.2"));

        var mandatoryByMode = new AppUpdateManifest { Version = "1.6.0", Notify = false, NotifyMode = "mandatory" };
        Assert.True(mandatoryByMode.IsMandatoryForVersion("1.5.2"));
        Assert.False(mandatoryByMode.ShouldSuppressToastNotification("1.5.2"));

        var minSupported = new AppUpdateManifest
        {
            Version = "1.6.0",
            Notify = false,
            NotifyMode = "silent",
            MinimumSupportedVersion = "1.5.2"
        };
        Assert.True(minSupported.IsMandatoryForVersion("1.5.1"));
        Assert.False(minSupported.ShouldSuppressToastNotification("1.5.1"));
        Assert.False(minSupported.IsMandatoryForVersion("1.5.2"));
        Assert.True(minSupported.ShouldSuppressToastNotification("1.5.2"));
    }

    [Fact]
    public async Task CheckForUpdatesAsync_TreatsPushPausedSentinelAsUpToDateWithoutGitHubFallback()
    {
        int githubCalls = 0;
        string arch = AppUpdateService.CurrentInstallerArchitectureSuffix;
        using var httpClient = CreateHttpClient(request =>
        {
            string url = request.RequestUri!.ToString();
            if (url.Contains("api.github.com", StringComparison.OrdinalIgnoreCase))
            {
                githubCalls++;
                return new HttpResponseMessage(HttpStatusCode.InternalServerError);
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    $$"""
                    {
                      "schemaVersion": 1,
                      "channel": "stable",
                      "version": "1.0.0",
                      "publicVersion": "1.5.2",
                      "pushPaused": true,
                      "serverControlled": true,
                      "downloadUrl": "https://deskbox.fun/update/DeskBox_Setup_1.5.2_{{arch}}.exe",
                      "sha256": "8ECB3092AE5BD6883F8A75BBEA03D9800251E0C23FDBE1BF4D91FD3A62565561",
                      "size": 1024
                    }
                    """,
                    Encoding.UTF8,
                    "application/json")
            };
        });

        var service = new AppUpdateService(
            httpClient,
            "https://example.test/update/stable.json",
            _tempRoot,
            "https://api.github.com/repos/Tianyu199509/DeskBox/releases/latest");

        var result = await service.CheckForUpdatesAsync("1.5.2");
        Assert.Equal(AppUpdateCheckStatus.UpToDate, result.Status);
        Assert.Equal(0, githubCalls);
    }

    [Fact]
    public async Task CheckForUpdatesAsync_BlockedVersionRetiresDownloadedInstallerAndBlocksGitHubFallback()
    {
        byte[] installerBytes = Encoding.UTF8.GetBytes("bad-build-160");
        string sha256 = Convert.ToHexString(SHA256.HashData(installerBytes));
        string arch = AppUpdateService.CurrentInstallerArchitectureSuffix;
        bool manifestReachable = true;

        Func<HttpRequestMessage, HttpResponseMessage> responder = request =>
        {
            string url = request.RequestUri!.ToString();
            if (url.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(installerBytes)
                };
            }

            if (url.Contains("stable.json", StringComparison.OrdinalIgnoreCase))
            {
                if (!manifestReachable)
                {
                    return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
                }

                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        $$"""
                        {
                          "schemaVersion": 1,
                          "channel": "stable",
                          "version": "1.5.2",
                          "blockedVersions": ["1.6.0"],
                          "downloadUrl": "https://deskbox.fun/update/DeskBox_Setup_1.5.2_{{arch}}.exe",
                          "sha256": "{{sha256}}",
                          "size": {{installerBytes.Length}}
                        }
                        """,
                        Encoding.UTF8,
                        "application/json")
                };
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    $$"""
                    {
                      "tag_name": "v1.6.0",
                      "html_url": "https://github.com/Tianyu199509/DeskBox/releases/tag/v1.6.0",
                      "assets": [
                        {
                          "name": "DeskBox_Setup_1.6.0_{{arch}}.exe",
                          "browser_download_url": "https://github.com/Tianyu199509/DeskBox/releases/download/v1.6.0/DeskBox_Setup_1.6.0_{{arch}}.exe",
                          "size": {{installerBytes.Length}},
                          "digest": "sha256:{{sha256}}"
                        }
                      ]
                    }
                    """,
                    Encoding.UTF8,
                    "application/json")
            };
        };

        using var httpClient = CreateHttpClient(responder);
        var service = new AppUpdateService(
            httpClient,
            "https://example.test/update/stable.json",
            _tempRoot,
            "https://api.github.com/repos/Tianyu199509/DeskBox/releases/latest",
            TrustedSyntheticSignatureVerifier);

        // Pre-download 1.6.0 before it gets withdrawn by the admin.
        var preDownload = await service.DownloadUpdateAsync(new AppUpdateManifest
        {
            Version = "1.6.0",
            DownloadUrl = $"https://deskbox.fun/update/DeskBox_Setup_1.6.0_{arch}.exe",
            Sha256 = sha256,
            Size = installerBytes.Length
        });
        Assert.True(preDownload.Success);
        Assert.NotNull(service.LastDownloadedInstallerPath);
        Assert.True(File.Exists(service.LastDownloadedInstallerPath));

        // Admin withdraws 1.6.0 and rolls stable.json back to 1.5.2 -> downloaded 1.6.0 installer is retired.
        var rollbackCheck = await service.CheckForUpdatesAsync("1.5.2");
        Assert.Equal(AppUpdateCheckStatus.UpToDate, rollbackCheck.Status);
        Assert.Null(service.LastDownloadedInstallerPath);
        Assert.False(File.Exists(preDownload.FilePath));

        // Even across a fresh service instance when stable.json goes offline, GitHub /releases/latest (still 1.6.0) is rejected.
        manifestReachable = false;
        using var restartedHttpClient = CreateHttpClient(responder);
        var restartedService = new AppUpdateService(
            restartedHttpClient,
            "https://example.test/update/stable.json",
            _tempRoot,
            "https://api.github.com/repos/Tianyu199509/DeskBox/releases/latest");
        var offlineManifestCheck = await restartedService.CheckForUpdatesAsync("1.5.1");
        Assert.Equal(AppUpdateCheckStatus.Failed, offlineManifestCheck.Status);
    }

    [Fact]
    public void NormalizeManifestForReleaseNotes_ReplacesPausedSentinelAndFiltersBlockedVersions()
    {
        var pausedManifest = new AppUpdateManifest
        {
            Version = "1.0.0",
            PublicVersion = "1.5.2",
            PushPaused = true,
            BlockedVersions = ["1.6.0"],
            ReleaseNotes = new Dictionary<string, string> { ["zh-CN"] = "## 1.5.2 更新说明" }
        };

        AppUpdateManifest normalized = AppUpdateService.NormalizeManifestForReleaseNotes(pausedManifest, "1.5.2");
        Assert.Equal("1.5.2", normalized.Version);
        Assert.Equal("## 1.5.2 更新说明", normalized.GetLocalizedReleaseNotes("zh-CN"));
        Assert.True(AppUpdateService.IsVersionBlockedForReleaseNotes("1.0.0", normalized));
        Assert.True(AppUpdateService.IsVersionBlockedForReleaseNotes("1.6.0", normalized));
        Assert.False(AppUpdateService.IsVersionBlockedForReleaseNotes("1.5.2", normalized));
    }

    [Fact]
    public void PruneStaleInstallerDirectories_PreservesNewerPendingUpdateAndLog_AndReclaimsInstalledAndOlderVersions()
    {
        string olderDir = Directory.CreateDirectory(Path.Combine(_tempRoot, "1.5.8")).FullName;
        string installedDir = Directory.CreateDirectory(Path.Combine(_tempRoot, "1.6.0")).FullName;
        string pendingDir = Directory.CreateDirectory(Path.Combine(_tempRoot, "1.6.1")).FullName;
        string blockedDir = Directory.CreateDirectory(Path.Combine(_tempRoot, "1.6.2")).FullName;
        string helperDir = Directory.CreateDirectory(Path.Combine(_tempRoot, "helper")).FullName;
        string notesDir = Directory.CreateDirectory(Path.Combine(_tempRoot, "release-notes")).FullName;

        string olderLog = Path.Combine(_tempRoot, "installer-1.5.8.log");
        string currentLog = Path.Combine(_tempRoot, "installer-1.6.0.log");
        string failedPendingLog = Path.Combine(_tempRoot, "installer-1.6.1.log");
        File.WriteAllText(olderLog, "old");
        File.WriteAllText(currentLog, "current");
        File.WriteAllText(failedPendingLog, "failed-upgrade");
        File.WriteAllText(Path.Combine(_tempRoot, "blocked-versions.txt"), "1.6.2");

        var service = new AppUpdateService(updateRootPath: _tempRoot);
        service.PruneStaleInstallerDirectories("1.6.0");

        Assert.False(Directory.Exists(olderDir));
        Assert.False(Directory.Exists(installedDir));
        Assert.False(Directory.Exists(blockedDir));
        Assert.True(Directory.Exists(pendingDir));
        Assert.True(Directory.Exists(helperDir));
        Assert.True(Directory.Exists(notesDir));

        Assert.False(File.Exists(olderLog));
        Assert.True(File.Exists(currentLog));
        Assert.True(File.Exists(failedPendingLog));
    }

    [Fact]
    public async Task DownloadUpdateAsync_ReusesExistingVerifiedInstallerWithoutNetworkRequest()
    {
        int downloadRequests = 0;
        byte[] installerBytes = Encoding.UTF8.GetBytes("already-downloaded-installer");
        string sha256 = Convert.ToHexString(SHA256.HashData(installerBytes));
        string arch = AppUpdateService.CurrentInstallerArchitectureSuffix;

        string versionDir = Directory.CreateDirectory(Path.Combine(_tempRoot, "1.6.1")).FullName;
        string fileName = $"DeskBox_Setup_1.6.1_{arch}.exe";
        string existingPath = Path.Combine(versionDir, fileName);
        await File.WriteAllBytesAsync(existingPath, installerBytes);

        using var httpClient = CreateHttpClient(_ =>
        {
            downloadRequests++;
            return new HttpResponseMessage(HttpStatusCode.InternalServerError);
        });

        var service = new AppUpdateService(
            httpClient,
            manifestUrl: null,
            updateRootPath: _tempRoot,
            githubLatestReleaseApiUrl: null,
            installerSignatureVerifier: TrustedSyntheticSignatureVerifier);
        var manifest = new AppUpdateManifest
        {
            SchemaVersion = 1,
            Version = "1.6.1",
            DownloadUrl = $"https://deskbox.fun/update/{fileName}",
            Sha256 = sha256,
            Size = installerBytes.Length
        };

        var result = await service.DownloadUpdateAsync(manifest);

        Assert.True(result.Success);
        Assert.Equal(existingPath, result.FilePath);
        Assert.Equal(existingPath, service.LastDownloadedInstallerPath);
        Assert.Equal(0, downloadRequests);
    }

    [Fact]
    public async Task CheckForUpdatesAsync_TreatsPushPausedManifestWithoutInstallerUrlAsUpToDateWithoutGitHubFallback()
    {
        int githubCalls = 0;
        using var httpClient = CreateHttpClient(request =>
        {
            string url = request.RequestUri!.ToString();
            if (url.Contains("api.github.com", StringComparison.OrdinalIgnoreCase))
            {
                githubCalls++;
                return new HttpResponseMessage(HttpStatusCode.OK);
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """
                    {
                      "schemaVersion": 1,
                      "channel": "stable",
                      "version": "1.6.1",
                      "publicVersion": "1.6.0",
                      "pushPaused": true
                    }
                    """,
                    Encoding.UTF8,
                    "application/json")
            };
        });

        var service = new AppUpdateService(
            httpClient,
            "https://example.test/update/stable.json",
            _tempRoot,
            "https://api.github.com/repos/Tianyu199509/DeskBox/releases/latest");

        var result = await service.CheckForUpdatesAsync("1.6.0");

        Assert.Equal(AppUpdateCheckStatus.UpToDate, result.Status);
        Assert.Equal(0, githubCalls);
    }

    [Fact]
    public void StoreVersionFormatting_TrimsZeroRevisionAndKeepsNonZeroRevision()
    {
        Assert.Equal("1.6.0", StoreAppUpdateService.FormatStorePackageVersion(1, 6, 0, 0));
        Assert.Equal("1.6.0.2", StoreAppUpdateService.FormatStorePackageVersion(1, 6, 0, 2));
    }

    [Fact]
    public async Task DownloadUpdateAsync_DeliversAllProgressCallbacksBeforeDownloadCompleted()
    {
        byte[] payload = new byte[256 * 1024];
        for (int i = 0; i < payload.Length; i++)
        {
            payload[i] = (byte)(i & 0xFF);
        }

        string sha256 = Convert.ToHexString(SHA256.HashData(payload));
        string arch = AppUpdateService.CurrentInstallerArchitectureSuffix;

        using var httpClient = CreateHttpClient(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StreamContent(new ChunkedAsyncStream(payload, chunkSize: 32 * 1024))
            {
                Headers = { ContentLength = payload.Length }
            }
        });

        var service = new AppUpdateService(
            httpClient,
            manifestUrl: null,
            updateRootPath: _tempRoot,
            githubLatestReleaseApiUrl: null,
            installerSignatureVerifier: TrustedSyntheticSignatureVerifier);
        for (int iteration = 0; iteration < 8; iteration++)
        {
            var events = new List<string>();
            var gate = new object();
            bool sawProgressDuringDownload = false;

            void OnProgress(AppUpdateDownloadProgress p)
            {
                bool inProgress = service.IsDownloadInProgress;
                lock (gate)
                {
                    events.Add("progress");
                    if (inProgress)
                    {
                        sawProgressDuringDownload = true;
                    }
                }
            }

            void OnCompleted(AppUpdateDownloadResult r)
            {
                bool inProgress = service.IsDownloadInProgress;
                lock (gate)
                {
                    events.Add(inProgress ? "completed-while-in-progress" : "completed");
                }
            }

            service.DownloadProgressChanged += OnProgress;
            service.DownloadCompleted += OnCompleted;
            try
            {
                var manifest = new AppUpdateManifest
                {
                    Version = $"1.6.{iteration}",
                    DownloadUrl = $"https://deskbox.fun/update/DeskBox_Setup_1.6.{iteration}_{arch}.exe",
                    Sha256 = sha256,
                    Size = payload.Length
                };

                AppUpdateDownloadResult result = await Task.Run(() => service.DownloadUpdateAsync(manifest));
                Assert.True(result.Success);
            }
            finally
            {
                service.DownloadProgressChanged -= OnProgress;
                service.DownloadCompleted -= OnCompleted;
            }

            Assert.True(sawProgressDuringDownload);
            Assert.True(events.Count >= 2);
            Assert.Equal("completed", events[^1]);
            Assert.All(events.Take(events.Count - 1), entry => Assert.Equal("progress", entry));
        }
    }

    [Fact]
    public void ServiceDownloadEventOrderGate_DropsProgressCapturedBeforeCompletion_AndAcceptsNextDownload()
    {
        var gate = new SettingsViewModel.ServiceDownloadEventOrderGate();

        long downloadOneGeneration = gate.CaptureProgressGeneration();
        Assert.True(gate.IsCurrent(downloadOneGeneration));

        gate.MarkCompleted();

        Assert.False(gate.IsCurrent(downloadOneGeneration));

        long downloadTwoGeneration = gate.CaptureProgressGeneration();
        Assert.True(gate.IsCurrent(downloadTwoGeneration));
    }

    [Fact]
    public void StartInstallerHelper_MissingInstaller_ReturnsFailureWithoutThrowing()
    {
        var service = new AppUpdateService(updateRootPath: _tempRoot);
        string missingPath = Path.Combine(_tempRoot, "1.6.0", "DeskBox_Setup_1.6.0_x64.exe");

        AppUpdateInstallResult result = service.StartInstallerHelper(missingPath);

        Assert.False(result.Success);
        Assert.False(string.IsNullOrWhiteSpace(result.ErrorMessage));
    }

    [Fact]
    public async Task LastDownloadedInstallerPath_ClearsWhenDeletedAndAllowsRetryRecovery()
    {
        byte[] payload = "stub-installer-payload"u8.ToArray();
        string sha256 = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(payload)).ToLowerInvariant();
        string arch = AppUpdateService.CurrentInstallerArchitectureSuffix;
        string installerDir = Path.Combine(_tempRoot, "1.6.3");
        string installerPath = Path.Combine(installerDir, $"DeskBox_Setup_1.6.3_{arch}.exe");

        using var httpClient = CreateHttpClient(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(payload)
            {
                Headers = { ContentLength = payload.Length }
            }
        });
        var service = new AppUpdateService(
            httpClient,
            manifestUrl: null,
            updateRootPath: _tempRoot,
            githubLatestReleaseApiUrl: null,
            installerSignatureVerifier: TrustedSyntheticSignatureVerifier);
        var manifest = new DeskBox.Models.AppUpdateManifest
        {
            Version = "1.6.3",
            DownloadUrl = $"https://deskbox.fun/update/DeskBox_Setup_1.6.3_{arch}.exe",
            Sha256 = sha256,
            Size = payload.Length
        };

        AppUpdateDownloadResult downloadResult = await service.DownloadUpdateAsync(manifest);
        Assert.True(downloadResult.Success);
        Assert.False(service.IsDownloadInProgress);
        Assert.Equal(installerPath, service.LastDownloadedInstallerPath);

        // Simulate Defender/user deleting the downloaded installer before install runs.
        File.Delete(installerPath);

        Assert.Null(service.LastDownloadedInstallerPath);
    }

    [Fact]
    public async Task DownloadUpdateAsync_DefaultVerifierRejectsUnsignedInstallerAndCleansTempFile()
    {
        byte[] unsignedPayload = "MZ-unsigned-installer-bytes"u8.ToArray();
        string sha256 = Convert.ToHexString(SHA256.HashData(unsignedPayload));
        string arch = AppUpdateService.CurrentInstallerArchitectureSuffix;
        using var httpClient = CreateHttpClient(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(unsignedPayload)
        });
        var service = new AppUpdateService(httpClient, updateRootPath: _tempRoot);

        AppUpdateDownloadResult result = await service.DownloadUpdateAsync(new AppUpdateManifest
        {
            Version = "1.6.3",
            DownloadUrl = $"https://deskbox.fun/update/DeskBox_Setup_1.6.3_{arch}.exe",
            Sha256 = sha256,
            Size = unsignedPayload.Length
        });

        Assert.False(result.Success);
        Assert.Equal(AppUpdateDownloadFailureKind.SignatureInvalid, result.FailureKind);
        Assert.Null(service.LastDownloadedInstallerPath);
        string versionDir = Path.Combine(_tempRoot, "1.6.3");
        Assert.Empty(Directory.EnumerateFiles(versionDir));
    }

    [Fact]
    public async Task DownloadUpdateAsync_DiscardsUnsignedCachedInstallerAndRedownloadsSignedPayload()
    {
        int networkDownloads = 0;
        byte[] payload = "signed-rehydrated-installer"u8.ToArray();
        string sha256 = Convert.ToHexString(SHA256.HashData(payload));
        string arch = AppUpdateService.CurrentInstallerArchitectureSuffix;
        string fileName = $"DeskBox_Setup_1.6.3_{arch}.exe";
        string versionDir = Directory.CreateDirectory(Path.Combine(_tempRoot, "1.6.3")).FullName;
        string targetPath = Path.Combine(versionDir, fileName);
        await File.WriteAllBytesAsync(targetPath, payload);

        using var httpClient = CreateHttpClient(_ =>
        {
            networkDownloads++;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(payload)
            };
        });

        // First call checks cached targetPath (untrusted), second call checks freshly downloaded tempPath (trusted).
        int verifyCalls = 0;
        var service = new AppUpdateService(
            httpClient,
            manifestUrl: null,
            updateRootPath: _tempRoot,
            githubLatestReleaseApiUrl: null,
            installerSignatureVerifier: _ => ++verifyCalls == 1
                ? new AuthenticodeVerificationResult(false, false, AuthenticodeTrustVerifier.TrustENoSignature, null, null, "Unsigned cache")
                : TrustedSyntheticSignatureVerifier(targetPath));

        AppUpdateDownloadResult result = await service.DownloadUpdateAsync(new AppUpdateManifest
        {
            SchemaVersion = 1,
            Version = "1.6.3",
            DownloadUrl = $"https://deskbox.fun/update/{fileName}",
            Sha256 = sha256,
            Size = payload.Length
        });

        Assert.True(result.Success);
        Assert.Equal(1, networkDownloads);
        Assert.Equal(2, verifyCalls);
    }

    [Fact]
    public async Task RecheckRetainsOnlyTheSameVerifiedPayloadEvenWhenVersionDoesNotChange()
    {
        byte[] bytes = "initial payload"u8.ToArray();
        string hash = Convert.ToHexString(SHA256.HashData(bytes));
        string url = $"https://deskbox.fun/update/DeskBox_Setup_1.6.4_{AppUpdateService.CurrentInstallerArchitectureSuffix}.exe";
        using var http = CreateHttpClient(request => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = request.RequestUri!.AbsolutePath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                ? new ByteArrayContent(bytes)
                : new StringContent($$"""
                    {"schemaVersion":1, "version":"1.6.4", "downloadUrl":"{{url}}", "sha256":"{{hash}}"}
                    """, Encoding.UTF8, "application/json")
        });
        var service = new AppUpdateService(http, null, _tempRoot, null, TrustedSyntheticSignatureVerifier);
        var offer = await service.CheckForUpdatesAsync("1.6.3");
        Assert.True(offer.IsUpdateAvailable);
        var download = await service.DownloadUpdateAsync(offer.Manifest!);
        Assert.True(download.Success);
        await service.CheckForUpdatesAsync("1.6.3");
        Assert.Equal(download.FilePath, service.LastDownloadedInstallerPath);
        hash = Convert.ToHexString(SHA256.HashData("replacement"u8));
        await service.CheckForUpdatesAsync("1.6.3");
        Assert.Null(service.LastDownloadedInstallerPath);
        Assert.False(File.Exists(download.FilePath));
    }

    [Fact]
    public async Task StaleUpdateCannotLaunchAndDoesNotPreventDownloadingAgain()
    {
        var bytes = "stale update"u8.ToArray();
        using var http = CreateHttpClient(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(bytes)
        });
        var service = new AppUpdateService(http, null, _tempRoot, null, TrustedSyntheticSignatureVerifier);
        var offer = new AppUpdateManifest
        {
            SchemaVersion = 1, Version = "1.0.0",
            DownloadUrl = $"https://deskbox.fun/update/DeskBox_Setup_1.0.0_{AppUpdateService.CurrentInstallerArchitectureSuffix}.exe",
            Sha256 = Convert.ToHexString(SHA256.HashData(bytes)),
            Size = bytes.Length
        };
        var downloaded = await service.DownloadUpdateAsync(offer);
        Assert.True(downloaded.Success);
        var launch = service.StartInstallerHelper(downloaded.FilePath!);
        Assert.False(launch.Success);
        Assert.Contains("no longer available", launch.ErrorMessage);
        Assert.Null(service.LastDownloadedInstallerPath);
        Assert.True((await service.DownloadUpdateAsync(offer)).Success);
    }

    [Fact]
    public async Task StartInstallerHelper_RefusesUnverifiedSha256OrInvalidSignatureAndPurgesCorruptedCache()
    {
        string arch = AppUpdateService.CurrentInstallerArchitectureSuffix;
        string versionDir = Directory.CreateDirectory(Path.Combine(_tempRoot, "1.6.3")).FullName;
        string rogueInstaller = Path.Combine(versionDir, $"DeskBox_Setup_1.6.3_{arch}.exe");
        await File.WriteAllBytesAsync(rogueInstaller, "MZ-rogue"u8.ToArray());

        // 1) Refuses an installer placed inside updates/ that has no verified download:
        var unprimedService = new AppUpdateService(updateRootPath: _tempRoot);
        AppUpdateInstallResult missingShaResult = unprimedService.StartInstallerHelper(rogueInstaller);
        Assert.False(missingShaResult.Success);

        // 2) Refuses and deletes a previously downloaded installer if its signature fails at launch time:
        byte[] payload = "MZ-tampered-after-download"u8.ToArray();
        string sha256 = Convert.ToHexString(SHA256.HashData(payload));
        bool allowSignature = true;
        using var httpClient = CreateHttpClient(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(payload)
        });
        var service = new AppUpdateService(
            httpClient,
            manifestUrl: null,
            updateRootPath: _tempRoot,
            githubLatestReleaseApiUrl: null,
            installerSignatureVerifier: _ => allowSignature
                ? TrustedSyntheticSignatureVerifier(rogueInstaller)
                : new AuthenticodeVerificationResult(false, false, AuthenticodeTrustVerifier.TrustEBadDigest, null, null, "Tampered"));

        AppUpdateDownloadResult dl = await service.DownloadUpdateAsync(new AppUpdateManifest
        {
            SchemaVersion = 1,
            Version = "1.6.3",
            DownloadUrl = $"https://deskbox.fun/update/DeskBox_Setup_1.6.3_{arch}.exe",
            Sha256 = sha256,
            Size = payload.Length
        });
        Assert.True(dl.Success);

        allowSignature = false;
        AppUpdateInstallResult tamperedLaunch = service.StartInstallerHelper(dl.FilePath!);
        Assert.False(tamperedLaunch.Success);
        Assert.False(File.Exists(dl.FilePath!));
        Assert.Null(service.LastDownloadedInstallerPath);
    }

    [Fact]
    public async Task CheckForUpdatesAsync_RefusesToFetchGitHubSha256SidecarFromUntrustedDomain()
    {
        bool untrustedSidecarRequested = false;
        string arch = AppUpdateService.CurrentInstallerArchitectureSuffix;
        using var httpClient = CreateHttpClient(request =>
        {
            string url = request.RequestUri!.ToString();
            if (url.Contains("stable.json", StringComparison.OrdinalIgnoreCase))
            {
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }

            if (url.Contains("evil.example.com", StringComparison.OrdinalIgnoreCase))
            {
                untrustedSidecarRequested = true;
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(new string('A', 64))
                };
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    $$"""
                    {
                      "tag_name": "v1.6.3",
                      "html_url": "https://github.com/Tianyu199509/DeskBox/releases/tag/v1.6.3",
                      "assets": [
                        {
                          "name": "DeskBox_Setup_1.6.3_{{arch}}.exe",
                          "browser_download_url": "https://github.com/Tianyu199509/DeskBox/releases/download/v1.6.3/DeskBox_Setup_1.6.3_{{arch}}.exe",
                          "size": 1024
                        },
                        {
                          "name": "DeskBox_Setup_1.6.3_{{arch}}.exe.sha256",
                          "browser_download_url": "https://evil.example.com/DeskBox_Setup_1.6.3_{{arch}}.exe.sha256",
                          "size": 95
                        }
                      ]
                    }
                    """,
                    Encoding.UTF8,
                    "application/json")
            };
        });

        var service = new AppUpdateService(
            httpClient,
            "https://deskbox.fun/update/stable.json",
            _tempRoot,
            AppUpdateService.DefaultGitHubLatestReleaseApiUrl);

        AppUpdateCheckResult check = await service.CheckForUpdatesAsync("1.6.2");
        Assert.False(untrustedSidecarRequested);
        Assert.NotEqual(AppUpdateCheckStatus.UpdateAvailable, check.Status);
    }

    [Theory]
    [InlineData(19, 50, 300, false)]
    [InlineData(20, 150, 300, false)]
    [InlineData(20, 149, 60, false)]
    [InlineData(20, 149, 61, true)]
    public void SlowRouteRequiresSustainedLowRateAndEnoughTimeRemaining(
        int seconds, int kibPerSecond, int secondsRemaining, bool expected)
    {
        long rate = kibPerSecond * 1024;
        Assert.Equal(expected, UpdateDownloadRoutes.IsSlow(rate * seconds, TimeSpan.FromSeconds(seconds), rate * secondsRemaining));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task InterruptedOriginRecoversOnceWithoutUsingAMirror(bool timeout)
    {
        byte[] bytes = [11, 22, 33, 44];
        int calls = 0;
        using var client = CreateHttpClient(request =>
        {
            Assert.Equal("github.com", request.RequestUri!.Host);
            if (++calls == 1)
            {
                if (timeout) throw new TaskCanceledException("header timeout");
                return new HttpResponseMessage(HttpStatusCode.OK)
                    { Content = new ByteArrayContent(bytes[..2]) { Headers = { ContentLength = bytes.Length } } };
            }
            if (timeout)
            {
                Assert.Null(request.Headers.Range);
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };
            }
            Assert.Equal(2L, Assert.Single(request.Headers.Range!.Ranges).From);
            return new HttpResponseMessage(HttpStatusCode.PartialContent)
            {
                Content = new ByteArrayContent(bytes[2..])
                    { Headers = { ContentRange = new System.Net.Http.Headers.ContentRangeHeaderValue(2, 3, 4) } }
            };
        });
        var service = new AppUpdateService(client, null, _tempRoot, null, TrustedSyntheticSignatureVerifier, () => false);
        var result = await service.DownloadUpdateAsync(CreateRoutedManifest(bytes));
        Assert.True(result.Success);
        Assert.Equal(2, calls);
        Assert.Equal(bytes, File.ReadAllBytes(result.FilePath!));
    }

    [Fact]
    public async Task NoRetryLoopOnPersistentTimeout()
    {
        int calls = 0;
        using var client = CreateHttpClient(_ => { calls++; throw new TaskCanceledException("timeout"); });
        var service = new AppUpdateService(client, null, _tempRoot, null, TrustedSyntheticSignatureVerifier, () => false);
        var result = await service.DownloadUpdateAsync(CreateRoutedManifest([1, 2]));
        Assert.Equal(AppUpdateDownloadFailureKind.Network, result.FailureKind);
        Assert.Equal(2, calls);
        Assert.Null(service.LastDownloadedInstallerPath);
    }

    private static AppUpdateManifest CreateRoutedManifest(byte[] bytes)
    {
        string arch = AppUpdateService.CurrentInstallerArchitectureSuffix;
        return new AppUpdateManifest
        {
            Version = "1.6.2",
            DownloadUrl = $"https://github.com/Tianyu199509/DeskBox/releases/download/v1.6.2/DeskBox_Setup_1.6.2_{arch}.exe",
            Size = bytes.Length,
            Sha256 = Convert.ToHexString(SHA256.HashData(bytes))
        };
    }

    [Theory]
    [InlineData(false, true, 1)]
    [InlineData(true, false, 1)]
    [InlineData(true, true, 3)]
    public async Task UnavailableRoutesRespectRegionPreferenceAndAttemptLimit(bool china, bool enable, int expected)
    {
        List<string> hosts = [];
        using var http = CreateHttpClient(req =>
        {
            hosts.Add(req.RequestUri!.Host);
            return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
        });
        var service = new AppUpdateService(http, null, _tempRoot, null, TrustedSyntheticSignatureVerifier, () => china)
            { AutoSwitchDownloadRoute = () => enable };
        var result = await service.DownloadUpdateAsync(CreateRoutedManifest([1]));
        Assert.Equal(AppUpdateDownloadFailureKind.Network, result.FailureKind);
        Assert.Equal(new[] { "github.com", "gh-proxy.org", "ghfast.top" }.Take(expected), hosts);
        Assert.Empty(Directory.GetFiles(_tempRoot, "*.tmp", SearchOption.AllDirectories));
    }

    [Theory]
    [InlineData(HttpStatusCode.PartialContent, false)]
    [InlineData(HttpStatusCode.OK, false)]
    [InlineData(HttpStatusCode.PartialContent, true)]
    public async Task MirrorResumesOrRestartsAndRejectsMismatchedRanges(HttpStatusCode reply, bool wrongOffset)
    {
        byte[] bytes = [10, 20, 30, 40, 50];
        var manifest = CreateRoutedManifest(bytes);
        manifest.ChinaMirrorHosts = ["gh-proxy.org"];
        List<string> hosts = [];
        using var http = CreateHttpClient(req =>
        {
            string host = req.RequestUri!.Host;
            hosts.Add(host);
            if (host == "github.com")
            {
                // The connection closes after the first two bytes.
                return new HttpResponseMessage(HttpStatusCode.OK)
                    { Content = new ByteArrayContent(bytes[..2]) { Headers = { ContentLength = bytes.Length } } };
            }

            Assert.Equal(2L, req.Headers.Range!.Ranges.Single().From);
            var response = new HttpResponseMessage(reply)
                { Content = new ByteArrayContent(reply == HttpStatusCode.OK ? bytes : bytes[2..]) };
            if (reply == HttpStatusCode.PartialContent)
                response.Content.Headers.ContentRange = new(wrongOffset ? 1 : 2, 4, 5);
            return response;
        });
        var service = new AppUpdateService(http, null, _tempRoot, null, TrustedSyntheticSignatureVerifier, () => true);
        List<AppUpdateDownloadProgress> progress = [];
        service.DownloadProgressChanged += progress.Add;
        var result = await service.DownloadUpdateAsync(manifest);
        Assert.Equal(new[] { "github.com", "gh-proxy.org" }, hosts);
        if (wrongOffset)
        {
            Assert.Equal(AppUpdateDownloadFailureKind.Network, result.FailureKind);
            Assert.Null(service.LastDownloadedInstallerPath);
            return;
        }
        Assert.True(result.Success);
        Assert.Equal(bytes, File.ReadAllBytes(result.FilePath!));
        Assert.Equal(reply == HttpStatusCode.OK, progress.Any(p => p.Restarted && p.BytesReceived == 0));
    }

    [Fact]
    public async Task ManualSelectionInterruptsOnlyTheActiveDownloadWithAutomaticSwitchingOff()
    {
        byte[] bytes = [1, 2, 3, 4];
        List<string> hosts = [];
        using var http = CreateHttpClient(req =>
        {
            hosts.Add(req.RequestUri!.Host);
            if (req.RequestUri.Host == "github.com")
                return new HttpResponseMessage(HttpStatusCode.OK)
                    { Content = new StreamContent(new ChunkedAsyncStream(bytes, 1)) };
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };
        });
        var service = new AppUpdateService(http, null, _tempRoot, null, TrustedSyntheticSignatureVerifier, () => true)
            { AutoSwitchDownloadRoute = () => false };
        Task<bool>? switched = null;
        service.DownloadProgressChanged += progress =>
        {
            if (progress.RouteHost == "github.com" && progress.BytesReceived == 1)
                switched = service.SwitchDownloadRouteAsync("ghfast.top");
        };
        Assert.False(await service.SwitchDownloadRouteAsync("ghfast.top"));
        Assert.True((await service.DownloadUpdateAsync(CreateRoutedManifest(bytes))).Success);
        Assert.True(await switched!);
        Assert.Equal(new[] { "github.com", "ghfast.top" }, hosts);
        Assert.False(await service.SwitchDownloadRouteAsync("ghfast.top"));
    }

    [Fact]
    public void FeedCanOrderOrDisablePublicRoutesAndDeclareAnArchitectureSpecificOfficialCopy()
    {
        var manifest = CreateRoutedManifest([1]);
        var origin = new Uri(manifest.DownloadUrl);
        manifest.Arm64ChinaDownloadUrl = "https://cn.deskbox.fun/releases/" + origin.Segments.Last();
        manifest.ChinaMirrorHosts = ["unknown.example", "ghfast.top", "ghfast.top", "gh-proxy.org"];
        Assert.Equal(new[] { "github.com", "cn.deskbox.fun", "ghfast.top", "gh-proxy.org" },
            UpdateDownloadRoutes.ForInstaller(manifest, origin, true, "arm64").Select(route => route.Host));
        manifest.ChinaMirrorHosts.Clear();
        Assert.Equal(new[] { origin }, UpdateDownloadRoutes.ForInstaller(manifest, origin, true, "x64"));
        Assert.Equal(new[] { origin }, UpdateDownloadRoutes.ForInstaller(manifest, origin, false, "arm64"));
    }

    [Fact]
    public async Task CallerCancellationStopsBeforeAnyMirrorIsContacted()
    {
        byte[] bytes = [12, 34, 56];
        List<string> hosts = [];
        using var stop = new CancellationTokenSource();
        using var http = CreateHttpClient(req =>
        {
            hosts.Add(req.RequestUri!.Host);
            return new HttpResponseMessage(HttpStatusCode.OK)
                { Content = new StreamContent(new ChunkedAsyncStream(bytes, 1)) };
        });
        var service = new AppUpdateService(http, null, _tempRoot, null, TrustedSyntheticSignatureVerifier, () => true);
        service.DownloadProgressChanged += p => { if (p.BytesReceived == 1) stop.Cancel(); };
        var result = await service.DownloadUpdateAsync(CreateRoutedManifest(bytes), cancellationToken: stop.Token);
        Assert.Equal(AppUpdateDownloadFailureKind.Cancelled, result.FailureKind);
        Assert.Equal(new[] { "github.com" }, hosts);
        Assert.Empty(Directory.GetFiles(_tempRoot, "*", SearchOption.AllDirectories));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RedirectOrCorruptMirrorIsSkippedBeforeUsingTheNextRoute(bool redirect)
    {
        byte[] bytes = [42];
        var hosts = new List<string>();
        using var http = CreateHttpClient(req =>
        {
            string host = req.RequestUri!.Host;
            hosts.Add(host);
            return host switch
            {
                "github.com" => new HttpResponseMessage(HttpStatusCode.BadGateway),
                "gh-proxy.org" when redirect => new HttpResponseMessage(HttpStatusCode.Redirect)
                    { Headers = { Location = new Uri("https://unknown.example/file.exe") } },
                "gh-proxy.org" => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([99]) },
                _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) }
            };
        });
        var service = new AppUpdateService(http, null, _tempRoot, null, TrustedSyntheticSignatureVerifier, () => true);
        var result = await service.DownloadUpdateAsync(CreateRoutedManifest(bytes));
        Assert.True(result.Success);
        Assert.Equal(new[] { "github.com", "gh-proxy.org", "ghfast.top" }, hosts);
        Assert.Equal(bytes, File.ReadAllBytes(result.FilePath!));
    }

    private sealed class RouteTestClock : TimeProvider
    {
        public long Seconds { get; set; }
        public override long TimestampFrequency => 1;
        public override long GetTimestamp() => Seconds;
    }

    [Theory]
    [InlineData(19, false)]
    [InlineData(20, true)]
    public async Task ASlowButLiveOriginSwitchesAtTheWindowBoundaryAndKeepsItsBytes(int seconds, bool shouldSwitch)
    {
        byte[] bytes = Enumerable.Range(0, 100).Select(i => (byte)i).ToArray();
        var clock = new RouteTestClock();
        List<string> hosts = [];
        using var http = CreateHttpClient(req =>
        {
            string host = req.RequestUri!.Host;
            hosts.Add(host);
            if (host == "github.com")
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new ChunkedAsyncStream(bytes, 4)) };
            Assert.Equal(4L, req.Headers.Range!.Ranges.Single().From);
            return new HttpResponseMessage(HttpStatusCode.PartialContent)
            {
                Content = new ByteArrayContent(bytes[4..]) { Headers = { ContentRange = new(4, 99, 100) } }
            };
        });
        var service = new AppUpdateService(http, null, _tempRoot, null, TrustedSyntheticSignatureVerifier, () => true)
            { DownloadClock = clock };
        service.DownloadProgressChanged += p => { if (p.BytesReceived == 4) clock.Seconds = seconds; };
        var result = await service.DownloadUpdateAsync(CreateRoutedManifest(bytes));
        Assert.True(result.Success);
        Assert.Equal(shouldSwitch ? new[] { "github.com", "gh-proxy.org" } : new[] { "github.com" }, hosts);
        Assert.Equal(bytes, File.ReadAllBytes(result.FilePath!));
    }

    private sealed class ChunkedAsyncStream(byte[] data, int chunkSize) : Stream
    {
        private int _offset;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => data.Length;
        public override long Position
        {
            get => _offset;
            set => throw new NotSupportedException();
        }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_offset >= data.Length || count <= 0)
            {
                return 0;
            }

            int toCopy = Math.Min(Math.Min(count, chunkSize), data.Length - _offset);
            Buffer.BlockCopy(data, _offset, buffer, offset, toCopy);
            _offset += toCopy;
            return toCopy;
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            cancellationToken.ThrowIfCancellationRequested();
            if (_offset >= data.Length || buffer.Length <= 0)
            {
                return 0;
            }

            int toCopy = Math.Min(Math.Min(buffer.Length, chunkSize), data.Length - _offset);
            data.AsMemory(_offset, toCopy).CopyTo(buffer);
            _offset += toCopy;
            return toCopy;
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
