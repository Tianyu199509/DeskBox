using DeskBox.Contracts;
using CommunityToolkit.Mvvm.Input;
using DeskBox.Models;
using DeskBox.Services;

namespace DeskBox.ViewModels;

public partial class SettingsViewModel
{
    public int CapsuleCustomWidthCount =>
        CapsuleOverrideState.Enumerate(_settingsService.Settings).Count(state => state.Width.HasValue);

    public int CapsuleOverrideWidgetCount => CapsuleOverrideState.Enumerate(_settingsService.Settings).Count();

    public bool HasCapsuleOverrides => CapsuleOverrideState.Enumerate(_settingsService.Settings).Any();

    public bool HasSmartCapsuleCollapseOverride => CapsuleOverrideState.Enumerate(_settingsService.Settings)
        .Any(state => state.Behavior == WidgetCollapseBehavior.Smart);

    // Both hosts execute the command against the authoritative graph. The
    // SettingsChanged notification refreshes this projection on success.
    [RelayCommand]
    private Task ResetCapsuleBehaviorOverridesAsync() =>
        ResetOverridesAsync(new(CapsuleOverrideResetScope.BehaviorOnly));

    [RelayCommand]
    private Task ResetCapsuleWidthOverridesAsync() =>
        ResetOverridesAsync(new(CapsuleOverrideResetScope.WidthsOnly));

    [RelayCommand]
    private Task ResetAllCapsuleOverridesAsync() =>
        ResetOverridesAsync(new(CapsuleOverrideResetScope.All));

    public void ResetCapsuleOverridesForWidget(string widgetId) =>
        _ = ResetOverridesAsync(new(CapsuleOverrideResetScope.WidgetAndGroup, widgetId));

    private async Task ResetOverridesAsync(CapsuleOverrideReset reset)
    {
        try
        {
            await _widgetActions.ResetCapsuleOverrides(reset);
        }
        catch (OperationCanceledException)
        {
            // The UI dispatcher has shut down. Leave the mirror untouched.
        }
    }

    private CapsuleOverrideSettingsItem CreateCapsuleOverrideSettingsItem(CapsuleOverrideState state)
    {
        WidgetConfig widget = state.Widget;
        var details = new List<string>(4);
        if (state.Behavior != WidgetCollapseBehavior.System)
        {
            details.Add(_localizationService.Format(
                "Settings.Capsule.Overrides.Item.Behavior",
                GetWidgetCollapseBehaviorDisplayName(WidgetCollapseBehaviorNames.ToSettingValue(state.Behavior))));
        }

        if (state.DirectionLabelKey is { } directionKey)
        {
            details.Add(_localizationService.T("Settings.Capsule.ExpansionDirection.Title") +
                " · " + _localizationService.T(directionKey));
        }

        if (state.Width is { } width)
        {
            details.Add(_localizationService.Format("Settings.Capsule.Overrides.Item.Width", Math.Round(width)));
        }

        if (state.HasPlacement)
        {
            details.Add(_localizationService.T("Settings.Capsule.Overrides.Item.Position"));
        }

        WidgetTitleIconKind iconKind = WidgetTitleIconKindNames.NormalizeKind(
            WidgetTitleIconKindNames.FromWidgetConfig(widget));
        string colorIconAssetName = WidgetTitleIconKindNames.GetColorAssetName(iconKind);
        string displayName = string.IsNullOrWhiteSpace(widget.Name)
            ? _localizationService.T(WidgetTitleIconKindNames.GetLocalizationKey(iconKind))
            : widget.Name.Trim();
        return new CapsuleOverrideSettingsItem(
            widget.Id,
            displayName,
            string.Join(" · ", details),
            GetWidgetKindGlyph(widget.WidgetKind),
            colorIconAssetName);
    }

    private string GetWidgetKindDisplayName(WidgetKind kind) => kind switch
    {
        WidgetKind.QuickCapture => _localizationService.T("WidgetTitleIcon.Label.QuickCapture"),
        WidgetKind.Todo => _localizationService.T("WidgetTitleIcon.Label.Todo"),
        WidgetKind.Music => _localizationService.T("WidgetTitleIcon.Label.Music"),
        WidgetKind.Weather => _localizationService.T("WidgetTitleIcon.Label.Weather"),
        WidgetKind.Tags => _localizationService.T("WidgetTitleIcon.Label.Tags"),
        WidgetKind.SystemMonitor => _localizationService.T("WidgetTitleIcon.Label.SystemMonitor"),
        _ => _localizationService.T("WidgetTitleIcon.Label.Default")
    };

    private static string GetWidgetKindGlyph(WidgetKind kind) => kind switch
    {
        WidgetKind.QuickCapture => "\uE70F",
        WidgetKind.Todo => "\uE73E",
        WidgetKind.Music => "\uE8D6",
        WidgetKind.Weather => "\uE706",
        _ => "\uE8A5"
    };

    /// <summary>
    /// Rebuilds the widget/group override projection and pushes it into the
    /// capsule editor (the section family's binding surface since batch 44).
    /// </summary>
    private void NotifyCapsuleOverridePropertiesChanged()
    {
        var items = new List<CapsuleOverrideSettingsItem>();
        bool hasWidths = false;
        bool hasSmart = false;
        foreach (var state in CapsuleOverrideState.Enumerate(_settingsService.Settings))
        {
            items.Add(CreateCapsuleOverrideSettingsItem(state));
            hasWidths |= state.Width is not null;
            hasSmart |= state.Behavior == WidgetCollapseBehavior.Smart;
        }

        _capsuleSettings.UpdateOverridePresentation(
            items,
            items.Count > 0,
            _localizationService.Format("Settings.Capsule.Overrides.Summary", items.Count),
            hasWidths,
            hasSmart);
        ResetCapsuleBehaviorOverridesCommand.NotifyCanExecuteChanged();
        ResetCapsuleWidthOverridesCommand.NotifyCanExecuteChanged();
        ResetAllCapsuleOverridesCommand.NotifyCanExecuteChanged();
    }
}
