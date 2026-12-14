using DeskBox.Models;
using DeskBox.Services;
using Microsoft.UI.Xaml;

namespace DeskBox.ViewModels;

public partial class SettingsViewModel
{
    public Visibility StartupPreferenceVisibility => _startupDetails?.Preference is not null
        ? Visibility.Visible : Visibility.Collapsed;

    public bool CanChooseStartupPreference => _startupDetails is
        { Preference: not null, ConflictingExecutable: null,
          State: StartupRegistrationState.Enabled or StartupRegistrationState.NotRegistered };

    public int StartupPreferenceIndex
    {
        get => (int)(_startupDetails?.Preference ?? StartupPreference.Automatic);
        set
        {
            if (!CanChooseStartupPreference || value == StartupPreferenceIndex ||
                !Enum.IsDefined((StartupPreference)value) || _isApplyingSettingsSnapshot || _isDisposed)
                return;
            _ = UpdateStartupAsync(() => _appActions.SetStartupPreferenceAsync((StartupPreference)value));
        }
    }

    public Visibility StartupRepairVisibility => _startupDetails is { Preference: not null, ConflictingExecutable: null } &&
        (_autoStartState is StartupRegistrationState.Enabled or StartupRegistrationState.PathMismatch ||
            (_autoStartState == StartupRegistrationState.NotRegistered && _autoStartPreferenceAtLoad == true))
            ? Visibility.Visible : Visibility.Collapsed;

    public string StartupHealthSummary
    {
        get
        {
            if (_startupDetails?.LastStartup is { RecommendCompatibility: true } &&
                _startupDetails.EffectiveMode == StartupMode.ScheduledTask)
                return _localizationService.T("Settings.AutoStart.RecommendCompatible");
            return _startupDetails?.EffectiveMode switch
            {
                StartupMode.ScheduledTask => _localizationService.T("Settings.AutoStart.Mode.ScheduledTask"),
                StartupMode.Standard => _localizationService.T("Settings.AutoStart.Mode.Standard"),
                _ => AutoStart ? _localizationService.T("Common.On") : _localizationService.T("Common.Off")
            };
        }
    }

    public string StartupHealthDetails
    {
        get
        {
            var lines = new List<string>();
            if (_startupDetails?.RegisteredExecutable is { } path) lines.Add(path);
            if (_startupDetails?.LastStartup is { } attempt)
            {
                string outcome = attempt.Stage == StartupStage.Ready
                    ? _localizationService.T("Common.Done")
                    : _localizationService.T("Settings.AutoStart.Incomplete");
                lines.Add(_localizationService.T("Settings.AutoStart.Last") + " · " +
                    attempt.StartedUtc.ToLocalTime().ToString("g") + " · " + outcome);
                if (attempt.FirstVisibleMs is { } first && !attempt.Hidden)
                    lines.Add(_localizationService.Format("Settings.AutoStart.FirstVisible", first));
                if (attempt.FirstReadyMs is { } usable && !attempt.Hidden)
                    lines.Add(_localizationService.Format("Settings.AutoStart.FirstReady", usable));
                if (attempt.Hidden)
                    lines.Add(_localizationService.T("Settings.AutoStart.Hidden"));
                if (attempt.Stage != StartupStage.Ready) lines.Add(attempt.Stage.ToString());
            }
            else lines.Add(_localizationService.T("Settings.AutoStart.NoHistory"));
            if (_startupDetails is { LastTaskRunLocal: { } run, LastTaskResult: { } result } &&
                _startupDetails.EffectiveMode == StartupMode.ScheduledTask)
                lines.Add(_localizationService.T("Settings.AutoStart.Mode.ScheduledTask") +
                    $" · {run:g} · 0x{result:X8}");
            return string.Join("\n", lines);
        }
    }

    private void RefreshStartupDetails()
    {
        OnPropertyChanged(nameof(StartupPreferenceVisibility));
        OnPropertyChanged(nameof(CanChooseStartupPreference));
        OnPropertyChanged(nameof(StartupPreferenceIndex));
        OnPropertyChanged(nameof(StartupRepairVisibility));
        OnPropertyChanged(nameof(StartupHealthSummary));
        OnPropertyChanged(nameof(StartupHealthDetails));
    }
}
