using DeskBox.Models;
using DeskBox.Services;
using DeskBox.Services.Studio;

namespace DeskBox.Tests;

public sealed class StudioIpcProtocolAndDpapiTests
{
    [Fact]
    public void StudioStagePngWireHelper_RequestAndReportRoundTripAndRejectMalformedInput()
    {
        var req = new StudioStagePngCaptureRequest("req-42", CapsuleMode: true);
        string reqJson = StudioStagePngWireHelper.EncodeRequest(req);
        Assert.True(StudioStagePngWireHelper.TryDecodeRequest(reqJson, out StudioStagePngCaptureRequest? decodedReq));
        Assert.NotNull(decodedReq);
        Assert.Equal("req-42", decodedReq.RequestId);
        Assert.True(decodedReq.CapsuleMode);

        Assert.False(StudioStagePngWireHelper.TryDecodeRequest(null, out _));
        Assert.False(StudioStagePngWireHelper.TryDecodeRequest("{}", out _));
        Assert.False(StudioStagePngWireHelper.TryDecodeRequest("{bad-json", out _));

        byte[] png = [0x89, 0x50, 0x4E, 0x47];
        var report = new StudioStagePngCaptureReport("req-42", true, png, 320, 240, 12, "warn");
        string reportJson = StudioStagePngWireHelper.EncodeReport(report);
        Assert.True(StudioStagePngWireHelper.TryDecodeReport(reportJson, out StudioStagePngCaptureReport? decodedReport));
        Assert.NotNull(decodedReport);
        Assert.Equal("req-42", decodedReport.RequestId);
        Assert.True(decodedReport.Ok);
        Assert.Equal(png, decodedReport.PngBytes);
        Assert.Equal(320, decodedReport.Width);
        Assert.Equal(240, decodedReport.Height);
        Assert.Equal(12, decodedReport.OverflowPx);
        Assert.Equal("warn", decodedReport.Error);

        Assert.False(StudioStagePngWireHelper.TryDecodeReport("", out _));
        Assert.False(StudioStagePngWireHelper.TryDecodeReport("{\"ok\":true}", out _));
        Assert.False(StudioStagePngWireHelper.TryDecodeReport(
            "{\"requestId\":\"r1\",\"ok\":true,\"pngBase64\":\"!!!not-base64!!!\"}",
            out _));
    }

    [Fact]
    public void DpapiSecretProtector_TryProtectUtf8ToBase64_RoundTripsAndHandlesEmptyOrInvalidCipher()
    {
        Assert.True(DpapiSecretProtector.TryProtectUtf8ToBase64(string.Empty, out string emptyCipher));
        Assert.Equal(string.Empty, emptyCipher);

        const string Secret = "sk-deskbox-测试密钥-12345!";
        Assert.True(DpapiSecretProtector.TryProtectUtf8ToBase64(Secret, out string cipher));
        Assert.False(string.IsNullOrWhiteSpace(cipher));
        Assert.NotEqual(Secret, cipher);
        Assert.Equal(Secret, DpapiSecretProtector.UnprotectBase64ToUtf8(cipher));

        Assert.Equal(string.Empty, DpapiSecretProtector.UnprotectBase64ToUtf8("not_valid_base64!!!"));
    }

    [Fact]
    public void CustomWidgetAiCredentialStore_Dispose_IsIdempotentWithWatcherEnabled()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"DeskBox_CredStore_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            using var store = new CustomWidgetAiCredentialStore(tempDir, watchExternalChanges: true);
            store.Dispose();
            store.Dispose();
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task RemoteAppUpdateService_Dispose_UnsubscribesStoreEventsAndIsIdempotent()
    {
        var stubStore = new StubAppUpdateService();
        string pipeName = "deskbox-tests-remote-update-" + Guid.NewGuid().ToString("N");
        await using SettingsIpcServer server = SettingsIpcServer.Start(
            pipeName,
            (_, _, _) => Task.FromResult<(bool Ok, string? Payload, string? Error)>((true, null, null)));
        await using SettingsIpcClient client = await SettingsIpcClient.ConnectAsync(
            pipeName,
            TimeSpan.FromMilliseconds(200),
            attempts: 25);
        var remote = new RemoteAppUpdateService(client, stubStore);

        int checkCount = 0;
        int progressCount = 0;
        int downloadCount = 0;
        remote.CheckCompleted += _ => checkCount++;
        remote.DownloadProgressChanged += _ => progressCount++;
        remote.DownloadCompleted += _ => downloadCount++;

        stubStore.RaiseAll();
        Assert.Equal(1, checkCount);
        Assert.Equal(1, progressCount);
        Assert.Equal(1, downloadCount);

        remote.Dispose();
        remote.Dispose();

        stubStore.RaiseAll();
        Assert.Equal(1, checkCount);
        Assert.Equal(1, progressCount);
        Assert.Equal(1, downloadCount);
    }

    private sealed class StubAppUpdateService : IAppUpdateService
    {
        public event Action<AppUpdateCheckResult>? CheckCompleted;
        public event Action<AppUpdateDownloadProgress>? DownloadProgressChanged;
        public event Action<AppUpdateDownloadResult>? DownloadCompleted;

        public AppUpdateCheckResult? LastCheckResult => null;
        public DateTime? LastCheckTimeUtc => null;
        public string ManifestUrl => string.Empty;
        public AppUpdateDeliveryKind DeliveryKind => AppUpdateDeliveryKind.DirectInstaller;
        public string? LastDownloadedInstallerPath => null;
        public bool IsDownloadInProgress => false;

        public Task<AppUpdateCheckResult> CheckForUpdatesAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new AppUpdateCheckResult(AppUpdateCheckStatus.UpToDate, "1.0.0"));

        public Task<AppUpdateCheckResult> CheckForUpdatesAsync(string currentVersion, CancellationToken cancellationToken = default) =>
            CheckForUpdatesAsync(cancellationToken);

        public Task<AppUpdateDownloadResult> DownloadUpdateAsync(
            AppUpdateManifest manifest,
            IProgress<AppUpdateDownloadProgress>? progress = null,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(AppUpdateDownloadResult.Failed(AppUpdateDownloadFailureKind.Network, "stub"));

        public AppUpdateInstallResult StartInstallerHelper(string installerPath, bool silent = true, string? appCultureName = null) =>
            AppUpdateInstallResult.Failed("stub");

        public void RaiseAll()
        {
            CheckCompleted?.Invoke(new AppUpdateCheckResult(AppUpdateCheckStatus.UpToDate, "1.0.0"));
            DownloadProgressChanged?.Invoke(new AppUpdateDownloadProgress(0, 100));
            DownloadCompleted?.Invoke(AppUpdateDownloadResult.Failed(AppUpdateDownloadFailureKind.Network, "stub"));
        }
    }
}
