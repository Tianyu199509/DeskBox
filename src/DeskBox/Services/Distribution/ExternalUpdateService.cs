using DeskBox.Models;

namespace DeskBox.Services.Distribution;

// A package manager, a developer or a future platform owns these binaries.
// No URL, cached installer or Direct fallback is exposed to the settings host.
internal sealed class ExternalUpdateService : IAppUpdateService
{
    public string ManifestUrl => string.Empty;
    public AppUpdateDeliveryKind DeliveryKind => AppUpdateDeliveryKind.External;
    public string? LastDownloadedInstallerPath => null;
    public bool IsDownloadInProgress => false;
    public AppUpdateCheckResult? LastCheckResult => null;
    public DateTime? LastCheckTimeUtc => null;
    public event Action<AppUpdateCheckResult>? CheckCompleted { add { } remove { } }
    public event Action<AppUpdateDownloadProgress>? DownloadProgressChanged { add { } remove { } }
    public event Action<AppUpdateDownloadResult>? DownloadCompleted { add { } remove { } }
    public Task<AppUpdateCheckResult> CheckForUpdatesAsync(CancellationToken token = default) =>
        CheckForUpdatesAsync(AppUpdateService.GetCurrentAppVersion(), token);
    public Task<AppUpdateCheckResult> CheckForUpdatesAsync(string currentVersion, CancellationToken token = default) =>
        Task.FromResult(new AppUpdateCheckResult(AppUpdateCheckStatus.Failed, currentVersion, errorMessage: "external-owner"));
    public Task<AppUpdateDownloadResult> DownloadUpdateAsync(AppUpdateManifest manifest,
        IProgress<AppUpdateDownloadProgress>? progress = null, CancellationToken cancellationToken = default) =>
        Task.FromResult(AppUpdateDownloadResult.Failed(AppUpdateDownloadFailureKind.InvalidManifest, "external-owner"));
    public AppUpdateInstallResult StartInstallerHelper(string path, bool silent = true, string? language = null) =>
        AppUpdateInstallResult.Rejected("external-owner");
}
