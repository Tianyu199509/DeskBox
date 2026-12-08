using System.Text;
using DeskBox.Controls.WidgetContents;
using DeskBox.Services;
using DeskBox.Services.Studio;
using DeskBox.Views;
using Microsoft.UI.Input;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.System;
using Windows.UI.Core;

namespace DeskBox.Controls.Studio;

/// <summary>
/// Builds native WinUI 3 inline Plan Confirmation Cards for <c>kind="clarify"</c> Studio turns,
/// combining checkable <see cref="StudioChatMessage.PlanChecklist"/> items, optional multi-dimension
/// choice pills with preselected recommended defaults, a 1-line supplementary note box, and a
/// 1-click "Build with Selected Plan" action that syncs to <c>brief.md</c>.
/// </summary>
internal static class StudioClarifyCardBuilder
{
    internal static bool CanSubmitClarifyPlan(
        bool isBusy,
        int checklistCount,
        int checkedChecklistCount,
        string? supplementaryNote) =>
        !isBusy &&
        (checklistCount <= 0 || checkedChecklistCount > 0 || !string.IsNullOrWhiteSpace(supplementaryNote));

    private sealed class DraftQuestionSnapshot
    {
        public HashSet<int> SelectedOptionIndices { get; } = [];
        public bool CustomInputActive { get; set; }
        public string CustomText { get; set; } = string.Empty;
    }

    private sealed class DraftPlanSnapshot
    {
        public List<DraftQuestionSnapshot> Questions { get; } = [];
        public HashSet<int>? CheckedChecklistIndices { get; set; }
        public string SupplementText { get; set; } = string.Empty;
    }

    internal sealed class QuestionSelectionState
    {
        public required StudioClarifyQuestionSpec Spec { get; init; }
        public HashSet<int> SelectedOptionIndices { get; } = [];
        public bool CustomInputActive { get; set; }
        public string CustomText { get; set; } = string.Empty;
        public List<Button> OptionButtons { get; } = [];
        public Button? CustomToggleButton { get; set; }
        public TextBox? CustomTextBox { get; set; }
    }

    private static readonly Dictionary<string, DraftPlanSnapshot> s_draftSelectionsByMessageId =
        new(StringComparer.Ordinal);

    internal static UIElement Build(
        CustomWidgetStudioWindow shell,
        StudioChatMessage message,
        bool isChinese,
        bool isFollowedByNewerTurn = false)
    {
        LocalizationService loc = shell.Localization;
        string cultureName = loc.CurrentCultureName;
        Windows.UI.Color accent = StudioUiPrimitives.ResolveAccentColor(shell);
        bool isDark = StudioUiPrimitives.GetStudioExplicitTheme(shell) == ElementTheme.Dark;

        // Compact receipt state once submitted, superseded, or bypassed by a newer user turn
        if (!string.IsNullOrWhiteSpace(message.SubmittedSummary) || message.IsSuperseded || isFollowedByNewerTurn)
        {
            s_draftSelectionsByMessageId.Remove(message.Id);
            string receiptText = !string.IsNullOrWhiteSpace(message.SubmittedSummary)
                ? message.SubmittedSummary!
                : (isFollowedByNewerTurn
                    ? loc.T("CustomWidget.Workshop.Clarify.ContinuedFollowUp")
                    : BuildDefaultSummaryLine(message.ClarifyQuestions, message.PlanChecklist, cultureName, loc));

            var receiptRow = new Grid { ColumnSpacing = 8 };
            receiptRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            receiptRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            receiptRow.Children.Add(new FontIcon
            {
                Glyph = "\uE73E",
                FontSize = 12,
                Foreground = StudioUiPrimitives.ThemeBrush(shell, "AccentTextFillColorPrimaryBrush"),
                VerticalAlignment = VerticalAlignment.Center
            });

            var summaryBlock = new TextBlock
            {
                Text = receiptText,
                FontSize = 12,
                Foreground = StudioUiPrimitives.ThemeBrush(shell, "TextFillColorSecondaryBrush"),
                TextWrapping = TextWrapping.Wrap,
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(summaryBlock, 1);
            receiptRow.Children.Add(summaryBlock);

            return new Border
            {
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(10, 7, 10, 7),
                BorderThickness = new Thickness(1),
                BorderBrush = new SolidColorBrush(Windows.UI.Color.FromArgb((byte)(isDark ? 64 : 52), accent.R, accent.G, accent.B)),
                Background = new SolidColorBrush(Windows.UI.Color.FromArgb((byte)(isDark ? 22 : 16), accent.R, accent.G, accent.B)),
                Child = receiptRow
            };
        }

        var rootStack = new StackPanel { Spacing = 10 };
        var states = new List<QuestionSelectionState>(message.ClarifyQuestions.Count);
        bool isBusy = shell.Session.IsAnyStudioJobRunning;
        Action? refreshSubmitState = null;
        s_draftSelectionsByMessageId.TryGetValue(message.Id, out DraftPlanSnapshot? savedPlan);

        var checkedChecklistIndices = new HashSet<int>();
        if (savedPlan?.CheckedChecklistIndices is { } savedChecklist)
        {
            foreach (int idx in savedChecklist)
            {
                if (idx >= 0 && idx < message.PlanChecklist.Count)
                {
                    checkedChecklistIndices.Add(idx);
                }
            }
        }
        else
        {
            for (int i = 0; i < message.PlanChecklist.Count; i++)
            {
                checkedChecklistIndices.Add(i);
            }
        }

        string supplementNote = savedPlan?.SupplementText ?? string.Empty;

        void PersistDraftSnapshot()
        {
            if (string.IsNullOrWhiteSpace(message.Id))
            {
                return;
            }

            if (s_draftSelectionsByMessageId.Count >= 64 && !s_draftSelectionsByMessageId.ContainsKey(message.Id))
            {
                s_draftSelectionsByMessageId.Clear();
            }

            var planSnap = new DraftPlanSnapshot
            {
                CheckedChecklistIndices = [.. checkedChecklistIndices],
                SupplementText = supplementNote
            };
            foreach (QuestionSelectionState s in states)
            {
                var snap = new DraftQuestionSnapshot
                {
                    CustomInputActive = s.CustomInputActive,
                    CustomText = s.CustomText
                };
                foreach (int sel in s.SelectedOptionIndices)
                {
                    snap.SelectedOptionIndices.Add(sel);
                }
                planSnap.Questions.Add(snap);
            }

            s_draftSelectionsByMessageId[message.Id] = planSnap;
        }

        // Section 1: Checkable PlanChecklist items
        if (message.PlanChecklist.Count > 0)
        {
            var checklistGroup = new StackPanel { Spacing = 5 };
            var checklistHeaderRow = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 6,
                VerticalAlignment = VerticalAlignment.Center
            };
            checklistHeaderRow.Children.Add(new TextBlock
            {
                Text = loc.T("CustomWidget.Workshop.Clarify.PlanChecklistHeader"),
                FontSize = 12,
                FontWeight = FontWeights.SemiBold,
                Foreground = StudioUiPrimitives.ThemeBrush(shell, "TextFillColorPrimaryBrush"),
                VerticalAlignment = VerticalAlignment.Center
            });
            checklistHeaderRow.Children.Add(new TextBlock
            {
                Text = loc.T("CustomWidget.Workshop.Clarify.ChecklistToggleHint"),
                FontSize = 11,
                Foreground = StudioUiPrimitives.ThemeBrush(shell, "TextFillColorTertiaryBrush"),
                VerticalAlignment = VerticalAlignment.Center
            });
            checklistGroup.Children.Add(checklistHeaderRow);

            var itemsStack = new StackPanel { Spacing = 4 };
            for (int i = 0; i < message.PlanChecklist.Count; i++)
            {
                int capturedIdx = i;
                string itemText = message.PlanChecklist[i];
                var checkIcon = new FontIcon
                {
                    FontSize = 12.5,
                    VerticalAlignment = VerticalAlignment.Center
                };
                var itemLabel = new TextBlock
                {
                    Text = itemText,
                    FontSize = 12,
                    TextWrapping = TextWrapping.Wrap,
                    VerticalAlignment = VerticalAlignment.Center
                };
                var itemGrid = new Grid { ColumnSpacing = 8 };
                itemGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                itemGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                itemGrid.Children.Add(checkIcon);
                Grid.SetColumn(itemLabel, 1);
                itemGrid.Children.Add(itemLabel);

                var itemBtn = new Button
                {
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    HorizontalContentAlignment = HorizontalAlignment.Stretch,
                    MinHeight = 30,
                    Padding = new Thickness(9, 5, 9, 5),
                    CornerRadius = new CornerRadius(6),
                    IsEnabled = !isBusy,
                    Content = itemGrid
                };
                AutomationProperties.SetName(itemBtn, itemText);

                void RefreshChecklistRow()
                {
                    bool isChecked = checkedChecklistIndices.Contains(capturedIdx);
                    checkIcon.Glyph = isChecked ? "\uE73A" : "\uE739";
                    checkIcon.Foreground = StudioUiPrimitives.ThemeBrush(
                        shell,
                        isChecked ? "AccentTextFillColorPrimaryBrush" : "TextFillColorTertiaryBrush");
                    itemLabel.Foreground = StudioUiPrimitives.ThemeBrush(
                        shell,
                        isChecked ? "TextFillColorPrimaryBrush" : "TextFillColorTertiaryBrush");
                    itemBtn.Opacity = isChecked ? 1.0 : 0.72;
                    itemBtn.BorderThickness = new Thickness(1);
                    itemBtn.BorderBrush = isChecked
                        ? new SolidColorBrush(Windows.UI.Color.FromArgb((byte)(isDark ? 96 : 76), accent.R, accent.G, accent.B))
                        : StudioUiPrimitives.ThemeBrush(shell, "DividerStrokeColorDefaultBrush");
                    itemBtn.Background = isChecked
                        ? new SolidColorBrush(Windows.UI.Color.FromArgb((byte)(isDark ? 30 : 18), accent.R, accent.G, accent.B))
                        : StudioUiPrimitives.ThemeBrush(shell, "SubtleFillColorTertiaryBrush");
                }

                itemBtn.Click += (_, _) =>
                {
                    if (!checkedChecklistIndices.Remove(capturedIdx))
                    {
                        checkedChecklistIndices.Add(capturedIdx);
                    }

                    PersistDraftSnapshot();
                    RefreshChecklistRow();
                    refreshSubmitState?.Invoke();
                };

                RefreshChecklistRow();
                itemsStack.Children.Add(itemBtn);
            }

            checklistGroup.Children.Add(itemsStack);
            rootStack.Children.Add(checklistGroup);
        }

        // Section 2: Optional ClarifyQuestions pills
        int questionOrdinal = 0;
        foreach (StudioClarifyQuestionSpec q in message.ClarifyQuestions)
        {
            if (q.Options.Count == 0)
            {
                continue;
            }

            var qState = new QuestionSelectionState { Spec = q };
            DraftQuestionSnapshot? restored = savedPlan is not null && questionOrdinal < savedPlan.Questions.Count
                ? savedPlan.Questions[questionOrdinal]
                : null;
            questionOrdinal++;

            if (restored is not null)
            {
                qState.CustomInputActive = restored.CustomInputActive;
                qState.CustomText = restored.CustomText;
                foreach (int idx in restored.SelectedOptionIndices)
                {
                    if (idx >= 0 && idx < q.Options.Count)
                    {
                        qState.SelectedOptionIndices.Add(idx);
                    }
                }
            }
            else
            {
                for (int i = 0; i < q.Options.Count; i++)
                {
                    if (q.Options[i].Recommended)
                    {
                        qState.SelectedOptionIndices.Add(i);
                        if (!q.MultiSelect)
                        {
                            break;
                        }
                    }
                }
            }
            if (qState.SelectedOptionIndices.Count == 0 && !qState.CustomInputActive)
            {
                qState.SelectedOptionIndices.Add(0);
            }

            states.Add(qState);

            var groupStack = new StackPanel { Spacing = 6 };
            var headerRow = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 6,
                VerticalAlignment = VerticalAlignment.Center
            };
            headerRow.Children.Add(new TextBlock
            {
                Text = q.Header,
                FontSize = 12,
                FontWeight = FontWeights.SemiBold,
                Foreground = StudioUiPrimitives.ThemeBrush(shell, "TextFillColorPrimaryBrush"),
                VerticalAlignment = VerticalAlignment.Center
            });
            if (q.MultiSelect)
            {
                headerRow.Children.Add(new TextBlock
                {
                    Text = loc.T("CustomWidget.Workshop.Clarify.MultiSelectHint"),
                    FontSize = 11,
                    Foreground = StudioUiPrimitives.ThemeBrush(shell, "TextFillColorTertiaryBrush"),
                    VerticalAlignment = VerticalAlignment.Center
                });
            }
            groupStack.Children.Add(headerRow);

            var optionsWrap = new CustomWidgetWrapPanel
            {
                HorizontalSpacing = 6,
                VerticalSpacing = 6
            };

            string customLabel = loc.T("CustomWidget.Workshop.Clarify.CustomButton");
            void RefreshQuestionVisuals()
            {
                for (int idx = 0; idx < qState.OptionButtons.Count; idx++)
                {
                    bool selected = qState.SelectedOptionIndices.Contains(idx) && (!qState.CustomInputActive || q.MultiSelect);
                    StudioClarifyOptionSpec optSpec = q.Options[idx];
                    string displayLabel = optSpec.Recommended
                        ? loc.Format("CustomWidget.Workshop.Clarify.RecommendedOptionFormat", optSpec.Label)
                        : optSpec.Label;
                    ApplyPillSelectionChrome(shell, qState.OptionButtons[idx], displayLabel, selected, accent, isDark);
                }

                if (qState.CustomToggleButton is not null)
                {
                    ApplyPillSelectionChrome(shell, qState.CustomToggleButton, customLabel, qState.CustomInputActive, accent, isDark);
                }

                if (qState.CustomTextBox is not null)
                {
                    qState.CustomTextBox.Visibility = qState.CustomInputActive
                        ? Visibility.Visible
                        : Visibility.Collapsed;
                }
            }

            for (int i = 0; i < q.Options.Count; i++)
            {
                int capturedIdx = i;
                var optBtn = new Button
                {
                    MinHeight = 28,
                    Padding = new Thickness(10, 4, 10, 4),
                    CornerRadius = new CornerRadius(6),
                    FontSize = 12,
                    IsEnabled = !isBusy
                };
                AutomationProperties.SetName(optBtn, q.Options[i].Label);
                optBtn.Click += (_, _) =>
                {
                    if (q.MultiSelect)
                    {
                        if (!qState.SelectedOptionIndices.Remove(capturedIdx))
                        {
                            qState.SelectedOptionIndices.Add(capturedIdx);
                        }
                    }
                    else
                    {
                        qState.CustomInputActive = false;
                        qState.SelectedOptionIndices.Clear();
                        qState.SelectedOptionIndices.Add(capturedIdx);
                    }

                    PersistDraftSnapshot();
                    RefreshQuestionVisuals();
                };

                qState.OptionButtons.Add(optBtn);
                optionsWrap.Children.Add(optBtn);
            }

            if (q.AllowCustomInput)
            {
                var customBtn = new Button
                {
                    MinHeight = 28,
                    Padding = new Thickness(10, 4, 10, 4),
                    CornerRadius = new CornerRadius(6),
                    FontSize = 12,
                    IsEnabled = !isBusy
                };
                AutomationProperties.SetName(customBtn, customLabel);

                var customBox = new TextBox
                {
                    Text = qState.CustomText,
                    PlaceholderText = !string.IsNullOrWhiteSpace(q.Placeholder)
                        ? q.Placeholder!
                        : loc.T("CustomWidget.Workshop.Clarify.CustomPlaceholder"),
                    FontSize = 12,
                    MinHeight = 30,
                    Padding = new Thickness(9, 5, 9, 5),
                    CornerRadius = new CornerRadius(6),
                    Visibility = Visibility.Collapsed,
                    IsEnabled = !isBusy
                };
                customBox.TextChanged += (_, _) =>
                {
                    qState.CustomText = customBox.Text?.Trim() ?? string.Empty;
                    PersistDraftSnapshot();
                };

                customBtn.Click += (_, _) =>
                {
                    qState.CustomInputActive = !qState.CustomInputActive;
                    if (qState.CustomInputActive && !q.MultiSelect)
                    {
                        qState.SelectedOptionIndices.Clear();
                    }
                    else if (!qState.CustomInputActive && qState.SelectedOptionIndices.Count == 0)
                    {
                        qState.SelectedOptionIndices.Add(0);
                    }

                    PersistDraftSnapshot();
                    RefreshQuestionVisuals();
                    if (qState.CustomInputActive)
                    {
                        customBox.Focus(FocusState.Programmatic);
                    }
                };

                qState.CustomToggleButton = customBtn;
                qState.CustomTextBox = customBox;
                optionsWrap.Children.Add(customBtn);
                groupStack.Children.Add(optionsWrap);
                groupStack.Children.Add(customBox);
            }
            else
            {
                groupStack.Children.Add(optionsWrap);
            }

            RefreshQuestionVisuals();
            rootStack.Children.Add(groupStack);
        }

        // Section 3: Supplementary 1-line micro-tweak box
        var supplementBox = new TextBox
        {
            Text = supplementNote,
            PlaceholderText = loc.T("CustomWidget.Workshop.Clarify.SupplementPlaceholder"),
            FontSize = 12,
            MinHeight = 30,
            MaxLength = 240,
            Padding = new Thickness(9, 5, 9, 5),
            CornerRadius = new CornerRadius(6),
            IsEnabled = !isBusy
        };
        supplementBox.TextChanged += (_, _) =>
        {
            supplementNote = supplementBox.Text?.Trim() ?? string.Empty;
            PersistDraftSnapshot();
            refreshSubmitState?.Invoke();
        };
        rootStack.Children.Add(supplementBox);

        async Task SubmitConfirmedPlanAsync()
        {
            if (shell.Session.IsAnyStudioJobRunning ||
                !CanSubmitClarifyPlan(false, message.PlanChecklist.Count, checkedChecklistIndices.Count, supplementNote))
            {
                return;
            }

            var checkedItems = new List<string>(message.PlanChecklist.Count);
            var uncheckedItems = new List<string>();
            for (int i = 0; i < message.PlanChecklist.Count; i++)
            {
                string rawItem = message.PlanChecklist[i];
                if (string.IsNullOrWhiteSpace(rawItem))
                {
                    continue;
                }

                if (checkedChecklistIndices.Contains(i))
                {
                    checkedItems.Add(rawItem.Trim());
                }
                else
                {
                    uncheckedItems.Add(rawItem.Trim());
                }
            }

            (string composedPrompt, string receiptSummary) = ComposeConfirmedPlanPrompt(
                states,
                checkedItems,
                supplementNote,
                cultureName,
                loc,
                includeOptionValues: message.Kind == "proposal");
            s_draftSelectionsByMessageId.Remove(message.Id);

            if (checkedItems.Count > 0 || uncheckedItems.Count > 0)
            {
                shell.Session.MergeTurnBriefUpdates(
                    new StudioBriefUpdateSpec
                    {
                        AddConfirmed = checkedItems,
                        AddRejected = uncheckedItems
                    },
                    newManifest: null,
                    userPrompt: null, stampRevision: false);
                shell.ChatPanel.RefreshBriefButtonChrome();
            }

            MarkClarifyMessageSubmitted(shell, message.Id, receiptSummary);
            await shell.Generation.BeginConfirmedPlanGenerationAsync(
                message,
                composedPrompt,
                receiptSummary,
                checkedItems);
        }

        supplementBox.PreviewKeyDown += (_, e) =>
        {
            if (DeskBox.Helpers.ImeCompositionGuard.IsImeCompositionKeyEvent(e))
            {
                return;
            }

            if (e.Key == VirtualKey.Enter)
            {
                CoreVirtualKeyStates shift = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift);
                if ((shift & CoreVirtualKeyStates.Down) == 0)
                {
                    e.Handled = true;
                    _ = StudioUiPrimitives.SafeInvokeAsync(shell, "SubmitClarifyPlanEnter", SubmitConfirmedPlanAsync);
                }
            }
        };

        // Section 4: Footer bar (hint + primary "Build with Selected Plan" button)
        var footerGrid = new Grid
        {
            ColumnSpacing = 10,
            Margin = new Thickness(0, 2, 0, 0)
        };
        footerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        footerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        string normalHintText = loc.T(states.Count > 0
            ? "CustomWidget.Workshop.Clarify.PreselectedHint"
            : "CustomWidget.Workshop.Clarify.ChecklistReadyHint");
        var footerHint = new TextBlock
        {
            Text = normalHintText,
            FontSize = 11.5,
            Foreground = StudioUiPrimitives.ThemeBrush(shell, "TextFillColorTertiaryBrush"),
            VerticalAlignment = VerticalAlignment.Center,
            TextWrapping = TextWrapping.Wrap
        };
        footerGrid.Children.Add(footerHint);

        string submitText = loc.T("CustomWidget.Workshop.Clarify.SubmitPlanButton");
        var submitBtn = new Button
        {
            Height = 30,
            Padding = new Thickness(13, 0, 13, 0),
            CornerRadius = new CornerRadius(6),
            Style = StudioUiPrimitives.AccentButtonStyle(),
            IsEnabled = CanSubmitClarifyPlan(isBusy, message.PlanChecklist.Count, checkedChecklistIndices.Count, supplementNote),
            Content = StudioUiPrimitives.CreateSmallIconLabel("\uE945", submitText)
        };
        AutomationProperties.SetName(submitBtn, submitText);
        submitBtn.Click += (_, _) => _ = StudioUiPrimitives.SafeInvokeAsync(shell, "SubmitClarifyPlan", SubmitConfirmedPlanAsync);

        refreshSubmitState = () =>
        {
            bool canSubmit = CanSubmitClarifyPlan(
                isBusy,
                message.PlanChecklist.Count,
                checkedChecklistIndices.Count,
                supplementNote);
            submitBtn.IsEnabled = canSubmit;
            if (!isBusy && !canSubmit)
            {
                footerHint.Text = loc.T("CustomWidget.Workshop.Clarify.SelectAtLeastOneHint");
                footerHint.Foreground = StudioUiPrimitives.ThemeBrush(shell, "SystemFillColorCautionBrush");
            }
            else
            {
                footerHint.Text = normalHintText;
                footerHint.Foreground = StudioUiPrimitives.ThemeBrush(shell, "TextFillColorTertiaryBrush");
            }
        };
        refreshSubmitState();

        Grid.SetColumn(submitBtn, 1);
        footerGrid.Children.Add(submitBtn);
        rootStack.Children.Add(footerGrid);

        return new Border
        {
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(12, 10, 12, 10),
            BorderThickness = new Thickness(1),
            BorderBrush = new SolidColorBrush(Windows.UI.Color.FromArgb((byte)(isDark ? 92 : 76), accent.R, accent.G, accent.B)),
            Background = new SolidColorBrush(Windows.UI.Color.FromArgb((byte)(isDark ? 24 : 16), accent.R, accent.G, accent.B)),
            Child = rootStack
        };
    }

    private static void ApplyPillSelectionChrome(
        CustomWidgetStudioWindow shell,
        Button btn,
        string labelText,
        bool isSelected,
        Windows.UI.Color accent,
        bool isDark)
    {
        if (isSelected)
        {
            btn.Background = new SolidColorBrush(Windows.UI.Color.FromArgb((byte)(isDark ? 56 : 36), accent.R, accent.G, accent.B));
            btn.BorderBrush = new SolidColorBrush(Windows.UI.Color.FromArgb((byte)(isDark ? 175 : 150), accent.R, accent.G, accent.B));
            btn.BorderThickness = new Thickness(1);
            Brush fg = StudioUiPrimitives.ThemeBrush(shell, "AccentTextFillColorPrimaryBrush");
            btn.Foreground = fg;
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5 };
            row.Children.Add(new FontIcon
            {
                Glyph = "\uE73E",
                FontSize = 10.5,
                Foreground = fg,
                VerticalAlignment = VerticalAlignment.Center
            });
            row.Children.Add(new TextBlock
            {
                Text = labelText,
                FontSize = 12,
                FontWeight = FontWeights.SemiBold,
                Foreground = fg,
                VerticalAlignment = VerticalAlignment.Center
            });
            btn.Content = row;
        }
        else
        {
            btn.Background = StudioUiPrimitives.ThemeBrush(shell, "SubtleFillColorSecondaryBrush");
            btn.BorderBrush = StudioUiPrimitives.ThemeBrush(shell, "CardStrokeColorDefaultBrush");
            btn.BorderThickness = new Thickness(1);
            Brush fg = StudioUiPrimitives.ThemeBrush(shell, "TextFillColorPrimaryBrush");
            btn.Foreground = fg;
            btn.Content = new TextBlock
            {
                Text = labelText,
                FontSize = 12,
                Foreground = fg,
                VerticalAlignment = VerticalAlignment.Center
            };
        }
    }

    internal static (string Prompt, string ReceiptSummary) ComposeConfirmedPlanPrompt(
        IReadOnlyList<QuestionSelectionState> states,
        bool isChinese)
        => ComposeConfirmedPlanPrompt(states, isChinese ? "zh-CN" : "en-US", loc: null);

    internal static (string Prompt, string ReceiptSummary) ComposeConfirmedPlanPrompt(
        IReadOnlyList<QuestionSelectionState> states,
        string cultureName,
        LocalizationService? loc)
        => ComposeConfirmedPlanPrompt(states, checkedChecklistItems: null, supplementaryNote: null, cultureName, loc);

    internal static (string Prompt, string ReceiptSummary) ComposeConfirmedPlanPrompt(
        IReadOnlyList<QuestionSelectionState> states,
        IReadOnlyList<string>? checkedChecklistItems,
        string? supplementaryNote,
        string cultureName,
        LocalizationService? loc,
        bool includeOptionValues = false)
    {
        bool useFullWidthPunct = cultureName.StartsWith("zh", StringComparison.OrdinalIgnoreCase) ||
                                 cultureName.StartsWith("ja", StringComparison.OrdinalIgnoreCase);
        string sep = useFullWidthPunct ? "、" : ", ";
        string colon = useFullWidthPunct ? "：" : ": ";

        var promptSb = new StringBuilder(320);
        promptSb.AppendLine(TranslateClarify(loc, cultureName, "CustomWidget.Workshop.Clarify.ConfirmedPromptHeader"));

        var summaryParts = new List<string>(states.Count + 2);
        if (checkedChecklistItems is { Count: > 0 })
        {
            foreach (string item in checkedChecklistItems)
            {
                if (!string.IsNullOrWhiteSpace(item))
                {
                    promptSb.Append("- [x] ").AppendLine(item.Trim());
                }
            }

            summaryParts.Add(FormatClarify(
                loc,
                cultureName,
                "CustomWidget.Workshop.Clarify.ChecklistConfirmedCountFormat",
                checkedChecklistItems.Count));
        }

        foreach (QuestionSelectionState st in states)
        {
            var chosenLabels = new List<string>(3);
            var chosenBriefs = new List<string>();
            foreach (int idx in st.SelectedOptionIndices.OrderBy(static x => x))
            {
                if (idx >= 0 && idx < st.Spec.Options.Count)
                {
                    StudioClarifyOptionSpec opt = st.Spec.Options[idx];
                    string readable = !string.IsNullOrWhiteSpace(opt.Label) ? opt.Label.Trim() : opt.Value.Trim();
                    if (!string.IsNullOrEmpty(readable))
                    {
                        chosenLabels.Add(readable);
                        if (includeOptionValues && !string.IsNullOrWhiteSpace(opt.Value) && opt.Value != readable)
                        {
                            chosenBriefs.Add(opt.Value.Trim());
                        }
                    }
                }
            }

            if (st.CustomInputActive && !string.IsNullOrWhiteSpace(st.CustomText))
            {
                chosenLabels.Add(st.CustomText);
            }

            if (chosenLabels.Count == 0 && st.Spec.Options.Count > 0)
            {
                StudioClarifyOptionSpec first = st.Spec.Options[0];
                chosenLabels.Add(!string.IsNullOrWhiteSpace(first.Label) ? first.Label.Trim() : first.Value.Trim());
            }

            if (chosenLabels.Count > 0)
            {
                string joined = string.Join(sep, chosenLabels);
                promptSb.Append("- ").Append(st.Spec.Header).Append(colon).AppendLine(joined);
                foreach (string brief in chosenBriefs)
                {
                    promptSb.AppendLine(brief);
                }
                summaryParts.Add($"{st.Spec.Header}: {joined}");
            }
        }

        if (!string.IsNullOrWhiteSpace(supplementaryNote))
        {
            string trimmedNote = supplementaryNote.Trim();
            string noteHeader = TranslateClarify(loc, cultureName, "CustomWidget.Workshop.Clarify.SupplementHeader");
            promptSb.Append("- ").Append(noteHeader).Append(colon).AppendLine(trimmedNote);
            summaryParts.Add(trimmedNote.Length > 28 ? trimmedNote[..27] + "…" : trimmedNote);
        }

        string summaryBody = summaryParts.Count > 0
            ? string.Join("  |  ", summaryParts)
            : TranslateClarify(loc, cultureName, "CustomWidget.Workshop.Process.PhaseCompleted");
        string receipt = FormatClarify(loc, cultureName, "CustomWidget.Workshop.Clarify.ConfirmedSummaryFormat", summaryBody);
        return (promptSb.ToString().Trim(), receipt);
    }

    private static string BuildDefaultSummaryLine(
        IReadOnlyList<StudioClarifyQuestionSpec> questions,
        IReadOnlyList<string> checklist,
        string cultureName,
        LocalizationService? loc)
    {
        var parts = new List<string>(questions.Count + 1);
        if (checklist.Count > 0)
        {
            parts.Add(FormatClarify(
                loc,
                cultureName,
                "CustomWidget.Workshop.Clarify.ChecklistConfirmedCountFormat",
                checklist.Count));
        }

        foreach (StudioClarifyQuestionSpec q in questions)
        {
            StudioClarifyOptionSpec? rec = q.Options.FirstOrDefault(static o => o.Recommended) ?? q.Options.FirstOrDefault();
            if (rec is not null)
            {
                parts.Add($"{q.Header}: {rec.Label}");
            }
        }

        return FormatClarify(
            loc,
            cultureName,
            "CustomWidget.Workshop.Clarify.ConfirmedSummaryFormat",
            parts.Count > 0
                ? string.Join("  |  ", parts)
                : TranslateClarify(loc, cultureName, "CustomWidget.Workshop.Process.PhaseCompleted"));
    }

    private static string TranslateClarify(LocalizationService? loc, string cultureName, string key) =>
        loc is not null
            ? loc.T(key)
            : LocalizationService.TranslateForCulture(cultureName, key);

    private static string FormatClarify(LocalizationService? loc, string cultureName, string key, object arg0) =>
        loc is not null
            ? loc.Format(key, arg0)
            : string.Format(System.Globalization.CultureInfo.CurrentCulture, LocalizationService.TranslateForCulture(cultureName, key), arg0);

    private static void MarkClarifyMessageSubmitted(
        CustomWidgetStudioWindow shell,
        string messageId,
        string submittedSummary)
    {
        List<StudioChatMessage> list = shell.Session.ChatMessages;
        for (int i = 0; i < list.Count; i++)
        {
            if (string.Equals(list[i].Id, messageId, StringComparison.Ordinal))
            {
                list[i] = list[i] with { SubmittedSummary = submittedSummary };
                shell.Session.PersistActiveDraftIfDirty();
                break;
            }
        }
    }
}
