using System.Diagnostics.CodeAnalysis;
using DeskBox.Contracts;
using DeskBox.Helpers;
using DeskBox.Models;
using DeskBox.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.System;

namespace DeskBox.Views.SettingsSections;

public sealed partial class AiSettingsSection : UserControl
{
    private LocalizationService? _localization;
    private readonly AiProviderConfigFormController _form;
    private bool _isSectionLoaded;
    private bool _isAiMethodUiSyncing;
    private bool _isSavingInlineCredentials;
    private bool _pendingFocusAgentHub;
    private bool _editing;
    private IReadOnlyList<string>? _draftModels;
    private IReadOnlyList<string>? _draftVision;
    private string? _selectedMcpClient;
    private CancellationTokenSource? _inlineAiOpCts;
    private CancellationTokenSource? _bridgeSelfTestCts;

    [DynamicDependency(DynamicallyAccessedMemberTypes.All, typeof(PasswordBox))]
    public AiSettingsSection()
    {
        InitializeComponent();
        _form = new AiProviderConfigFormController(T, Format, () => ActiveCultureName);
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        ActualThemeChanged += OnActualThemeChanged;
        RegisterPropertyChangedCallback(VisibilityProperty, OnVisibilityChanged);
    }

    private string ActiveCultureName => AiProviderConfigFormController.ResolveCultureName(_localization);
    private string T(string key) => AiProviderConfigFormController.Translate(_localization, key);
    private string Format(string key, params object[] args) => AiProviderConfigFormController.Format(_localization, key, args);

    public void Configure(ISettingsWidgetActions widgetActions, IntPtr ownerWindow, LocalizationService? localization = null)
    {
        _ = widgetActions;
        _ = ownerWindow;
        if (localization is not null && !ReferenceEquals(_localization, localization))
        {
            if (_localization is not null)
            {
                _localization.LanguageChanged -= OnLanguageChanged;
            }
            _localization = localization;
            if (_isSectionLoaded)
            {
                _localization.LanguageChanged -= OnLanguageChanged;
                _localization.LanguageChanged += OnLanguageChanged;
            }
        }
    }

    public void StageFocusAgentHub()
    {
        _pendingFocusAgentHub = true;
        if (_isSectionLoaded)
        {
            FocusAgentHubOnUi();
        }
    }

    public void RefreshState()
    {
        if (!_isSectionLoaded)
        {
            return;
        }

        RefreshAiMethodSettingsUi();
        if (AgentHubHostPanel.IsExpanded)
        {
            RebuildAgentHubCards();
        }
        else
        {
            AgentHubDynamicContentPanel.Children.Clear();
        }

        if (_pendingFocusAgentHub)
        {
            FocusAgentHubOnUi();
        }
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        _isSectionLoaded = true;
        CustomWidgetAiCredentialStore.Shared.CheckForExternalChangesAndNotify();
        SettingsWindow.ApplyNoticeMessageTypography(AiStatusInfoBar);
        if (_localization is not null)
        {
            _localization.LanguageChanged -= OnLanguageChanged;
            _localization.LanguageChanged += OnLanguageChanged;
        }
        CustomWidgetAiCredentialStore.Shared.CredentialsChanged -= OnAiCredentialsChanged;
        CustomWidgetAiCredentialStore.Shared.CredentialsChanged += OnAiCredentialsChanged;
        RefreshAiMethodSettingsUi();
        if (AgentHubHostPanel.IsExpanded)
        {
            RebuildAgentHubCards();
        }
        else
        {
            AgentHubDynamicContentPanel.Children.Clear();
        }

        if (_pendingFocusAgentHub)
        {
            FocusAgentHubOnUi();
        }
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        _isSectionLoaded = false;
        _editing = false;
        if (Interlocked.Exchange(ref _inlineAiOpCts, null) is { } inlineCts)
        {
            try { inlineCts.Cancel(); } catch { }
        }
        if (Interlocked.Exchange(ref _bridgeSelfTestCts, null) is { } bridgeCts)
        {
            try { bridgeCts.Cancel(); } catch { }
        }
        if (_localization is not null)
        {
            _localization.LanguageChanged -= OnLanguageChanged;
        }
        CustomWidgetAiCredentialStore.Shared.CredentialsChanged -= OnAiCredentialsChanged;
    }

    private void OnAiCredentialsChanged(object? sender, EventArgs e)
    {
        if (_isSavingInlineCredentials || !_isSectionLoaded)
        {
            return;
        }

        DispatcherQueue.TryEnqueue(() =>
        {
            if (_isSectionLoaded && !_isSavingInlineCredentials && !_editing)
            {
                RefreshAiMethodSettingsUi();
                if (AgentHubHostPanel.IsExpanded)
                {
                    RebuildAgentHubCards();
                }
            }
        });
    }

    private void OnVisibilityChanged(DependencyObject sender, DependencyProperty dp)
    {
        if (Visibility != Visibility.Visible)
        {
            _inlineAiOpCts?.Cancel();
            _editing = false;
            AiStatusInfoBar.IsOpen = false;
            _bridgeSelfTestCts?.Cancel();
            if (AiInlineModelComboBox.IsDropDownOpen)
            {
                AiInlineModelComboBox.IsDropDownOpen = false;
            }
        }
        else if (_isSectionLoaded)
        {
            RefreshAiMethodSettingsUi();
            if (AgentHubHostPanel.IsExpanded)
            {
                RebuildAgentHubCards();
            }
        }
    }

    private void OnLanguageChanged()
    {
        if (!_isSectionLoaded)
        {
            return;
        }

        RefreshAiMethodSettingsUi();
        if (AgentHubHostPanel.IsExpanded)
        {
            RebuildAgentHubCards();
        }
        else
        {
            AgentHubDynamicContentPanel.Children.Clear();
        }
    }

    private void OnActualThemeChanged(FrameworkElement sender, object args) => OnLanguageChanged();

    private void FocusAgentHubOnUi()
    {
        _pendingFocusAgentHub = false;
        AgentHubHostPanel.IsExpanded = true;
        RebuildAgentHubCards();
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            if (_isSectionLoaded && AgentHubHostPanel.XamlRoot is not null)
            {
                AgentHubHostPanel.StartBringIntoView(new BringIntoViewOptions
                {
                    AnimationDesired = FluentMotionHelper.AreAnimationsEnabled,
                    VerticalAlignmentRatio = 0.05
                });
            }
        });
    }

    private void RefreshAiMethodSettingsUi()
    {
        CustomWidgetStudioPreferencesStore prefs = CustomWidgetStudioPreferencesStore.Shared;
        string? readyProvider = DeskBoxAiService.Shared.ResolveActiveProviderId(prefs.PreferredAiProviderId);
        string preferred = !string.IsNullOrWhiteSpace(prefs.PreferredAiProviderId)
            ? prefs.PreferredAiProviderId
            : (readyProvider ?? string.Empty);

        _isAiMethodUiSyncing = true;
        try
        {
            string selectedProvider = _form.PopulateProviderCombo(AiProviderComboBox, preferred);
            SyncInlineProviderDetailsUi(selectedProvider);
        }
        finally
        {
            _isAiMethodUiSyncing = false;
        }

        if (readyProvider is null && !AiKeyExpander.IsExpanded)
        {
            AiKeyExpander.IsExpanded = true;
        }

        UpdateAiKeyCardDescription(readyProvider);
    }

    private void SyncInlineProviderDetailsUi(string providerId)
    {
        CustomWidgetAiProviderPreset preset = DeskBoxAiService.FindProviderPreset(providerId);
        AiProviderCredentialEntry? entry = CustomWidgetAiCredentialStore.Shared.Get(preset.Id);
        ResolvedAiInvocation resolved = DeskBoxAiService.Shared.ResolveEffectiveSettings(preset.Id);
        bool isConfigured = DeskBoxAiService.IsProviderConfigured(preset, entry);

        AiInlineApiKeyPasswordBox.Visibility = preset.RequiresApiKey ? Visibility.Visible : Visibility.Collapsed;
        AiInlineApiKeyPasswordBox.FlowDirection = FlowDirection.LeftToRight;
        _draftModels = null;
        _draftVision = null;
        _editing = false;
        AiInlineApiKeyPasswordBox.Password = string.Empty;
        AiInlineApiKeyPasswordBox.PlaceholderText = preset.RequiresApiKey ? "sk-..." : string.Empty;
        AiInlineKeyCard.Header = T(preset.RequiresApiKey ? "CustomWidget.AiConfig.ApiKeyHeader" : "CustomWidget.AiHelp.LocalHeader");
        AiInlineKeyCard.Description = !preset.RequiresApiKey
            ? T("CustomWidget.AiHelp.LocalHint")
            : isConfigured ? Format("Settings.AiSettings.KeyConfiguredHint", preset.DisplayName)
                           : T("CustomWidget.AiHelp.KeyHint");
        AiInlineClearKeyButton.Visibility = isConfigured ? Visibility.Visible : Visibility.Collapsed;
        string clearLabel = T(preset.RequiresApiKey ? "CustomWidget.AiConfig.RemoveKeyButton" : "CustomWidget.AiConfig.DisableLocalButton");
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(AiInlineClearKeyButton, clearLabel);
        ToolTipService.SetToolTip(AiInlineClearKeyButton, clearLabel);

        IReadOnlyList<string> selectableModels = DeskBoxAiService.Shared.GetSelectableModels(preset.Id);
        AiProviderConfigFormController.PopulateModelCombo(AiInlineModelComboBox, preset, selectableModels, resolved.Model);
        _form.PopulateThinkingCombo(AiInlineThinkingComboBox, resolved.ThinkingMode, detailedLabels: false);
        _form.PopulateContextWindowCombo(AiInlineContextWindowComboBox, DeskBoxAiService.ParseContextWindowMode(entry?.ContextWindowMode));
        AiInlineContextWindowCard.Description = _form.BuildContextWindowDescription(resolved);

        string visionLabel = _form.GetVisionSupportLabel();
        AiInlineVisionSupportCard.Header = visionLabel;
        AiInlineVisionSupportCard.Description = _form.GetVisionSupportDescription();
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(AiInlineVisionSupportComboBox, visionLabel);
        _form.PopulateVisionSupportCombo(AiInlineVisionSupportComboBox, DeskBoxAiService.ParseVisionSupportMode(entry?.VisionSupportMode));

        AiInlineEndpointTextBox.FlowDirection = FlowDirection.LeftToRight;
        AiInlineEndpointTextBox.PlaceholderText = _form.ResolveEndpointPlaceholder(preset, entry);
        AiInlineEndpointTextBox.Text = entry?.CustomEndpoint ?? string.Empty;
        AiInlineResetEndpointButton.Visibility = resolved.UsesCustomEndpoint ? Visibility.Visible : Visibility.Collapsed;
        AiEndpointStatusCard.Description = resolved.UsesCustomEndpoint
            ? Format("CustomWidget.AiConfig.CustomUrlSummary", resolved.Endpoint)
            : Format("CustomWidget.AiConfig.DefaultUrlSummary", resolved.Endpoint);

    }

    private void UpdateAiKeyCardDescription(string? readyProviderId)
    {
        string selectedId = ResolveSelectedAiProviderId();
        CustomWidgetAiProviderPreset selectedPreset = DeskBoxAiService.FindProviderPreset(selectedId);
        AiProviderCredentialEntry? entry = CustomWidgetAiCredentialStore.Shared.Get(selectedId);
        bool selectedIsConfigured = DeskBoxAiService.IsProviderConfigured(selectedPreset, entry);

        if (readyProviderId is null)
        {
            AiKeyExpander.Description = T("CustomWidget.Connect.ModelPurpose");
        }
        else
        {
            var active = DeskBoxAiService.Shared.ResolveEffectiveSettings(readyProviderId);
            AiKeyExpander.Description = Format("Settings.AiSettings.EntrySummary.Configured", active.Preset.DisplayName, active.Model);
        }

        if ((!selectedIsConfigured || !selectedPreset.RequiresApiKey) &&
            !string.IsNullOrWhiteSpace(selectedPreset.ConsoleUrl) &&
            Uri.TryCreate(selectedPreset.ConsoleUrl, UriKind.Absolute, out Uri? keyUri))
        {
            AiGetKeyHeaderLink.NavigateUri = keyUri;
            AiGetKeyHeaderLink.Content = T(selectedPreset.RequiresApiKey ? "CustomWidget.AiConfig.GetApiKeyShort" : "CustomWidget.AiConfig.LocalDocsLink");
            AiGetKeyHeaderLink.Visibility = Visibility.Visible;
        }
        else
        {
            AiGetKeyHeaderLink.Visibility = Visibility.Collapsed;
        }
    }

    private string ResolveSelectedAiProviderId() => _form.ResolveSelectedProviderId(AiProviderComboBox);

    private void AiProviderComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isAiMethodUiSyncing)
        {
            return;
        }

        if (Interlocked.Exchange(ref _inlineAiOpCts, null) is { } prevCts)
        {
            try { prevCts.Cancel(); } catch { }
        }

        string providerId = ResolveSelectedAiProviderId();
        AiStatusInfoBar.IsOpen = false;
        _isAiMethodUiSyncing = true;
        try { SyncInlineProviderDetailsUi(providerId); }
        finally { _isAiMethodUiSyncing = false; }
        _editing = true;
        UpdateAiKeyCardDescription(DeskBoxAiService.Shared.ResolveActiveProviderId());
    }

    private AiProviderCredentialEntry ReadDraft()
    {
        var preset = DeskBoxAiService.FindProviderPreset(ResolveSelectedAiProviderId());
        return _form.BuildCandidate(preset.Id, AiInlineApiKeyPasswordBox.Password, AiInlineEndpointTextBox.Text,
            AiProviderConfigFormController.ReadModelComboText(AiInlineModelComboBox, preset, _draftModels),
            AiProviderConfigFormController.ReadThinkingWire(AiInlineThinkingComboBox),
            AiProviderConfigFormController.ReadContextWindowWire(AiInlineContextWindowComboBox),
            _draftModels, AiProviderConfigFormController.ReadVisionSupportWire(AiInlineVisionSupportComboBox),
            _draftVision, hasExplicitDiscoveredVisionModels: _draftModels is not null);
    }

    private void AiInlineSaveAndTestButton_Click(object sender, RoutedEventArgs e) =>
        _ = RunProviderOperationAsync(save: true);

    private void AiInlineFetchModelsButton_Click(object sender, RoutedEventArgs e) =>
        _ = RunProviderOperationAsync(save: false);

    private async Task RunProviderOperationAsync(bool save)
    {
        if (!_isSectionLoaded || _inlineAiOpCts is not null) return;
        using var operation = new CancellationTokenSource();
        _inlineAiOpCts = operation;
        try
        {
            var draft = ReadDraft();
            if (_form.Validate(draft) is { } invalid)
            {
                ShowBanner(InfoBarSeverity.Warning, invalid);
                return;
            }

            _editing = true;
            bool Current() => _isSectionLoaded && !operation.IsCancellationRequested &&
                ReferenceEquals(_inlineAiOpCts, operation) && AiProviderConfigFormController.SameInputs(draft, ReadDraft());
            AiInlineSaveAndTestButton.IsEnabled = AiInlineFetchModelsButton.IsEnabled = false;
            ShowBanner(InfoBarSeverity.Informational,
                T(save ? "CustomWidget.AiConfig.TestingInProgress" : "CustomWidget.AiConfig.FetchModels"));
            if (save)
            {
                _isSavingInlineCredentials = true;
                var result = await DeskBoxAiService.Shared.TestAndSaveProviderAsync(draft, Current, operation.Token);
                if (operation.IsCancellationRequested || !_isSectionLoaded) return;
                if (!result.Success)
                {
                    ShowBanner(InfoBarSeverity.Error, _form.FormatTestFailure(result));
                    return;
                }
                RefreshAiMethodSettingsUi();
                ShowBanner(InfoBarSeverity.Success, _form.FormatTestSuccess(result));
                return;
            }

            var list = await AiProviderConfigFormController.FetchDraftModelsAsync(draft, operation.Token);
            if (!Current()) return;
            if (!list.Success || list.Models.Count == 0)
            {
                ShowBanner(InfoBarSeverity.Warning, _form.FormatFetchFailure(list));
                return;
            }

            _draftModels = list.Models;
            _draftVision = list.DiscoveredVisionModels;
            var preset = DeskBoxAiService.FindProviderPreset(draft.ProviderId);
            string chosen = list.Models.FirstOrDefault(m => string.Equals(m, draft.CustomModel, StringComparison.OrdinalIgnoreCase))
                ?? list.Models[0];
            _isAiMethodUiSyncing = true;
            try { AiProviderConfigFormController.PopulateModelCombo(AiInlineModelComboBox, preset, list.Models, chosen); }
            finally { _isAiMethodUiSyncing = false; }
            ShowBanner(InfoBarSeverity.Success, _form.FormatFetchSuccess(list.Models.Count));
            if (AiKeyExpander.IsExpanded && AiInlineModelComboBox.IsLoaded && AiInlineModelComboBox.XamlRoot is not null)
                AiInlineModelComboBox.IsDropDownOpen = true;
        }
        catch (OperationCanceledException) when (operation.IsCancellationRequested) { }
        catch (Exception ex)
        {
            App.Log($"[AiSettings] Configuration failed ({ex.GetType().Name}).");
            if (_isSectionLoaded && !operation.IsCancellationRequested)
                ShowBanner(InfoBarSeverity.Error, T("CustomWidget.AiHelp.NotSaved"));
        }
        finally
        {
            _isSavingInlineCredentials = false;
            if (ReferenceEquals(Interlocked.CompareExchange(ref _inlineAiOpCts, null, operation), operation) || _inlineAiOpCts is null)
                AiInlineSaveAndTestButton.IsEnabled = AiInlineFetchModelsButton.IsEnabled = true;
        }
    }

    private void AiInlineApiKeyPasswordBox_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter && AiInlineSaveAndTestButton.IsEnabled)
        {
            e.Handled = true;
            AiInlineSaveAndTestButton_Click(AiInlineSaveAndTestButton, new RoutedEventArgs());
        }
    }

    private void AiInlineClearKeyButton_Click(object sender, RoutedEventArgs e)
    {
        _inlineAiOpCts?.Cancel();
        string providerId = ResolveSelectedAiProviderId();
        _isSavingInlineCredentials = true;
        try
        {
            AiProviderConfigFormController.ClearOrDisableProvider(providerId);
        }
        finally
        {
            _isSavingInlineCredentials = false;
        }

        AiInlineApiKeyPasswordBox.Password = string.Empty;
        RefreshAiMethodSettingsUi();
    }

    private void MarkDraftChanged()
    {
        if (_isAiMethodUiSyncing || !_isSectionLoaded) return;
        _editing = true;
        _inlineAiOpCts?.Cancel();
        AiStatusInfoBar.IsOpen = false;
    }

    private void AiInlinePasswordChanged(object sender, RoutedEventArgs e) => MarkDraftChanged();

    private void AiInlineEndpointChanged(object sender, TextChangedEventArgs e)
    {
        if (_isAiMethodUiSyncing || !_isSectionLoaded) return;
        MarkDraftChanged();
        _draftModels = null;
        _draftVision = null;
        AiInlineResetEndpointButton.Visibility = string.IsNullOrWhiteSpace(AiInlineEndpointTextBox.Text)
            ? Visibility.Collapsed : Visibility.Visible;
        var resolved = DeskBoxAiService.ResolveCandidate(ReadDraft());
        AiEndpointStatusCard.Description = string.IsNullOrWhiteSpace(resolved.Endpoint)
            ? T("CustomWidget.AiHelp.Address") : resolved.Endpoint;
    }

    private void AiInlineResetEndpointButton_Click(object sender, RoutedEventArgs e) =>
        AiInlineEndpointTextBox.Text = string.Empty;

    private void AiInlineModelComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_isAiMethodUiSyncing && AiInlineModelComboBox.SelectedItem is string model)
            SyncModelChoice(model, null);
    }

    private void AiInlineModelComboBox_TextSubmitted(ComboBox sender, ComboBoxTextSubmittedEventArgs args)
    {
        if (!_isAiMethodUiSyncing && !string.IsNullOrWhiteSpace(args.Text))
            SyncModelChoice(args.Text.Trim(), null);
    }

    private void AiInlineThinkingComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_isAiMethodUiSyncing && AiInlineThinkingComboBox.SelectedItem is ComboBoxItem { Tag: string wire })
            SyncModelChoice(null, wire);
    }

    private void SyncModelChoice(string? model, string? thinking)
    {
        MarkDraftChanged();
        var preset = DeskBoxAiService.FindProviderPreset(ResolveSelectedAiProviderId());
        var options = _draftModels ?? DeskBoxAiService.Shared.GetSelectableModels(preset.Id);
        var (chosen, wire) = DeskBoxAiService.SynchronizeModelAndThinkingSelection(preset,
            AiInlineModelComboBox.Text, AiProviderConfigFormController.ReadThinkingWire(AiInlineThinkingComboBox),
            model, thinking, options);
        _isAiMethodUiSyncing = true;
        try
        {
            if (model is not null) AiInlineModelComboBox.Text = model;
            else AiProviderConfigFormController.PopulateModelCombo(AiInlineModelComboBox, preset, options,
                string.IsNullOrWhiteSpace(chosen) ? options.FirstOrDefault() ?? preset.DefaultModel : chosen);
            AiInlineThinkingComboBox.SelectedIndex = wire switch { "enabled" => 1, "disabled" => 2, _ => 0 };
        }
        finally { _isAiMethodUiSyncing = false; }
    }

    private void AiInlineOptionChanged(object sender, SelectionChangedEventArgs e) => MarkDraftChanged();

    private void ExternalAgentExpander_Expanded(object sender, EventArgs e)
    {
        if (_isSectionLoaded && AgentHubDynamicContentPanel is { Children.Count: 0 })
        {
            RebuildAgentHubCards();
        }
    }

    private void RebuildAgentHubCards()
    {
        if (!_isSectionLoaded || AgentHubDynamicContentPanel is null)
        {
            return;
        }

        var bridgeCts = new CancellationTokenSource();
        if (Interlocked.Exchange(ref _bridgeSelfTestCts, bridgeCts) is { } prevBridgeCts)
        {
            try { prevBridgeCts.Cancel(); } catch { }
        }

        AgentHubDynamicContentPanel.Children.Clear();
        McpQuickConnectPanelBuilder.PopulatePanel(
            AgentHubDynamicContentPanel,
            ActualTheme,
            T,
            Format,
            ActiveCultureName,
            _selectedMcpClient,
            id => _selectedMcpClient = id,
            onSelfTestBanner: (ok, msg) => ShowBanner(ok ? InfoBarSeverity.Success : InfoBarSeverity.Warning, msg),
            bridgeCts.Token);
    }

    private void ShowBanner(InfoBarSeverity severity, string message, Button? actionButton = null)
    {
        AiStatusInfoBar.Severity = severity;
        AiStatusInfoBar.Title = string.Empty;
        AiStatusInfoBar.ActionButton = actionButton;
        AiStatusInfoBar.Message = message;
        AiStatusInfoBar.IsOpen = true;
    }
}
