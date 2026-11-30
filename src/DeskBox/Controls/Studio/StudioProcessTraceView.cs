using System.Globalization;
using System.Text;
using DeskBox.Controls.WidgetContents;
using DeskBox.Models;
using DeskBox.Services;
using DeskBox.Services.Studio;
using DeskBox.Views;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace DeskBox.Controls.Studio;

/// <summary>
/// Native WinUI 3 Fluent 2 renderer for the Custom Widget Workshop's 4-phase process record
/// (<c>1 · 理解需求</c> → <c>2 · 搭建结构</c> → <c>3 · 编写逻辑</c> → <c>4 · 校验修复</c>),
/// supporting live streaming auto-collapse, paused Phase-1 plan confirmation, verified checklist
/// badges, and lazy 3-level (<c>L1 Phase → L2 Step/Thought → L3 Raw Detail</c>) retrospective inspection.
/// </summary>
internal static class StudioProcessTraceView
{
    private static readonly StudioProcessPhase[] AllPhases =
    [
        StudioProcessPhase.Understand,
        StudioProcessPhase.Assemble,
        StudioProcessPhase.Script,
        StudioProcessPhase.Validate
    ];

    internal sealed class LiveStepRowRefs
    {
        public required StackPanel Root { get; init; }
        public required Grid MainRow { get; init; }
        public required Grid IndicatorSlot { get; init; }
        public required TextBlock LabelText { get; init; }
        public required CustomWidgetWrapPanel NodePillsWrap { get; init; }
        public required TextBlock DurationText { get; init; }
        public required Button DetailToggleBtn { get; init; }
        public required FontIcon DetailChevron { get; init; }
        public required Border DetailBox { get; init; }
        public required TextBlock DetailText { get; init; }
        public StudioProcessStepKind Kind { get; set; }
        public string? BoundDetail { get; set; }
    }

    private sealed class LivePhaseSlot
    {
        public required StudioProcessPhase Phase { get; init; }
        public required Border Container { get; init; }
        public required Button HeaderButton { get; init; }
        public required Grid IndicatorSlot { get; init; }
        public required TextBlock PhaseTitleText { get; init; }
        public required TextBlock SummaryText { get; init; }
        public required TextBlock DurationText { get; init; }
        public required FontIcon ChevronIcon { get; init; }
        public required StackPanel BodyPanel { get; init; }
        public required StackPanel LiveThinkingHost { get; init; }
        public required StackPanel StepsPanel { get; init; }
        public List<StudioCoCreationChatPanel.ReconciledTraceEntry<LiveStepRowRefs>> StepCache { get; } = [];
        public StudioProcessPhaseVisualState? LastVisualState { get; set; }
        public bool IsExpanded { get; set; }
    }

    internal sealed class LiveProcessTraceCard
    {
        private readonly CustomWidgetStudioWindow _shell;
        private readonly LocalizationService _loc;
        private readonly bool _isChinese;
        private readonly ProgressRing _headerRing;
        private readonly TextBlock _stageTitleText;
        private readonly Border _statsBadgeBorder;
        private readonly TextBlock _statsBadgeText;
        private readonly Dictionary<StudioProcessPhase, LivePhaseSlot> _phaseSlots = new(4);
        private readonly Dictionary<StudioProcessPhase, bool?> _manualPhaseOverride = new(4);
        private readonly Border _liveThinkingBorder;
        private readonly TextBlock _liveThinkingTitleText;
        private readonly TextBlock _liveThinkingPreviewText;
        private readonly Button _liveThinkingRawToggleBtn;
        private readonly ScrollViewer _liveThinkingRawScroller;
        private readonly TextBlock _liveThinkingRawText;

        private StudioProcessPhase _lastAutoActivePhase = StudioProcessPhase.Understand;
        private StudioProcessPhase? _mountedLiveThinkingPhase;
        private bool _rawThinkingExpanded;
        private bool _autoExpandNextSettledThinkingRow;
        private bool _liveThinkingStickToBottom = true;
        private double _lastThinkingScrollOffset;
        private int _programmaticThinkingScrollDepth;

        internal Border RootElement { get; }

        public LiveProcessTraceCard(
            CustomWidgetStudioWindow shell,
            string initialStageTitle,
            string? detectedWidgetName,
            string activeModelName,
            TimeSpan initialElapsed,
            int initialTokenTotal,
            AiGenerationStage initialStage,
            IReadOnlyList<StudioStreamStepItem> initialSteps)
        {
            _shell = shell;
            _loc = shell.Localization;
            _isChinese = _loc.CurrentCultureName.StartsWith("zh", StringComparison.OrdinalIgnoreCase);

            var column = new StackPanel { Spacing = 8 };

            // 1. Top live status header (calm model · mm:ss pill, detailed tokens in tooltip)
            var headerGrid = new Grid
            {
                ColumnSpacing = 8,
                Padding = new Thickness(2, 0, 2, 0)
            };
            headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var titleLeft = new Grid { ColumnSpacing = 9, VerticalAlignment = VerticalAlignment.Center };
            titleLeft.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            titleLeft.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            _headerRing = new ProgressRing
            {
                IsActive = true,
                Width = 15,
                Height = 15,
                Foreground = StudioUiPrimitives.ThemeBrush(_shell, "TextFillColorSecondaryBrush"),
                VerticalAlignment = VerticalAlignment.Center
            };
            titleLeft.Children.Add(_headerRing);

            _stageTitleText = new TextBlock
            {
                Text = FormatStageHeadline(initialStageTitle, detectedWidgetName),
                FontSize = 13,
                FontWeight = FontWeights.SemiBold,
                Foreground = StudioUiPrimitives.ThemeBrush(_shell, "TextFillColorPrimaryBrush"),
                VerticalAlignment = VerticalAlignment.Center,
                MaxLines = 1,
                TextWrapping = TextWrapping.NoWrap,
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            Grid.SetColumn(_stageTitleText, 1);
            titleLeft.Children.Add(_stageTitleText);
            headerGrid.Children.Add(titleLeft);

            _statsBadgeText = new TextBlock
            {
                FontSize = 11.5,
                Foreground = StudioUiPrimitives.ThemeBrush(_shell, "TextFillColorSecondaryBrush"),
                VerticalAlignment = VerticalAlignment.Center
            };
            _statsBadgeBorder = new Border
            {
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(8, 2, 8, 2),
                Background = StudioUiPrimitives.ThemeBrush(_shell, "SubtleFillColorSecondaryBrush"),
                VerticalAlignment = VerticalAlignment.Center,
                Child = _statsBadgeText
            };
            Grid.SetColumn(_statsBadgeBorder, 1);
            headerGrid.Children.Add(_statsBadgeBorder);
            column.Children.Add(headerGrid);

            // 2. Shared live thinking stream (mounted at the chronological bottom of the active phase)
            var liveThinkStack = new StackPanel { Spacing = 4 };
            var liveThinkTopRow = new Grid { ColumnSpacing = 7 };
            liveThinkTopRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            liveThinkTopRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            liveThinkTopRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            liveThinkTopRow.Children.Add(new FontIcon
            {
                Glyph = "\uE945",
                FontSize = 11.5,
                Foreground = StudioUiPrimitives.ThemeBrush(_shell, "TextFillColorSecondaryBrush"),
                VerticalAlignment = VerticalAlignment.Center
            });

            _liveThinkingTitleText = new TextBlock
            {
                Text = _loc.T("CustomWidget.Workshop.Process.LiveThinkingStreaming"),
                FontSize = 12,
                FontWeight = FontWeights.SemiBold,
                Foreground = StudioUiPrimitives.ThemeBrush(_shell, "TextFillColorPrimaryBrush"),
                MaxLines = 1,
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(_liveThinkingTitleText, 1);
            liveThinkTopRow.Children.Add(_liveThinkingTitleText);

            _liveThinkingRawToggleBtn = new Button
            {
                Height = 22,
                Padding = new Thickness(6, 0, 6, 0),
                CornerRadius = new CornerRadius(4),
                FontSize = 11,
                Foreground = StudioUiPrimitives.ThemeBrush(_shell, "TextFillColorSecondaryBrush"),
                Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
                BorderThickness = new Thickness(0),
                Content = _loc.T("CustomWidget.Workshop.Stream.Expand")
            };
            Grid.SetColumn(_liveThinkingRawToggleBtn, 2);
            liveThinkTopRow.Children.Add(_liveThinkingRawToggleBtn);
            liveThinkStack.Children.Add(liveThinkTopRow);

            _liveThinkingPreviewText = new TextBlock
            {
                FontSize = 11.5,
                LineHeight = 16,
                MaxLines = 2,
                TextWrapping = TextWrapping.Wrap,
                TextTrimming = TextTrimming.CharacterEllipsis,
                Foreground = StudioUiPrimitives.ThemeBrush(_shell, "TextFillColorTertiaryBrush"),
                Visibility = Visibility.Collapsed
            };
            liveThinkStack.Children.Add(_liveThinkingPreviewText);

            _liveThinkingRawText = new TextBlock
            {
                FontSize = 11,
                LineHeight = 16,
                TextWrapping = TextWrapping.Wrap,
                IsTextSelectionEnabled = true,
                Foreground = StudioUiPrimitives.ThemeBrush(_shell, "TextFillColorSecondaryBrush")
            };
            _liveThinkingRawScroller = new ScrollViewer
            {
                MaxHeight = 168,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                Visibility = Visibility.Collapsed,
                Content = _liveThinkingRawText
            };
            _shell.ChatPanel.AttachScrollerWheelHandoff(_liveThinkingRawScroller);
            _liveThinkingRawScroller.ViewChanged += (_, _) =>
            {
                if (_programmaticThinkingScrollDepth > 0)
                {
                    return;
                }

                double offset = _liveThinkingRawScroller.VerticalOffset;
                double distanceToBottom = _liveThinkingRawScroller.ScrollableHeight - offset;
                if (distanceToBottom <= 24.0)
                {
                    _liveThinkingStickToBottom = true;
                }
                else if (offset < _lastThinkingScrollOffset - 1.0)
                {
                    _liveThinkingStickToBottom = false;
                }

                _lastThinkingScrollOffset = offset;
            };
            liveThinkStack.Children.Add(_liveThinkingRawScroller);

            _liveThinkingRawToggleBtn.Click += (_, _) =>
            {
                _rawThinkingExpanded = !_rawThinkingExpanded;
                _autoExpandNextSettledThinkingRow = _rawThinkingExpanded;
                _liveThinkingRawScroller.Visibility = _rawThinkingExpanded ? Visibility.Visible : Visibility.Collapsed;
                _liveThinkingPreviewText.Visibility = !_rawThinkingExpanded && !string.IsNullOrWhiteSpace(_liveThinkingPreviewText.Text)
                    ? Visibility.Visible
                    : Visibility.Collapsed;
                _liveThinkingRawToggleBtn.Content = _loc.T(_rawThinkingExpanded
                    ? "CustomWidget.Workshop.Stream.Collapse"
                    : "CustomWidget.Workshop.Stream.Expand");
                if (_rawThinkingExpanded)
                {
                    _liveThinkingStickToBottom = true;
                    ScrollLiveThinkingToBottom();
                }
            };

            _liveThinkingBorder = new Border
            {
                CornerRadius = new CornerRadius(0),
                Padding = new Thickness(9, 3, 4, 3),
                Margin = new Thickness(2, 1, 0, 1),
                Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
                BorderThickness = new Thickness(2, 0, 0, 0),
                BorderBrush = StudioUiPrimitives.ThemeBrush(_shell, "DividerStrokeColorDefaultBrush"),
                Visibility = Visibility.Collapsed,
                Child = liveThinkStack
            };

            // 3. Fixed 4-phase skeleton
            var phasesStack = new StackPanel { Spacing = 6 };
            foreach (StudioProcessPhase phase in AllPhases)
            {
                LivePhaseSlot slot = CreateLivePhaseSlot(phase);
                _phaseSlots[phase] = slot;
                phasesStack.Children.Add(slot.Container);
            }
            column.Children.Add(phasesStack);

            UpdateElapsed(activeModelName, initialElapsed, initialTokenTotal);
            SyncPhases(initialSteps, initialStage, activeToolName: null, liveThoughtTitle: null, rawThinkingText: null);

            RootElement = new Border
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                CornerRadius = new CornerRadius(0),
                Padding = new Thickness(0, 2, 0, 4),
                BorderThickness = new Thickness(0),
                Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
                Child = column
            };
        }

        private LivePhaseSlot CreateLivePhaseSlot(StudioProcessPhase phase)
        {
            var indicatorSlot = new Grid
            {
                Width = 14,
                Height = 14,
                VerticalAlignment = VerticalAlignment.Center
            };

            var phaseTitleText = new TextBlock
            {
                Text = FormatPhaseIndexedTitle(_loc, phase),
                FontSize = 12,
                VerticalAlignment = VerticalAlignment.Center
            };

            var summaryText = new TextBlock
            {
                FontSize = 11.5,
                Foreground = StudioUiPrimitives.ThemeBrush(_shell, "TextFillColorSecondaryBrush"),
                MaxLines = 1,
                TextWrapping = TextWrapping.NoWrap,
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center
            };

            var durationText = new TextBlock
            {
                FontSize = 11,
                Foreground = StudioUiPrimitives.ThemeBrush(_shell, "TextFillColorTertiaryBrush"),
                VerticalAlignment = VerticalAlignment.Center,
                Visibility = Visibility.Collapsed
            };

            var chevron = new FontIcon
            {
                Glyph = "\uE70D",
                FontSize = 10,
                Foreground = StudioUiPrimitives.ThemeBrush(_shell, "TextFillColorTertiaryBrush"),
                VerticalAlignment = VerticalAlignment.Center
            };

            var headerRow = new Grid { ColumnSpacing = 7 };
            headerRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            headerRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            headerRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            headerRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            headerRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            headerRow.Children.Add(indicatorSlot);
            Grid.SetColumn(phaseTitleText, 1);
            headerRow.Children.Add(phaseTitleText);
            Grid.SetColumn(summaryText, 2);
            headerRow.Children.Add(summaryText);
            Grid.SetColumn(durationText, 3);
            headerRow.Children.Add(durationText);
            Grid.SetColumn(chevron, 4);
            headerRow.Children.Add(chevron);

            var headerBtn = new Button
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                MinHeight = 30,
                Padding = new Thickness(9, 5, 9, 5),
                CornerRadius = new CornerRadius(6),
                Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
                BorderThickness = new Thickness(0),
                Content = headerRow
            };
            AutomationProperties.SetName(headerBtn, FormatPhaseIndexedTitle(_loc, phase));

            var liveThinkingHost = new StackPanel();
            var stepsPanel = new StackPanel { Spacing = 5 };
            var bodyPanel = new StackPanel
            {
                Spacing = 6,
                Padding = new Thickness(10, 2, 10, 8),
                Visibility = Visibility.Collapsed
            };
            // Completed/settled steps come FIRST; live streaming thinking stays at the chronological tail (BOTTOM).
            bodyPanel.Children.Add(stepsPanel);
            bodyPanel.Children.Add(liveThinkingHost);

            var outerStack = new StackPanel { Spacing = 0 };
            outerStack.Children.Add(headerBtn);
            outerStack.Children.Add(bodyPanel);

            var container = new Border
            {
                CornerRadius = new CornerRadius(7),
                BorderThickness = new Thickness(1),
                BorderBrush = StudioUiPrimitives.ThemeBrush(_shell, "DividerStrokeColorDefaultBrush"),
                Background = StudioUiPrimitives.ThemeBrush(_shell, "SubtleFillColorTertiaryBrush"),
                Child = outerStack
            };

            var slot = new LivePhaseSlot
            {
                Phase = phase,
                Container = container,
                HeaderButton = headerBtn,
                IndicatorSlot = indicatorSlot,
                PhaseTitleText = phaseTitleText,
                SummaryText = summaryText,
                DurationText = durationText,
                ChevronIcon = chevron,
                BodyPanel = bodyPanel,
                LiveThinkingHost = liveThinkingHost,
                StepsPanel = stepsPanel
            };

            headerBtn.Click += (_, _) =>
            {
                if (slot.LastVisualState is StudioProcessPhaseVisualState.Pending or StudioProcessPhaseVisualState.Skipped &&
                    slot.StepCache.Count == 0)
                {
                    return;
                }

                bool nextExpanded = !slot.IsExpanded;
                _manualPhaseOverride[phase] = nextExpanded;
                ApplySlotExpansion(slot, nextExpanded);
            };

            return slot;
        }

        public void UpdateElapsed(string model, TimeSpan elapsed, int liveOutputTokens)
        {
            _statsBadgeText.Text = FormatCalmModelTime(model, elapsed);
            string fullStats = _shell.ChatPanel.FormatDirectStatsText(model, elapsed, liveOutputTokens);
            ToolTipService.SetToolTip(_statsBadgeBorder, fullStats);
        }

        public void UpdateProgress(
            AiGenerationStreamProgress progress,
            string stageTitle,
            string? detectedWidgetName,
            IReadOnlyList<StudioStreamStepItem> traceSteps,
            int totalOutputTokens)
        {
            string? latchedTitle = StudioProcessTracePlanner.NormalizeThoughtTitle(progress.LiveThoughtTitle);
            string headline = !string.IsNullOrWhiteSpace(latchedTitle) && progress.Stage == AiGenerationStage.Thinking
                ? latchedTitle!
                : stageTitle;
            _stageTitleText.Text = FormatStageHeadline(headline, detectedWidgetName);

            UpdateElapsed(progress.Model, progress.Elapsed, totalOutputTokens);
            SyncPhases(
                traceSteps,
                progress.Stage,
                progress.ActiveToolName,
                latchedTitle,
                progress.ThinkingText);
        }

        private void SyncPhases(
            IReadOnlyList<StudioStreamStepItem> steps,
            AiGenerationStage stage,
            string? activeToolName,
            string? liveThoughtTitle,
            string? rawThinkingText)
        {
            IReadOnlyList<StudioProcessPhaseGroup> groups = StudioProcessTracePlanner.BuildPhaseGroups(
                steps,
                isInFlight: true,
                currentStage: stage,
                activeToolName: activeToolName,
                turnKind: null,
                translate: key => _loc.T(key),
                format: (key, args) => _loc.Format(key, args));

            StudioProcessPhase currentAutoPhase = groups
                .FirstOrDefault(static g => g.VisualState == StudioProcessPhaseVisualState.Running)?.Phase
                ?? StudioProcessPhase.Understand;
            if (currentAutoPhase != _lastAutoActivePhase)
            {
                // Auto-collapse previous phases and auto-open the newly active phase on phase transitions.
                _manualPhaseOverride.Remove(_lastAutoActivePhase);
                _manualPhaseOverride.Remove(currentAutoPhase);
                _lastAutoActivePhase = currentAutoPhase;
            }

            MountLiveThinkingIntoActivePhase(currentAutoPhase, stage, liveThoughtTitle, rawThinkingText);

            foreach (StudioProcessPhaseGroup group in groups)
            {
                LivePhaseSlot slot = _phaseSlots[group.Phase];
                ApplyPhaseHeaderVisuals(slot, group);

                bool canExpand = group.VisualState is not StudioProcessPhaseVisualState.Pending &&
                                 (group.VisualState is not StudioProcessPhaseVisualState.Skipped || group.Steps.Count > 0);
                bool shouldExpand = canExpand &&
                    (_manualPhaseOverride.TryGetValue(group.Phase, out bool? manual) && manual.HasValue
                        ? manual.Value
                        : group.DefaultExpanded);

                SyncLivePhaseSteps(slot, group.Steps, isRunningPhase: group.VisualState == StudioProcessPhaseVisualState.Running);
                slot.ChevronIcon.Visibility = canExpand ? Visibility.Visible : Visibility.Collapsed;
                slot.HeaderButton.IsHitTestVisible = canExpand;
                ApplySlotExpansion(slot, shouldExpand);
            }
        }

        private void MountLiveThinkingIntoActivePhase(
            StudioProcessPhase activePhase,
            AiGenerationStage stage,
            string? liveThoughtTitle,
            string? rawThinkingText)
        {
            bool hasCurrentRoundThinking = stage == AiGenerationStage.Thinking &&
                (!string.IsNullOrWhiteSpace(rawThinkingText) || !string.IsNullOrWhiteSpace(liveThoughtTitle));

            if (!hasCurrentRoundThinking)
            {
                _liveThinkingBorder.Visibility = Visibility.Collapsed;
                _liveThinkingRawText.Text = string.Empty;
                return;
            }

            bool wasCollapsed = _liveThinkingBorder.Visibility != Visibility.Visible;
            if (wasCollapsed)
            {
                _liveThinkingStickToBottom = true;
                _lastThinkingScrollOffset = 0;
            }

            if (_mountedLiveThinkingPhase != activePhase)
            {
                if (_mountedLiveThinkingPhase is { } prevPhase && _phaseSlots.TryGetValue(prevPhase, out LivePhaseSlot? prevSlot))
                {
                    prevSlot.LiveThinkingHost.Children.Remove(_liveThinkingBorder);
                }

                if (_phaseSlots.TryGetValue(activePhase, out LivePhaseSlot? nextSlot) &&
                    !nextSlot.LiveThinkingHost.Children.Contains(_liveThinkingBorder))
                {
                    nextSlot.LiveThinkingHost.Children.Add(_liveThinkingBorder);
                }

                _mountedLiveThinkingPhase = activePhase;
            }

            if (!string.IsNullOrWhiteSpace(liveThoughtTitle))
            {
                _liveThinkingTitleText.Text = liveThoughtTitle!;
                _liveThinkingPreviewText.Visibility = Visibility.Collapsed;
            }
            else
            {
                _liveThinkingTitleText.Text = _loc.T("CustomWidget.Workshop.Process.LiveThinkingStreaming");
                string twoLinePreview = ExtractCompactStreamingPreview(rawThinkingText, _isChinese);
                _liveThinkingPreviewText.Text = twoLinePreview;
                _liveThinkingPreviewText.Visibility = !_rawThinkingExpanded && !string.IsNullOrWhiteSpace(twoLinePreview)
                    ? Visibility.Visible
                    : Visibility.Collapsed;
            }

            if (!string.IsNullOrWhiteSpace(rawThinkingText))
            {
                _liveThinkingRawToggleBtn.Visibility = Visibility.Visible;
                _liveThinkingRawScroller.Visibility = _rawThinkingExpanded ? Visibility.Visible : Visibility.Collapsed;
                if (_rawThinkingExpanded)
                {
                    _autoExpandNextSettledThinkingRow = true;
                }

                string boundedRaw = rawThinkingText.Length > 8000
                    ? "…\n" + rawThinkingText[^8000..]
                    : rawThinkingText;
                if (!string.Equals(_liveThinkingRawText.Text, boundedRaw, StringComparison.Ordinal))
                {
                    _liveThinkingRawText.Text = boundedRaw;
                    ScrollLiveThinkingToBottom();
                }
            }
            else
            {
                _liveThinkingRawToggleBtn.Visibility = Visibility.Collapsed;
                _liveThinkingRawScroller.Visibility = Visibility.Collapsed;
            }

            _liveThinkingBorder.Visibility = Visibility.Visible;
        }

        private void ScrollLiveThinkingToBottom()
        {
            if (!_rawThinkingExpanded || !_liveThinkingStickToBottom || _shell.IsClosed)
            {
                return;
            }

            _shell.DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
            {
                if (_shell.IsClosed || !_rawThinkingExpanded || !_liveThinkingStickToBottom ||
                    _liveThinkingRawScroller.Visibility != Visibility.Visible)
                {
                    return;
                }

                _liveThinkingRawScroller.UpdateLayout();
                double target = _liveThinkingRawScroller.ScrollableHeight;
                if (target <= 0)
                {
                    return;
                }

                _programmaticThinkingScrollDepth++;
                try
                {
                    _liveThinkingRawScroller.ChangeView(null, target, null, disableAnimation: true);
                    _lastThinkingScrollOffset = target;
                }
                finally
                {
                    _programmaticThinkingScrollDepth--;
                }
            });
        }

        private void ApplyPhaseHeaderVisuals(LivePhaseSlot slot, StudioProcessPhaseGroup group)
        {
            if (slot.LastVisualState != group.VisualState)
            {
                DeactivateIndicatorSlot(slot.IndicatorSlot);
                slot.IndicatorSlot.Children.Clear();
                slot.IndicatorSlot.Children.Add(CreatePhaseIndicatorElement(_shell, group.VisualState));
                slot.LastVisualState = group.VisualState;
            }

            bool isRunning = group.VisualState == StudioProcessPhaseVisualState.Running;
            bool isMuted = group.VisualState is StudioProcessPhaseVisualState.Pending or StudioProcessPhaseVisualState.Skipped;

            slot.PhaseTitleText.FontWeight = isRunning ? FontWeights.SemiBold : FontWeights.Normal;
            slot.PhaseTitleText.Foreground = StudioUiPrimitives.ThemeBrush(
                _shell,
                isMuted ? "TextFillColorTertiaryBrush" : "TextFillColorPrimaryBrush");

            slot.SummaryText.Text = string.IsNullOrWhiteSpace(group.Summary)
                ? string.Empty
                : $"· {group.Summary}";
            slot.SummaryText.Foreground = StudioUiPrimitives.ThemeBrush(
                _shell,
                isMuted ? "TextFillColorTertiaryBrush" : "TextFillColorSecondaryBrush");

            if (!isRunning && !isMuted && group.DurationMs >= 100)
            {
                slot.DurationText.Text = FormatStepDuration(group.DurationMs);
                slot.DurationText.Visibility = Visibility.Visible;
            }
            else
            {
                slot.DurationText.Visibility = Visibility.Collapsed;
            }

            slot.Container.Opacity = group.VisualState == StudioProcessPhaseVisualState.Skipped ? 0.68 : 1.0;
            slot.Container.Background = StudioUiPrimitives.ThemeBrush(
                _shell,
                isRunning ? "SubtleFillColorSecondaryBrush" : "SubtleFillColorTertiaryBrush");
        }

        private static void ApplySlotExpansion(LivePhaseSlot slot, bool expanded)
        {
            slot.IsExpanded = expanded;
            slot.BodyPanel.Visibility = expanded ? Visibility.Visible : Visibility.Collapsed;
            slot.SummaryText.Visibility = expanded && slot.LastVisualState == StudioProcessPhaseVisualState.Running
                ? Visibility.Collapsed
                : Visibility.Visible;
            slot.ChevronIcon.Glyph = expanded ? "\uE70E" : "\uE70D";
        }

        private void SyncLivePhaseSteps(
            LivePhaseSlot slot,
            IReadOnlyList<StudioStreamStepItem> steps,
            bool isRunningPhase)
        {
            string emptyFallback = slot.Phase == StudioProcessPhase.Understand && isRunningPhase
                ? _loc.T("CustomWidget.Workshop.Stream.StepConnect")
                : string.Empty;

            StudioCoCreationChatPanel.ReconcileTraceRows<LiveStepRowRefs>(
                slot.StepCache,
                steps,
                renderEmptyState: () =>
                {
                    DeactivateStepRows(slot.StepCache);
                    slot.StepCache.Clear();
                    slot.StepsPanel.Children.Clear();
                    if (!string.IsNullOrEmpty(emptyFallback) && _liveThinkingBorder.Visibility != Visibility.Visible)
                    {
                        slot.StepsPanel.Children.Add(new TextBlock
                        {
                            Text = emptyFallback,
                            FontSize = 11.5,
                            Foreground = StudioUiPrimitives.ThemeBrush(_shell, "TextFillColorTertiaryBrush"),
                            TextWrapping = TextWrapping.Wrap
                        });
                    }
                },
                clearEmptyStateIfPresent: () =>
                {
                    if (slot.StepsPanel.Children.Count > 0)
                    {
                        slot.StepsPanel.Children.Clear();
                    }
                },
                createRow: step =>
                {
                    LiveStepRowRefs view = CreateStepRowView(_shell, step, _shell.ChatPanel.TryResolveNodePathFromDiffPill);
                    if (_autoExpandNextSettledThinkingRow &&
                        step.Kind == StudioProcessStepKind.Thinking &&
                        !string.IsNullOrWhiteSpace(step.Detail))
                    {
                        view.DetailBox.Visibility = Visibility.Visible;
                        view.DetailChevron.Glyph = "\uE70D";
                        _autoExpandNextSettledThinkingRow = false;
                    }
                    slot.StepsPanel.Children.Add(view.Root);
                    return view;
                },
                updateLabel: (view, newLabel) =>
                {
                    view.LabelText.Text = newLabel;
                    ToolTipService.SetToolTip(view.MainRow, newLabel);
                },
                updateState: (view, newState) =>
                {
                    DeactivateIndicatorSlot(view.IndicatorSlot);
                    view.IndicatorSlot.Children.Clear();
                    view.IndicatorSlot.Children.Add(CreateStepIndicatorElement(_shell, view.Kind, newState));
                    view.LabelText.FontWeight = newState == StudioStreamStepState.Running
                        ? FontWeights.SemiBold
                        : FontWeights.Normal;
                    view.LabelText.Foreground = StudioUiPrimitives.ThemeBrush(_shell, ResolveStepForegroundKey(view.Kind, newState));
                },
                removeRowAt: (index, view) =>
                {
                    DeactivateIndicatorSlot(view.IndicatorSlot);
                    if (index < slot.StepsPanel.Children.Count)
                    {
                        slot.StepsPanel.Children.RemoveAt(index);
                    }
                });

            // Sync supplemental metadata (TargetNodes, DurationMs, Detail) on existing cached rows without touching ProgressRing
            int count = Math.Min(slot.StepCache.Count, steps.Count);
            for (int i = 0; i < count; i++)
            {
                RefreshStepRowMetadata(_shell, slot.StepCache[i].View, steps[i], _shell.ChatPanel.TryResolveNodePathFromDiffPill);
            }
        }

        public void Deactivate()
        {
            _headerRing.IsActive = false;
            foreach (LivePhaseSlot slot in _phaseSlots.Values)
            {
                DeactivateIndicatorSlot(slot.IndicatorSlot);
                DeactivateStepRows(slot.StepCache);
            }
        }
    }

    /// <summary>
    /// Builds the paused Phase-1 (<c>1 · 理解需求</c>) 4-phase frame containing Phase 1 steps,
    /// the AI's brief explanation, the interactive Plan Confirmation Card, and queued Phases 2–4 below.
    /// </summary>
    internal static Border BuildActiveClarifyPhaseFrame(
        CustomWidgetStudioWindow shell,
        StudioChatMessage msg,
        UIElement formattedReplyBlock,
        UIElement clarifyCard,
        UIElement? suggestionsWrap)
    {
        LocalizationService loc = shell.Localization;
        bool isChinese = loc.CurrentCultureName.StartsWith("zh", StringComparison.OrdinalIgnoreCase);

        var outerColumn = new StackPanel { Spacing = 8 };

        // Badge row
        var badgeRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            VerticalAlignment = VerticalAlignment.Center
        };
        badgeRow.Children.Add(new Border
        {
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(7, 2, 7, 2),
            Background = StudioUiPrimitives.ThemeBrush(shell, "SubtleFillColorSecondaryBrush"),
            Child = new TextBlock
            {
                Text = loc.T("CustomWidget.Workshop.CoCreate.KindClarify"),
                FontSize = 11.5,
                FontWeight = FontWeights.SemiBold,
                Foreground = StudioUiPrimitives.ThemeBrush(shell, "TextFillColorSecondaryBrush")
            }
        });
        outerColumn.Children.Add(badgeRow);

        IReadOnlyList<StudioStreamStepItem> effectiveSteps = EnsureSynthesizedThinkingStep(
            msg.ExecutionSteps,
            msg.ThinkingText,
            isChinese,
            loc);
        IReadOnlyList<StudioProcessPhaseGroup> groups = StudioProcessTracePlanner.BuildPhaseGroups(
            effectiveSteps,
            isInFlight: false,
            currentStage: AiGenerationStage.Thinking,
            activeToolName: null,
            turnKind: "clarify",
            translate: key => loc.T(key),
            format: (key, args) => loc.Format(key, args));

        var phasesStack = new StackPanel { Spacing = 6 };
        foreach (StudioProcessPhaseGroup group in groups)
        {
            if (group.Phase == StudioProcessPhase.Understand)
            {
                var p1Header = BuildStaticPhaseHeaderRow(shell, loc, group, isExpanded: true, showChevron: false);
                var p1Body = new StackPanel
                {
                    Spacing = 8,
                    Padding = new Thickness(10, 4, 10, 10)
                };

                if (group.Steps.Count > 0)
                {
                    var p1StepsStack = new StackPanel { Spacing = 5 };
                    foreach (StudioStreamStepItem step in group.Steps)
                    {
                        LiveStepRowRefs row = CreateStepRowView(shell, step, shell.ChatPanel.TryResolveNodePathFromDiffPill);
                        p1StepsStack.Children.Add(row.Root);
                    }
                    p1Body.Children.Add(p1StepsStack);
                }

                if (!string.IsNullOrWhiteSpace(msg.Text))
                {
                    p1Body.Children.Add(formattedReplyBlock);
                }

                p1Body.Children.Add(clarifyCard);
                if (suggestionsWrap is not null)
                {
                    p1Body.Children.Add(suggestionsWrap);
                }

                var p1Stack = new StackPanel { Spacing = 2 };
                p1Stack.Children.Add(new Border
                {
                    Padding = new Thickness(9, 6, 9, 4),
                    Child = p1Header
                });
                p1Stack.Children.Add(p1Body);

                phasesStack.Children.Add(new Border
                {
                    CornerRadius = new CornerRadius(7),
                    BorderThickness = new Thickness(1),
                    BorderBrush = StudioUiPrimitives.ThemeBrush(shell, "DividerStrokeColorDefaultBrush"),
                    Background = StudioUiPrimitives.ThemeBrush(shell, "SubtleFillColorSecondaryBrush"),
                    Child = p1Stack
                });
            }
            else
            {
                phasesStack.Children.Add(new Border
                {
                    CornerRadius = new CornerRadius(7),
                    Padding = new Thickness(9, 5, 9, 5),
                    BorderThickness = new Thickness(1),
                    BorderBrush = StudioUiPrimitives.ThemeBrush(shell, "DividerStrokeColorDefaultBrush"),
                    Background = StudioUiPrimitives.ThemeBrush(shell, "SubtleFillColorTertiaryBrush"),
                    Opacity = 0.72,
                    Child = BuildStaticPhaseHeaderRow(shell, loc, group, isExpanded: false, showChevron: false)
                });
            }
        }

        outerColumn.Children.Add(phasesStack);

        return new Border
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            CornerRadius = new CornerRadius(0),
            Padding = new Thickness(0, 2, 0, 4),
            BorderThickness = new Thickness(0),
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            Opacity = msg.IsSuperseded ? 0.55 : 1.0,
            Child = outerColumn
        };
    }

    /// <summary>
    /// Builds the subtle checked-off requirement checklist pills (<c>需求核对</c>) inside L0 Conclusion Cards.
    /// </summary>
    internal static UIElement? BuildVerifiedChecklistSection(
        CustomWidgetStudioWindow shell,
        IReadOnlyList<string>? checklist)
    {
        if (checklist is not { Count: > 0 })
        {
            return null;
        }

        var listStack = new StackPanel { Spacing = 4 };
        listStack.Children.Add(new TextBlock
        {
            Text = shell.Localization.T("CustomWidget.Workshop.Process.ChecklistVerifiedLabel"),
            FontSize = 11,
            FontWeight = FontWeights.SemiBold,
            Foreground = StudioUiPrimitives.ThemeBrush(shell, "TextFillColorTertiaryBrush")
        });

        var wrap = new CustomWidgetWrapPanel
        {
            HorizontalSpacing = 6,
            VerticalSpacing = 5
        };
        foreach (string item in checklist)
        {
            if (string.IsNullOrWhiteSpace(item))
            {
                continue;
            }

            var row = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 5,
                VerticalAlignment = VerticalAlignment.Center
            };
            row.Children.Add(new FontIcon
            {
                Glyph = "\uE73E",
                FontSize = 10,
                Foreground = StudioUiPrimitives.ThemeBrush(shell, "SystemFillColorSuccessBrush"),
                VerticalAlignment = VerticalAlignment.Center
            });
            row.Children.Add(new TextBlock
            {
                Text = item.Trim(),
                FontSize = 11.5,
                Foreground = StudioUiPrimitives.ThemeBrush(shell, "TextFillColorSecondaryBrush"),
                MaxWidth = 340,
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center
            });

            var pill = new Border
            {
                CornerRadius = new CornerRadius(5),
                Padding = new Thickness(7, 3, 8, 3),
                Background = StudioUiPrimitives.ThemeBrush(shell, "SubtleFillColorTertiaryBrush"),
                BorderThickness = new Thickness(1),
                BorderBrush = StudioUiPrimitives.ThemeBrush(shell, "DividerStrokeColorDefaultBrush"),
                Child = row
            };
            ToolTipService.SetToolTip(pill, item.Trim());
            wrap.Children.Add(pill);
        }

        if (wrap.Children.Count == 0)
        {
            return null;
        }

        listStack.Children.Add(wrap);
        return listStack;
    }

    /// <summary>
    /// Builds the collapsed-by-default <c>› 查看制作过程</c> footer expander on completed turns,
    /// lazily materializing L1 (4 phases) → L2 (steps &amp; 1-line thought titles) → L3 (raw details) on click.
    /// </summary>
    internal static UIElement? BuildCompletedProcessExpander(
        CustomWidgetStudioWindow shell,
        StudioChatMessage msg,
        Func<string, string?> resolveNodePath)
    {
        bool hasSteps = msg.ExecutionSteps is { Count: > 0 };
        bool hasThinking = !string.IsNullOrWhiteSpace(msg.ThinkingText);
        if (!hasSteps && !hasThinking)
        {
            return null;
        }

        LocalizationService loc = shell.Localization;
        bool isChinese = loc.CurrentCultureName.StartsWith("zh", StringComparison.OrdinalIgnoreCase);

        string compactMeta = ExtractCompactModelTimeSummary(msg.ExecutionSummary);
        string collapsedLabel = !string.IsNullOrWhiteSpace(compactMeta)
            ? loc.Format("CustomWidget.Workshop.Process.ViewProcessFormat", compactMeta)
            : loc.T("CustomWidget.Workshop.Process.ViewProcess");
        string expandedLabel = !string.IsNullOrWhiteSpace(compactMeta)
            ? loc.Format("CustomWidget.Workshop.Process.HideProcessFormat", compactMeta)
            : loc.T("CustomWidget.Workshop.Process.ViewProcess");

        var rootChevron = new FontIcon
        {
            Glyph = "\uE76C",
            FontSize = 10,
            Foreground = StudioUiPrimitives.ThemeBrush(shell, "TextFillColorTertiaryBrush"),
            VerticalAlignment = VerticalAlignment.Center
        };
        var rootLabelText = new TextBlock
        {
            Text = collapsedLabel,
            FontSize = 11.5,
            Foreground = StudioUiPrimitives.ThemeBrush(shell, "TextFillColorSecondaryBrush"),
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center
        };
        var toggleRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            VerticalAlignment = VerticalAlignment.Center
        };
        toggleRow.Children.Add(rootChevron);
        toggleRow.Children.Add(rootLabelText);

        var rootToggleBtn = new Button
        {
            Padding = new Thickness(7, 3, 9, 3),
            CornerRadius = new CornerRadius(5),
            Background = StudioUiPrimitives.ThemeBrush(shell, "SubtleFillColorTertiaryBrush"),
            BorderThickness = new Thickness(0),
            HorizontalAlignment = HorizontalAlignment.Left,
            Content = toggleRow
        };
        if (!string.IsNullOrWhiteSpace(msg.ExecutionSummary))
        {
            ToolTipService.SetToolTip(rootToggleBtn, msg.ExecutionSummary);
        }

        var l1PhasesHost = new StackPanel
        {
            Spacing = 5,
            Margin = new Thickness(0, 4, 0, 0),
            Visibility = Visibility.Collapsed
        };

        bool l1Materialized = false;
        rootToggleBtn.Click += (_, _) =>
        {
            bool expand = l1PhasesHost.Visibility != Visibility.Visible;
            if (expand && !l1Materialized)
            {
                l1Materialized = true;
                PopulateRetrospectivePhases(shell, loc, isChinese, msg, l1PhasesHost, resolveNodePath);
            }

            l1PhasesHost.Visibility = expand ? Visibility.Visible : Visibility.Collapsed;
            rootChevron.Glyph = expand ? "\uE70D" : "\uE76C";
            rootLabelText.Text = expand ? expandedLabel : collapsedLabel;
        };

        var wrapper = new StackPanel { Spacing = 2 };
        wrapper.Children.Add(rootToggleBtn);
        wrapper.Children.Add(l1PhasesHost);
        return wrapper;
    }

    private static void PopulateRetrospectivePhases(
        CustomWidgetStudioWindow shell,
        LocalizationService loc,
        bool isChinese,
        StudioChatMessage msg,
        StackPanel l1PhasesHost,
        Func<string, string?> resolveNodePath)
    {
        IReadOnlyList<StudioStreamStepItem> effectiveSteps = EnsureSynthesizedThinkingStep(
            msg.ExecutionSteps,
            msg.ThinkingText,
            isChinese,
            loc);
        // Mark any residual Running step from interrupted history as Completed for clean retrospective display.
        var normalizedSteps = new List<StudioStreamStepItem>(effectiveSteps.Count);
        foreach (StudioStreamStepItem s in effectiveSteps)
        {
            normalizedSteps.Add(s.State == StudioStreamStepState.Running
                ? s with { State = StudioStreamStepState.Completed }
                : s);
        }

        string normalizedKind = string.Equals(msg.Kind, "clarify", StringComparison.OrdinalIgnoreCase)
            ? "answer"
            : msg.Kind;
        IReadOnlyList<StudioProcessPhaseGroup> groups = StudioProcessTracePlanner.BuildPhaseGroups(
            normalizedSteps,
            isInFlight: false,
            currentStage: AiGenerationStage.Validating,
            activeToolName: null,
            turnKind: normalizedKind,
            translate: key => loc.T(key),
            format: (key, args) => loc.Format(key, args));

        foreach (StudioProcessPhaseGroup group in groups)
        {
            bool canExpandL2 = group.Steps.Count > 0 && group.VisualState != StudioProcessPhaseVisualState.Skipped;
            if (!canExpandL2)
            {
                l1PhasesHost.Children.Add(new Border
                {
                    CornerRadius = new CornerRadius(6),
                    Padding = new Thickness(9, 5, 9, 5),
                    BorderThickness = new Thickness(1),
                    BorderBrush = StudioUiPrimitives.ThemeBrush(shell, "DividerStrokeColorDefaultBrush"),
                    Background = StudioUiPrimitives.ThemeBrush(shell, "SubtleFillColorTertiaryBrush"),
                    Opacity = group.VisualState == StudioProcessPhaseVisualState.Skipped ? 0.66 : 0.9,
                    Child = BuildStaticPhaseHeaderRow(shell, loc, group, isExpanded: false, showChevron: false)
                });
                continue;
            }

            var chevron = new FontIcon
            {
                Glyph = "\uE76C",
                FontSize = 9.5,
                Foreground = StudioUiPrimitives.ThemeBrush(shell, "TextFillColorTertiaryBrush"),
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid headerGrid = BuildStaticPhaseHeaderRow(shell, loc, group, isExpanded: false, showChevron: true, customChevron: chevron);

            var phaseBtn = new Button
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                MinHeight = 28,
                Padding = new Thickness(9, 5, 9, 5),
                CornerRadius = new CornerRadius(6),
                Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
                BorderThickness = new Thickness(0),
                Content = headerGrid
            };

            var l2StepsPanel = new StackPanel
            {
                Spacing = 5,
                Padding = new Thickness(12, 2, 10, 8),
                Visibility = Visibility.Collapsed
            };

            bool l2Materialized = false;
            StudioProcessPhaseGroup capturedGroup = group;
            phaseBtn.Click += (_, _) =>
            {
                bool expand = l2StepsPanel.Visibility != Visibility.Visible;
                if (expand && !l2Materialized)
                {
                    l2Materialized = true;
                    foreach (StudioStreamStepItem step in capturedGroup.Steps)
                    {
                        LiveStepRowRefs rowView = CreateStepRowView(shell, step, resolveNodePath);
                        l2StepsPanel.Children.Add(rowView.Root);
                    }
                }

                l2StepsPanel.Visibility = expand ? Visibility.Visible : Visibility.Collapsed;
                chevron.Glyph = expand ? "\uE70D" : "\uE76C";
            };

            var phaseStack = new StackPanel { Spacing = 0 };
            phaseStack.Children.Add(phaseBtn);
            phaseStack.Children.Add(l2StepsPanel);

            l1PhasesHost.Children.Add(new Border
            {
                CornerRadius = new CornerRadius(6),
                BorderThickness = new Thickness(1),
                BorderBrush = StudioUiPrimitives.ThemeBrush(shell, "DividerStrokeColorDefaultBrush"),
                Background = StudioUiPrimitives.ThemeBrush(shell, "SubtleFillColorTertiaryBrush"),
                Child = phaseStack
            });
        }
    }

    private static Grid BuildStaticPhaseHeaderRow(
        CustomWidgetStudioWindow shell,
        LocalizationService loc,
        StudioProcessPhaseGroup group,
        bool isExpanded,
        bool showChevron,
        FontIcon? customChevron = null)
    {
        bool isMuted = group.VisualState is StudioProcessPhaseVisualState.Pending or StudioProcessPhaseVisualState.Skipped;
        bool isHighlight = group.VisualState is StudioProcessPhaseVisualState.Running or StudioProcessPhaseVisualState.AwaitingConfirmation;

        var row = new Grid { ColumnSpacing = 7 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        row.Children.Add(CreatePhaseIndicatorElement(shell, group.VisualState));

        var titleText = new TextBlock
        {
            Text = FormatPhaseIndexedTitle(loc, group.Phase),
            FontSize = 12,
            FontWeight = isHighlight ? FontWeights.SemiBold : FontWeights.Normal,
            Foreground = StudioUiPrimitives.ThemeBrush(
                shell,
                isMuted ? "TextFillColorTertiaryBrush" : "TextFillColorPrimaryBrush"),
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(titleText, 1);
        row.Children.Add(titleText);

        var summaryText = new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(group.Summary) ? string.Empty : $"· {group.Summary}",
            FontSize = 11.5,
            Foreground = StudioUiPrimitives.ThemeBrush(
                shell,
                isMuted ? "TextFillColorTertiaryBrush" : "TextFillColorSecondaryBrush"),
            MaxLines = 1,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(summaryText, 2);
        row.Children.Add(summaryText);

        if (!isMuted && group.DurationMs >= 100)
        {
            var durText = new TextBlock
            {
                Text = FormatStepDuration(group.DurationMs),
                FontSize = 11,
                Foreground = StudioUiPrimitives.ThemeBrush(shell, "TextFillColorTertiaryBrush"),
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(durText, 3);
            row.Children.Add(durText);
        }

        if (showChevron)
        {
            FontIcon chev = customChevron ?? new FontIcon
            {
                Glyph = isExpanded ? "\uE70E" : "\uE76C",
                FontSize = 9.5,
                Foreground = StudioUiPrimitives.ThemeBrush(shell, "TextFillColorTertiaryBrush"),
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(chev, 4);
            row.Children.Add(chev);
        }

        return row;
    }

    private static LiveStepRowRefs CreateStepRowView(
        CustomWidgetStudioWindow shell,
        StudioStreamStepItem step,
        Func<string, string?> resolveNodePath)
    {
        var root = new StackPanel { Spacing = 4 };
        var mainRow = new Grid { ColumnSpacing = 7 };
        mainRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        mainRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        mainRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        mainRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        mainRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var indicatorSlot = new Grid
        {
            Width = 14,
            Height = 14,
            VerticalAlignment = VerticalAlignment.Center
        };
        indicatorSlot.Children.Add(CreateStepIndicatorElement(shell, step.Kind, step.State));
        mainRow.Children.Add(indicatorSlot);

        var labelText = new TextBlock
        {
            Text = step.Label,
            FontSize = 11.5,
            FontWeight = step.State == StudioStreamStepState.Running ? FontWeights.SemiBold : FontWeights.Normal,
            Foreground = StudioUiPrimitives.ThemeBrush(shell, ResolveStepForegroundKey(step.Kind, step.State)),
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxLines = 1,
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(labelText, 1);
        mainRow.Children.Add(labelText);
        ToolTipService.SetToolTip(mainRow, step.Label);

        var nodePillsWrap = new CustomWidgetWrapPanel
        {
            HorizontalSpacing = 4,
            VerticalSpacing = 3,
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Collapsed
        };
        Grid.SetColumn(nodePillsWrap, 2);
        mainRow.Children.Add(nodePillsWrap);

        var durationText = new TextBlock
        {
            FontSize = 10.5,
            Foreground = StudioUiPrimitives.ThemeBrush(shell, "TextFillColorTertiaryBrush"),
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Collapsed
        };
        Grid.SetColumn(durationText, 3);
        mainRow.Children.Add(durationText);

        var detailChevron = new FontIcon
        {
            Glyph = "\uE76C",
            FontSize = 9.5,
            Foreground = StudioUiPrimitives.ThemeBrush(shell, "TextFillColorTertiaryBrush"),
            VerticalAlignment = VerticalAlignment.Center
        };
        var detailToggleBtn = new Button
        {
            Width = 22,
            Height = 20,
            Padding = new Thickness(0),
            CornerRadius = new CornerRadius(4),
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            BorderThickness = new Thickness(0),
            Visibility = Visibility.Collapsed,
            Content = detailChevron
        };
        string detailHeaderKey = step.Kind == StudioProcessStepKind.Thinking
            ? "CustomWidget.Workshop.Process.RawThinkingLabel"
            : "CustomWidget.Workshop.Process.RawDetailLabel";
        ToolTipService.SetToolTip(detailToggleBtn, shell.Localization.T(detailHeaderKey));
        AutomationProperties.SetName(detailToggleBtn, shell.Localization.T(detailHeaderKey));
        Grid.SetColumn(detailToggleBtn, 4);
        mainRow.Children.Add(detailToggleBtn);

        var detailText = new TextBlock
        {
            FontSize = 11,
            LineHeight = 16,
            TextWrapping = TextWrapping.Wrap,
            IsTextSelectionEnabled = true,
            FontFamily = step.Kind == StudioProcessStepKind.Thinking
                ? FontFamily.XamlAutoFontFamily
                : new FontFamily("Cascadia Mono, Consolas, Courier New"),
            Foreground = StudioUiPrimitives.ThemeBrush(shell, "TextFillColorSecondaryBrush")
        };

        var detailScroller = new ScrollViewer
        {
            MaxHeight = 190,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = detailText
        };
        shell.ChatPanel.AttachScrollerWheelHandoff(detailScroller);

        var copyDetailBtn = StudioUiPrimitives.CreateIconButton("\uE8C8", shell.Localization.T("Common.Copy"));
        copyDetailBtn.Width = 22;
        copyDetailBtn.Height = 22;
        copyDetailBtn.CornerRadius = new CornerRadius(4);

        var detailHeaderGrid = new Grid { Margin = new Thickness(0, 0, 0, 2) };
        detailHeaderGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        detailHeaderGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        detailHeaderGrid.Children.Add(new TextBlock
        {
            Text = shell.Localization.T(detailHeaderKey),
            FontSize = 10.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = StudioUiPrimitives.ThemeBrush(shell, "TextFillColorTertiaryBrush"),
            VerticalAlignment = VerticalAlignment.Center
        });
        Grid.SetColumn(copyDetailBtn, 1);
        detailHeaderGrid.Children.Add(copyDetailBtn);

        var detailInner = new StackPanel { Spacing = 2 };
        detailInner.Children.Add(detailHeaderGrid);
        detailInner.Children.Add(detailScroller);

        var detailBox = new Border
        {
            CornerRadius = new CornerRadius(0),
            Padding = new Thickness(9, 3, 4, 4),
            Margin = new Thickness(7, 1, 0, 2),
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            BorderThickness = new Thickness(2, 0, 0, 0),
            BorderBrush = StudioUiPrimitives.ThemeBrush(shell, "DividerStrokeColorDefaultBrush"),
            Visibility = Visibility.Collapsed,
            Child = detailInner
        };

        copyDetailBtn.Click += (_, _) =>
        {
            if (!string.IsNullOrWhiteSpace(detailText.Text))
            {
                shell.SetClipboardText(detailText.Text);
            }
        };

        detailToggleBtn.Click += (_, _) =>
        {
            bool expand = detailBox.Visibility != Visibility.Visible;
            detailBox.Visibility = expand ? Visibility.Visible : Visibility.Collapsed;
            detailChevron.Glyph = expand ? "\uE70D" : "\uE76C";
        };

        root.Children.Add(mainRow);
        root.Children.Add(detailBox);

        var refs = new LiveStepRowRefs
        {
            Root = root,
            MainRow = mainRow,
            IndicatorSlot = indicatorSlot,
            LabelText = labelText,
            NodePillsWrap = nodePillsWrap,
            DurationText = durationText,
            DetailToggleBtn = detailToggleBtn,
            DetailChevron = detailChevron,
            DetailBox = detailBox,
            DetailText = detailText,
            Kind = step.Kind
        };

        RefreshStepRowMetadata(shell, refs, step, resolveNodePath);
        return refs;
    }

    private static void RefreshStepRowMetadata(
        CustomWidgetStudioWindow shell,
        LiveStepRowRefs refs,
        StudioStreamStepItem step,
        Func<string, string?> resolveNodePath)
    {
        if (refs.Kind != step.Kind)
        {
            refs.Kind = step.Kind;
            DeactivateIndicatorSlot(refs.IndicatorSlot);
            refs.IndicatorSlot.Children.Clear();
            refs.IndicatorSlot.Children.Add(CreateStepIndicatorElement(shell, step.Kind, step.State));
            refs.LabelText.Foreground = StudioUiPrimitives.ThemeBrush(shell, ResolveStepForegroundKey(step.Kind, step.State));
        }

        if (step.DurationMs >= 80 && step.State != StudioStreamStepState.Running)
        {
            refs.DurationText.Text = FormatStepDuration(step.DurationMs);
            refs.DurationText.Visibility = Visibility.Visible;
        }
        else
        {
            refs.DurationText.Visibility = Visibility.Collapsed;
        }

        string? normalizedDetail = string.IsNullOrWhiteSpace(step.Detail) ? null : step.Detail.Trim();
        if (!string.Equals(refs.BoundDetail, normalizedDetail, StringComparison.Ordinal))
        {
            refs.BoundDetail = normalizedDetail;
            if (normalizedDetail is not null)
            {
                refs.DetailText.Text = normalizedDetail;
                refs.DetailToggleBtn.Visibility = Visibility.Visible;
            }
            else
            {
                refs.DetailText.Text = string.Empty;
                refs.DetailToggleBtn.Visibility = Visibility.Collapsed;
                refs.DetailBox.Visibility = Visibility.Collapsed;
            }
        }

        if (step.TargetNodes is { Count: > 0 } targets && refs.NodePillsWrap.Children.Count == 0)
        {
            int shown = 0;
            foreach (string rawNode in targets)
            {
                if (string.IsNullOrWhiteSpace(rawNode))
                {
                    continue;
                }

                if (shown >= 3)
                {
                    refs.NodePillsWrap.Children.Add(new TextBlock
                    {
                        Text = $"+{targets.Count - shown}",
                        FontSize = 10,
                        Foreground = StudioUiPrimitives.ThemeBrush(shell, "TextFillColorTertiaryBrush"),
                        VerticalAlignment = VerticalAlignment.Center
                    });
                    break;
                }

                string cleanNode = rawNode.StartsWith('#') ? rawNode : "#" + rawNode;
                var nodeBtn = new Button
                {
                    CornerRadius = new CornerRadius(4),
                    Padding = new Thickness(5, 1, 5, 1),
                    MinHeight = 0,
                    MinWidth = 0,
                    BorderThickness = new Thickness(0),
                    Background = StudioUiPrimitives.ThemeBrush(shell, "SubtleFillColorSecondaryBrush"),
                    Content = new TextBlock
                    {
                        Text = cleanNode,
                        FontSize = 10.5,
                        Foreground = StudioUiPrimitives.ThemeBrush(shell, "TextFillColorSecondaryBrush")
                    }
                };
                nodeBtn.PointerEntered += (_, _) =>
                {
                    if (shell.Session.SelectedTargetNode is null &&
                        shell.StageViewport.PreviewContent is { } pc &&
                        resolveNodePath(cleanNode) is { } path)
                    {
                        pc.SelectedNodePath = path;
                    }
                };
                nodeBtn.PointerExited += (_, _) =>
                {
                    if (shell.Session.SelectedTargetNode is null &&
                        shell.StageViewport.PreviewContent is { } pc)
                    {
                        pc.SelectedNodePath = null;
                    }
                };
                nodeBtn.Click += (_, _) =>
                {
                    if (shell.Session.IsAnyStudioJobRunning)
                    {
                        return;
                    }

                    if (shell.StageViewport.PreviewContent is { } pc &&
                        resolveNodePath(cleanNode) is { } path)
                    {
                        pc.SelectedNodePath = path;
                    }
                    _ = shell.PreviewTheme.PulseStageAsync();
                };
                refs.NodePillsWrap.Children.Add(nodeBtn);
                shown++;
            }

            refs.NodePillsWrap.Visibility = refs.NodePillsWrap.Children.Count > 0
                ? Visibility.Visible
                : Visibility.Collapsed;
        }
    }

    private static IReadOnlyList<StudioStreamStepItem> EnsureSynthesizedThinkingStep(
        IReadOnlyList<StudioStreamStepItem>? steps,
        string? rawThinkingText,
        bool isChinese,
        LocalizationService loc)
    {
        IReadOnlyList<StudioStreamStepItem> baseList = steps ?? [];
        if (string.IsNullOrWhiteSpace(rawThinkingText) ||
            baseList.Any(static s => s.Kind == StudioProcessStepKind.Thinking))
        {
            return baseList;
        }

        string title = StudioProcessTracePlanner.ResolveThoughtTitle(
            explicitThoughtTitle: null,
            rawThinkingText: rawThinkingText,
            phase: StudioProcessPhase.Understand,
            isChinese: isChinese,
            translate: key => loc.T(key));
        string detail = rawThinkingText.Trim();
        if (detail.Length > 2400)
        {
            detail = "…\n" + detail[^2400..];
        }

        var list = new List<StudioStreamStepItem>(baseList.Count + 1)
        {
            new(
                "synth-think",
                StudioStreamStepState.Completed,
                title,
                Phase: StudioProcessPhase.Understand,
                Kind: StudioProcessStepKind.Thinking,
                Detail: detail)
        };
        list.AddRange(baseList);
        return list;
    }

    private static UIElement CreatePhaseIndicatorElement(
        CustomWidgetStudioWindow shell,
        StudioProcessPhaseVisualState state) =>
        state switch
        {
            StudioProcessPhaseVisualState.Running => new ProgressRing
            {
                IsActive = true,
                Width = 12,
                Height = 12,
                Foreground = StudioUiPrimitives.ThemeBrush(shell, "TextFillColorSecondaryBrush"),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            },
            StudioProcessPhaseVisualState.AwaitingConfirmation => new FontIcon
            {
                Glyph = "\uE946",
                FontSize = 11.5,
                Foreground = StudioUiPrimitives.ThemeBrush(shell, "TextFillColorSecondaryBrush"),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            },
            StudioProcessPhaseVisualState.Completed => new FontIcon
            {
                Glyph = "\uE73E",
                FontSize = 11,
                Foreground = StudioUiPrimitives.ThemeBrush(shell, "SystemFillColorSuccessBrush"),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            },
            StudioProcessPhaseVisualState.Warning => new FontIcon
            {
                Glyph = "\uE7BA",
                FontSize = 11,
                Foreground = StudioUiPrimitives.ThemeBrush(shell, "SystemFillColorCautionBrush"),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            },
            StudioProcessPhaseVisualState.Skipped => new TextBlock
            {
                Text = "—",
                FontSize = 11,
                Foreground = StudioUiPrimitives.ThemeBrush(shell, "TextFillColorTertiaryBrush"),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            },
            _ => new FontIcon
            {
                Glyph = "\uEA3A",
                FontSize = 10,
                Foreground = StudioUiPrimitives.ThemeBrush(shell, "TextFillColorTertiaryBrush"),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            }
        };

    private static UIElement CreateStepIndicatorElement(
        CustomWidgetStudioWindow shell,
        StudioProcessStepKind kind,
        StudioStreamStepState state)
    {
        if (state == StudioStreamStepState.Running)
        {
            return new ProgressRing
            {
                IsActive = true,
                Width = 11.5,
                Height = 11.5,
                Foreground = StudioUiPrimitives.ThemeBrush(shell, "TextFillColorSecondaryBrush"),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
        }

        if (kind == StudioProcessStepKind.Thinking)
        {
            return new FontIcon
            {
                Glyph = "\uE945",
                FontSize = 11,
                Foreground = StudioUiPrimitives.ThemeBrush(shell, "TextFillColorSecondaryBrush"),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
        }

        if (kind == StudioProcessStepKind.PlanConfirmation)
        {
            return new FontIcon
            {
                Glyph = "\uE73E",
                FontSize = 11,
                Foreground = StudioUiPrimitives.ThemeBrush(shell, "SystemFillColorSuccessBrush"),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
        }

        return state switch
        {
            StudioStreamStepState.Warning => new FontIcon
            {
                Glyph = "\uE7BA",
                FontSize = 11,
                Foreground = StudioUiPrimitives.ThemeBrush(shell, "SystemFillColorCautionBrush"),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            },
            _ => new FontIcon
            {
                Glyph = "\uE73E",
                FontSize = 10.5,
                Foreground = StudioUiPrimitives.ThemeBrush(shell, "SystemFillColorSuccessBrush"),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            }
        };
    }

    private static string ResolveStepForegroundKey(StudioProcessStepKind kind, StudioStreamStepState state)
    {
        if (state == StudioStreamStepState.Warning)
        {
            return "SystemFillColorCautionBrush";
        }

        if (state == StudioStreamStepState.Running || kind is StudioProcessStepKind.Thinking or StudioProcessStepKind.PlanConfirmation)
        {
            return "TextFillColorPrimaryBrush";
        }

        return "TextFillColorSecondaryBrush";
    }

    internal static string FormatPhaseIndexedTitle(LocalizationService loc, StudioProcessPhase phase) =>
        phase switch
        {
            StudioProcessPhase.Understand => $"1 · {loc.T("CustomWidget.Workshop.Stream.StepUnderstand")}",
            StudioProcessPhase.Assemble => $"2 · {loc.T("CustomWidget.Workshop.Process.StepAssemble")}",
            StudioProcessPhase.Script => $"3 · {loc.T("CustomWidget.Workshop.Process.StepScript")}",
            _ => $"4 · {loc.T("CustomWidget.Workshop.Process.StepValidate")}"
        };

    private static string FormatStageHeadline(string stageTitle, string? detectedWidgetName) =>
        string.IsNullOrWhiteSpace(detectedWidgetName)
            ? stageTitle
            : $"{stageTitle} · {detectedWidgetName.Trim()}";

    private static string FormatCalmModelTime(string model, TimeSpan elapsed)
    {
        string timeText = $"{(int)elapsed.TotalMinutes:D2}:{elapsed.Seconds:D2}";
        string shortModel = model.Contains('/') ? model[(model.LastIndexOf('/') + 1)..] : model;
        if (shortModel.Length > 20)
        {
            shortModel = shortModel[..20] + "…";
        }

        return string.IsNullOrWhiteSpace(shortModel)
            ? timeText
            : $"{shortModel} · {timeText}";
    }

    private static string ExtractCompactModelTimeSummary(string? executionSummary)
    {
        if (string.IsNullOrWhiteSpace(executionSummary))
        {
            return string.Empty;
        }

        int arrowIdx = executionSummary.IndexOf(" · ↑", StringComparison.Ordinal);
        if (arrowIdx > 0)
        {
            return executionSummary[..arrowIdx].Trim();
        }

        if (executionSummary.StartsWith('↑'))
        {
            return string.Empty;
        }

        return executionSummary.Trim();
    }

    private static string FormatStepDuration(long durationMs)
    {
        double sec = durationMs / 1000.0;
        return sec >= 10.0
            ? string.Create(CultureInfo.InvariantCulture, $"{sec:F0}s")
            : string.Create(CultureInfo.InvariantCulture, $"{sec:F1}s");
    }

    private static string ExtractCompactStreamingPreview(string? rawThinking, bool isChinese)
    {
        if (string.IsNullOrWhiteSpace(rawThinking))
        {
            return string.Empty;
        }

        string tail = rawThinking.Length > 420 ? rawThinking[^420..] : rawThinking;
        string[] lines = tail.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var picked = new List<string>(2);
        for (int i = lines.Length - 1; i >= 0 && picked.Count < 2; i--)
        {
            string line = lines[i].TrimStart('-', '*', '#', '>', ' ');
            if (line.Length < 3 || line.StartsWith('{') || line.StartsWith('`'))
            {
                continue;
            }

            if (isChinese && !ContainsAnyCjk(line))
            {
                continue;
            }

            picked.Insert(0, line);
        }

        return picked.Count > 0 ? string.Join("\n", picked) : string.Empty;
    }

    private static bool ContainsAnyCjk(string text)
    {
        foreach (char ch in text)
        {
            if (ch is >= '\u4E00' and <= '\u9FFF')
            {
                return true;
            }
        }

        return false;
    }

    private static void DeactivateIndicatorSlot(Grid slot)
    {
        foreach (UIElement child in slot.Children)
        {
            if (child is ProgressRing ring)
            {
                ring.IsActive = false;
            }
        }
    }

    private static void DeactivateStepRows(
        IList<StudioCoCreationChatPanel.ReconciledTraceEntry<LiveStepRowRefs>> rows)
    {
        for (int i = 0; i < rows.Count; i++)
        {
            DeactivateIndicatorSlot(rows[i].View.IndicatorSlot);
        }
    }
}
