using System.Diagnostics;
using System.Globalization;
using System.Net.Http.Headers;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using DeskBox.Models;
using DeskBox.Platform;

namespace DeskBox.Services;

public sealed partial class AppUpdateService : IAppUpdateService
{
    public const string DefaultManifestUrl = "https://deskbox.fun/update/stable.json";
    public const string DefaultGitHubLatestReleaseApiUrl = "https://api.github.com/repos/Tianyu199509/DeskBox/releases/latest";
    public const string DefaultManualDownloadUrl = "https://deskbox.fun/download/";
    private const string BlockedVersionsFileName = "blocked-versions.txt";

    private static HashSet<string> s_sharedBlockedVersions = new(StringComparer.OrdinalIgnoreCase);

    private readonly HttpClient _httpClient;
    private readonly string _manifestUrl;
    private readonly string _githubLatestReleaseApiUrl;
    private readonly string _updateRootPath;
    private string UpdateRoot => UpdatePathPolicy.ResolveRoot(_updateRootPath);
    private string BlockedVersionsPath => UpdatePathPolicy.Child(UpdateRoot, BlockedVersionsFileName);
    private readonly Func<string, AuthenticodeVerificationResult> _installerSignatureVerifier;
    private readonly object _blockedVersionsGate = new();
    private HashSet<string>? _cachedBlockedVersions;

    // Display-only manifest fetches are static calls (no service instance on
    // surfaces like the release-notes window), so they share one client
    // instead of allocating per call.
    private static readonly HttpClient s_contentHttpClient = CreateContentHttpClient();
    private static readonly Lazy<HttpClient> s_defaultHttpClient = new(CreateDefaultHttpClient);

    private static HttpClient CreateDefaultHttpClient() => CreateUpdateHttpClient(isMirror: false);

    private static HttpClient CreateUpdateHttpClient(bool isMirror)
    {
        var client = new HttpClient(new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            PooledConnectionIdleTimeout = TimeSpan.FromMinutes(1),
            AllowAutoRedirect = !isMirror,
            UseCookies = !isMirror,
            AutomaticDecompression = isMirror ? System.Net.DecompressionMethods.None : System.Net.DecompressionMethods.All
        })
        {
            Timeout = TimeSpan.FromSeconds(20)
        };
        client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("DeskBox", GetCurrentAppVersion()));
        return client;
    }

    private static HttpClient CreateContentHttpClient()
    {
        var client = new HttpClient(new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            PooledConnectionIdleTimeout = TimeSpan.FromMinutes(1),
            AutomaticDecompression = System.Net.DecompressionMethods.All
        })
        {
            Timeout = TimeSpan.FromSeconds(10)
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd($"DeskBox/{GetCurrentAppVersion()}");
        return client;
    }

    public AppUpdateService(
        HttpClient? httpClient = null,
        string? manifestUrl = null,
        string? updateRootPath = null,
        string? githubLatestReleaseApiUrl = null)
        : this(httpClient, manifestUrl, updateRootPath, githubLatestReleaseApiUrl, null)
    {
    }

    internal AppUpdateService(
        HttpClient? httpClient,
        string? manifestUrl,
        string? updateRootPath,
        string? githubLatestReleaseApiUrl,
        Func<string, AuthenticodeVerificationResult>? installerSignatureVerifier,
        Func<bool>? isChinaRegion = null)
    {
        if (httpClient is null)
        {
            _httpClient = s_defaultHttpClient.Value;
        }
        else
        {
            _httpClient = httpClient;
            if (_httpClient.DefaultRequestHeaders.UserAgent.Count == 0)
            {
                try
                {
                    _httpClient.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("DeskBox", GetCurrentAppVersion()));
                }
                catch (InvalidOperationException)
                {
                }
            }
        }

        _mirrorHttpClient = httpClient;
        _isChinaRegion = isChinaRegion ?? UpdateDownloadRoutes.IsChinaRegion;
        _manifestUrl = string.IsNullOrWhiteSpace(manifestUrl)
            ? DefaultManifestUrl
            : manifestUrl;
        _githubLatestReleaseApiUrl = string.IsNullOrWhiteSpace(githubLatestReleaseApiUrl)
            ? DefaultGitHubLatestReleaseApiUrl
            : githubLatestReleaseApiUrl;
        _updateRootPath = string.IsNullOrWhiteSpace(updateRootPath)
            ? DeskBoxDataPathService.Current.UpdatesDirectory
            : updateRootPath;
        _installerSignatureVerifier = installerSignatureVerifier ?? AuthenticodeTrustVerifier.VerifyFile;
    }

    public AppUpdateCheckResult? LastCheckResult { get; private set; }
    public DateTime? LastCheckTimeUtc { get; private set; }
    public event Action<AppUpdateCheckResult>? CheckCompleted;
    public event Action<AppUpdateDownloadProgress>? DownloadProgressChanged;
    public event Action<AppUpdateDownloadResult>? DownloadCompleted;

    private sealed record VerifiedDownload(string Path, string Version, string Sha256);
    private VerifiedDownload? _download;
    private const int Idle = 0, Downloading = 1, Installing = 2;
    private int _transferState;

    public string? LastDownloadedInstallerPath
    {
        get
        {
            var download = Volatile.Read(ref _download);
            if (download is not null && !File.Exists(download.Path))
            {
                Interlocked.CompareExchange(ref _download, null, download);
                return null;
            }

            return download?.Path;
        }
    }
    public bool IsDownloadInProgress => Volatile.Read(ref _transferState) == Downloading;

    public void ClearLastDownloadedInstaller() => Volatile.Write(ref _download, null);

    // Retiring a downloaded installer must also reclaim its files: each
    // download lives in a version-scoped folder under the updates root, and
    // without this the folder grows by one installer with every release.
    // The expected-path guard pins the delete to that layout even if the
    // fields ever drift; the helper folder is never touched.
    private void TryDeleteRetiredInstallerDirectory(VerifiedDownload retired)
    {
        string retiredPath = retired.Path;
        string retiredVersion = retired.Version;
        if (string.IsNullOrWhiteSpace(retiredPath) ||
            string.IsNullOrWhiteSpace(retiredVersion))
        {
            return;
        }

        try
        {
            string expectedDirectory = UpdatePathPolicy.Child(
                UpdateRoot,
                SanitizePathSegment(retiredVersion));
            if (!string.Equals(
                    Path.GetDirectoryName(retiredPath),
                    expectedDirectory,
                    StringComparison.OrdinalIgnoreCase) ||
                !Directory.Exists(expectedDirectory))
            {
                return;
            }

            using var pin = new UpdatePathPolicy.DirectoryLease(Path.GetDirectoryName(expectedDirectory)!);
            ManagedPath.RejectLink(expectedDirectory);
            Directory.Delete(expectedDirectory, recursive: true);
            App.Log($"[Update] Deleted retired installer directory '{expectedDirectory}'");
        }
        catch (Exception ex)
        {
            App.Log($"[Update] Failed to delete retired installer directory: {ex.Message}");
        }
    }

    // One successful update leaves its installer directory behind: the
    // process that downloaded it exits for the install, and the next process
    // starts with empty download fields, so the in-session retirement above
    // never fires for it. Sweep the updates root at startup: keep only the
    // running version's directory (still a retry source until the first
    // check retires it), the updater helper, the offline release-notes
    // cache, and the current version's installer logs.
    public void PruneStaleInstallerDirectories() =>
        PruneStaleInstallerDirectories(GetCurrentAppVersion());

    internal void PruneStaleInstallerDirectories(string currentVersion)
    {
        try
        {
            string root = UpdateRoot;
            if (!Directory.Exists(root))
            {
                return;
            }

            using var pin = new UpdatePathPolicy.DirectoryLease(root);
            string currentSegment = SanitizePathSegment(currentVersion);
            foreach (string directory in Directory.EnumerateDirectories(root))
            {
                string name = Path.GetFileName(directory);
                // Never reclaim an unrecognized directory (for example a
                // directory named like an old log). Only installer versions.
                if (!TryParseVersion(name, out _) ||
                    (IsRemoteVersionNewer(currentVersion, name) && !IsKnownBlockedVersion(name)))
                {
                    continue;
                }

                try
                {
                    ManagedPath.RejectLink(directory);
                    Directory.Delete(directory, recursive: true);
                    App.Log($"[Update] Pruned stale installer directory '{name}'");
                }
                catch (Exception ex)
                {
                    App.Log($"[Update] Failed to prune stale installer directory '{name}': {ex.Message}");
                }
            }

            foreach (string logFile in Directory.EnumerateFiles(
                         root,
                         "installer-*.log"))
            {
                string fileName = Path.GetFileName(logFile);
                if (!TryExtractInstallerLogVersion(fileName, out string logVersion) ||
                    !TryParseVersion(logVersion, out _) ||
                    string.Equals(currentSegment, logVersion, StringComparison.OrdinalIgnoreCase) ||
                    IsRemoteVersionNewer(currentVersion, logVersion))
                {
                    continue;
                }

                try
                {
                    ManagedPath.RejectLink(logFile);
                    File.Delete(logFile);
                    App.Log($"[Update] Pruned stale installer log '{fileName}'");
                }
                catch (Exception ex)
                {
                    App.Log($"[Update] Failed to prune stale installer log: {ex.Message}");
                }
            }
        }
        catch (Exception ex)
        {
            App.Log($"[Update] Failed to sweep the updates root: {ex.Message}");
        }
    }

    private static bool TryExtractInstallerLogVersion(string fileName, out string version)
    {
        const string Prefix = "installer-";
        const string Suffix = ".log";
        if (fileName.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase) &&
            fileName.EndsWith(Suffix, StringComparison.OrdinalIgnoreCase) &&
            fileName.Length > Prefix.Length + Suffix.Length)
        {
            version = fileName[Prefix.Length..^Suffix.Length];
            int suffix = version.LastIndexOf('-');
            if (suffix > 0 && Guid.TryParseExact(version.AsSpan(suffix + 1), "N", out _))
                version = version[..suffix];
            return true;
        }

        version = string.Empty;
        return false;
    }

    public string ManifestUrl => _manifestUrl;
    public AppUpdateDeliveryKind DeliveryKind => AppUpdateDeliveryKind.DirectInstaller;
    internal static string CurrentInstallerArchitectureSuffix =>
        GetInstallerArchitectureSuffix(RuntimeInformation.ProcessArchitecture);

    public async Task<AppUpdateCheckResult> CheckForUpdatesAsync(CancellationToken cancellationToken = default)
    {
        return await CheckForUpdatesAsync(GetCurrentAppVersion(), cancellationToken);
    }

    public async Task<AppUpdateCheckResult> CheckForUpdatesAsync(string currentVersion, CancellationToken cancellationToken = default)
    {
        var manifestResult = await CheckManifestForUpdatesAsync(currentVersion, cancellationToken);
        if (manifestResult.Status is AppUpdateCheckStatus.UpdateAvailable or AppUpdateCheckStatus.UpToDate)
        {
            return SetLastCheckResult(manifestResult);
        }

        var githubResult = await CheckGitHubLatestReleaseForUpdatesAsync(currentVersion, cancellationToken);
        if (githubResult.Status is AppUpdateCheckStatus.UpdateAvailable or AppUpdateCheckStatus.UpToDate)
        {
            return SetLastCheckResult(githubResult);
        }

        return SetLastCheckResult(manifestResult);
    }

    private async Task<AppUpdateCheckResult> CheckManifestForUpdatesAsync(string currentVersion, CancellationToken cancellationToken)
    {
        try
        {
            using var response = await _httpClient.GetAsync(_manifestUrl, cancellationToken);
            response.EnsureSuccessStatusCode();

            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            var manifest = await JsonSerializer.DeserializeAsync(
                stream,
                AppUpdateJsonContext.Default.UpdateManifest,
                cancellationToken);
            if (manifest is { SchemaVersion: 1 })
            {
                RecordBlockedVersions(manifest.BlockedVersions);
                if (manifest.PushPaused ||
                    manifest.IsVersionBlocked(manifest.Version) ||
                    IsKnownBlockedVersion(manifest.Version))
                {
                    return new AppUpdateCheckResult(AppUpdateCheckStatus.UpToDate, currentVersion, manifest);
                }
            }

            if (manifest is null ||
                !TrySelectInstallerForArchitecture(
                    manifest,
                    CurrentInstallerArchitectureSuffix) ||
                !IsManifestUsable(manifest) ||
                string.IsNullOrWhiteSpace(manifest.Sha256))
            {
                return new AppUpdateCheckResult(
                    AppUpdateCheckStatus.InvalidManifest,
                    currentVersion,
                    manifest,
                    "The update manifest is missing installer metadata for this processor architecture.");
            }

            bool shouldOfferUpdate =
                !manifest.PushPaused &&
                !manifest.IsVersionBlocked(manifest.Version) &&
                !IsKnownBlockedVersion(manifest.Version) &&
                IsRemoteVersionNewer(currentVersion, manifest.Version);

            return shouldOfferUpdate
                ? new AppUpdateCheckResult(AppUpdateCheckStatus.UpdateAvailable, currentVersion, manifest)
                : new AppUpdateCheckResult(AppUpdateCheckStatus.UpToDate, currentVersion, manifest);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or IOException)
        {
            return new AppUpdateCheckResult(AppUpdateCheckStatus.Failed, currentVersion, errorMessage: FormatUpdateCheckErrorMessage(ex));
        }
    }

    private async Task<AppUpdateCheckResult> CheckGitHubLatestReleaseForUpdatesAsync(string currentVersion, CancellationToken cancellationToken)
    {
        try
        {
            using var response = await _httpClient.GetAsync(_githubLatestReleaseApiUrl, cancellationToken);
            response.EnsureSuccessStatusCode();

            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            var release = await JsonSerializer.DeserializeAsync(
                stream,
                AppUpdateJsonContext.Default.GitHubRelease,
                cancellationToken);
            var manifest = await CreateManifestFromGitHubReleaseAsync(release, cancellationToken);
            if (!IsManifestUsable(manifest) || string.IsNullOrWhiteSpace(manifest!.Sha256))
            {
                return new AppUpdateCheckResult(
                    AppUpdateCheckStatus.InvalidManifest,
                    currentVersion,
                    manifest,
                    "The GitHub release metadata is missing required fields.");
            }

            if (IsKnownBlockedVersion(manifest.Version))
            {
                return new AppUpdateCheckResult(
                    AppUpdateCheckStatus.Failed,
                    currentVersion,
                    errorMessage: $"Release {manifest.Version} is blocked by server policy.");
            }

            return IsRemoteVersionNewer(currentVersion, manifest.Version)
                ? new AppUpdateCheckResult(AppUpdateCheckStatus.UpdateAvailable, currentVersion, manifest)
                : new AppUpdateCheckResult(AppUpdateCheckStatus.UpToDate, currentVersion, manifest);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or IOException)
        {
            return new AppUpdateCheckResult(AppUpdateCheckStatus.Failed, currentVersion, errorMessage: FormatUpdateCheckErrorMessage(ex));
        }
    }

    internal static string FormatUpdateCheckErrorMessage(Exception ex)
    {
        if (ex is TaskCanceledException)
        {
            return $"TIMEOUT: {ex.Message}";
        }

        if (ex is HttpRequestException httpEx)
        {
            if (httpEx.StatusCode is { } statusCode)
            {
                return $"HTTP_{(int)statusCode}: {httpEx.Message}";
            }

            if (httpEx.HttpRequestError is HttpRequestError.NameResolutionError
                    or HttpRequestError.ConnectionError
                    or HttpRequestError.ProxyTunnelError ||
                httpEx.InnerException is System.Net.Sockets.SocketException)
            {
                return $"NETWORK_UNAVAILABLE: {httpEx.Message}";
            }
        }

        if (ex.GetBaseException() is System.Net.Sockets.SocketException)
        {
            return $"NETWORK_UNAVAILABLE: {ex.Message}";
        }

        return ex.Message;
    }

    public async Task<AppUpdateDownloadResult> DownloadUpdateAsync(
        AppUpdateManifest manifest,
        IProgress<AppUpdateDownloadProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        // One download at a time across all initiators (settings one-click
        // and the background auto-download); the loser gets a cancelled-kind
        // result, which every caller already treats as a quiet no-op.
        if (Interlocked.CompareExchange(ref _transferState, Downloading, Idle) != Idle)
        {
            return AppUpdateDownloadResult.Failed(
                AppUpdateDownloadFailureKind.Cancelled,
                "Another update download is already in progress.");
        }

        AppUpdateDownloadResult result;
        try
        {
            // Deep review R13 (R12 debt ③): the core reports every 128KB
            // chunk; the throttler collapses that to percent steps / 100ms
            // beats so the IPC push lane and the About page stop flooding.
            // Use a synchronous IProgress<T> wrapper so every throttled progress
            // tick completes inline before DownloadUpdateCoreAsync returns and
            // before IsDownloadInProgress / DownloadCompleted change (System.Progress<T>
            // posts to the thread pool when constructed off-UI, which allowed the
            // final 100% tick to land after DownloadCompleted).
            var throttle = new AppUpdateDownloadProgressThrottle();
            var reportingProgress = new SynchronousProgress<AppUpdateDownloadProgress>(p =>
            {
                if (!throttle.ShouldPush(p, Environment.TickCount64))
                {
                    return;
                }

                progress?.Report(p);
                DownloadProgressChanged?.Invoke(p);
            });
            result = await DownloadUpdateCoreAsync(manifest, reportingProgress, cancellationToken);
            if (result.Success && !string.IsNullOrWhiteSpace(result.FilePath))
            {
                Volatile.Write(ref _download, new VerifiedDownload(
                    result.FilePath, manifest.Version, NormalizeSha256(manifest.Sha256)));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            App.Log($"[Update] Download path rejected: {ex.Message}");
            result = DownloadStorageFailure(ex);
        }
        finally
        {
            Volatile.Write(ref _transferState, Idle);
        }

        DownloadCompleted?.Invoke(result);
        return result;
    }

    internal static AppUpdateDownloadResult DownloadStorageFailure(Exception error) =>
        AppUpdateDownloadResult.Failed(UpdatePathPolicy.StorageFailure(error) switch
        {
            "unsafe-path" => AppUpdateDownloadFailureKind.UnsafePath,
            "access-denied" => AppUpdateDownloadFailureKind.AccessDenied,
            "disk-full" => AppUpdateDownloadFailureKind.DiskFull,
            "files-in-use" => AppUpdateDownloadFailureKind.FilesInUse,
            _ => AppUpdateDownloadFailureKind.FileSystem
        }, error.Message);

    private async Task<AppUpdateDownloadResult> DownloadUpdateCoreAsync(
        AppUpdateManifest manifest,
        IProgress<AppUpdateDownloadProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (!TrySelectInstallerForArchitecture(
                manifest,
                CurrentInstallerArchitectureSuffix) ||
            !IsManifestUsable(manifest))
        {
            return AppUpdateDownloadResult.Failed(AppUpdateDownloadFailureKind.InvalidManifest);
        }

        if (string.IsNullOrWhiteSpace(manifest.Sha256))
        {
            return AppUpdateDownloadResult.Failed(AppUpdateDownloadFailureKind.HashMissing);
        }

        if (!Uri.TryCreate(manifest.DownloadUrl, UriKind.Absolute, out var downloadUri))
        {
            return AppUpdateDownloadResult.Failed(AppUpdateDownloadFailureKind.InvalidManifest);
        }

        if (!IsInstallerDownloadCompatibleWithArchitecture(
                manifest.DownloadUrl,
                CurrentInstallerArchitectureSuffix))
        {
            return AppUpdateDownloadResult.Failed(
                AppUpdateDownloadFailureKind.InvalidManifest,
                "The installer architecture does not match this DeskBox process.");
        }

        string targetDirectory = UpdatePathPolicy.Child(UpdateRoot, SanitizePathSegment(manifest.Version));
        string fileName = GetInstallerFileName(downloadUri, manifest.Version);
        Directory.CreateDirectory(targetDirectory);
        using var pin = new UpdatePathPolicy.DirectoryLease(targetDirectory);
        string targetPath = UpdatePathPolicy.Child(targetDirectory, fileName);
        string tempPath = UpdatePathPolicy.Child(targetDirectory, fileName + ".tmp");
        string expectedSha256 = NormalizeSha256(manifest.Sha256);

        try
        {
            if (await TryReuseVerifiedInstallerAsync(targetPath, expectedSha256, progress, cancellationToken).ConfigureAwait(false))
            {
                return AppUpdateDownloadResult.Completed(targetPath);
            }

            if (File.Exists(tempPath))
            {
                File.Delete(tempPath);
            }

            var transfer = await DownloadInstallerBytesAsync(manifest, downloadUri, tempPath, expectedSha256,
                progress, cancellationToken).ConfigureAwait(false);
            if (!transfer.Success)
            {
                TryDelete(tempPath);
                return transfer;
            }

            cancellationToken.ThrowIfCancellationRequested();
            ManagedPath.RejectLink(tempPath);
            AuthenticodeVerificationResult sigResult = _installerSignatureVerifier(tempPath);
            if (!sigResult.IsTrustedOfficialRelease)
            {
                App.Log(
                    $"[Update] Downloaded installer failed Authenticode publisher verification: " +
                    $"status=0x{sigResult.WinTrustStatus:X8} hasValidSig={sigResult.HasAnyValidAuthenticodeSignature} " +
                    $"cn='{sigResult.SignerCommonName ?? "none"}' root='{sigResult.RootThumbprint ?? "none"}' " +
                    $"reason={sigResult.FailureReason}");
                TryDelete(tempPath);
                return AppUpdateDownloadResult.Failed(
                    AppUpdateDownloadFailureKind.SignatureInvalid,
                    sigResult.FailureReason);
            }

            ManagedPath.RejectLink(tempPath);
            ManagedPath.RejectLink(targetPath);
            File.Move(tempPath, targetPath, overwrite: true);
            long verifiedSize = new FileInfo(targetPath).Length;
            progress?.Report(new AppUpdateDownloadProgress(verifiedSize, verifiedSize));
            return AppUpdateDownloadResult.Completed(targetPath);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            TryDelete(tempPath);
            return AppUpdateDownloadResult.Failed(AppUpdateDownloadFailureKind.Cancelled);
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException)
        {
            TryDelete(tempPath);
            return AppUpdateDownloadResult.Failed(AppUpdateDownloadFailureKind.Network, ex.Message);
        }
        catch (ManagedPathException) { throw; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            TryDelete(tempPath);
            return DownloadStorageFailure(ex);
        }
    }

    private async Task<bool> TryReuseVerifiedInstallerAsync(
        string targetPath,
        string expectedSha256,
        IProgress<AppUpdateDownloadProgress>? progress,
        CancellationToken cancellationToken)
    {
        if (!File.Exists(targetPath))
        {
            return false;
        }

        try
        {
            long length;
            string actualSha256;
            await using (var existingStream = new FileStream(
                targetPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                bufferSize: 1024 * 128,
                useAsync: true))
            {
                length = existingStream.Length;
                byte[] hashBytes = await SHA256.HashDataAsync(existingStream, cancellationToken).ConfigureAwait(false);
                actualSha256 = Convert.ToHexString(hashBytes);
            }

            if (!string.Equals(actualSha256, expectedSha256, StringComparison.OrdinalIgnoreCase))
            {
                TryDelete(targetPath);
                return false;
            }

            AuthenticodeVerificationResult sigResult = _installerSignatureVerifier(targetPath);
            if (!sigResult.IsTrustedOfficialRelease)
            {
                App.Log(
                    $"[Update] Cached installer failed Authenticode verification; discarding cached installer: " +
                    $"status=0x{sigResult.WinTrustStatus:X8} reason={sigResult.FailureReason}");
                TryDelete(targetPath);
                return false;
            }

            progress?.Report(new AppUpdateDownloadProgress(length, length));
            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            // Fall through and re-download if the existing file cannot be read.
        }

        return false;
    }

    public AppUpdateInstallResult StartInstallerHelper(
        string installerPath,
        bool silent = true,
        string? appCultureName = null)
    {
        // Both the toast and the settings host can request the same handoff.
        // Only the winner may stage a helper or replace its cached installer.
        if (Interlocked.CompareExchange(ref _transferState, Installing, Idle) != Idle)
        {
            return AppUpdateInstallResult.Failed("An update is already in progress.");
        }

        bool started = false;
        try
        {
            var result = StartInstallerHelperCore(installerPath, silent, appCultureName);
            started = result.Success;
            return result;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            App.Log($"[Update] Installer storage unavailable: {ex.Message}");
            return AppUpdateInstallResult.Rejected(UpdatePathPolicy.StorageFailure(ex));
        }
        finally
        {
            if (!started) Volatile.Write(ref _transferState, Idle);
        }
    }

    private AppUpdateInstallResult StartInstallerHelperCore(string installerPath, bool silent, string? appCultureName)
    {
        if (string.IsNullOrWhiteSpace(installerPath))
            return AppUpdateInstallResult.Failed("The downloaded installer no longer exists.");
        string resolvedInstaller = UpdatePathPolicy.Installer(_updateRootPath, installerPath);
        if (!File.Exists(resolvedInstaller))
            return AppUpdateInstallResult.Failed("The downloaded installer no longer exists.");
        using var pin = new UpdatePathPolicy.DirectoryLease(Path.GetDirectoryName(resolvedInstaller)!);
        var download = Volatile.Read(ref _download);
        if (download is null || string.IsNullOrWhiteSpace(download.Sha256) ||
            !string.Equals(resolvedInstaller, Path.GetFullPath(download.Path), StringComparison.OrdinalIgnoreCase))
        {
            App.Log($"[Update] StartInstallerHelper refused: missing verified SHA-256 metadata for '{resolvedInstaller}'.");
            return AppUpdateInstallResult.Failed(
                "The downloaded installer is missing verified SHA-256 metadata. Please download the update again.");
        }

        AuthenticodeVerificationResult sigResult = _installerSignatureVerifier(resolvedInstaller);
        if (!sigResult.IsTrustedOfficialRelease)
        {
            App.Log(
                $"[Update] StartInstallerHelper refused: installer failed Authenticode publisher verification " +
                $"(status=0x{sigResult.WinTrustStatus:X8}, reason={sigResult.FailureReason}).");
            TryDelete(resolvedInstaller);
            ClearLastDownloadedInstaller();
            return AppUpdateInstallResult.Rejected("publisher-invalid", "The downloaded installer failed publisher signature verification.");
        }

        if (!IsRemoteVersionNewer(GetCurrentAppVersion(), download.Version) ||
            IsKnownBlockedVersion(download.Version) || IsRetiredByCheck(download, LastCheckResult) ||
            !ReferenceEquals(download, Volatile.Read(ref _download)))
        {
            App.Log($"[Update] Refused stale or blocked installer for {download.Version}.");
            ClearLastDownloadedInstaller();
            return AppUpdateInstallResult.Rejected("version-invalid", "The update is no longer available. Check for updates again.");
        }

        string? appPath = AppExecutablePath.ResolveMainExecutablePath();
        if (string.IsNullOrWhiteSpace(appPath) || !File.Exists(appPath))
        {
            appPath = Path.Combine(AppContext.BaseDirectory, "DeskBox.exe");
        }

        if (!TryGetInstallDirectory(appPath, out string installDirectory))
        {
            App.Log("[Update] StartInstallerHelper failed: could not resolve current installation directory.");
            return AppUpdateInstallResult.Failed(
                "DeskBox could not determine the current installation directory. Please use the manual installer instead.");
        }

        try
        {
            var identity = Distribution.InstallationIdentity.Resolve(AppDistributionService.Current);
            if (!identity.CanLaunchInstaller(installDirectory) ||
                identity.Key != AppDistributionService.Current.Installation.Key ||
                identity.Scope != AppDistributionService.Current.Installation.Scope)
                return AppUpdateInstallResult.Rejected("external-owner");
            // Hand Inno the spelling from the verified registration. Its
            // scope and in-place guards intentionally require an exact match.
            installDirectory = identity.Directory;
            appPath = Path.Combine(installDirectory, "DeskBox.exe");
            string helperPath = PrepareDetachedUpdaterHelper(AppContext.BaseDirectory, UpdateRoot);
            if (!File.Exists(helperPath))
            {
                App.Log("[Update] StartInstallerHelper failed: DeskBox.Updater.exe was not found in the application directory.");
                return AppUpdateInstallResult.Failed("DeskBox.Updater.exe was not found in the application directory.");
            }

            using var helperPin = new UpdatePathPolicy.DirectoryLease(Path.GetDirectoryName(helperPath)!);
            using var helperLock = File.OpenRead(helperPath);
            UpdatePathPolicy.ConfirmFile(helperPath, helperLock);
            using var source = File.OpenRead(Path.Combine(AppContext.BaseDirectory, "DeskBox.Updater.exe"));
            if (!SHA256.HashData(source).AsSpan().SequenceEqual(SHA256.HashData(helperLock)))
                throw new ManagedPathException("Detached updater differs from the installed helper.");
            var startInfo = new ProcessStartInfo
            {
                FileName = helperPath,
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = Path.GetDirectoryName(helperPath) ?? _updateRootPath
            };
            startInfo.ArgumentList.Add("--pid");
            startInfo.ArgumentList.Add(Environment.ProcessId.ToString(CultureInfo.InvariantCulture));
            startInfo.ArgumentList.Add("--installer");
            startInfo.ArgumentList.Add(resolvedInstaller);
            startInfo.ArgumentList.Add("--sha256");
            startInfo.ArgumentList.Add(download.Sha256);
            startInfo.ArgumentList.Add("--app");
            startInfo.ArgumentList.Add(appPath);
            startInfo.ArgumentList.Add("--install-dir");
            startInfo.ArgumentList.Add(installDirectory);
            if (silent)
            {
                AddAutomaticInstallArguments(startInfo, download.Version, appCultureName);
            }

            var result = StartAndMonitorInstaller(startInfo);
            if (result.FailureCode is "hash-invalid" or "publisher-invalid")
            {
                TryDelete(resolvedInstaller);
                ClearLastDownloadedInstaller();
            }
            return result;
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            int? nativeError = ex is System.ComponentModel.Win32Exception win32 ? win32.NativeErrorCode : null;
            App.Log(
                $"[Update] StartInstallerHelper failed: exception={ex.GetType().Name} " +
                $"nativeError={(nativeError?.ToString(CultureInfo.InvariantCulture) ?? "none")} " +
                $"message={ex.Message}");
            if (nativeError is int errorCode && IsPolicyOrSignatureBlockWin32Error(errorCode))
            {
                return AppUpdateInstallResult.PolicyBlocked(ex.Message);
            }

            if (nativeError is 5 or 19 or 32 or 33 or 39 or 65 or 112 or 740 or 1295)
                return AppUpdateInstallResult.Rejected(UpdatePathPolicy.StorageFailure(ex));
            return AppUpdateInstallResult.Failed(ex.Message);
        }
    }

    internal static void AddAutomaticInstallArguments(ProcessStartInfo startInfo, string version, string? appCultureName)
    {
        if (!TryParseVersion(version, out Version target))
            throw new InvalidOperationException("Invalid update version.");

        // Keep --silent first for helpers predating version pinning.
        startInfo.ArgumentList.Add("--silent");
        startInfo.ArgumentList.Add("--target-version");
        startInfo.ArgumentList.Add(target.ToString());
        if (MapAppCultureToInstallerLanguage(appCultureName) is { } language)
        {
            startInfo.ArgumentList.Add("--installer-lang");
            startInfo.ArgumentList.Add(language);
        }
    }

    internal static bool IsPolicyOrSignatureBlockWin32Error(int nativeErrorCode)
    {
        int code = (nativeErrorCode & unchecked((int)0xFFFF0000)) == unchecked((int)0x80070000)
            ? nativeErrorCode & 0xFFFF
            : nativeErrorCode;

        return code switch
        {
            577 => true, // ERROR_INVALID_IMAGE_HASH
            786 => true, // ERROR_ACCESS_DISABLED_NO_SAFER_UI_BY_POLICY
            1260 => true, // ERROR_ACCESS_DISABLED_BY_POLICY
            4551 => true, // ERROR_SYSTEM_INTEGRITY_POLICY_VIOLATION (Smart App Control / WDAC)
            >= 4556 and <= 4559 => true, // ERROR_SYSTEM_INTEGRITY_REPUTATION_*
            >= 4580 and <= 4582 => true, // ERROR_SYSTEM_INTEGRITY_REPUTATION_UNFRIENDLY_FILE / UNATTAINABLE / EXPLICIT_DENY
            8235 => true, // ERROR_DS_REFERRAL (UAC ValidateAdminCodeSignatures)
            _ => false
        };
    }

    /// <summary>
    /// Maps the app's effective UI culture (LocalizationService.CurrentCultureName)
    /// to the installer language names declared in installer/DeskBox.iss — the
    /// exact reverse of InstallLanguageCode in that script, which writes
    /// HKCU\Software\DeskBox\InstallLanguage after each install. Both sides
    /// and the [Languages] sections must be extended together when a language
    /// is added; DeskBox.Updater.KnownInstallerLanguages whitelists the same
    /// names before they reach the installer command line.
    /// </summary>
    internal static string? MapAppCultureToInstallerLanguage(string? appCultureName)
    {
        return appCultureName switch
        {
            LocalizationService.LanguageChinese => "chinesesimplified",
            LocalizationService.LanguageChineseTraditional => "chinesetraditional",
            LocalizationService.LanguageEnglish => "english",
            LocalizationService.LanguageJapanese => "japanese",
            LocalizationService.LanguageGerman => "german",
            LocalizationService.LanguagePortuguese => "brazilianportuguese",
            LocalizationService.LanguageHindi => "hindi",
            LocalizationService.LanguageSpanish => "spanish",
            LocalizationService.LanguageFrench => "french",
            LocalizationService.LanguageArabic => "arabic",
            LocalizationService.LanguageBengali => "bengali",
            LocalizationService.LanguageRussian => "russian",
            LocalizationService.LanguageKorean => "korean",
            LocalizationService.LanguageTurkish => "turkish",
            _ => null,
        };
    }

    internal static bool TryGetInstallDirectory(string? appPath, out string installDirectory)
    {
        installDirectory = string.Empty;
        if (string.IsNullOrWhiteSpace(appPath) || !File.Exists(appPath))
        {
            return false;
        }

        try
        {
            string fullAppPath = Path.GetFullPath(appPath);
            if (!string.Equals(
                    Path.GetFileName(fullAppPath),
                    "DeskBox.exe",
                    StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            string? directory = Path.GetDirectoryName(fullAppPath);
            if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
            {
                return false;
            }

            installDirectory = directory;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    internal static string PrepareDetachedUpdaterHelper(string appDirectory, string updateRootPath)
    {
        string sourceHelperPath = Path.Combine(appDirectory, "DeskBox.Updater.exe");
        if (!File.Exists(sourceHelperPath))
        {
            return sourceHelperPath;
        }

        string helperRoot = UpdatePathPolicy.Child(UpdatePathPolicy.ResolveRoot(updateRootPath), "helper");
        Directory.CreateDirectory(helperRoot);
        using var pin = new UpdatePathPolicy.DirectoryLease(helperRoot);

        // Clean up stale helper directories from previous updates.
        try
        {
            if (Directory.Exists(helperRoot))
            {
                foreach (var oldDir in Directory.GetDirectories(helperRoot))
                {
                    try
                    {
                        ManagedPath.RejectLink(oldDir);
                        Directory.Delete(oldDir, recursive: true);
                    }
                    catch (Exception ex)
                    {
                        App.Log($"[Update] Failed to clean old helper directory '{oldDir}': {ex.Message}");
                    }
                }
            }
        }
        catch (Exception ex)
        {
            App.Log($"[Update] Failed to enumerate helper directories: {ex.Message}");
        }

        string helperDirectory = Path.Combine(
            helperRoot,
            FormattableString.Invariant($"{DateTimeOffset.UtcNow:yyyyMMddHHmmss}-{Environment.ProcessId}-{Guid.NewGuid():N}"));
        Directory.CreateDirectory(helperDirectory);
        using var destination = new UpdatePathPolicy.DirectoryLease(helperDirectory);

        foreach (var sourcePath in Directory.EnumerateFiles(appDirectory, "DeskBox.Updater.*", SearchOption.TopDirectoryOnly))
        {
            string targetPath = Path.Combine(helperDirectory, Path.GetFileName(sourcePath));
            ManagedPath.RejectLink(sourcePath);
            File.Copy(sourcePath, targetPath, overwrite: false);
        }

        return Path.Combine(helperDirectory, "DeskBox.Updater.exe");
    }

    public static string GetCurrentAppVersion()
    {
        return Assembly.GetExecutingAssembly()
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()
            ?.InformationalVersion
            .Split('+')[0] ??
            Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ??
            "0.0.0";
    }

    public static bool IsRemoteVersionNewer(string currentVersion, string remoteVersion)
    {
        if (!TryParseVersion(currentVersion, out var current) ||
            !TryParseVersion(remoteVersion, out var remote))
        {
            return false;
        }

        // Setup and PE files use four fields, the feed normally uses three.
        return (remote.Major, remote.Minor, Math.Max(0, remote.Build), Math.Max(0, remote.Revision))
            .CompareTo((current.Major, current.Minor, Math.Max(0, current.Build), Math.Max(0, current.Revision))) > 0;
    }

    public static bool TryParseVersion(string? value, out Version version)
    {
        version = new Version(0, 0, 0);
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        string normalized = value.Trim();
        if (normalized.StartsWith('v') || normalized.StartsWith('V'))
        {
            normalized = normalized[1..];
        }

        int suffixIndex = normalized.IndexOfAny(['-', '+']);
        if (suffixIndex >= 0)
        {
            normalized = normalized[..suffixIndex];
        }

        return Version.TryParse(normalized, out version!);
    }

    public static bool IsManifestUsable(AppUpdateManifest? manifest)
    {
        return manifest is not null &&
            manifest.SchemaVersion == 1 &&
            !string.IsNullOrWhiteSpace(manifest.Version) &&
            Uri.TryCreate(manifest.DownloadUrl, UriKind.Absolute, out Uri? downloadUri) &&
            IsTrustedInstallerDownloadUri(downloadUri) &&
            (string.IsNullOrWhiteSpace(manifest.Arm64DownloadUrl) ||
                (Uri.TryCreate(manifest.Arm64DownloadUrl, UriKind.Absolute, out Uri? arm64Uri) &&
                    IsTrustedInstallerDownloadUri(arm64Uri)));
    }

    /// <summary>
    /// Fetches the published manifest purely for display surfaces (release
    /// notes, update summary). Unlike <see cref="IsManifestUsable"/>, this
    /// validation only requires the content fields: the installer-pinning
    /// rules exist to protect the download/install path and must not gate
    /// plain text display — that gate is what left Store builds (whose
    /// synthesized manifest carries a ms-windowsstore:// download target)
    /// with an eternally empty release-notes window.
    /// </summary>
    public static async Task<AppUpdateManifest?> FetchContentManifestAsync(
        CancellationToken cancellationToken = default)
    {
        try
        {
            return await FetchContentManifestAsync(DefaultManifestUrl, s_contentHttpClient, cancellationToken);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or IOException)
        {
            return null;
        }
    }

    internal static async Task<AppUpdateManifest?> FetchContentManifestAsync(
        string manifestUrl,
        HttpClient httpClient,
        CancellationToken cancellationToken)
    {
        using var response = await httpClient.GetAsync(manifestUrl, cancellationToken);
        response.EnsureSuccessStatusCode();

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        var manifest = await JsonSerializer.DeserializeAsync(
            stream,
            AppUpdateJsonContext.Default.UpdateManifest,
            cancellationToken);
        if (manifest is { SchemaVersion: 1 } &&
            string.Equals(manifestUrl, DefaultManifestUrl, StringComparison.OrdinalIgnoreCase))
        {
            UpdateSharedBlockedVersions(manifest.BlockedVersions);
        }

        return IsContentManifestUsable(manifest) ? manifest : null;
    }

    internal static bool IsContentManifestUsable(AppUpdateManifest? manifest)
    {
        return manifest is not null &&
            manifest.SchemaVersion == 1 &&
            !string.IsNullOrWhiteSpace(manifest.Version) &&
            manifest.HasReleaseNotesOrUrl;
    }

    /// <summary>
    /// Normalizes a server manifest before handing it to release-notes display
    /// surfaces so an emergency push pause (sentinel version <c>1.0.0</c> with
    /// <c>pushPaused: true</c>) or a rolled-back feed never pollutes the
    /// release-notes header, version rail, or disk cache under <c>1.0.0</c>.
    /// </summary>
    public static AppUpdateManifest NormalizeManifestForReleaseNotes(
        AppUpdateManifest? manifest,
        string currentVersion)
    {
        string safeCurrent = string.IsNullOrWhiteSpace(currentVersion)
            ? GetCurrentAppVersion()
            : currentVersion.Trim();

        if (manifest is null)
        {
            return CreateReleaseNotesOnlyManifest(safeCurrent);
        }

        List<string> blocked = manifest.BlockedVersions is { Count: > 0 }
            ? [.. manifest.BlockedVersions]
            : [];

        bool isSentinelPause =
            manifest.PushPaused ||
            string.Equals(AppUpdateManifest.NormalizeVersionToken(manifest.Version), "1.0.0", StringComparison.OrdinalIgnoreCase);

        if (isSentinelPause)
        {
            string candidatePublic = manifest.PublicVersion?.Trim() ?? string.Empty;
            if (!string.IsNullOrWhiteSpace(candidatePublic) &&
                !string.Equals(AppUpdateManifest.NormalizeVersionToken(candidatePublic), "1.0.0", StringComparison.OrdinalIgnoreCase) &&
                !manifest.IsVersionBlocked(candidatePublic) &&
                (!IsRemoteVersionNewer(candidatePublic, safeCurrent) || manifest.IsVersionBlocked(safeCurrent)))
            {
                return new AppUpdateManifest
                {
                    SchemaVersion = manifest.SchemaVersion,
                    Channel = manifest.Channel,
                    Version = AppUpdateManifest.NormalizeVersionToken(candidatePublic),
                    ReleaseDate = manifest.ReleaseDate,
                    ReleaseNotesUrl = manifest.ReleaseNotesUrl,
                    Summary = new Dictionary<string, string>(manifest.Summary, StringComparer.OrdinalIgnoreCase),
                    ReleaseNotes = new Dictionary<string, string>(manifest.ReleaseNotes, StringComparer.OrdinalIgnoreCase),
                    BlockedVersions = blocked,
                };
            }

            AppUpdateManifest fallback = CreateReleaseNotesOnlyManifest(safeCurrent);
            fallback.BlockedVersions = blocked;
            return fallback;
        }

        if (manifest.IsVersionBlocked(manifest.Version) ||
            (IsRemoteVersionNewer(manifest.Version, safeCurrent) && !manifest.IsVersionBlocked(safeCurrent)))
        {
            AppUpdateManifest fallback = CreateReleaseNotesOnlyManifest(safeCurrent);
            fallback.BlockedVersions = blocked;
            return fallback;
        }

        return manifest;
    }

    public static bool IsVersionBlockedForReleaseNotes(string? version, AppUpdateManifest? activeManifest = null)
    {
        if (string.IsNullOrWhiteSpace(version))
        {
            return true;
        }

        string normalized = AppUpdateManifest.NormalizeVersionToken(version);
        if (string.Equals(normalized, "1.0.0", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (activeManifest is not null && activeManifest.IsVersionBlocked(normalized))
        {
            return true;
        }

        HashSet<string> sharedBlocked = Volatile.Read(ref s_sharedBlockedVersions);
        return sharedBlocked.Contains(normalized);
    }

    /// <summary>
    /// Builds a display-only manifest that resolves notes for an exact
    /// version through the project's GitHub release tag; the release-notes
    /// loader converts github.com tag pages to the API endpoint and caches
    /// the body locally for offline viewing. Used when no full manifest is
    /// reachable or when the published manifest already moved on to a newer
    /// version than the one that needs showing.
    /// </summary>
    public static AppUpdateManifest CreateReleaseNotesOnlyManifest(string version) =>
        CreateReleaseNotesOnlyManifest(version, AppDistributionService.Current);

    internal static AppUpdateManifest CreateReleaseNotesOnlyManifest(string version, AppDistributionService distribution)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(version);
        bool isStore = distribution.IsMicrosoftStore || distribution.IsStorePackageIdentity;
        return new AppUpdateManifest
        {
            Channel = isStore ? "store" : "direct",
            Version = version.Trim(),
            ReleaseNotesUrl = isStore
                ? string.Empty
                : $"https://github.com/Tianyu199509/DeskBox/releases/tag/v{version.Trim()}",
        };
    }

    /// <summary>
    /// The installer may only come from DeskBox's own distribution hosts over
    /// HTTPS. The manifest hash proves integrity but not authenticity: a
    /// compromised feed can serve a malicious installer together with its own
    /// correct hash, so the origin itself has to be pinned.
    /// </summary>
    private static bool IsTrustedInstallerDownloadUri(Uri uri)
    {
        if (!string.Equals(uri.Scheme, "https", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (IsHostOrSubdomain(uri, "deskbox.fun"))
        {
            return true;
        }

        // GitHub hosts third-party repositories, so trusting the whole domain
        // would let a tampered manifest point at any attacker repository with
        // a matching hash. Only this project's own release downloads count;
        // the actual asset bytes arrive via redirect from
        // objects.githubusercontent.com, which the HTTP client follows and
        // which therefore must never be trusted as a manifest origin itself.
        return string.Equals(uri.Host, "github.com", StringComparison.OrdinalIgnoreCase) &&
            uri.AbsolutePath.StartsWith(
                "/Tianyu199509/DeskBox/releases/download/",
                StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsHostOrSubdomain(Uri uri, string domain)
    {
        return uri.Host.Equals(domain, StringComparison.OrdinalIgnoreCase) ||
            uri.Host.EndsWith("." + domain, StringComparison.OrdinalIgnoreCase);
    }

    internal static bool TrySelectInstallerForArchitecture(
        AppUpdateManifest manifest,
        string architectureSuffix)
    {
        if (string.Equals(architectureSuffix, "x64", StringComparison.OrdinalIgnoreCase))
        {
            return IsInstallerDownloadCompatibleWithArchitecture(
                manifest.DownloadUrl,
                architectureSuffix);
        }

        if (!string.Equals(architectureSuffix, "arm64", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(manifest.Arm64DownloadUrl))
        {
            // Backward compatibility for an ARM64-only manifest that already
            // used the primary installer fields.
            return IsInstallerDownloadCompatibleWithArchitecture(
                manifest.DownloadUrl,
                architectureSuffix);
        }

        manifest.DownloadUrl = manifest.Arm64DownloadUrl;
        manifest.Sha256 = manifest.Arm64Sha256;
        manifest.Size = manifest.Arm64Size;
        return IsInstallerDownloadCompatibleWithArchitecture(
            manifest.DownloadUrl,
            architectureSuffix);
    }

    private async Task<AppUpdateManifest?> CreateManifestFromGitHubReleaseAsync(
        GitHubReleaseResponse? release,
        CancellationToken cancellationToken)
    {
        if (release is null || string.IsNullOrWhiteSpace(release.TagName))
        {
            return null;
        }

        // A release object from a proxy or mirror may carry "assets": null;
        // treat it like a release without assets instead of throwing.
        GitHubReleaseAsset[] assets = release.Assets ?? [];
        var installerAsset = assets.FirstOrDefault(IsInstallerAsset);
        if (installerAsset is null || string.IsNullOrWhiteSpace(installerAsset.BrowserDownloadUrl))
        {
            return null;
        }

        string sha256 = ExtractSha256FromDigest(installerAsset.Digest);
        if (string.IsNullOrWhiteSpace(sha256))
        {
            var shaAsset = assets.FirstOrDefault(asset =>
                string.Equals(asset.Name, installerAsset.Name + ".sha256", StringComparison.OrdinalIgnoreCase));
            sha256 = await DownloadSha256FromAssetAsync(shaAsset, cancellationToken);
        }

        if (string.IsNullOrWhiteSpace(sha256))
        {
            return null;
        }

        string version = NormalizeVersionText(release.TagName);
        return new AppUpdateManifest
        {
            SchemaVersion = 1,
            Channel = "stable",
            Version = version,
            DownloadUrl = installerAsset.BrowserDownloadUrl,
            ManualDownloadUrl = DefaultManualDownloadUrl,
            MirrorUrl = DefaultManualDownloadUrl,
            Sha256 = sha256,
            Size = Math.Max(0, installerAsset.Size),
            ReleaseNotesUrl = release.HtmlUrl,
            ReleaseNotes = string.IsNullOrWhiteSpace(release.Body)
                ? []
                : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["en-US"] = release.Body
                },
            Summary = []
        };
    }

    private async Task<string> DownloadSha256FromAssetAsync(GitHubReleaseAsset? shaAsset, CancellationToken cancellationToken)
    {
        if (shaAsset is null ||
            string.IsNullOrWhiteSpace(shaAsset.BrowserDownloadUrl) ||
            !Uri.TryCreate(shaAsset.BrowserDownloadUrl, UriKind.Absolute, out Uri? shaUri) ||
            !IsTrustedInstallerDownloadUri(shaUri))
        {
            return string.Empty;
        }

        using var response = await _httpClient.GetAsync(shaUri, cancellationToken);
        response.EnsureSuccessStatusCode();
        string content = await response.Content.ReadAsStringAsync(cancellationToken);
        return ExtractSha256FromText(content);
    }

    private AppUpdateCheckResult SetLastCheckResult(AppUpdateCheckResult result)
    {
        LastCheckResult = result;
        LastCheckTimeUtc = DateTime.UtcNow;

        // A downloaded installer only stays valid for the version it was
        // downloaded for: a check offering a different version retires it,
        // and so does an up-to-date answer (the running build IS the
        // downloaded one). A periodic re-check offering the SAME version
        // must keep it — that is exactly the downloaded-but-not-yet-
        // installed state the 24h loop would otherwise strand.
        var download = Volatile.Read(ref _download);
        if (download is not null &&
            (IsRetiredByCheck(download, result) || IsKnownBlockedVersion(download.Version)) &&
            ReferenceEquals(Interlocked.CompareExchange(ref _download, null, download), download) &&
            Volatile.Read(ref _transferState) == Idle)
        {
            TryDeleteRetiredInstallerDirectory(download);
        }

        CheckCompleted?.Invoke(result);
        return result;
    }

    private static bool IsRetiredByCheck(VerifiedDownload download, AppUpdateCheckResult? check) =>
        check?.Status == AppUpdateCheckStatus.UpToDate ||
        (check is { IsUpdateAvailable: true, Manifest: { } offer } &&
         (!string.Equals(AppUpdateManifest.NormalizeVersionToken(offer.Version),
             AppUpdateManifest.NormalizeVersionToken(download.Version), StringComparison.OrdinalIgnoreCase) ||
          !string.Equals(NormalizeSha256(offer.Sha256), download.Sha256, StringComparison.OrdinalIgnoreCase)));

    private void RecordBlockedVersions(IReadOnlyCollection<string>? blockedVersions)
    {
        var next = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (blockedVersions is not null)
        {
            foreach (string raw in blockedVersions)
            {
                if (!string.IsNullOrWhiteSpace(raw))
                {
                    next.Add(AppUpdateManifest.NormalizeVersionToken(raw));
                }
            }
        }

        lock (_blockedVersionsGate)
        {
            _cachedBlockedVersions = next;
            try
            {
                if (next.Count == 0)
                {
                    DeskBox.Platform.CustomWidgetStorageFileOps.DeleteFileIfExists(BlockedVersionsPath);
                }
                else
                {
                    Directory.CreateDirectory(UpdateRoot);
                    DeskBox.Platform.CustomWidgetStorageFileOps.ReplaceTextFileAtomically(
                        BlockedVersionsPath,
                        string.Join(Environment.NewLine, next.OrderBy(v => v, StringComparer.OrdinalIgnoreCase)));
                }
            }
            catch (Exception ex)
            {
                App.Log($"[Update] Failed to persist blocked versions: {ex.Message}");
            }
        }

        if (string.Equals(
                Path.GetFullPath(_updateRootPath),
                Path.GetFullPath(DeskBoxDataPathService.Current.UpdatesDirectory),
                StringComparison.OrdinalIgnoreCase))
        {
            UpdateSharedBlockedVersions(next);
        }
    }

    internal bool IsKnownBlockedVersion(string? version)
    {
        if (string.IsNullOrWhiteSpace(version))
        {
            return false;
        }

        string normalized = AppUpdateManifest.NormalizeVersionToken(version);
        lock (_blockedVersionsGate)
        {
            if (_cachedBlockedVersions is null)
            {
                var loaded = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                try
                {
                    if (File.Exists(BlockedVersionsPath))
                    {
                        foreach (string line in File.ReadAllLines(BlockedVersionsPath))
                        {
                            if (!string.IsNullOrWhiteSpace(line))
                            {
                                loaded.Add(AppUpdateManifest.NormalizeVersionToken(line));
                            }
                        }
                    }
                }
                catch
                {
                }

                _cachedBlockedVersions = loaded;
            }

            return _cachedBlockedVersions.Contains(normalized);
        }
    }

    private static void UpdateSharedBlockedVersions(IEnumerable<string>? blockedVersions)
    {
        var next = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (blockedVersions is not null)
        {
            foreach (string raw in blockedVersions)
            {
                if (!string.IsNullOrWhiteSpace(raw))
                {
                    next.Add(AppUpdateManifest.NormalizeVersionToken(raw));
                }
            }
        }

        Volatile.Write(ref s_sharedBlockedVersions, next);
    }

    internal static string GetInstallerFileName(Uri downloadUri, string version)
    {
        string fileName = Path.GetFileName(downloadUri.LocalPath);
        return string.IsNullOrWhiteSpace(fileName) ||
            !fileName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
            ? $"DeskBox_Setup_{SanitizePathSegment(version)}_{CurrentInstallerArchitectureSuffix}.exe"
            : SanitizeFileName(fileName);
    }

    internal static string GetInstallerArchitectureSuffix(Architecture architecture)
    {
        return architecture switch
        {
            Architecture.Arm64 => "arm64",
            Architecture.X64 => "x64",
            _ => string.Empty
        };
    }

    private static string SanitizePathSegment(string value)
    {
        string sanitized = SanitizeFileName(value);
        return string.IsNullOrWhiteSpace(sanitized) ? "latest" : sanitized;
    }

    private static string SanitizeFileName(string value)
    {
        var invalidChars = Path.GetInvalidFileNameChars();
        return string.Concat(value.Select(ch => invalidChars.Contains(ch) ? '_' : ch));
    }

    private static string NormalizeSha256(string sha256)
    {
        return sha256.Replace(" ", string.Empty, StringComparison.Ordinal)
            .Replace("-", string.Empty, StringComparison.Ordinal)
            .Trim()
            .ToUpperInvariant();
    }

    private static bool IsInstallerAsset(GitHubReleaseAsset asset)
    {
        return IsInstallerAssetName(asset.Name, CurrentInstallerArchitectureSuffix);
    }

    internal static bool IsInstallerAssetName(string assetName, string architectureSuffix)
    {
        return !string.IsNullOrWhiteSpace(architectureSuffix) &&
            !string.IsNullOrWhiteSpace(assetName) &&
            assetName.StartsWith("DeskBox_Setup_", StringComparison.OrdinalIgnoreCase) &&
            assetName.EndsWith($"_{architectureSuffix}.exe", StringComparison.OrdinalIgnoreCase);
    }

    internal static bool IsInstallerDownloadCompatibleWithArchitecture(
        string downloadUrl,
        string architectureSuffix)
    {
        if (string.IsNullOrWhiteSpace(architectureSuffix) ||
            !Uri.TryCreate(downloadUrl, UriKind.Absolute, out Uri? uri))
        {
            return false;
        }

        string fileName = Path.GetFileName(uri.LocalPath);
        if (!fileName.StartsWith("DeskBox_Setup_", StringComparison.OrdinalIgnoreCase))
        {
            // Keep compatibility with a server endpoint that returns a
            // redirect or content-disposition filename instead of exposing
            // the final installer name in the URL.
            return true;
        }

        return fileName.EndsWith($"_{architectureSuffix}.exe", StringComparison.OrdinalIgnoreCase);
    }

    private static string ExtractSha256FromDigest(string? digest)
    {
        if (string.IsNullOrWhiteSpace(digest))
        {
            return string.Empty;
        }

        const string prefix = "sha256:";
        string value = digest.Trim();
        if (value.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            value = value[prefix.Length..];
        }

        return IsSha256Hex(value) ? NormalizeSha256(value) : string.Empty;
    }

    private static string ExtractSha256FromText(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        foreach (var token in value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
        {
            string normalized = NormalizeSha256(token);
            if (IsSha256Hex(normalized))
            {
                return normalized;
            }
        }

        return string.Empty;
    }

    private static bool IsSha256Hex(string value)
    {
        return value.Length == 64 && value.All(Uri.IsHexDigit);
    }

    private static string NormalizeVersionText(string value)
    {
        string normalized = value.Trim();
        return normalized.StartsWith('v') || normalized.StartsWith('V')
            ? normalized[1..]
            : normalized;
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
        }
    }

    private sealed class SynchronousProgress<T>(Action<T> handler) : IProgress<T>
    {
        public void Report(T value) => handler(value);
    }

    private sealed class GitHubReleaseResponse
    {
        [JsonPropertyName("tag_name")]
        public string TagName { get; set; } = string.Empty;

        [JsonPropertyName("html_url")]
        public string HtmlUrl { get; set; } = string.Empty;

        [JsonPropertyName("body")]
        public string Body { get; set; } = string.Empty;

        public GitHubReleaseAsset[] Assets { get; set; } = [];
    }

    private sealed class GitHubReleaseAsset
    {
        public string Name { get; set; } = string.Empty;

        [JsonPropertyName("browser_download_url")]
        public string BrowserDownloadUrl { get; set; } = string.Empty;

        public long Size { get; set; }

        public string Digest { get; set; } = string.Empty;
    }

    [JsonSourceGenerationOptions(
        JsonSerializerDefaults.Web,
        GenerationMode = JsonSourceGenerationMode.Metadata,
        PropertyNameCaseInsensitive = true)]
    [JsonSerializable(typeof(AppUpdateManifest), TypeInfoPropertyName = "UpdateManifest")]
    [JsonSerializable(typeof(GitHubReleaseResponse), TypeInfoPropertyName = "GitHubRelease")]
    private sealed partial class AppUpdateJsonContext : JsonSerializerContext
    {
    }
}
