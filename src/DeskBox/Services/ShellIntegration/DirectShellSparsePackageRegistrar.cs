using System.Xml;
using DeskBox.Platform;

namespace DeskBox.Services.ShellIntegration;

public sealed record RegisteredSparsePackageInfo(
    string PackageFullName,
    Version Version,
    string? ExternalLocationPath);

public readonly record struct SparseDeploymentOutcome(
    bool Succeeded,
    int HResult,
    string? ErrorText);

public interface IDirectSparsePackageBackend
{
    IReadOnlyList<RegisteredSparsePackageInfo> FindCurrentUserPackages(string packageIdentityName);
    Task<SparseDeploymentOutcome> RegisterSparsePackageAsync(
        Uri msixFileUri,
        Uri externalLocationUri,
        CancellationToken cancellationToken);
    Task<SparseDeploymentOutcome> RemovePackageAsync(
        string packageFullName,
        CancellationToken cancellationToken);
}

public enum SparsePackageReconcileStatus
{
    SkippedStoreChannel,
    DisabledUnregistered,
    DisabledRemoved,
    MissingPayload,
    UnsignedOrUntrustedPayload,
    AlreadyUpToDate,
    RegisteredOrUpdated,
    DeploymentSkippedExpectedEnvironmentError,
    DeploymentFailed,
}

public sealed record SparsePackageReconcileResult(
    SparsePackageReconcileStatus Status,
    int HResult = 0,
    string? Detail = null);

/// <summary>
/// Idempotently registers or updates the Direct-channel external-location Sparse MSIX
/// (<c>TianyuZhu.DeskBox.Shell</c>) from inside the interactive user session without
/// giving <c>DeskBox.exe</c> itself package identity.
/// </summary>
public sealed class DirectShellSparsePackageRegistrar
{
    // Expected non-fatal HRESULTs in unsigned dev builds, locked-down sideloading policies,
    // or environments without the Certum root cached yet.
    private static readonly HashSet<int> ExpectedNonFatalHResults =
    [
        unchecked((int)0x800B0100), // TRUST_E_NOSIGNATURE
        unchecked((int)0x800B0109), // CERT_E_UNTRUSTEDROOT
        unchecked((int)0x800B010A), // CERT_E_CHAINING
        unchecked((int)0x80073CFF), // ERROR_INSTALL_PACKAGE_NOT_FOUND / sideloading blocked
        unchecked((int)0x80073CF0), // ERROR_INSTALL_OPEN_PACKAGE_FAILED
        unchecked((int)0x80073CF3), // ERROR_INSTALL_RESOLVE_DEPENDENCY_FAILED
        unchecked((int)0x80073CF9), // ERROR_INSTALL_FAILED
        unchecked((int)0x80073D0A), // ERROR_INSTALL_FIREWALL_SERVICE_NOT_RUNNING
    ];

    private readonly SemaphoreSlim _reconcileGate = new(1, 1);
    private readonly AppDistributionService _distribution;
    private readonly IDirectSparsePackageBackend _backend;
    private readonly Func<string, OfficialPackageSignatureCheckResult> _signatureVerifier;
    private readonly Func<string, Version?> _msixVersionReader;
    private readonly Action<string>? _log;

    public DirectShellSparsePackageRegistrar(
        AppDistributionService distribution,
        IDirectSparsePackageBackend? backend = null,
        Action<string>? log = null)
        : this(
            distribution,
            backend ?? new WinRtPackageManagerSparseBackend(),
            ShellIntegrationFileOps.VerifyOfficialSignedPackageFile,
            TryReadMsixIdentityVersion,
            log)
    {
    }

    internal DirectShellSparsePackageRegistrar(
        AppDistributionService distribution,
        IDirectSparsePackageBackend backend,
        Func<string, OfficialPackageSignatureCheckResult> signatureVerifier,
        Func<string, Version?> msixVersionReader,
        Action<string>? log = null)
    {
        ArgumentNullException.ThrowIfNull(distribution);
        ArgumentNullException.ThrowIfNull(backend);
        ArgumentNullException.ThrowIfNull(signatureVerifier);
        ArgumentNullException.ThrowIfNull(msixVersionReader);
        _distribution = distribution;
        _backend = backend;
        _signatureVerifier = signatureVerifier;
        _msixVersionReader = msixVersionReader;
        _log = log;
    }

    public async Task<SparsePackageReconcileResult> ReconcileAsync(
        bool enabled,
        string applicationDirectory,
        CancellationToken cancellationToken = default)
    {
        if (_distribution.IsMicrosoftStore || _distribution.IsStorePackageIdentity)
        {
            return new SparsePackageReconcileResult(SparsePackageReconcileStatus.SkippedStoreChannel);
        }

        await _reconcileGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            IReadOnlyList<RegisteredSparsePackageInfo> existing = _backend.FindCurrentUserPackages(
                ShellContextMenuConstants.DirectSparsePackageIdentityName);

            if (!enabled)
            {
                if (existing.Count == 0)
                {
                    return new SparsePackageReconcileResult(SparsePackageReconcileStatus.DisabledUnregistered);
                }

                foreach (RegisteredSparsePackageInfo pkg in existing)
                {
                    SparseDeploymentOutcome removeOutcome = await _backend
                        .RemovePackageAsync(pkg.PackageFullName, cancellationToken)
                        .ConfigureAwait(false);
                    if (!removeOutcome.Succeeded)
                    {
                        _log?.Invoke(
                            $"[ShellMenu] Sparse package removal left dormant '{pkg.PackageFullName}' " +
                            $"(hr=0x{removeOutcome.HResult:X8}: {removeOutcome.ErrorText ?? "none"}).");
                    }
                    else
                    {
                        _log?.Invoke($"[ShellMenu] Unregistered Sparse package '{pkg.PackageFullName}'.");
                    }
                }

                return new SparsePackageReconcileResult(SparsePackageReconcileStatus.DisabledRemoved);
            }

            if (string.IsNullOrWhiteSpace(applicationDirectory) || !Directory.Exists(applicationDirectory))
            {
                return new SparsePackageReconcileResult(SparsePackageReconcileStatus.MissingPayload, Detail: "missing-app-dir");
            }

            string normalizedAppDir = NormalizeDirectoryPath(applicationDirectory);
            string msixPath = Path.Combine(normalizedAppDir, ShellContextMenuConstants.DirectSparseMsixFileName);
            string dllPath = Path.Combine(normalizedAppDir, ShellContextMenuConstants.ShellExtensionDllFileName);
            if (!File.Exists(msixPath) || !File.Exists(dllPath))
            {
                return new SparsePackageReconcileResult(SparsePackageReconcileStatus.MissingPayload, Detail: "missing-msix-or-dll");
            }

            OfficialPackageSignatureCheckResult sigCheck = _signatureVerifier(msixPath);
            if (!sigCheck.IsTrustedOfficialRelease)
            {
                _log?.Invoke(
                    $"[ShellMenu] Skipping Sparse MSIX registration because '{ShellContextMenuConstants.DirectSparseMsixFileName}' " +
                    $"is not signed with the official release certificate ({sigCheck.FailureReason}).");
                return new SparsePackageReconcileResult(
                    SparsePackageReconcileStatus.UnsignedOrUntrustedPayload,
                    sigCheck.WinTrustStatus,
                    sigCheck.FailureReason);
            }

            Version? targetVersion = _msixVersionReader(msixPath);
            if (targetVersion is not null &&
                existing.Count == 1 &&
                existing[0].Version == targetVersion &&
                !string.IsNullOrWhiteSpace(existing[0].ExternalLocationPath) &&
                string.Equals(
                    NormalizeDirectoryPath(existing[0].ExternalLocationPath!),
                    normalizedAppDir,
                    StringComparison.OrdinalIgnoreCase))
            {
                return new SparsePackageReconcileResult(
                    SparsePackageReconcileStatus.AlreadyUpToDate,
                    Detail: existing[0].PackageFullName);
            }

            Uri msixUri = new(msixPath, UriKind.Absolute);
            Uri externalLocationUri = new(
                normalizedAppDir + Path.DirectorySeparatorChar,
                UriKind.Absolute);

            SparseDeploymentOutcome outcome = await _backend
                .RegisterSparsePackageAsync(msixUri, externalLocationUri, cancellationToken)
                .ConfigureAwait(false);
            if (outcome.Succeeded)
            {
                _log?.Invoke(
                    $"[ShellMenu] Registered Sparse package '{ShellContextMenuConstants.DirectSparsePackageIdentityName}' " +
                    $"version={targetVersion?.ToString() ?? "unknown"} externalLocation='{normalizedAppDir}'.");
                return new SparsePackageReconcileResult(SparsePackageReconcileStatus.RegisteredOrUpdated);
            }

            if (ExpectedNonFatalHResults.Contains(outcome.HResult))
            {
                _log?.Invoke(
                    $"[ShellMenu] Sparse MSIX registration skipped cleanly (hr=0x{outcome.HResult:X8}: " +
                    $"{outcome.ErrorText ?? "expected environment policy"}).");
                return new SparsePackageReconcileResult(
                    SparsePackageReconcileStatus.DeploymentSkippedExpectedEnvironmentError,
                    outcome.HResult,
                    outcome.ErrorText);
            }

            _log?.Invoke(
                $"[ShellMenu] Sparse MSIX registration failed (hr=0x{outcome.HResult:X8}: " +
                $"{outcome.ErrorText ?? "unknown"}).");
            return new SparsePackageReconcileResult(
                SparsePackageReconcileStatus.DeploymentFailed,
                outcome.HResult,
                outcome.ErrorText);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _log?.Invoke($"[ShellMenu] Sparse MSIX reconcile unexpected error: {ex.Message}");
            return new SparsePackageReconcileResult(
                SparsePackageReconcileStatus.DeploymentFailed,
                ex.HResult,
                ex.Message);
        }
        finally
        {
            _reconcileGate.Release();
        }
    }

    public static bool TryHandleUninstallCli(string[]? args, out int exitCode)
    {
        exitCode = 0;
        if (args is null || args.Length == 0)
        {
            return false;
        }

        bool matched = false;
        bool removeForAllUsers = false;
        foreach (string raw in args)
        {
            string token = raw.Trim().Trim('"');
            if (string.Equals(token, ShellContextMenuConstants.UnregisterSparseMsixArgument, StringComparison.OrdinalIgnoreCase))
            {
                matched = true;
            }
            else if (string.Equals(token, "--all-users", StringComparison.OrdinalIgnoreCase))
            {
                removeForAllUsers = true;
            }
        }

        if (!matched)
        {
            return false;
        }

        try
        {
            using var hardExitWatchdog = new Timer(
                static _ => Environment.Exit(0),
                state: null,
                dueTime: TimeSpan.FromSeconds(15),
                period: Timeout.InfiniteTimeSpan);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(12));
            UnregisterOwnedSparsePackagesAsync(AppContext.BaseDirectory, removeForAllUsers, cts.Token)
                .GetAwaiter()
                .GetResult();
        }
        catch
        {
            // Non-fatal: uninstaller must never block or fail if AppXSvc is disabled or unavailable.
        }

        return true;
    }

    private static async Task UnregisterOwnedSparsePackagesAsync(
        string? installDirectory,
        bool removeForAllUsers,
        CancellationToken cancellationToken)
    {
        string? normalizedInstallDir = string.IsNullOrWhiteSpace(installDirectory)
            ? null
            : NormalizeDirectoryPath(installDirectory);

        var manager = new Windows.Management.Deployment.PackageManager();
        var targets = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        void CollectMatching(IEnumerable<Windows.ApplicationModel.Package> packages)
        {
            foreach (Windows.ApplicationModel.Package pkg in packages)
            {
                Windows.ApplicationModel.PackageId id = pkg.Id;
                if (!string.Equals(
                        id.Name,
                        ShellContextMenuConstants.DirectSparsePackageIdentityName,
                        StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                string? extPath = null;
                try
                {
                    extPath = pkg.EffectiveExternalPath;
                    if (string.IsNullOrWhiteSpace(extPath))
                    {
                        extPath = pkg.EffectivePath;
                    }
                }
                catch
                {
                }

                bool isOwnedOrOrphaned =
                    string.IsNullOrWhiteSpace(extPath) ||
                    normalizedInstallDir is null ||
                    !Directory.Exists(extPath) ||
                    string.Equals(
                        NormalizeDirectoryPath(extPath),
                        normalizedInstallDir,
                        StringComparison.OrdinalIgnoreCase);

                if (isOwnedOrOrphaned)
                {
                    targets[id.FullName] = id.Name;
                }
            }
        }

        string? userSid = System.Security.Principal.WindowsIdentity.GetCurrent().User?.Value;
        if (!string.IsNullOrWhiteSpace(userSid))
        {
            try
            {
                CollectMatching(manager.FindPackagesForUser(userSid));
            }
            catch
            {
            }
        }

        if (removeForAllUsers)
        {
            try
            {
                CollectMatching(manager.FindPackages());
            }
            catch
            {
            }
        }

        var uninstallBackend = new WinRtSparsePackageUninstallBackend(manager);
        foreach ((string fullName, string packageName) in targets)
        {
            await RemoveOwnedPackageWithCrossAdminFallbackAsync(
                uninstallBackend,
                fullName,
                packageName,
                removeForAllUsers,
                cancellationToken).ConfigureAwait(false);
        }
    }

    internal interface ISparsePackageUninstallBackend
    {
        Task<bool> TryRemovePackageAllUsersAsync(string packageFullName, CancellationToken cancellationToken);
        IReadOnlyList<string> FindPackageUserSids(string packageFullName);
        Task<bool> TryCleanupPackageForUserAsync(
            string packageName,
            string userSecurityId,
            CancellationToken cancellationToken);
        Task<bool> TryRemovePackageCurrentUserAsync(string packageFullName, CancellationToken cancellationToken);
    }

    internal static async Task RemoveOwnedPackageWithCrossAdminFallbackAsync(
        ISparsePackageUninstallBackend backend,
        string fullName,
        string packageName,
        bool removeForAllUsers,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(backend);
        cancellationToken.ThrowIfCancellationRequested();

        if (!removeForAllUsers)
        {
            _ = await backend.TryRemovePackageCurrentUserAsync(fullName, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (await backend.TryRemovePackageAllUsersAsync(fullName, cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        // Cross-admin fallback: when an elevated admin runs --all-users uninstall for a Sparse
        // MSIX that was registered per-user by a standard user account, RemoveForAllUsers can
        // fail with 0x80073CF1 because the package is not staged for the admin account. Enumerate
        // every user SID associated with fullName and clean it up explicitly.
        foreach (string targetUserSid in backend.FindPackageUserSids(fullName))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(targetUserSid))
            {
                continue;
            }

            _ = await backend
                .TryCleanupPackageForUserAsync(packageName, targetUserSid, cancellationToken)
                .ConfigureAwait(false);
        }

        _ = await backend.TryRemovePackageCurrentUserAsync(fullName, cancellationToken).ConfigureAwait(false);
    }

    private sealed class WinRtSparsePackageUninstallBackend(Windows.Management.Deployment.PackageManager manager)
        : ISparsePackageUninstallBackend
    {
        public async Task<bool> TryRemovePackageAllUsersAsync(
            string packageFullName,
            CancellationToken cancellationToken)
        {
            try
            {
                Windows.Management.Deployment.DeploymentResult result = await manager
                    .RemovePackageAsync(
                        packageFullName,
                        Windows.Management.Deployment.RemovalOptions.RemoveForAllUsers)
                    .AsTask(cancellationToken)
                    .ConfigureAwait(false);
                return (result.ExtendedErrorCode?.HResult ?? 0) == 0;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                return false;
            }
        }

        public IReadOnlyList<string> FindPackageUserSids(string packageFullName)
        {
            var sids = new List<string>();
            try
            {
                foreach (Windows.Management.Deployment.PackageUserInformation userInfo in manager.FindUsers(packageFullName))
                {
                    if (!string.IsNullOrWhiteSpace(userInfo.UserSecurityId))
                    {
                        sids.Add(userInfo.UserSecurityId);
                    }
                }
            }
            catch
            {
            }

            return sids;
        }

        public async Task<bool> TryCleanupPackageForUserAsync(
            string packageName,
            string userSecurityId,
            CancellationToken cancellationToken)
        {
            try
            {
                Windows.Management.Deployment.DeploymentResult result = await manager
                    .CleanupPackageForUserAsync(packageName, userSecurityId)
                    .AsTask(cancellationToken)
                    .ConfigureAwait(false);
                return (result.ExtendedErrorCode?.HResult ?? 0) == 0;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                return false;
            }
        }

        public async Task<bool> TryRemovePackageCurrentUserAsync(
            string packageFullName,
            CancellationToken cancellationToken)
        {
            try
            {
                Windows.Management.Deployment.DeploymentResult result = await manager
                    .RemovePackageAsync(packageFullName)
                    .AsTask(cancellationToken)
                    .ConfigureAwait(false);
                return (result.ExtendedErrorCode?.HResult ?? 0) == 0;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                return false;
            }
        }
    }

    internal static Version? TryReadMsixIdentityVersion(string msixFilePath)
    {
        try
        {
            using System.IO.Compression.ZipArchive archive = System.IO.Compression.ZipFile.OpenRead(msixFilePath);
            System.IO.Compression.ZipArchiveEntry? entry = archive.GetEntry("AppxManifest.xml");
            if (entry is null)
            {
                return null;
            }

            using Stream stream = entry.Open();
            var settings = new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null,
            };
            using var reader = XmlReader.Create(stream, settings);
            while (reader.Read())
            {
                if (reader.NodeType == XmlNodeType.Element &&
                    string.Equals(reader.LocalName, "Identity", StringComparison.Ordinal))
                {
                    string? rawVersion = reader.GetAttribute("Version");
                    if (Version.TryParse(rawVersion, out Version? parsed))
                    {
                        return parsed;
                    }

                    return null;
                }
            }
        }
        catch
        {
        }

        return null;
    }

    private static string NormalizeDirectoryPath(string path) =>
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(path.Trim()));

    private sealed class WinRtPackageManagerSparseBackend : IDirectSparsePackageBackend
    {
        public IReadOnlyList<RegisteredSparsePackageInfo> FindCurrentUserPackages(string packageIdentityName)
        {
            var list = new List<RegisteredSparsePackageInfo>();
            try
            {
                string? userSid = System.Security.Principal.WindowsIdentity.GetCurrent().User?.Value;
                if (string.IsNullOrWhiteSpace(userSid))
                {
                    return list;
                }

                var manager = new Windows.Management.Deployment.PackageManager();
                foreach (Windows.ApplicationModel.Package pkg in manager.FindPackagesForUser(userSid))
                {
                    Windows.ApplicationModel.PackageId id = pkg.Id;
                    if (!string.Equals(id.Name, packageIdentityName, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    Windows.ApplicationModel.PackageVersion v = id.Version;
                    var version = new Version(v.Major, v.Minor, v.Build, v.Revision);
                    string? externalPath = null;
                    try
                    {
                        externalPath = pkg.EffectiveExternalPath;
                        if (string.IsNullOrWhiteSpace(externalPath))
                        {
                            externalPath = pkg.EffectivePath;
                        }
                    }
                    catch
                    {
                    }

                    list.Add(new RegisteredSparsePackageInfo(id.FullName, version, externalPath));
                }
            }
            catch
            {
            }

            return list;
        }

        public async Task<SparseDeploymentOutcome> RegisterSparsePackageAsync(
            Uri msixFileUri,
            Uri externalLocationUri,
            CancellationToken cancellationToken)
        {
            try
            {
                var manager = new Windows.Management.Deployment.PackageManager();
                var options = new Windows.Management.Deployment.AddPackageOptions
                {
                    ExternalLocationUri = externalLocationUri,
                };
                Windows.Management.Deployment.DeploymentResult result = await manager
                    .AddPackageByUriAsync(msixFileUri, options)
                    .AsTask(cancellationToken)
                    .ConfigureAwait(false);
                if (result.IsRegistered)
                {
                    return new SparseDeploymentOutcome(true, 0, null);
                }

                int hr = result.ExtendedErrorCode?.HResult ?? unchecked((int)0x80004005);
                return new SparseDeploymentOutcome(false, hr, result.ErrorText);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                return new SparseDeploymentOutcome(false, ex.HResult, ex.Message);
            }
        }

        public async Task<SparseDeploymentOutcome> RemovePackageAsync(
            string packageFullName,
            CancellationToken cancellationToken)
        {
            try
            {
                var manager = new Windows.Management.Deployment.PackageManager();
                Windows.Management.Deployment.DeploymentResult result = await manager
                    .RemovePackageAsync(packageFullName)
                    .AsTask(cancellationToken)
                    .ConfigureAwait(false);
                int hr = result.ExtendedErrorCode?.HResult ?? 0;
                return new SparseDeploymentOutcome(hr == 0, hr, result.ErrorText);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                return new SparseDeploymentOutcome(false, ex.HResult, ex.Message);
            }
        }
    }
}
