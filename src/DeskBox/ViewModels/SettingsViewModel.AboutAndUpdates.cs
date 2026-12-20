using System.Reflection;
using DeskBox.Models;
using DeskBox.Services;
using Microsoft.UI.Xaml;

namespace DeskBox.ViewModels;

public partial class SettingsViewModel
{
    public string AppVersion =>
        Assembly.GetExecutingAssembly()
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()
            ?.InformationalVersion
            .Split('+')[0] ??
        Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ??
        "1.0.2";
    public string DistributionChannelText => _localizationService.T(IsStoreUpdateDelivery
        ? "Settings.About.Channel.Store"
        : "Settings.About.Channel.Direct");
    public string OfficialWebsiteDisplayText => OfficialWebsiteUrl.Replace("https://", string.Empty).TrimEnd('/');
    public string OfficialWebsiteLink => OfficialWebsiteUrl;
    public string MicrosoftStoreLink => SupportBadgeStoreLinks.Web;
    public string MicrosoftStoreAppLink => SupportBadgeStoreLinks.App;
    public Visibility StoreSupportCardVisibility => IsDirectInstallerUpdateDelivery ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>
    /// Donation QR assets ship only in Direct builds; Store policy forbids
    /// payment QR codes in the package, so every surface that shows one must
    /// collapse under the Store channel.
    /// </summary>
    public Visibility DonationQrCodeVisibility => IsDirectInstallerUpdateDelivery ? Visibility.Visible : Visibility.Collapsed;
    public string OpenSourceRepositoryDisplayText =>
        _localizationService.Format(
            "Settings.About.Developer",
            RepositoryUrl.Replace("https://", string.Empty).Replace("http://", string.Empty).TrimEnd('/'));
    public string AvailableUpdateReleaseNotesUrl => _availableUpdateManifest?.ReleaseNotesUrl ?? string.Empty;
    /// <summary>
    /// Latest manifest returned by a successful check. This is intentionally
    /// separate from the available-update manifest so release notes remain
    /// accessible when the current build is already up to date.
    /// </summary>
    public AppUpdateManifest? LatestUpdateManifest => _availableUpdateManifest ?? _latestUpdateManifest;
    public string ViewReleaseNotesButtonText => _localizationService.T("Settings.Update.ViewReleaseNotes");
    public string ManualUpdateDownloadUrl => GetManualUpdateDownloadUrl(_availableUpdateManifest);
    // Store builds deliver updates through the Store itself; the auto-check
    // toggle has no effect there (the background check short-circuits), so the
    // card folds the same way the install-button card does.
    public Visibility UpdateAutoCheckVisibility =>
        IsDirectInstallerUpdateDelivery ? Visibility.Visible : Visibility.Collapsed;
    public Visibility UpdateAutoDownloadVisibility =>
        IsDirectInstallerUpdateDelivery ? Visibility.Visible : Visibility.Collapsed;
    public Visibility UpdateToastNotificationVisibility =>
        IsDirectInstallerUpdateDelivery ? Visibility.Visible : Visibility.Collapsed;
    public Visibility UpdateRouteSettingsVisibility =>
        IsDirectInstallerUpdateDelivery && UpdateDownloadRoutes.IsChinaRegion() ? Visibility.Visible : Visibility.Collapsed;
    public IReadOnlyList<Uri> DownloadRoutes =>
        _availableUpdateManifest is { } manifest && Uri.TryCreate(manifest.DownloadUrl, UriKind.Absolute, out var origin)
            ? UpdateDownloadRoutes.ForInstaller(manifest, origin, UpdateRouteSettingsVisibility == Visibility.Visible,
                AppUpdateService.CurrentInstallerArchitectureSuffix)
            : [];
    public Visibility SwitchUpdateRouteVisibility =>
        IsDownloadingUpdate && DownloadRoutes.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
    internal Task<bool> SwitchUpdateRouteAsync(string host) => _appUpdateService.SwitchDownloadRouteAsync(host);
    internal string? CurrentDownloadHost { get; private set; }
    private bool _routeRestarted;
    private bool _isOnAboutPage;
    private readonly ServiceDownloadEventOrderGate _serviceDownloadEventGate = new();

    internal sealed class ServiceDownloadEventOrderGate
    {
        private long _completedGeneration;

        public long CaptureProgressGeneration() => Volatile.Read(ref _completedGeneration);

        public bool IsCurrent(long capturedGeneration) =>
            Volatile.Read(ref _completedGeneration) == capturedGeneration;

        public void MarkCompleted() => Interlocked.Increment(ref _completedGeneration);
    }

    public string DistributionChannelAndArchText =>
        $"{DistributionChannelText} · {System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture}";

    /// <summary>
    /// The floating update-activity card (settings page bottom-right, the
    /// PowerToys pattern): visible whenever an update story is live — an
    /// update waiting, a download in flight or finished, or a failure —
    /// until the user dismisses it for this window session, except when
    /// already viewing the About page where the inline update controls live.
    /// </summary>
    public Visibility UpdateActivityCardVisibility =>
        IsDirectInstallerUpdateDelivery &&
        !_isOnAboutPage &&
        !_updateActivityDismissed &&
        (IsCheckingForUpdates ||
         IsDownloadingUpdate ||
         IsUpdateDownloaded ||
         _lastUpdateDownloadFailed ||
         _availableUpdateManifest is not null)
            ? Visibility.Visible : Visibility.Collapsed;

    public void SetIsOnAboutPage(bool isOnAboutPage)
    {
        if (_isOnAboutPage == isOnAboutPage)
        {
            return;
        }

        _isOnAboutPage = isOnAboutPage;
        OnPropertyChanged(nameof(UpdateActivityCardVisibility));
    }

    public void DismissUpdateActivity()
    {
        if (!_updateActivityDismissed)
        {
            _updateActivityDismissed = true;
            OnPropertyChanged(nameof(UpdateActivityCardVisibility));
        }
    }

    /// <summary>
    /// Re-arms the floating card for a fresh window session (dismissals are
    /// per-session, mirroring PowerToys' BeginWindowSession).
    /// </summary>
    public void BeginUpdateActivitySession()
    {
        if (_updateActivityDismissed)
        {
            _updateActivityDismissed = false;
            OnPropertyChanged(nameof(UpdateActivityCardVisibility));
        }
    }

    /// <summary>
    /// Drops the service event subscriptions; the app-scoped update service
    /// outlives this window, so an open window closing must not leak the VM
    /// through them.
    /// </summary>
    public void DetachFromUpdateService()
    {
        _appUpdateService.DownloadProgressChanged -= OnServiceDownloadProgress;
        _appUpdateService.DownloadCompleted -= OnServiceDownloadCompleted;
    }

    private void OnServiceDownloadProgress(AppUpdateDownloadProgress progress)
    {
        long generation = _serviceDownloadEventGate.CaptureProgressGeneration();
        // Background auto-downloads raise progress from a thread-pool thread;
        // mutating observable state from there reaches WinRT bindings
        // off-thread and dies with RPC_E_WRONG_THREAD, so marshal to the
        // VM's UI thread first.
        if (_uiDispatcherQueue is { } queue && !queue.HasThreadAccess)
        {
            queue.TryEnqueue(() => ApplyServiceDownloadProgress(progress, generation));
            return;
        }

        ApplyServiceDownloadProgress(progress, generation);
    }

    private void ApplyServiceDownloadProgress(AppUpdateDownloadProgress progress, long generation)
    {
        if ((_isVmDownloadInFlight && _appUpdateService is not RemoteAppUpdateService) || !_serviceDownloadEventGate.IsCurrent(generation))
        {
            return;
        }

        CurrentDownloadHost = progress.RouteHost;
        _routeRestarted = progress.Restarted;
        _updateBytesReceived = progress.BytesReceived;
        _updateTotalBytes = progress.TotalBytes;
        UpdateProgressValue = progress.Percent;
        if (!IsDownloadingUpdate)
        {
            IsDownloadingUpdate = true;
            UpdateProgressValue = progress.Percent;
            UpdateStatusText = _localizationService.Format(
                "Settings.Update.Status.Downloading",
                _availableUpdateManifest?.Version ?? string.Empty);
            UpdateDetailText = _localizationService.T("Settings.Update.Detail.Downloading");
            // Entering the downloading state flips every computed binding
            // (progress rows, badge, activity card, action buttons); the
            // service-mirror path must notify them all or a settings page
            // that was already open keeps the stale "available" face until
            // the download completes.
            NotifyUpdateActionPropertiesChanged();
        }

        OnPropertyChanged(nameof(UpdateProgressText));
        OnPropertyChanged(nameof(UpdateProgressIsIndeterminate));
    }

    private void OnServiceDownloadCompleted(AppUpdateDownloadResult result)
    {
        _serviceDownloadEventGate.MarkCompleted();
        // Same marshal as the progress handler: the completion event can
        // arrive from the background download's thread.
        if (_uiDispatcherQueue is { } queue && !queue.HasThreadAccess)
        {
            queue.TryEnqueue(() => ApplyServiceDownloadCompleted(result));
            return;
        }

        ApplyServiceDownloadCompleted(result);
    }

    private void ApplyServiceDownloadCompleted(AppUpdateDownloadResult result)
    {
        if (_isVmDownloadInFlight)
        {
            return;
        }

        IsDownloadingUpdate = false;
        if (result.Success)
        {
            _showManualUpdateFallback = false;
            _lastUpdateDownloadFailed = false;
            UpdateProgressValue = 100;
            UpdateStatusText = _localizationService.Format(
                "Settings.Update.Status.Downloaded",
                _availableUpdateManifest?.Version ?? string.Empty);
            UpdateDetailText = _localizationService.T("Settings.Update.Detail.Downloaded");
        }
        else if (result.FailureKind != AppUpdateDownloadFailureKind.Cancelled)
        {
            ApplyDownloadFailure(result);
        }

        NotifyUpdateActionPropertiesChanged();
    }
    public Visibility UpdateProgressVisibility => IsDownloadingUpdate ? Visibility.Visible : Visibility.Collapsed;
    public Visibility UpdateProgressTextVisibility => IsDownloadingUpdate ? Visibility.Visible : Visibility.Collapsed;
    public Visibility UpdateReleaseNotesVisibility =>
        string.IsNullOrWhiteSpace(AvailableUpdateReleaseNotesUrl) ? Visibility.Collapsed : Visibility.Visible;
    public Visibility ManualUpdateFallbackVisibility => CanOpenManualUpdateDownload ? Visibility.Visible : Visibility.Collapsed;
    // Aliases for XAML binding compatibility
    public Visibility UpdateFallbackVisibility => ManualUpdateFallbackVisibility;
    public bool CanOpenUpdateFallback => CanOpenManualUpdateDownload;
    public Visibility InstallUpdateButtonVisibility => IsDirectInstallerUpdateDelivery ? Visibility.Visible : Visibility.Collapsed;
    public Visibility UpdateReminderBadgeVisibility =>
        _availableUpdateManifest is not null ? Visibility.Visible : Visibility.Collapsed;
    /// <summary>
    /// Badge state for the update status card, string-typed for the AOT
    /// binder (see <see cref="Services.UpdateStatusBadgeStates"/>). Store
    /// builds hide the badge: they have no download state machine, so the
    /// amber/red states would be lies.
    /// </summary>
    public string UpdateBadgeStateName => UpdateStatusBadgePolicy.GetStateName(
        IsCheckingForUpdates,
        IsDownloadingUpdate,
        _lastUpdateDownloadFailed,
        _availableUpdateManifest is not null);
    public Visibility UpdateBadgeVisibility =>
        IsDirectInstallerUpdateDelivery ? Visibility.Visible : Visibility.Collapsed;
    public bool CanCheckForUpdates => !IsCheckingForUpdates && !IsDownloadingUpdate;
    public bool CanDownloadUpdate => _availableUpdateManifest is not null && !IsCheckingForUpdates && !IsDownloadingUpdate;
    public bool CanOpenManualUpdateDownload =>
        IsDirectInstallerUpdateDelivery &&
        !string.IsNullOrWhiteSpace(ManualUpdateDownloadUrl) &&
        _showManualUpdateFallback;
    public bool IsAvailableUpdateMandatory =>
        _availableUpdateManifest is { } manifest && manifest.IsMandatoryForVersion(AppVersion);
    public Visibility UpdateMandatoryBadgeVisibility =>
        IsDirectInstallerUpdateDelivery && IsAvailableUpdateMandatory ? Visibility.Visible : Visibility.Collapsed;
    public string UpdateMandatoryBadgeText => _localizationService.T("Settings.Update.MandatoryBadge");
    public string UpdateSummaryText =>
        _availableUpdateManifest?.GetLocalizedSummary(_localizationService.CurrentCultureName) ?? string.Empty;
    public Visibility UpdateSummaryVisibility =>
        IsDirectInstallerUpdateDelivery && !string.IsNullOrWhiteSpace(UpdateSummaryText)
            ? Visibility.Visible : Visibility.Collapsed;
    public bool CanInstallUpdate =>
        IsDirectInstallerUpdateDelivery &&
        !IsCheckingForUpdates &&
        !IsDownloadingUpdate &&
        !string.IsNullOrWhiteSpace(_appUpdateService.LastDownloadedInstallerPath) &&
        File.Exists(_appUpdateService.LastDownloadedInstallerPath);
    public bool CanRetryMissingUpdateDownload =>
        IsDirectInstallerUpdateDelivery &&
        _availableUpdateManifest is not null &&
        !IsUpdateDownloaded &&
        !IsCheckingForUpdates &&
        !IsDownloadingUpdate;
    public string UpdateDownloadActionText => _localizationService.T(IsStoreUpdateDelivery
        ? "Settings.Update.StoreInstall"
        : "Settings.Update.Download");
    public string UpdateFallbackActionText => _localizationService.T("Settings.Update.ManualDownload");
    public bool UpdateProgressIsIndeterminate => IsDownloadingUpdate && _updateTotalBytes is not > 0;
    public string UpdateProgressText => IsStoreUpdateDelivery
        ? FormatStoreUpdateProgress(UpdateProgressValue, UpdateProgressIsIndeterminate)
        : CurrentDownloadHost is { } host
        ? $"{host} · {(_routeRestarted ? _localizationService.T("Settings.Update.RouteRestarted") + " · " : string.Empty)}{DownloadByteProgress}"
        : DownloadByteProgress;
    internal static string FormatStoreUpdateProgress(double percent, bool indeterminate) =>
        indeterminate ? string.Empty : $"{Math.Clamp(percent, 0, 100):0}%";

    private string DownloadByteProgress => _updateTotalBytes is > 0
        ? $"{FormatByteSize(_updateBytesReceived)} / {FormatByteSize(_updateTotalBytes.Value)} · {Math.Clamp(UpdateProgressValue, 0, 100):0}%"
        : FormatByteSize(_updateBytesReceived);

    // One-click update properties
    public bool HasUpdateAvailable => _availableUpdateManifest is not null;
    internal string? DownloadedInstallerPath => _appUpdateService.LastDownloadedInstallerPath;
    public bool IsUpdateDownloaded => File.Exists(DownloadedInstallerPath);
    // Only a button explicitly offering to restart DeskBox grants consent.
    // Checking, retrying, a toast activation and Store updates have other semantics.
    internal string? DirectUpdateButtonVersion =>
        IsDirectInstallerUpdateDelivery && (!_lastUpdateDownloadFailed || IsUpdateDownloaded)
            ? _availableUpdateManifest?.Version
            : null;
    public Visibility UpdateCardVisibility =>
        _availableUpdateManifest is not null || _showManualUpdateFallback
            ? Visibility.Visible : Visibility.Collapsed;
    public string OneClickActionButtonText
    {
        get
        {
            if (IsCheckingForUpdates)
                return _localizationService.T("Settings.Update.Status.Checking");
            if (IsDownloadingUpdate)
                return IsStoreUpdateDelivery
                    ? _localizationService.T("Settings.Update.Status.StoreInstalling")
                    : _localizationService.Format("Settings.Update.Status.Downloading", _availableUpdateManifest?.Version ?? "");
            if (DirectUpdateButtonVersion is not null || IsUpdateDownloaded)
                return _localizationService.T("Settings.Update.OneClick.Install");
            if (_lastUpdateDownloadFailed)
                return _localizationService.T("Settings.Update.OneClick.Retry");
            if (_availableUpdateManifest is not null)
                return IsStoreUpdateDelivery
                    ? UpdateDownloadActionText
                    : _localizationService.Format("Settings.Update.OneClick.UpdateTo", _availableUpdateManifest.Version);
            return _localizationService.T("Settings.Update.Check");
        }
    }
    private bool _updateActionActive;
    public bool IsOneClickActionEnabled => !_updateActionActive && !IsCheckingForUpdates && !IsDownloadingUpdate;
    internal void SetUpdateActionActive(bool active)
    {
        _updateActionActive = active;
        OnPropertyChanged(nameof(IsOneClickActionEnabled));
    }

    private bool IsStoreUpdateDelivery => _appUpdateService.DeliveryKind == AppUpdateDeliveryKind.MicrosoftStore;
    private bool IsDirectInstallerUpdateDelivery => _appUpdateService.DeliveryKind == AppUpdateDeliveryKind.DirectInstaller;

    public void RefreshCachedUpdateState()
    {
        ApplyCachedUpdateResult();
    }

    /// <summary>
    /// Check and download. The caller owns consent to restart DeskBox.
    /// </summary>
    public async Task<AppUpdateDownloadResult?> OneClickUpdateActionAsync()
    {
        if (IsCheckingForUpdates || IsDownloadingUpdate)
        {
            return null;
        }

        // A background auto-download may already own the service's single
        // download slot; entering here anyway would lose the Interlocked
        // race and briefly paint a "cancelled / use manual download"
        // failure over a download that is still running. Mirror the
        // in-progress state instead — the service's completion event
        // settles it.
        (_appUpdateService as RemoteAppUpdateService)?.RefreshState();
        if (_appUpdateService.IsDownloadInProgress)
        {
            IsDownloadingUpdate = true;
            if (_availableUpdateManifest is not null)
            {
                UpdateStatusText = _localizationService.Format(
                    "Settings.Update.Status.Downloading",
                    _availableUpdateManifest.Version);
                UpdateDetailText = _localizationService.T("Settings.Update.Detail.Downloading");
            }

            NotifyUpdateActionPropertiesChanged();
            // Re-probe fresh remote state in case the background download already
            // completed while the cached snapshot still showed in-progress (GH#659).
            (_appUpdateService as RemoteAppUpdateService)?.RefreshState();
            if (!_appUpdateService.IsDownloadInProgress)
            {
                IsDownloadingUpdate = false;
                ApplyCachedUpdateResult();
            }

            return null;
        }

        // If already downloaded, the caller should handle install confirmation.
        if (IsUpdateDownloaded)
        {
            return null;
        }

        // If update is available but not yet downloaded, start downloading.
        if (_availableUpdateManifest is not null)
        {
            return await DownloadAvailableUpdateAsync();
        }

        // Otherwise, check for updates first.
        await CheckForUpdatesAsync();

        // If check found an update, auto-start download for direct installer delivery.
        // Store delivery downloads and installs in a single OS step that closes the app,
        // so let the user see the discovered version and click once more to confirm.
        if (_availableUpdateManifest is not null && !IsUpdateDownloaded && !IsStoreUpdateDelivery)
        {
            return await DownloadAvailableUpdateAsync();
        }

        return null;
    }

    public async Task CheckForUpdatesAsync()
    {
        if (IsCheckingForUpdates || IsDownloadingUpdate)
        {
            return;
        }

        _updateOperationCts?.Cancel();
        var cts = new CancellationTokenSource();
        _updateOperationCts = cts;
        IsCheckingForUpdates = true;
        UpdateStatusText = _localizationService.T("Settings.Update.Status.Checking");
        UpdateDetailText = _localizationService.T("Settings.Update.Detail.Checking");
        NotifyUpdateActionPropertiesChanged();

        try
        {
            var result = await _appUpdateService.CheckForUpdatesAsync(AppVersion, cts.Token);
            // Record-keeping stamp only: the coordinator stores the
            // timestamp and schedules one silent debounced save (no
            // SettingsChanged pass), exactly as the direct write did.
            _maintenanceSettings.RecordUpdateCheck(DateTimeOffset.Now);
            ApplyUpdateCheckResult(result);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            // Restore the previous cached state (or Ready when no check has
            // completed yet) so a cancelled check never leaves "Checking..." stuck.
            UpdateStatusText = _localizationService.T("Settings.Update.Status.Ready");
            UpdateDetailText = GetReadyUpdateDetailText();
            ApplyCachedUpdateResult();
        }
        catch (Exception ex)
        {
            // Deep review R13-2 (D19): without this catch a failed check
            // (IPC refusal, slow-network timeout) left the status row
            // stuck on "checking" forever — the in-process service reports
            // failures as a Failed result, so mirror that here.
            ApplyUpdateCheckResult(new AppUpdateCheckResult(
                DeskBox.Models.AppUpdateCheckStatus.Failed,
                AppVersion,
                errorMessage: ex.Message));
        }
        finally
        {
            IsCheckingForUpdates = false;
            NotifyUpdateActionPropertiesChanged();
        }
    }

    /// <summary>
    /// Raw manifest fetch for the release-notes window. Deliberately skips
    /// every update-UI state mutation <see cref="CheckForUpdatesAsync"/>
    /// performs: the notes button is always visible now, and when no check
    /// has produced a manifest yet the dialog resolves its own lazily.
    /// An in-flight interactive check is awaited and reused rather than
    /// racing a second network round-trip.
    /// </summary>
    public async Task<AppUpdateManifest?> FetchLatestManifestForReleaseNotesAsync(CancellationToken cancellationToken = default)
    {
        for (int i = 0; IsCheckingForUpdates && i < 80; i++)
        {
            await Task.Delay(250, cancellationToken);
        }

        if (LatestUpdateManifest is not null)
        {
            return LatestUpdateManifest;
        }

        try
        {
            var result = await _appUpdateService.CheckForUpdatesAsync(AppVersion, cancellationToken);
            if (result.Manifest is not null && AppUpdateService.IsManifestUsable(result.Manifest))
            {
                return AppUpdateService.NormalizeManifestForReleaseNotes(result.Manifest, AppVersion);
            }

            // Store builds synthesize a ms-windowsstore:// manifest that the
            // installer gate above rejects, and an up-to-date direct check
            // carries no manifest at all; display surfaces still deserve the
            // published notes, so fall back to the content-only manifest.
            var contentManifest = await AppUpdateService.FetchContentManifestAsync(cancellationToken);
            return contentManifest is not null
                ? AppUpdateService.NormalizeManifestForReleaseNotes(contentManifest, AppVersion)
                : null;
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    public async Task<AppUpdateDownloadResult?> DownloadAvailableUpdateAsync()
    {
        if (_availableUpdateManifest is null || IsCheckingForUpdates || IsDownloadingUpdate)
        {
            return null;
        }

        _updateOperationCts?.Cancel();
        var cts = new CancellationTokenSource();
        _updateOperationCts = cts;
        _lastUpdateDownloadFailed = false;
        IsDownloadingUpdate = true;
        UpdateProgressValue = 0;
        _updateBytesReceived = 0;
        _updateTotalBytes = null;
        UpdateStatusText = IsStoreUpdateDelivery
            ? _localizationService.T("Settings.Update.Status.StoreInstalling")
            : _localizationService.Format("Settings.Update.Status.Downloading", _availableUpdateManifest.Version);
        UpdateDetailText = IsStoreUpdateDelivery
            ? _localizationService.T("Settings.Update.Detail.StoreInstalling")
            : _localizationService.T("Settings.Update.Detail.Downloading");
        NotifyUpdateActionPropertiesChanged();

        CurrentDownloadHost = null;
        _routeRestarted = false;
        bool downloadActive = true;
        var progress = new Progress<AppUpdateDownloadProgress>(downloadProgress =>
        {
            if (!downloadActive)
            {
                return;
            }

            CurrentDownloadHost = downloadProgress.RouteHost;
            _routeRestarted = downloadProgress.Restarted;
            _updateBytesReceived = downloadProgress.BytesReceived;
            _updateTotalBytes = downloadProgress.TotalBytes;
            UpdateProgressValue = downloadProgress.Percent;
            OnPropertyChanged(nameof(UpdateProgressText));
            OnPropertyChanged(nameof(UpdateProgressIsIndeterminate));
        });

        try
        {
            _isVmDownloadInFlight = true;
            var result = await _appUpdateService.DownloadUpdateAsync(_availableUpdateManifest, progress, cts.Token);
            if (result.Success && IsStoreUpdateDelivery)
            {
                _availableUpdateManifest = null;
                _showManualUpdateFallback = false;
                UpdateProgressValue = 100;
                UpdateStatusText = _localizationService.T("Settings.Update.Status.StoreInstallComplete");
                UpdateDetailText = _localizationService.T("Settings.Update.Detail.StoreInstallComplete");
                return result;
            }

            if (result.Success && !string.IsNullOrWhiteSpace(result.FilePath))
            {
                // The service recorded the installer path; this branch only
                // owns the presentation state.
                _showManualUpdateFallback = false;
                UpdateProgressValue = 100;
                UpdateStatusText = _localizationService.Format("Settings.Update.Status.Downloaded", _availableUpdateManifest.Version);
                UpdateDetailText = _localizationService.T("Settings.Update.Detail.Downloaded");
                return result;
            }

            ApplyDownloadFailure(result);
            return result;
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            var cancelled = AppUpdateDownloadResult.Failed(AppUpdateDownloadFailureKind.Cancelled);
            ApplyDownloadFailure(cancelled);
            return cancelled;
        }
        catch (Exception ex)
        {
            var failed = AppUpdateDownloadResult.Failed(AppUpdateDownloadFailureKind.Network, ex.Message);
            ApplyDownloadFailure(failed);
            return failed;
        }
        finally
        {
            downloadActive = false;
            _isVmDownloadInFlight = false;
            IsDownloadingUpdate = false;
            NotifyUpdateActionPropertiesChanged();
        }
    }

    public AppUpdateInstallResult StartDownloadedUpdateInstall(string confirmedPath)
    {
        (_appUpdateService as RemoteAppUpdateService)?.RefreshState();
        string? installerPath = _appUpdateService.LastDownloadedInstallerPath;
        if (!CanInstallUpdate || string.IsNullOrWhiteSpace(installerPath) ||
            !string.Equals(confirmedPath, installerPath, StringComparison.OrdinalIgnoreCase))
        {
            App.Log(
                $"[Update] StartDownloadedUpdateInstall blocked: canInstall={CanInstallUpdate} " +
                $"direct={IsDirectInstallerUpdateDelivery} checking={IsCheckingForUpdates} " +
                $"downloading={IsDownloadingUpdate} hasPath={!string.IsNullOrWhiteSpace(installerPath)} " +
                $"fileExists={!string.IsNullOrWhiteSpace(installerPath) && File.Exists(installerPath)}");
            IsDownloadingUpdate = false;
            _lastUpdateDownloadFailed = _availableUpdateManifest is not null;
            _showManualUpdateFallback = IsDirectInstallerUpdateDelivery;
            if (_availableUpdateManifest is not null)
            {
                UpdateStatusText = _localizationService.Format(
                    "Settings.Update.Status.Available",
                    _availableUpdateManifest.Version);
            }

            UpdateDetailText = _localizationService.T("Settings.Update.Detail.DownloadMissing");
            NotifyUpdateActionPropertiesChanged();
            return AppUpdateInstallResult.Failed(_localizationService.T("Settings.Update.Detail.DownloadMissing"));
        }

        AppUpdateInstallResult result;
        try
        {
            result = _appUpdateService.StartInstallerHelper(
                installerPath,
                silent: true,
                appCultureName: _localizationService.CurrentCultureName);
        }
        catch (Exception ex)
        {
            App.Log($"[Update] StartDownloadedUpdateInstall threw exception: {ex}");
            result = AppUpdateInstallResult.Failed(ex.Message);
        }

        if (result.Success)
        {
            _showManualUpdateFallback = false;
            UpdateStatusText = _localizationService.T("Settings.Update.Status.Installing");
            UpdateDetailText = _localizationService.T("Settings.Update.Detail.Installing");
        }
        else
        {
            App.Log($"[Update] StartDownloadedUpdateInstall failed: {result.ErrorMessage ?? "unknown"}");
            _showManualUpdateFallback = IsDirectInstallerUpdateDelivery;
            string localizedError = GetFriendlyInstallFailureText(result.ErrorMessage);
            (_appUpdateService as RemoteAppUpdateService)?.RefreshState();
            if (string.IsNullOrWhiteSpace(_appUpdateService.LastDownloadedInstallerPath))
            {
                _lastUpdateDownloadFailed = _availableUpdateManifest is not null;
                UpdateStatusText = _availableUpdateManifest is not null
                    ? _localizationService.Format("Settings.Update.Status.Available", _availableUpdateManifest.Version)
                    : _localizationService.T("Settings.Update.Status.Failed");
            }
            else
            {
                UpdateStatusText = _localizationService.T("Settings.Update.Status.Failed");
            }

            UpdateDetailText = localizedError;
            result = result.BlockedByPolicy
                ? AppUpdateInstallResult.PolicyBlocked(localizedError)
                : AppUpdateInstallResult.Failed(localizedError);
        }

        NotifyUpdateActionPropertiesChanged();
        return result;
    }

    private void ApplyCachedUpdateResult()
    {
        (_appUpdateService as RemoteAppUpdateService)?.RefreshState();
        if (_appUpdateService.LastCheckResult is { } result)
        {
            ApplyUpdateCheckResult(result);
        }

        if (!_isVmDownloadInFlight)
        {
            bool serviceDownloading = _appUpdateService.IsDownloadInProgress;
            if (IsDownloadingUpdate != serviceDownloading)
            {
                IsDownloadingUpdate = serviceDownloading;
            }

            if (serviceDownloading && _availableUpdateManifest is not null)
            {
                UpdateStatusText = _localizationService.Format(
                    "Settings.Update.Status.Downloading",
                    _availableUpdateManifest.Version);
                UpdateDetailText = _localizationService.T("Settings.Update.Detail.Downloading");
            }
        }

        // A background auto-download may have finished while this surface
        // was closed: the check result alone says "update available" while
        // the button already reads "install". Keep the status text in the
        // downloaded state when the package is on disk.
        if (_availableUpdateManifest is not null && IsUpdateDownloaded)
        {
            IsDownloadingUpdate = false;
            _lastUpdateDownloadFailed = false;
            UpdateStatusText = _localizationService.Format(
                "Settings.Update.Status.Downloaded",
                _availableUpdateManifest.Version);
            UpdateDetailText = _localizationService.T("Settings.Update.Detail.Downloaded");
        }

        NotifyUpdateActionPropertiesChanged();
    }

    private void ApplyUpdateCheckResult(AppUpdateCheckResult result)
    {
        if (result.Manifest is not null && AppUpdateService.IsManifestUsable(result.Manifest))
        {
            _latestUpdateManifest = AppUpdateService.NormalizeManifestForReleaseNotes(result.Manifest, AppVersion);
        }

        // Downloaded-installer lifetime is owned by the service (version-
        // aware invalidation); applying a check result never resets it here,
        // so a periodic re-check cannot strand a downloaded-not-installed
        // update the way the old unconditional clear did.
        if (result.IsUpdateAvailable && result.Manifest is not null)
        {
            _availableUpdateManifest = result.Manifest;
            _showManualUpdateFallback = false;
            _lastUpdateDownloadFailed = false;
            UpdateStatusText = IsStoreUpdateDelivery
                ? _localizationService.T("Settings.Update.Status.StoreAvailable")
                : _localizationService.Format("Settings.Update.Status.Available", result.Manifest.Version);
            UpdateDetailText = _localizationService.T(IsStoreUpdateDelivery
                ? "Settings.Update.Detail.StoreAvailable"
                : "Settings.Update.Detail.Available");
        }
        else if (result.Status == AppUpdateCheckStatus.UpToDate)
        {
            _availableUpdateManifest = null;
            _showManualUpdateFallback = false;
            _lastUpdateDownloadFailed = false;
            UpdateStatusText = _localizationService.T("Settings.Update.Status.UpToDate");
            UpdateDetailText = BuildUpToDateDetailText(result);
        }
        else if (result.Status == AppUpdateCheckStatus.InvalidManifest)
        {
            _availableUpdateManifest = null;
            _showManualUpdateFallback = IsDirectInstallerUpdateDelivery;
            _lastUpdateDownloadFailed = false;
            UpdateStatusText = _localizationService.T("Settings.Update.Status.Failed");
            UpdateDetailText = _localizationService.T("Settings.Update.Detail.InvalidManifest");
        }
        else
        {
            _availableUpdateManifest = null;
            _showManualUpdateFallback = IsDirectInstallerUpdateDelivery;
            _lastUpdateDownloadFailed = false;
            UpdateStatusText = _localizationService.T("Settings.Update.Status.Failed");
            UpdateDetailText = string.IsNullOrWhiteSpace(result.ErrorMessage)
                ? _localizationService.T("Settings.Update.Detail.Failed")
                : GetFriendlyUpdateErrorText(result.ErrorMessage);
        }

        NotifyUpdateActionPropertiesChanged();
    }

    private void ApplyDownloadFailure(AppUpdateDownloadResult result)
    {
        bool isRealFailure = result.FailureKind != AppUpdateDownloadFailureKind.Cancelled;
        _showManualUpdateFallback = IsDirectInstallerUpdateDelivery && isRealFailure;
        _lastUpdateDownloadFailed = isRealFailure;
        UpdateStatusText = _localizationService.T("Settings.Update.Status.Failed");
        UpdateDetailText = result.FailureKind switch
        {
            AppUpdateDownloadFailureKind.Cancelled => _localizationService.T("Settings.Update.Detail.DownloadCancelled"),
            AppUpdateDownloadFailureKind.HashMissing => _localizationService.T("Settings.Update.Detail.HashMissing"),
            AppUpdateDownloadFailureKind.HashMismatch or AppUpdateDownloadFailureKind.SignatureInvalid =>
                _localizationService.T("Settings.Update.Detail.HashMismatch"),
            AppUpdateDownloadFailureKind.InvalidManifest => _localizationService.T("Settings.Update.Detail.InvalidManifest"),
            _ when !string.IsNullOrWhiteSpace(result.ErrorMessage) =>
                GetFriendlyUpdateErrorText(result.ErrorMessage),
            _ => _localizationService.T("Settings.Update.Detail.Failed")
        };
    }

    private string GetFriendlyUpdateErrorText(string errorMessage)
    {
        if (string.IsNullOrWhiteSpace(errorMessage))
        {
            return _localizationService.T("Settings.Update.Detail.Failed");
        }

        if (errorMessage.Contains("STORE_NOT_PACKAGED", StringComparison.OrdinalIgnoreCase))
        {
            return _localizationService.T("Settings.Update.Detail.StoreNotPackaged");
        }

        if (errorMessage.Contains("STORE_CANCELED", StringComparison.OrdinalIgnoreCase))
        {
            return _localizationService.T("Settings.Update.Detail.StoreCanceled");
        }

        if (errorMessage.Contains("STORE_INSTALL_FAILED", StringComparison.OrdinalIgnoreCase))
        {
            return _localizationService.T("Settings.Update.Detail.StoreInstallFailed");
        }

        if (errorMessage.Contains("STORE_UNAVAILABLE", StringComparison.OrdinalIgnoreCase))
        {
            return _localizationService.T("Settings.Update.Detail.StoreUnavailable");
        }

        if (errorMessage.Contains("404", StringComparison.OrdinalIgnoreCase) ||
            errorMessage.Contains("NotFound", StringComparison.OrdinalIgnoreCase) ||
            errorMessage.Contains("Not Found", StringComparison.OrdinalIgnoreCase))
        {
            return _localizationService.T("Settings.Update.Detail.ManifestNotFound");
        }

        if (errorMessage.Contains("403", StringComparison.OrdinalIgnoreCase) ||
            errorMessage.Contains("401", StringComparison.OrdinalIgnoreCase) ||
            errorMessage.Contains("Forbidden", StringComparison.OrdinalIgnoreCase) ||
            errorMessage.Contains("Unauthorized", StringComparison.OrdinalIgnoreCase))
        {
            return _localizationService.T("Settings.Update.Detail.AccessDenied");
        }

        if (errorMessage.Contains("TIMEOUT", StringComparison.OrdinalIgnoreCase) ||
            errorMessage.Contains("timed out", StringComparison.OrdinalIgnoreCase) ||
            errorMessage.Contains("timeout", StringComparison.OrdinalIgnoreCase) ||
            errorMessage.Contains("TaskCanceledException", StringComparison.OrdinalIgnoreCase) ||
            errorMessage.Contains("operation was canceled", StringComparison.OrdinalIgnoreCase))
        {
            return _localizationService.T("Settings.Update.Detail.Timeout");
        }

        if (errorMessage.Contains("NETWORK_UNAVAILABLE", StringComparison.OrdinalIgnoreCase) ||
            errorMessage.Contains("NameResolution", StringComparison.OrdinalIgnoreCase) ||
            errorMessage.Contains("No such host", StringComparison.OrdinalIgnoreCase) ||
            errorMessage.Contains("remote name could not be resolved", StringComparison.OrdinalIgnoreCase) ||
            errorMessage.Contains("无法解析", StringComparison.OrdinalIgnoreCase) ||
            errorMessage.Contains("网络", StringComparison.OrdinalIgnoreCase))
        {
            return _localizationService.T("Settings.Update.Detail.NetworkUnavailable");
        }

        return _localizationService.T("Settings.Update.Detail.Failed");
    }

    private string GetFriendlyInstallFailureText(string? errorMessage)
    {
        if (string.IsNullOrWhiteSpace(errorMessage))
        {
            return _localizationService.T("Settings.Update.InstallStartFailedBody");
        }

        if (errorMessage.Contains("no longer exists", StringComparison.OrdinalIgnoreCase))
        {
            return _localizationService.T("Settings.Update.Detail.DownloadMissing");
        }

        if (errorMessage.Contains("missing verified SHA-256", StringComparison.OrdinalIgnoreCase))
        {
            return _localizationService.T("Settings.Update.Detail.HashMissing");
        }

        if (errorMessage.Contains("signature verification", StringComparison.OrdinalIgnoreCase) ||
            errorMessage.Contains("managed update directory", StringComparison.OrdinalIgnoreCase))
        {
            return _localizationService.T("Settings.Update.Detail.HashMismatch");
        }

        if (errorMessage.Contains("TIMEOUT", StringComparison.OrdinalIgnoreCase) ||
            errorMessage.Contains("timed out", StringComparison.OrdinalIgnoreCase) ||
            errorMessage.Contains("timeout", StringComparison.OrdinalIgnoreCase))
        {
            return _localizationService.T("Settings.Update.Detail.Timeout");
        }

        return _localizationService.T("Settings.Update.InstallStartFailedBody");
    }

    internal static string GetManualUpdateDownloadUrl(AppUpdateManifest? manifest)
    {
        // This action is labelled "Official download". Older manifests may
        // carry a direct cloud-drive link; let the website offer those mirrors.
        _ = manifest;
        return AppUpdateService.DefaultManualDownloadUrl;
    }

    private static string FormatByteSize(long bytes)
    {
        const double KiloByte = 1024d;
        const double MegaByte = KiloByte * 1024d;
        const double GigaByte = MegaByte * 1024d;

        return bytes switch
        {
            >= (long)GigaByte => $"{bytes / GigaByte:0.0} GB",
            >= (long)MegaByte => $"{bytes / MegaByte:0.0} MB",
            >= (long)KiloByte => $"{bytes / KiloByte:0.0} KB",
            _ => $"{Math.Max(0, bytes)} B"
        };
    }

    private void NotifyUpdateActionPropertiesChanged()
    {
        OnPropertyChanged(nameof(CanCheckForUpdates));
        OnPropertyChanged(nameof(CanDownloadUpdate));
        OnPropertyChanged(nameof(CanInstallUpdate));
        OnPropertyChanged(nameof(InstallUpdateButtonVisibility));
        OnPropertyChanged(nameof(UpdateDownloadActionText));
        OnPropertyChanged(nameof(UpdateProgressVisibility));
        OnPropertyChanged(nameof(SwitchUpdateRouteVisibility));
        OnPropertyChanged(nameof(UpdateProgressTextVisibility));
        OnPropertyChanged(nameof(UpdateProgressIsIndeterminate));
        OnPropertyChanged(nameof(UpdateReleaseNotesVisibility));
        OnPropertyChanged(nameof(AvailableUpdateReleaseNotesUrl));
        OnPropertyChanged(nameof(LatestUpdateManifest));
        OnPropertyChanged(nameof(ViewReleaseNotesButtonText));
        OnPropertyChanged(nameof(ManualUpdateDownloadUrl));
        OnPropertyChanged(nameof(CanOpenManualUpdateDownload));
        OnPropertyChanged(nameof(ManualUpdateFallbackVisibility));
        OnPropertyChanged(nameof(CanOpenUpdateFallback));
        OnPropertyChanged(nameof(UpdateFallbackVisibility));
        OnPropertyChanged(nameof(UpdateFallbackActionText));
        OnPropertyChanged(nameof(IsAvailableUpdateMandatory));
        OnPropertyChanged(nameof(UpdateMandatoryBadgeVisibility));
        OnPropertyChanged(nameof(UpdateMandatoryBadgeText));
        OnPropertyChanged(nameof(UpdateSummaryText));
        OnPropertyChanged(nameof(UpdateSummaryVisibility));
        OnPropertyChanged(nameof(UpdateReminderBadgeVisibility));
        OnPropertyChanged(nameof(UpdateProgressText));
        OnPropertyChanged(nameof(UpdateBadgeStateName));
        OnPropertyChanged(nameof(UpdateBadgeVisibility));
        OnPropertyChanged(nameof(UpdateActivityCardVisibility));
        // One-click update properties
        OnPropertyChanged(nameof(HasUpdateAvailable));
        OnPropertyChanged(nameof(IsUpdateDownloaded));
        OnPropertyChanged(nameof(UpdateCardVisibility));
        OnPropertyChanged(nameof(OneClickActionButtonText));
        OnPropertyChanged(nameof(IsOneClickActionEnabled));
    }

    private string GetReadyUpdateDetailText()
    {
        return _localizationService.T(IsStoreUpdateDelivery
            ? "Settings.Update.Detail.StoreReady"
            : "Settings.Update.Detail.Ready");
    }

    /// <summary>
    /// Builds the detail line shown under "当前已是最新版本". Replaces the
    /// old redundant "暂时没有发现可用的新版本" with metadata that actually
    /// carries information: current version, last check time, distribution channel.
    /// </summary>
    private string BuildUpToDateDetailText(AppUpdateCheckResult result)
    {
        string version = string.IsNullOrWhiteSpace(result.CurrentVersion) ? AppVersion : result.CurrentVersion;
        string checkedAt = FormatCheckTime(_appUpdateService.LastCheckTimeUtc);
        string channel = DistributionChannelText;
        return _localizationService.Format("Settings.Update.Detail.CurrentVersion", version, checkedAt, channel);
    }

    private string FormatCheckTime(DateTime? utc)
    {
        if (utc is null)
        {
            return "—";
        }

        DateTime local = utc.Value.ToLocalTime();
        DateTime now = DateTime.Now;
        if (local.Date == now.Date)
        {
            return local.ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture);
        }

        if (local.Year == now.Year)
        {
            return local.ToString("MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture);
        }

        return local.ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture);
    }
}
