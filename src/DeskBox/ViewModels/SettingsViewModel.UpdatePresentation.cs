using DeskBox.Models;
using Microsoft.UI.Xaml;

namespace DeskBox.ViewModels;

public partial class SettingsViewModel
{
    internal AppUpdateManifest? UpdateNotesManifest =>
        IsDirectInstallerUpdateDelivery && _availableUpdateManifest is { } manifest &&
        (manifest.HasReleaseNotesOrUrl || manifest.Summary.Values.Any(s => !string.IsNullOrWhiteSpace(s)))
            ? manifest : null;
    public string UpdateNotesTitle =>
        _localizationService.Format("Settings.Update.NotesTitle", UpdateNotesManifest?.Version ?? string.Empty);
    public string UpdateSummaryText => UpdateNotesManifest is { } manifest
        ? UpdateNotesPreview.Create(manifest, _localizationService.CurrentCultureName)
        : string.Empty;
    public Visibility UpdateSummaryVisibility => UpdateNotesManifest is null ? Visibility.Collapsed : Visibility.Visible;
    public Visibility UpdateHistoryButtonVisibility => UpdateNotesManifest is null ? Visibility.Visible : Visibility.Collapsed;
    public Visibility UpdatePrimaryActionVisibility =>
        IsExternalUpdateDelivery || IsDownloadingUpdate || IsCheckingForUpdates ? Visibility.Collapsed : Visibility.Visible;

    public bool UpdateProgressIsIndeterminate => IsDownloadingUpdate && _updateTotalBytes is not > 0;
    public string UpdateRouteText => (CurrentDownloadHost ?? DownloadRoutes.FirstOrDefault()?.Host) switch
    {
        "github.com" => "GitHub",
        null or "" => _localizationService.T("Settings.Update.SwitchRoute"),
        string host => host
    };
    public string UpdatePercentText => FormatStoreUpdateProgress(UpdateProgressValue, UpdateProgressIsIndeterminate);
    public string UpdateTransferText => IsStoreUpdateDelivery ? string.Empty :
        (_routeRestarted ? _localizationService.T("Settings.Update.RouteRestarted") + " · " : string.Empty) +
        (_updateTotalBytes is > 0
            ? $"{FormatByteSize(_updateBytesReceived)} / {FormatByteSize(_updateTotalBytes.Value)}"
            : FormatByteSize(_updateBytesReceived));
    // The floating activity card still has a single progress line.
    public string UpdateProgressText => IsStoreUpdateDelivery ? UpdatePercentText :
        (CurrentDownloadHost is { } host ? host + " · " : string.Empty) +
        UpdateTransferText + (UpdateProgressIsIndeterminate ? string.Empty : " · " + UpdatePercentText);
    internal static string FormatStoreUpdateProgress(double percent, bool indeterminate) =>
        indeterminate ? string.Empty : $"{Math.Clamp(percent, 0, 100):0}%";

    private void NotifyTransferChanged()
    {
        OnPropertyChanged(nameof(UpdateRouteText));
        OnPropertyChanged(nameof(UpdateTransferText));
        OnPropertyChanged(nameof(UpdatePercentText));
        OnPropertyChanged(nameof(UpdateProgressText));
        OnPropertyChanged(nameof(UpdateProgressIsIndeterminate));
    }

    private void SetDownloadingText()
    {
        UpdateStatusText = IsStoreUpdateDelivery
            ? _localizationService.T("Settings.Update.Status.StoreInstalling")
            : _localizationService.Format("Settings.Update.Status.Downloading", _availableUpdateManifest?.Version ?? string.Empty);
        UpdateDetailText = IsStoreUpdateDelivery
            ? _localizationService.T("Settings.Update.Detail.StoreInstalling")
            : _localizationService.T("Settings.Update.Detail.Downloading");
    }
}
