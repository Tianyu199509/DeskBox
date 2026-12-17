using DeskBox.Models;
using DeskBox.Services;
using Microsoft.UI;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace DeskBox.Helpers;

/// <summary>
/// Shared Windows 11 Fluent API configuration, model selector, thinking-mode switch,
/// and live connectivity tester dialog used by both Settings and the Widget Workshop window.
/// </summary>
public static class CustomWidgetAiConfigDialogHelper
{
    internal static async Task<bool> ConfigureWorkshopAsync(XamlRoot root, ElementTheme theme,
        LocalizationService? localization, CustomWidgetStudioPreferencesStore preferences, string? providerId = null)
    {
        string? initial = string.IsNullOrWhiteSpace(providerId) ? preferences.PreferredAiProviderId : providerId;
        string? saved = await ShowAsync(root, theme, localization, string.IsNullOrWhiteSpace(initial) ? null : initial);
        if (string.IsNullOrWhiteSpace(saved)) return false;

        var preset = DeskBoxAiService.FindProviderPreset(saved);
        if (!DeskBoxAiService.IsProviderConfigured(preset, CustomWidgetAiCredentialStore.Shared.Get(saved)))
            return false; // Clearing a provider must not resubmit a failed prompt to another service.
        preferences.SetPreferredStudioChannel(CustomWidgetStudioPreferencesStore.ChannelDirect);
        return true;
    }

    public static async Task<string?> ShowAsync(
        XamlRoot xamlRoot,
        ElementTheme requestedTheme,
        LocalizationService? loc,
        string? initialProviderId,
        bool expandAdvanced = false,
        bool hideThinkingOption = false)
    {
        string T(string k) => AiProviderConfigFormController.Translate(loc, k);
        string F(string k, params object[] a) => AiProviderConfigFormController.Format(loc, k, a);
        string culture = AiProviderConfigFormController.ResolveCultureName(loc);
        var form = new AiProviderConfigFormController(T, F, () => culture);

        using var activeOpCtsBox = new OpCancellationHolder();
        bool syncingProviderFields = false;
        IReadOnlyList<string>? stagedFetchedModels = null;
        IReadOnlyList<string>? stagedDiscoveredVisionModels = null;
        bool hasStagedDiscoveredVisionModels = false;
        Brush ResolveThemeBrush(string key) => ResolveThemeBrushFor(key, requestedTheme);

        var scrollContent = new StackPanel
        {
            Spacing = 12,
            MinWidth = 436,
            MaxWidth = 468
        };

        scrollContent.Children.Add(new TextBlock
        {
            Text = T("CustomWidget.Studio.KeyDialog.Description"),
            FontSize = 12,
            Foreground = ResolveThemeBrush("TextFillColorSecondaryBrush"),
            TextWrapping = TextWrapping.Wrap
        });

        var providerCombo = new ComboBox
        {
            Header = T("CustomWidget.AiConfig.ProviderHeader"),
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        string selectedInitialId = form.PopulateProviderCombo(providerCombo, initialProviderId);
        CustomWidgetAiProviderPreset initialPreset = CustomWidgetAiGeneratorService.FindProviderPreset(selectedInitialId);
        scrollContent.Children.Add(providerCombo);

        var keySection = new StackPanel { Spacing = 4 };
        var keyHeaderRow = new Grid { ColumnSpacing = 8 };
        keyHeaderRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        keyHeaderRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var keyHeaderLabel = new TextBlock
        {
            Text = T("CustomWidget.AiConfig.ApiKeyHeader"),
            FontSize = 13,
            VerticalAlignment = VerticalAlignment.Center
        };
        keyHeaderRow.Children.Add(keyHeaderLabel);

        var getKeyLink = new HyperlinkButton
        {
            Padding = new Thickness(6, 2, 6, 2),
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center,
            Content = T("CustomWidget.AiConfig.GetApiKeyLink")
        };
        Grid.SetColumn(getKeyLink, 1);
        keyHeaderRow.Children.Add(getKeyLink);
        keySection.Children.Add(keyHeaderRow);

        var keyBox = new PasswordBox
        {
            PlaceholderText = "sk-…",
            PasswordRevealMode = PasswordRevealMode.Peek,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            FlowDirection = FlowDirection.LeftToRight
        };
        AutomationProperties.SetName(keyBox, T("CustomWidget.AiConfig.ApiKeyHeader"));
        keySection.Children.Add(keyBox);

        var localNoKeyBanner = new Border
        {
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(12, 8, 12, 8),
            Background = ResolveThemeBrush("SubtleFillColorSecondaryBrush"),
            Visibility = Visibility.Collapsed,
            Child = new TextBlock
            {
                Text = T("CustomWidget.AiHelp.LocalHint"),
                FontSize = 12,
                Foreground = ResolveThemeBrush("TextFillColorSecondaryBrush"),
                TextWrapping = TextWrapping.Wrap
            }
        };
        keySection.Children.Add(localNoKeyBanner);
        scrollContent.Children.Add(keySection);

        var modelSection = new StackPanel { Spacing = 6 };
        modelSection.Children.Add(new TextBlock
        {
            Text = T("CustomWidget.Studio.KeyDialog.ModelHeader"),
            FontSize = 13
        });

        var modelRow = new Grid { ColumnSpacing = 8 };
        modelRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        modelRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var modelCombo = new ComboBox
        {
            IsEditable = true,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            PlaceholderText = initialPreset.DefaultModel,
            FlowDirection = FlowDirection.LeftToRight
        };
        AutomationProperties.SetName(modelCombo, T("CustomWidget.Studio.KeyDialog.ModelHeader"));
        modelRow.Children.Add(modelCombo);

        var fetchModelsBtn = new Button
        {
            Height = 32,
            Padding = new Thickness(12, 0, 12, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Content = CreateIconTextRow("\uE72C", T("CustomWidget.AiConfig.FetchModels"))
        };
        AutomationProperties.SetName(fetchModelsBtn, T("CustomWidget.AiConfig.FetchModels"));
        Grid.SetColumn(fetchModelsBtn, 1);
        modelRow.Children.Add(fetchModelsBtn);
        modelSection.Children.Add(modelRow);
        scrollContent.Children.Add(modelSection);

        var statusInfoBar = new InfoBar { IsClosable = true, IsOpen = false };

        var advancedStack = new StackPanel { Spacing = 10 };
        var thinkingCombo = new ComboBox
        {
            Header = T("CustomWidget.AiConfig.ThinkingHeader"),
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        if (!hideThinkingOption)
        {
            advancedStack.Children.Add(thinkingCombo);
            advancedStack.Children.Add(new TextBlock
            {
                Text = T("CustomWidget.AiConfig.ThinkingHint"),
                FontSize = 11.5,
                Foreground = ResolveThemeBrush("TextFillColorSecondaryBrush"),
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, -4, 0, 0)
            });
        }

        var contextWindowCombo = new ComboBox
        {
            Header = T("CustomWidget.AiConfig.ContextWindowHeader"),
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        var contextWindowHintText = new TextBlock
        {
            Text = T("CustomWidget.AiConfig.ContextWindowDesc"),
            FontSize = 11.5,
            Foreground = ResolveThemeBrush("TextFillColorSecondaryBrush"),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, -4, 0, 0)
        };
        advancedStack.Children.Add(contextWindowCombo);
        advancedStack.Children.Add(contextWindowHintText);

        var visionSupportCombo = new ComboBox
        {
            Header = form.GetVisionSupportLabel(),
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        AutomationProperties.SetName(visionSupportCombo, form.GetVisionSupportLabel());
        var visionSupportHintText = new TextBlock
        {
            Text = form.GetVisionSupportDescription(),
            FontSize = 11.5,
            Foreground = ResolveThemeBrush("TextFillColorSecondaryBrush"),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, -4, 0, 0)
        };
        advancedStack.Children.Add(visionSupportCombo);
        advancedStack.Children.Add(visionSupportHintText);

        var endpointBox = new TextBox
        {
            Header = T("CustomWidget.AiConfig.EndpointOptionalHeader"),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            FlowDirection = FlowDirection.LeftToRight
        };
        var endpointResolvedText = new TextBlock
        {
            FontSize = 11.5,
            Foreground = ResolveThemeBrush("TextFillColorSecondaryBrush"),
            TextWrapping = TextWrapping.Wrap,
            Visibility = Visibility.Collapsed,
            Margin = new Thickness(0, -4, 0, 0)
        };
        advancedStack.Children.Add(endpointBox);
        advancedStack.Children.Add(endpointResolvedText);

        var advancedExpander = new Expander
        {
            IsExpanded = false,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Header = new TextBlock
            {
                Text = T("CustomWidget.AiConfig.AdvancedExpanderHeader"),
                FontSize = 12.5,
                FontWeight = FontWeights.SemiBold
            },
            Content = advancedStack
        };
        scrollContent.Children.Add(advancedExpander);
        scrollContent.Children.Add(statusInfoBar);

        var dialog = new ContentDialog
        {
            XamlRoot = xamlRoot,
            RequestedTheme = requestedTheme,
            FlowDirection = CustomWidgetLocaleCatalog.IsRightToLeftCulture(culture)
                ? FlowDirection.RightToLeft
                : FlowDirection.LeftToRight,
            Title = T("CustomWidget.AiConfig.DialogTitle"),
            Content = new ScrollViewer
            {
                MaxHeight = 520,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                Content = scrollContent
            },
            PrimaryButtonText = T("Settings.AiSettings.SaveAndTestButton"),
            CloseButtonText = T("Common.Cancel"),
            DefaultButton = ContentDialogButton.Primary
        };
        if (Application.Current?.Resources is { } res &&
            res.TryGetValue("DefaultContentDialogStyle", out object? styleObj) &&
            styleObj is Style dialogStyle)
        {
            dialog.Style = dialogStyle;
        }

        void ShowDialogStatus(InfoBarSeverity severity, string message)
        {
            statusInfoBar.Severity = severity;
            statusInfoBar.Title = string.Empty;
            statusInfoBar.Message = message;
            statusInfoBar.IsOpen = true;
            if (statusInfoBar.IsLoaded) statusInfoBar.StartBringIntoView();
        }

        void UpdateEndpointPreview()
        {
            string rawUrl = endpointBox.Text.Trim();
            if (string.IsNullOrWhiteSpace(rawUrl))
            {
                endpointResolvedText.Visibility = Visibility.Collapsed;
                return;
            }

            string normalized = CustomWidgetAiGeneratorService.NormalizeChatCompletionsEndpoint(rawUrl);
            endpointResolvedText.Text = F("CustomWidget.AiConfig.ResolvedUrl", normalized);
            endpointResolvedText.Visibility = string.Equals(rawUrl.TrimEnd('/'), normalized, StringComparison.OrdinalIgnoreCase)
                ? Visibility.Collapsed
                : Visibility.Visible;
        }

        void LoadProviderIntoForm(string providerId)
        {
            syncingProviderFields = true;
            try
            {
                activeOpCtsBox.CancelCurrent();
                statusInfoBar.IsOpen = false;

                CustomWidgetAiProviderPreset preset = CustomWidgetAiGeneratorService.FindProviderPreset(providerId);
                AiProviderCredentialEntry? existing = CustomWidgetAiCredentialStore.Shared.Get(preset.Id);
                stagedFetchedModels = existing?.FetchedModels;
                stagedDiscoveredVisionModels = existing?.DiscoveredVisionModels;
                hasStagedDiscoveredVisionModels = false;
                bool isCustomProvider = string.Equals(preset.Id, CustomWidgetAiGeneratorService.CustomProviderId, StringComparison.OrdinalIgnoreCase);

                keyBox.Password = string.Empty;
                keyBox.PlaceholderText = existing is { ApiKey.Length: > 0 }
                    ? T("CustomWidget.Renderer.Ai.OverwriteKeyPlaceholder") : "sk-…";
                keyBox.Visibility = preset.RequiresApiKey ? Visibility.Visible : Visibility.Collapsed;
                localNoKeyBanner.Visibility = preset.RequiresApiKey ? Visibility.Collapsed : Visibility.Visible;
                keyHeaderLabel.Text = T(preset.RequiresApiKey ? "CustomWidget.AiConfig.ApiKeyHeader" : "CustomWidget.AiHelp.LocalHeader");

                if (!string.IsNullOrWhiteSpace(preset.ConsoleUrl) &&
                    Uri.TryCreate(preset.ConsoleUrl, UriKind.Absolute, out Uri? consoleUri))
                {
                    getKeyLink.NavigateUri = consoleUri;
                    getKeyLink.Content = T(preset.RequiresApiKey ? "CustomWidget.AiConfig.GetApiKeyLink" : "CustomWidget.AiConfig.LocalDocsLink");
                    getKeyLink.Visibility = Visibility.Visible;
                }
                else
                {
                    getKeyLink.Visibility = Visibility.Collapsed;
                }

                ResolvedAiInvocation resolved = DeskBoxAiService.Shared.ResolveEffectiveSettings(preset.Id);
                IReadOnlyList<string> selectableModels = DeskBoxAiService.Shared.GetSelectableModels(preset.Id, stagedFetchedModels);
                AiProviderConfigFormController.PopulateModelCombo(modelCombo, preset, selectableModels, resolved.Model);
                form.PopulateThinkingCombo(thinkingCombo, resolved.ThinkingMode, detailedLabels: true);

                AiContextWindowMode contextMode = DeskBoxAiService.ParseContextWindowMode(existing?.ContextWindowMode);
                form.PopulateContextWindowCombo(contextWindowCombo, contextMode);
                contextWindowHintText.Text = form.BuildContextWindowDescription(resolved);

                AiVisionSupportMode visionMode = DeskBoxAiService.ParseVisionSupportMode(existing?.VisionSupportMode);
                form.PopulateVisionSupportCombo(visionSupportCombo, visionMode);

                endpointBox.Header = T(isCustomProvider ? "CustomWidget.Studio.KeyDialog.EndpointHeader" : "CustomWidget.AiConfig.EndpointOptionalHeader");
                endpointBox.PlaceholderText = form.ResolveEndpointPlaceholder(preset, existing);
                endpointBox.Text = existing?.CustomEndpoint ?? string.Empty;
                UpdateEndpointPreview();

                advancedExpander.IsExpanded = expandAdvanced ||
                                              isCustomProvider ||
                                              !string.IsNullOrWhiteSpace(existing?.CustomEndpoint) ||
                                              (!hideThinkingOption && resolved.ThinkingMode != AiThinkingMode.Auto) ||
                                              contextMode != AiContextWindowMode.Auto ||
                                              visionMode != AiVisionSupportMode.Auto;

                bool isConfigured = DeskBoxAiService.IsProviderConfigured(preset, existing);
                dialog.SecondaryButtonText = isConfigured
                    ? T(preset.RequiresApiKey ? "CustomWidget.Studio.KeyDialog.ClearButton" : "CustomWidget.AiConfig.DisableLocalButton")
                    : string.Empty;
            }
            finally
            {
                syncingProviderFields = false;
            }
        }

        LoadProviderIntoForm(initialPreset.Id);

        providerCombo.SelectionChanged += (_, _) =>
        {
            if (!syncingProviderFields)
            {
                LoadProviderIntoForm(form.ResolveSelectedProviderId(providerCombo));
            }
        };

        modelCombo.SelectionChanged += (_, _) =>
        {
            if (syncingProviderFields || modelCombo.SelectedItem is not string selectedModel)
            {
                return;
            }

            CustomWidgetAiProviderPreset preset = CustomWidgetAiGeneratorService.FindProviderPreset(form.ResolveSelectedProviderId(providerCombo));
            IReadOnlyList<string> availableModels = stagedFetchedModels ?? DeskBoxAiService.Shared.GetSelectableModels(preset.Id);
            (_, string syncedThinkingWire) = DeskBoxAiService.SynchronizeModelAndThinkingSelection(
                preset,
                existingCustomModel: null,
                existingThinkingWire: AiProviderConfigFormController.ReadThinkingWire(thinkingCombo),
                newChosenModel: selectedModel,
                newThinkingWire: null,
                availableModels: availableModels);
            syncingProviderFields = true;
            try
            {
                modelCombo.Text = selectedModel;
                thinkingCombo.SelectedIndex = DeskBoxAiService.ParseThinkingMode(syncedThinkingWire) switch
                {
                    AiThinkingMode.Enabled => 1,
                    AiThinkingMode.Disabled => 2,
                    _ => 0
                };
            }
            finally
            {
                syncingProviderFields = false;
            }
        };

        thinkingCombo.SelectionChanged += (_, _) =>
        {
            if (syncingProviderFields || (thinkingCombo.SelectedItem as ComboBoxItem)?.Tag is not string selectedWire)
            {
                return;
            }

            CustomWidgetAiProviderPreset preset = CustomWidgetAiGeneratorService.FindProviderPreset(form.ResolveSelectedProviderId(providerCombo));
            IReadOnlyList<string> availableModels = stagedFetchedModels ?? DeskBoxAiService.Shared.GetSelectableModels(preset.Id);
            (string syncedCustomModel, _) = DeskBoxAiService.SynchronizeModelAndThinkingSelection(
                preset,
                existingCustomModel: AiProviderConfigFormController.ReadModelComboText(modelCombo, preset, stagedFetchedModels),
                existingThinkingWire: null,
                newChosenModel: null,
                newThinkingWire: selectedWire,
                availableModels: availableModels);
            string targetModel = string.IsNullOrWhiteSpace(syncedCustomModel)
                ? (availableModels.FirstOrDefault() ?? preset.DefaultModel)
                : syncedCustomModel;
            syncingProviderFields = true;
            try
            {
                AiProviderConfigFormController.PopulateModelCombo(modelCombo, preset, availableModels, targetModel);
            }
            finally
            {
                syncingProviderFields = false;
            }
        };

        endpointBox.TextChanged += (_, _) =>
        {
            if (!syncingProviderFields)
            {
                stagedFetchedModels = null;
                stagedDiscoveredVisionModels = null;
                hasStagedDiscoveredVisionModels = false;
            }
            UpdateEndpointPreview();
        };

        bool isDialogClosed = false;
        AiProviderCredentialEntry ReadDraft()
        {
            var preset = DeskBoxAiService.FindProviderPreset(form.ResolveSelectedProviderId(providerCombo));
            return form.BuildCandidate(preset.Id, keyBox.Password, endpointBox.Text,
                AiProviderConfigFormController.ReadModelComboText(modelCombo, preset, stagedFetchedModels),
                hideThinkingOption ? CustomWidgetAiCredentialStore.Shared.Get(preset.Id)?.ThinkingMode ?? "auto"
                    : AiProviderConfigFormController.ReadThinkingWire(thinkingCombo),
                AiProviderConfigFormController.ReadContextWindowWire(contextWindowCombo),
                stagedFetchedModels, AiProviderConfigFormController.ReadVisionSupportWire(visionSupportCombo),
                stagedDiscoveredVisionModels, hasStagedDiscoveredVisionModels);
        }

        dialog.PrimaryButtonClick += async (_, args) =>
        {
            var deferral = args.GetDeferral();
            args.Cancel = true;
            try
            {
                var draft = ReadDraft();
                if (form.Validate(draft) is { } invalid)
                {
                    ShowDialogStatus(InfoBarSeverity.Warning, invalid);
                    return;
                }
                var token = activeOpCtsBox.Reset();
                ShowDialogStatus(InfoBarSeverity.Informational, T("CustomWidget.AiConfig.TestingInProgress"));
                var result = await DeskBoxAiService.Shared.TestAndSaveProviderAsync(draft,
                    () => !isDialogClosed && AiProviderConfigFormController.SameInputs(draft, ReadDraft()), token);
                if (isDialogClosed || token.IsCancellationRequested) return;
                if (result.Success) args.Cancel = false;
                else ShowDialogStatus(InfoBarSeverity.Error, form.FormatTestFailure(result));
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                App.Log($"[AiConfig] Could not save ({ex.GetType().Name}).");
                if (!isDialogClosed) ShowDialogStatus(InfoBarSeverity.Error, T("CustomWidget.AiHelp.NotSaved"));
            }
            finally { deferral.Complete(); }
        };

        bool isFetchingModels = false;
        fetchModelsBtn.Click += async (_, _) =>
        {
            if (isDialogClosed)
            {
                return;
            }
            if (isFetchingModels)
            {
                activeOpCtsBox.CancelCurrent();
                return;
            }

            string providerId = form.ResolveSelectedProviderId(providerCombo);
            CustomWidgetAiProviderPreset preset = CustomWidgetAiGeneratorService.FindProviderPreset(providerId);
            CancellationToken token = activeOpCtsBox.Reset();
            isFetchingModels = true;
            fetchModelsBtn.Content = CreateSpinnerRow(T("Common.Cancel"));
            statusInfoBar.IsOpen = false;

            try
            {
                var draft = ReadDraft();
                if (form.Validate(draft) is { } invalid)
                {
                    ShowDialogStatus(InfoBarSeverity.Warning, invalid);
                    return;
                }
                var listResult = await AiProviderConfigFormController.FetchDraftModelsAsync(draft, token);
                if (token.IsCancellationRequested || isDialogClosed || !AiProviderConfigFormController.SameInputs(draft, ReadDraft()))
                    return;
                if (listResult.Success && listResult.Models.Count > 0)
                {
                    stagedFetchedModels = CustomWidgetAiCredentialStore.NormalizeModelCatalog(listResult.Models) ?? listResult.Models;
                    stagedDiscoveredVisionModels = CustomWidgetAiCredentialStore.NormalizeModelCatalog(listResult.DiscoveredVisionModels);
                    hasStagedDiscoveredVisionModels = true;
                    string currentModel = AiProviderConfigFormController.ReadModelComboText(modelCombo, preset, stagedFetchedModels);
                    string chosen = stagedFetchedModels.FirstOrDefault(
                        m => string.Equals(m, currentModel, StringComparison.OrdinalIgnoreCase)) ?? stagedFetchedModels[0];
                    syncingProviderFields = true;
                    try
                    {
                        AiProviderConfigFormController.PopulateModelCombo(modelCombo, preset, stagedFetchedModels, chosen);
                    }
                    finally
                    {
                        syncingProviderFields = false;
                    }
                    if (!isDialogClosed && modelCombo.IsLoaded && modelCombo.XamlRoot is not null)
                    {
                        modelCombo.IsDropDownOpen = true;
                    }
                    ShowDialogStatus(InfoBarSeverity.Success, form.FormatFetchSuccess(stagedFetchedModels.Count));
                }
                else
                {
                    ShowDialogStatus(InfoBarSeverity.Warning, form.FormatFetchFailure(listResult));
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                if (!isDialogClosed)
                {
                    ShowDialogStatus(InfoBarSeverity.Warning, AiServiceFeedback.FromException(ex));
                }
            }
            finally
            {
                isFetchingModels = false;
                if (!isDialogClosed)
                {
                    fetchModelsBtn.Content = CreateIconTextRow("\uE72C", T("CustomWidget.AiConfig.FetchModels"));
                }
            }
        };

        dialog.Closing += (_, _) =>
        {
            isDialogClosed = true;
            activeOpCtsBox.CancelCurrent();
        };
        dialog.Closed += (_, _) =>
        {
            isDialogClosed = true;
            activeOpCtsBox.CancelCurrent();
        };

        ContentDialogResult result = await dialog.ShowAsync();
        string finalProviderId = form.ResolveSelectedProviderId(providerCombo);
        CustomWidgetAiProviderPreset finalPreset = CustomWidgetAiGeneratorService.FindProviderPreset(finalProviderId);

        if (result == ContentDialogResult.Primary) return finalPreset.Id;

        if (result == ContentDialogResult.Secondary)
        {
            AiProviderConfigFormController.ClearOrDisableProvider(finalPreset.Id);
            return finalPreset.Id;
        }

        return null;
    }

    private static StackPanel CreateIconTextRow(string glyph, string text)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        row.Children.Add(new FontIcon { Glyph = glyph, FontSize = 13 });
        row.Children.Add(new TextBlock { Text = text, VerticalAlignment = VerticalAlignment.Center });
        return row;
    }

    private static StackPanel CreateSpinnerRow(string text)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        row.Children.Add(new ProgressRing { IsActive = true, Width = 14, Height = 14, VerticalAlignment = VerticalAlignment.Center });
        row.Children.Add(new TextBlock { Text = text, VerticalAlignment = VerticalAlignment.Center });
        return row;
    }

    private static Brush ResolveThemeBrushFor(string key, ElementTheme requestedTheme) =>
        NeutralInteractionBrush.ResolveThemedResource(key, requestedTheme)
        ?? (Application.Current?.Resources is { } res && res.TryGetValue(key, out object? value) && value is Brush brush
            ? brush
            : new SolidColorBrush(Colors.Gray));

    private sealed class OpCancellationHolder : IDisposable
    {
        private CancellationTokenSource? _cts;

        public CancellationToken Reset()
        {
            CancelCurrent();
            _cts = new CancellationTokenSource();
            return _cts.Token;
        }

        public void CancelCurrent()
        {
            if (_cts is null)
            {
                return;
            }

            try
            {
                _cts.Cancel();
                _cts.Dispose();
            }
            catch
            {
            }

            _cts = null;
        }

        public void Dispose() => CancelCurrent();
    }
}
