using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using DeskBox.Contracts;
using DeskBox.Controls.WidgetContents;
using DeskBox.FileSafety;
using DeskBox.Helpers;
using DeskBox.Models;
using DeskBox.Platform;
using DeskBox.Services;
using DeskBox.Services.Studio;
using DeskBox.ViewModels;
using DeskBox.Views;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Input;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage.Streams;
using Windows.System;
using Windows.UI.Core;
using ToolkitControls = CommunityToolkit.WinUI.Controls;

namespace DeskBox.Controls.Studio;

internal sealed class StudioCoCreationChatPanel : IDisposable
{
    private readonly CustomWidgetStudioWindow _shell;
    private LocalizationService _loc => _shell.Localization;
    private IStudioHostBridge _hostBridge => _shell.HostBridge;
    private CustomWidgetStudioPreferencesStore _prefs => _shell.Preferences;
    private CustomWidgetStudioSessionStore _sessionStore => _shell.SessionStore;
    private StudioSessionController _session => _shell.Session;

    internal StudioCoCreationChatPanel(CustomWidgetStudioWindow shell)
    {
        _shell = shell;
    }
    private int _lastRenderedChatMessageCount;
    private Button? _undoButton;
    private Button? _redoButton;
    private DropDownButton? _revisionsMenuButton;
    private Button? _briefHeaderButton;
    private ScrollViewer? _chatStreamScroller;
    private StackPanel? _chatStreamPanel;
    private Border? _stageHealthDiagnosticBar;
    private CustomWidgetWrapPanel? _suggestionChipsPanel;
    private Border? _targetNodePillBorder;
    private TextBlock? _targetNodePillText;
    private TextBox? _refineTextBox;
    private Button? _refineSubmitButton;
    private Button? _applyInPlaceButton;
    private Button? _commitButton;
    private StudioProcessTraceView.LiveProcessTraceCard? _liveProcessTrace;
    private TextBlock? _discussionPreview;
    internal StudioTurnIntent DirectTurnIntent { get; set; }
    private string? DiscussionTitle => DirectTurnIntent switch
    {
        StudioTurnIntent.Propose => _loc.T("CustomWidget.Workshop.Stream.PreparingOptions"),
        StudioTurnIntent.Answer => _loc.T("CustomWidget.Workshop.Stream.Answering"),
        _ => null
    };

    private string _directActiveProviderName = string.Empty;
    private string _directActiveModelName = string.Empty;
    private long _directStartTickMs;
    private int _directLastCharTotal;
    private int _directLastTokenTotal;
    private IReadOnlyList<StudioStreamStepItem> _inFlightTraceSteps = [];
    private readonly List<string> _mcpActivityItems = [];
    private bool _chatStickToBottom = true;
    private double _lastChatScrollOffset;
    private double _lastChatScrollableHeight;
    private int _programmaticChatScrollDepth;
    private bool _pendingChatStickyScrollQueued;
    private StackPanel? _retainedStreamHostPanel;
    private readonly Dictionary<string, (string StateKey, UIElement Element)> _retainedStreamItems = new(StringComparer.Ordinal);
    private StudioHealthRepairController? _healthRepair;

    internal StudioHealthRepairController HealthRepair => _healthRepair ??= new StudioHealthRepairController(_shell);

    internal int LastRenderedChatMessageCount { get => _lastRenderedChatMessageCount; set => _lastRenderedChatMessageCount = value; }
    internal Button? UndoButton { get => _undoButton; set => _undoButton = value; }
    internal Button? RedoButton { get => _redoButton; set => _redoButton = value; }
    internal DropDownButton? RevisionsMenuButton { get => _revisionsMenuButton; set => _revisionsMenuButton = value; }
    internal Button? BriefHeaderButton { get => _briefHeaderButton; set => _briefHeaderButton = value; }
    internal ScrollViewer? ChatStreamScroller { get => _chatStreamScroller; set => _chatStreamScroller = value; }
    internal StackPanel? ChatStreamPanel { get => _chatStreamPanel; set => _chatStreamPanel = value; }
    internal Border? StageHealthDiagnosticBar { get => _stageHealthDiagnosticBar; set => _stageHealthDiagnosticBar = value; }
    internal CustomWidgetWrapPanel? SuggestionChipsPanel { get => _suggestionChipsPanel; set => _suggestionChipsPanel = value; }
    internal Border? TargetNodePillBorder { get => _targetNodePillBorder; set => _targetNodePillBorder = value; }
    internal TextBlock? TargetNodePillText { get => _targetNodePillText; set => _targetNodePillText = value; }
    internal TextBox? RefineTextBox { get => _refineTextBox; set => _refineTextBox = value; }
    internal Button? RefineSubmitButton { get => _refineSubmitButton; set => _refineSubmitButton = value; }
    internal Button? ApplyInPlaceButton { get => _applyInPlaceButton; set => _applyInPlaceButton = value; }
    internal Button? CommitButton { get => _commitButton; set => _commitButton = value; }
    internal string DirectActiveProviderName { get => _directActiveProviderName; set => _directActiveProviderName = value; }
    internal string DirectActiveModelName { get => _directActiveModelName; set => _directActiveModelName = value; }
    internal long DirectStartTickMs { get => _directStartTickMs; set => _directStartTickMs = value; }
    internal int DirectLastCharTotal { get => _directLastCharTotal; set => _directLastCharTotal = value; }
    internal int DirectLastTokenTotal { get => _directLastTokenTotal; set => _directLastTokenTotal = value; }
    internal IReadOnlyList<StudioStreamStepItem> InFlightTraceSteps { get => _inFlightTraceSteps; set => _inFlightTraceSteps = value; }
    internal bool ChatStickToBottom { get => _chatStickToBottom; set => _chatStickToBottom = value; }
    internal bool PendingChatStickyScrollQueued { get => _pendingChatStickyScrollQueued; set => _pendingChatStickyScrollQueued = value; }

    internal void RefreshInPlaceGenerationChrome(bool refreshStream = true)
    {
        if (_shell.StageViewport.StageGeneratingProgressBar is not null)
        {
            _shell.StageViewport.StageGeneratingProgressBar.IsIndeterminate = _session.IsInPlaceGenerating;
            if (_shell.StageViewport.StageGeneratingProgressRing is not null)
            {
                _shell.StageViewport.StageGeneratingProgressRing.IsActive = _session.IsInPlaceGenerating;
            }
            _shell.StageViewport.StageGeneratingProgressBar.Visibility = _session.IsInPlaceGenerating ? Visibility.Visible : Visibility.Collapsed;
        }

        if (_shell.StageViewport.StageGeneratingStatusPill is not null && _shell.StageViewport.StageGeneratingStatusText is not null)
        {
            if (_session.IsInPlaceGenerating)
            {
                _shell.StageViewport.StageGeneratingStatusText.Text = _session.WaitingKind == WaitingKind.AgentMcp
                    ? _loc.T("CustomWidget.Workshop.Stage.StatusWaitingAgent")
                    : DiscussionTitle ?? _loc.T("CustomWidget.Workshop.Stage.StatusUpdating");
                _shell.StageViewport.StageGeneratingStatusPill.Visibility = Visibility.Visible;
            }
            else
            {
                _shell.StageViewport.StageGeneratingStatusPill.Visibility = Visibility.Collapsed;
            }
        }

        _shell.ComposerBuilder.RefreshComposerAsyncStatus();

        if (_refineTextBox is not null)
        {
            _refineTextBox.IsEnabled = !_session.IsI18nQueueRunning;
        }

        if (_commitButton is not null)
        {
            _commitButton.IsEnabled = !_session.IsAnyStudioJobRunning && !string.IsNullOrWhiteSpace(_session.CurrentManifestJson);
        }

        if (_applyInPlaceButton is not null)
        {
            _applyInPlaceButton.IsEnabled = !_session.IsAnyStudioJobRunning && !string.IsNullOrWhiteSpace(_session.CurrentManifestJson);
        }

        if (_undoButton is not null)
        {
            _undoButton.IsEnabled = !_session.IsAnyStudioJobRunning && _session.RevisionIndex > 0;
        }

        if (_redoButton is not null)
        {
            _redoButton.IsEnabled = !_session.IsAnyStudioJobRunning && _session.RevisionIndex < _session.Revisions.Count - 1;
        }

        RefreshTargetNodePillChrome();
        _shell.StageViewport.RefreshScriptErrorBannerChrome();
        _shell.LocaleCenter.RefreshLocaleCenterChrome();
        RefreshSuggestionChips();

        if (refreshStream)
        {
            RefreshCoCreationStream();
        }
    }

    internal FrameworkElement BuildRefinePanel()
    {
        var layout = new Grid { Margin = new Thickness(8, 0, 0, 0), RowSpacing = 10 };
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        layout.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        // Row 0 — Docked Multi-Locale Progress & Live Preview Center
        _shell.LocaleCenter.LocaleCenterHostBorder = _shell.LocaleCenter.BuildLocaleCenterPanel();
        layout.Children.Add(_shell.LocaleCenter.LocaleCenterHostBorder);

        // Row 1 — Persistent Multi-Turn Co-Creation Stream (sits directly on Mica workspace layer)
        _chatStreamPanel = new StackPanel
        {
            Spacing = 10,
            Padding = new Thickness(0, 4, 8, 14)
        };
        _chatStreamScroller = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = _chatStreamPanel
        };
        _chatStreamScroller.ViewChanged += (s, _) =>
        {
            if (s is not ScrollViewer sv)
            {
                return;
            }

            if (_programmaticChatScrollDepth > 0)
            {
                _lastChatScrollOffset = sv.VerticalOffset;
                _lastChatScrollableHeight = sv.ScrollableHeight;
                return;
            }

            _chatStickToBottom = StudioUxInteractionHelper.ComputeNextChatStickToBottom(
                _chatStickToBottom,
                _lastChatScrollOffset,
                _lastChatScrollableHeight,
                sv.VerticalOffset,
                sv.ScrollableHeight);
            _lastChatScrollOffset = sv.VerticalOffset;
            _lastChatScrollableHeight = sv.ScrollableHeight;
        };
        _chatStreamScroller.PointerWheelChanged += (s, e) =>
        {
            if (s is not ScrollViewer sv)
            {
                return;
            }

            int delta = e.GetCurrentPoint(sv).Properties.MouseWheelDelta;
            if (delta > 0 && sv.ScrollableHeight > 0.5)
            {
                _chatStickToBottom = false;
            }
        };
        Grid.SetRow(_chatStreamScroller, 1);
        layout.Children.Add(_chatStreamScroller);

        // Row 1 — Bottom Dock: InfoBar + Picked Node Pill + Curated Chips + Compact-Submit Multi-Line Composer
        var dockStack = new StackPanel { Spacing = 8 };

        _shell.PageInfoBar = _shell.CreatePageInfoBar();
        dockStack.Children.Add(_shell.PageInfoBar);

        _shell.StageViewport.ScriptErrorBannerText = new TextBlock
        {
            FontSize = 12,
            Foreground = StudioUiPrimitives.ThemeBrush(_shell, "SystemFillColorCriticalBrush"),
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxLines = 2,
            TextWrapping = TextWrapping.Wrap,
            IsTextSelectionEnabled = true
        };
        var copyScriptErrBtn = StudioUiPrimitives.CreateIconButton("\uE8C8", _loc.T("Common.Copy"));
        copyScriptErrBtn.Width = 26;
        copyScriptErrBtn.Height = 26;
        copyScriptErrBtn.CornerRadius = new CornerRadius(5);
        copyScriptErrBtn.Click += (_, _) =>
        {
            string errText = _shell.StageViewport.ScriptErrorBannerText?.Text ?? string.Empty;
            if (!string.IsNullOrWhiteSpace(errText))
            {
                _shell.SetClipboardText(errText);
            }
        };

        _shell.StageViewport.ScriptErrorFixButton = new Button
        {
            Height = 26,
            Padding = new Thickness(9, 0, 9, 0),
            CornerRadius = new CornerRadius(5),
            FontSize = 11.5,
            VerticalAlignment = VerticalAlignment.Center,
            Content = StudioUiPrimitives.CreateSmallIconLabel("\uE945", _loc.T("CustomWidget.Workshop.ScriptError.FixWithAi"))
        };
        _shell.StageViewport.ScriptErrorFixButton.Click += (_, _) => _ = StudioUiPrimitives.SafeInvokeAsync(
            _shell,
            "ScriptErrorBannerAutoFix",
            _shell.StageViewport.TriggerRuntimeScriptAutoFixAsync);

        var scriptErrorActions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 4,
            VerticalAlignment = VerticalAlignment.Center
        };
        scriptErrorActions.Children.Add(copyScriptErrBtn);
        scriptErrorActions.Children.Add(_shell.StageViewport.ScriptErrorFixButton);

        var scriptErrorGrid = new Grid { ColumnSpacing = 8 };
        scriptErrorGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        scriptErrorGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        scriptErrorGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        scriptErrorGrid.Children.Add(new FontIcon
        {
            Glyph = "\uE7BA",
            FontSize = 13,
            Foreground = StudioUiPrimitives.ThemeBrush(_shell, "SystemFillColorCriticalBrush"),
            VerticalAlignment = VerticalAlignment.Center
        });
        Grid.SetColumn(_shell.StageViewport.ScriptErrorBannerText, 1);
        scriptErrorGrid.Children.Add(_shell.StageViewport.ScriptErrorBannerText);
        Grid.SetColumn(scriptErrorActions, 2);
        scriptErrorGrid.Children.Add(scriptErrorActions);

        _shell.StageViewport.ScriptErrorBannerBorder = new Border
        {
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(10, 6, 8, 6),
            Background = StudioUiPrimitives.ThemeBrush(_shell, "SystemFillColorCriticalBackgroundBrush"),
            BorderThickness = new Thickness(1),
            BorderBrush = StudioUiPrimitives.ThemeBrush(_shell, "DividerStrokeColorDefaultBrush"),
            Visibility = Visibility.Collapsed,
            Child = scriptErrorGrid
        };
        dockStack.Children.Add(_shell.StageViewport.ScriptErrorBannerBorder);

        _targetNodePillText = new TextBlock
        {
            FontSize = 12,
            Foreground = StudioUiPrimitives.ThemeBrush(_shell, "AccentTextFillColorPrimaryBrush"),
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxLines = 1
        };
        var clearPickBtn = new Button
        {
            Width = 22,
            Height = 22,
            Padding = new Thickness(0),
            CornerRadius = new CornerRadius(4),
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            BorderThickness = new Thickness(0),
            Content = new FontIcon { Glyph = "\uE711", FontSize = 10 }
        };
        ToolTipService.SetToolTip(clearPickBtn, _loc.T("CustomWidget.Workshop.CoCreate.ClearPick"));
        AutomationProperties.SetName(clearPickBtn, _loc.T("CustomWidget.Workshop.CoCreate.ClearPick"));
        clearPickBtn.Click += (_, _) =>
        {
            _session.SelectedTargetNode = null;
            if (_shell.StageViewport.PreviewContent is not null)
            {
                _shell.StageViewport.PreviewContent.SelectedNodePath = null;
            }
            RefreshTargetNodePillChrome();
        };

        var targetPillGrid = new Grid { ColumnSpacing = 6 };
        targetPillGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        targetPillGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        targetPillGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        targetPillGrid.Children.Add(new FontIcon
        {
            Glyph = "\uE81D",
            FontSize = 12,
            Foreground = StudioUiPrimitives.ThemeBrush(_shell, "AccentTextFillColorPrimaryBrush"),
            VerticalAlignment = VerticalAlignment.Center
        });
        Grid.SetColumn(_targetNodePillText, 1);
        targetPillGrid.Children.Add(_targetNodePillText);
        targetPillGrid.ColumnDefinitions.Add(new ColumnDefinition { Width=GridLength.Auto });
        var properties=StudioUiPrimitives.CreateIconButton("\uE70F",_loc.T("CustomWidget.Workshop.Editor.Title"));
        properties.Height=properties.Width=24;
        properties.Click+=(_,_)=>_shell.StageInspector.RefreshStageInspectorBar();
        Grid.SetColumn(properties,2);
        targetPillGrid.Children.Add(properties);
        Grid.SetColumn(clearPickBtn, 3);
        targetPillGrid.Children.Add(clearPickBtn);

        _targetNodePillBorder = new Border
        {
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(10, 4, 6, 4),
            HorizontalAlignment = HorizontalAlignment.Left,
            Background = StudioUiPrimitives.ThemeBrush(_shell, "SubtleFillColorSecondaryBrush"),
            BorderThickness = new Thickness(1),
            BorderBrush = StudioUiPrimitives.ThemeBrush(_shell, "DividerStrokeColorDefaultBrush"),
            Visibility = Visibility.Collapsed,
            Child = targetPillGrid
        };
        dockStack.Children.Add(_targetNodePillBorder);

        _stageHealthDiagnosticBar = new Border
        {
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(10, 7, 10, 7),
            BorderThickness = new Thickness(1),
            BorderBrush = StudioUiPrimitives.ThemeBrush(_shell, "CardStrokeColorDefaultBrush"),
            Background = StudioUiPrimitives.ThemeBrush(_shell, "SubtleFillColorSecondaryBrush"),
            Visibility = Visibility.Collapsed
        };
        dockStack.Children.Add(_stageHealthDiagnosticBar);

        _suggestionChipsPanel = new CustomWidgetWrapPanel { HorizontalSpacing = 6, VerticalSpacing = 6 };
        dockStack.Children.Add(_suggestionChipsPanel);

        Border refineComposer = _shell.ComposerBuilder.CreateComposerCard(
            initialText: _session.RefineDraftIdea,
            placeholderText: _loc.T("CustomWidget.Workshop.Refine.Placeholder"),
            automationName: _loc.T("CustomWidget.Workshop.Refine.Header"),
            submitLabel: _loc.T("CustomWidget.Workshop.Refine.Button"),
            shortcutHintText: _loc.T("CustomWidget.Workshop.Composer.RefineHint"),
            minTextHeight: 46,
            maxTextHeight: 164,
            compactToolbar: true,
            includeCodeToolInMore: true,
            onTextEdited: text => _session.RefineDraftIdea = text,
            out TextBox refineBox,
            out Button refineSubmitBtn);
        _refineTextBox = refineBox;
        _refineSubmitButton = refineSubmitBtn;
        dockStack.Children.Add(refineComposer);

        Grid.SetRow(dockStack, 2);
        layout.Children.Add(dockStack);

        return layout;
    }

    internal void RefreshBriefButtonChrome()
    {
        if (_briefHeaderButton is null)
        {
            return;
        }

        bool hasBrief = !string.IsNullOrWhiteSpace(_session.BriefMarkdown);
        string label = _loc.T(hasBrief
            ? "CustomWidget.Workshop.CoCreate.BriefButtonActive"
            : "CustomWidget.Workshop.CoCreate.BriefButton");
        _briefHeaderButton.Content = StudioUiPrimitives.CreateSmallIconLabel(hasBrief ? "\uE90A" : "\uE7C3", label);
        ToolTipService.SetToolTip(_briefHeaderButton, _loc.T("CustomWidget.Workshop.CoCreate.BriefDialogDesc"));
        AutomationProperties.SetName(_briefHeaderButton, label);
    }

    internal void RefreshTargetNodePillChrome()
    {
        if (_targetNodePillBorder is null || _targetNodePillText is null)
        {
            return;
        }

        if (_session.IsInPlaceGenerating || _session.IsCapsulePreviewMode || _session.SelectedTargetNode is not { } picked)
        {
            _targetNodePillBorder.Visibility = Visibility.Collapsed;
            _shell.StageInspector.RefreshStageInspectorBar();
            return;
        }

        string nodeTag = CustomWidgetNativeRenderer.FormatPickedNodeTag(picked.NodeType, picked.DisplayLabel, _loc);
        string baseText = _loc.Format("CustomWidget.Workshop.CoCreate.PickedPillSingle", nodeTag);
        _targetNodePillText.Text = baseText;
        ToolTipService.SetToolTip(_targetNodePillText, StudioManifestInspector.InspectNodeScriptSummary(
            _session.CurrentManifestJson,picked.NodePath) ?? baseText);
        _targetNodePillBorder.Visibility = Visibility.Visible;
        if (_shell.StageInspector.StageInspectorBarBorder is {} bar) bar.Visibility=Visibility.Collapsed;
    }

    internal void RefreshSuggestionChips()
    {
        if (_suggestionChipsPanel is null)
        {
            return;
        }

        if (_stageHealthDiagnosticBar is not null)
        {
            bool suppressHealthBar =
                _session.IsInPlaceGenerating ||
                _shell.StageViewport.IsBlockingPageDiagnosticOpen ||
                !string.IsNullOrWhiteSpace(_session.LiveRuntimeScriptError);

            bool isUserFork = false;
            if (!suppressHealthBar)
            {
                CustomWidgetManifest? curManifest = _shell.StageViewport.ResolvePreviewManifestWithSidecar(_session.CurrentManifestJson);
                isUserFork = curManifest is not null &&
                    (curManifest.Id.StartsWith("user.fork-", StringComparison.OrdinalIgnoreCase) ||
                     !string.IsNullOrWhiteSpace(curManifest.ForkedFromId));
            }

            // P0-4：健康卡片显示“共 N 个问题”（可展开分组）+“修复全部”循环，见 StudioHealthRepairController。
            HealthRepair.Render(_stageHealthDiagnosticBar, suppressHealthBar, isUserFork);
        }

        if (_suggestionChipsPanel is null)
        {
            return;
        }

        _suggestionChipsPanel.Children.Clear();
        var addedLabels = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var addedPrompts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddPromptChip(string chipLabel, string promptToFill, string? glyph = null, IconElement? iconElement = null)
        {
            if (_suggestionChipsPanel.Children.Count >= 2 ||
                string.IsNullOrWhiteSpace(chipLabel) ||
                string.IsNullOrWhiteSpace(promptToFill) ||
                !addedLabels.Add(chipLabel) ||
                !addedPrompts.Add(promptToFill.Trim()))
            {
                return;
            }

            Button chip = StudioUiPrimitives.CreateChipButton(chipLabel, glyph, iconElement);
            chip.Click += (_, _) =>
            {
                if (_refineTextBox is null)
                {
                    return;
                }

                string existing = (_refineTextBox.Text ?? string.Empty).Trim();
                if (string.IsNullOrEmpty(existing))
                {
                    _refineTextBox.Text = promptToFill;
                }
                else if (!existing.Contains(promptToFill, StringComparison.Ordinal))
                {
                    _refineTextBox.Text = $"{existing}\n{promptToFill}";
                }
                _refineTextBox.SelectionStart = (_refineTextBox.Text ?? string.Empty).Length;
                _refineTextBox.Focus(FocusState.Programmatic);
            };
            _suggestionChipsPanel.Children.Add(chip);
        }

        if (_session.WorkPlan is {Complete:false} plan)
        {
            var resumePlan = new Button
            {
                Content=StudioUiPrimitives.CreateSmallIconLabel("\uE9D5",
                    _loc.Format("CustomWidget.Workshop.Plan.Progress",plan.Next,plan.Items.Count)),
                Height=28,Padding=new Thickness(8,0,8,0),IsEnabled=!_session.IsAnyStudioJobRunning
            };
            ToolTipService.SetToolTip(resumePlan,plan.Active!.Title);
            resumePlan.Click+=(_,_)=>_shell.StageViewport.OpenWorkPlan();
            _suggestionChipsPanel.Children.Add(resumePlan);
        }
        var nextStep = _session.WorkPlan is { Complete:false } ? null : _session.CurrentBrief.NextSteps.FirstOrDefault();
        if (nextStep is not null)
        {
            string resume = _loc.Format("CustomWidget.Workshop.Memory.Continue", nextStep);
            AddPromptChip(StudioManifestInspector.TruncateTextElements(resume, 28), resume);
        }

        if (_session.IsCapsulePreviewMode)
        {
            AddPromptChip(
                _loc.T("CustomWidget.Workshop.Chip.CapsuleAction.Label"),
                _loc.T("CustomWidget.Workshop.Chip.CapsuleAction.Prompt"),
                "\uE710");
            AddPromptChip(
                _loc.T("CustomWidget.Workshop.Chip.CapsuleProgress.Label"),
                _loc.T("CustomWidget.Workshop.Chip.CapsuleProgress.Prompt"),
                glyph: null, iconElement: StudioUiPrimitives.CreateCapsuleViewportIcon());
        }

        StudioChatMessage? lastAssistant = _session.ChatMessages.LastOrDefault(static m =>
            string.Equals(m.Role, "assistant", StringComparison.OrdinalIgnoreCase) &&
            !m.IsSuperseded);
        if (lastAssistant is { Suggestions.Count: > 0 } &&
            !string.Equals(lastAssistant.Kind, "clarify", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(lastAssistant.Kind, "answer", StringComparison.OrdinalIgnoreCase))
        {
            foreach (string s in lastAssistant.Suggestions.Take(3))
            {
                string shortText = StudioManifestInspector.TruncateTextElements(s, 24);
                AddPromptChip(shortText, s, "\uE945");
            }
        }

        if (_session.ChatMessages.Count == 0)
        {
            (string Label, string Prompt)[] craftChips =
            [
                ("CustomWidget.Workshop.Chip.Softer.Label", "CustomWidget.Workshop.Chip.Softer.Prompt"),
                ("CustomWidget.Workshop.Chip.Bigger.Label", "CustomWidget.Workshop.Chip.Bigger.Prompt"),
                ("CustomWidget.Workshop.Chip.Progress.Label", "CustomWidget.Workshop.Chip.Progress.Prompt"),
                ("CustomWidget.Workshop.Chip.Compact.Label", "CustomWidget.Workshop.Chip.Compact.Prompt")
            ];
            foreach ((string labelKey, string promptKey) in craftChips)
            {
                AddPromptChip(_loc.T(labelKey), _loc.T(promptKey));
            }
        }

        _suggestionChipsPanel.Visibility = _suggestionChipsPanel.Children.Count > 0
            ? Visibility.Visible
            : Visibility.Collapsed;
        _suggestionChipsPanel.IsHitTestVisible = !_session.IsAnyStudioJobRunning;
        _suggestionChipsPanel.Opacity = _session.IsAnyStudioJobRunning ? 0.45 : 1.0;
    }

    private string ShortRevisionTitle(StudioPersistedRevision revision)
    {
        string text=revision.ChangeSummary ?? "";
        int node=text.IndexOf(" · #", StringComparison.Ordinal);
        if (node>0) text=text[..node];
        return string.IsNullOrWhiteSpace(text) ? _loc.T("CustomWidget.Workshop.CoCreate.ManualQuickEdit") : text;
    }

    internal void RefreshCoCreationStream()
    {
        if (_chatStreamPanel is null)
        {
            return;
        }

        if (!ReferenceEquals(_retainedStreamHostPanel, _chatStreamPanel))
        {
            _retainedStreamItems.Clear();
            _retainedStreamHostPanel = _chatStreamPanel;
        }

        _chatStreamPanel.Padding = new Thickness(0, 4, 8, 14);

        if (_session.ChatMessages.Count == 0 && !_session.IsInPlaceGenerating)
        {
            _retainedStreamItems.Clear();
            _lastRenderedChatMessageCount = 0;
            var emptyCard = new Border
            {
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(14, 12, 14, 12),
                Background = StudioUiPrimitives.ThemeBrush(_shell, "SubtleFillColorTertiaryBrush"),
                BorderThickness = new Thickness(1),
                BorderBrush = StudioUiPrimitives.ThemeBrush(_shell, "DividerStrokeColorDefaultBrush")
            };
            var emptyStack = new StackPanel { Spacing = 6 };
            if (_session.RevisionIndex >= 0 && _session.RevisionIndex < _session.Revisions.Count)
            {
                emptyStack.Children.Add(new TextBlock
                {
                    Text = _loc.Format("CustomWidget.Workshop.History.Item", _session.RevisionIndex + 1, ShortRevisionTitle(_session.Revisions[_session.RevisionIndex])),
                    FontSize = 12.5,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = StudioUiPrimitives.ThemeBrush(_shell, "AccentTextFillColorPrimaryBrush"),
                    TextWrapping = TextWrapping.Wrap
                });
            }

            emptyStack.Children.Add(new TextBlock
            {
                Text = _loc.T("CustomWidget.Workshop.CoCreate.EmptyStreamHint"),
                FontSize = 12.5,
                LineHeight = 19,
                Foreground = StudioUiPrimitives.ThemeBrush(_shell, "TextFillColorSecondaryBrush"),
                TextWrapping = TextWrapping.Wrap
            });
            emptyCard.Child = emptyStack;
            ReconcilePanelChildren(_chatStreamPanel, [emptyCard]);
            return;
        }

        var desiredChildren = new List<UIElement>();
        var activeKeys = new HashSet<string>(StringComparer.Ordinal);
        string themeCultureSalt = $"{_loc.CurrentCultureName}:{StudioUiPrimitives.GetStudioExplicitTheme(_shell)}";
        if (_session.ChatMessages.FirstOrDefault()?.EarlierPageId is { } earlierPage)
        {
            const string key = "history-page";
            string state = earlierPage + themeCultureSalt;
            if (!_retainedStreamItems.TryGetValue(key, out var item) || item.StateKey != state)
            {
                var earlier = new Button { Content = _loc.T("CustomWidget.Workshop.Memory.Earlier"), HorizontalAlignment = HorizontalAlignment.Center };
                earlier.Click += (_, _) => _ = StudioUiPrimitives.SafeInvokeAsync(_shell, "EarlierMessages", () => ShowEarlierMessagesAsync(earlierPage));
                item = (state, earlier);
                _retainedStreamItems[key] = item;
            }
            activeKeys.Add(key);
            desiredChildren.Add(item.Element);
        }

        int prevRenderedCount = _lastRenderedChatMessageCount;
        bool shouldAnimateNewBubbles = _session.ChatMessages.Count > prevRenderedCount &&
                                       (_session.ChatMessages.Count - prevRenderedCount) <= 3;

        var aiLinkedRevIndices = new HashSet<int>();
        foreach (StudioChatMessage chatMsg in _session.ChatMessages)
        {
            if (!string.IsNullOrWhiteSpace(chatMsg.LinkedRevisionId))
            {
                int idx = _session.Revisions.FindIndex(r =>
                    string.Equals(r.RevisionId, chatMsg.LinkedRevisionId, StringComparison.Ordinal));
                if (idx >= 0)
                {
                    aiLinkedRevIndices.Add(idx);
                }
            }
        }

        void AppendRetainedManualDivider(int revIdx, StudioPersistedRevision rev)
        {
            string divKey = $"div:{rev.RevisionId}:{revIdx}";
            string divState = $"{_session.RevisionIndex == revIdx}:{_session.IsAnyStudioJobRunning}:{rev.ChangeSummary}:{themeCultureSalt}";
            activeKeys.Add(divKey);
            if (_retainedStreamItems.TryGetValue(divKey, out var cachedDiv) &&
                string.Equals(cachedDiv.StateKey, divState, StringComparison.Ordinal))
            {
                desiredChildren.Add(cachedDiv.Element);
                return;
            }

            UIElement divider = CreateManualRevisionDivider(revIdx, rev);
            _retainedStreamItems[divKey] = (divState, divider);
            desiredChildren.Add(divider);
        }

        int nextManualRevCursor = 0;
        void FlushManualDividersUpTo(int? stopBeforeRevIndexExclusive, long? maxCreatedTicksInclusive)
        {
            while (nextManualRevCursor < _session.Revisions.Count)
            {
                if (stopBeforeRevIndexExclusive is int limitIdx && nextManualRevCursor >= limitIdx)
                {
                    break;
                }

                if (aiLinkedRevIndices.Contains(nextManualRevCursor))
                {
                    break;
                }

                StudioPersistedRevision rev = _session.Revisions[nextManualRevCursor];
                if (maxCreatedTicksInclusive is long maxTicks &&
                    rev.CreatedAtUtcTicks > 0 &&
                    maxTicks > 0 &&
                    rev.CreatedAtUtcTicks > maxTicks)
                {
                    break;
                }

                if (string.Equals(rev.Source, "manual", StringComparison.OrdinalIgnoreCase))
                {
                    AppendRetainedManualDivider(nextManualRevCursor, rev);
                }

                nextManualRevCursor++;
            }
        }

        for (int msgIndex = 0; msgIndex < _session.ChatMessages.Count; msgIndex++)
        {
            StudioChatMessage msg = _session.ChatMessages[msgIndex];
            bool isNewlyAdded = shouldAnimateNewBubbles && msgIndex >= prevRenderedCount;
            if (string.Equals(msg.Role, "user", StringComparison.OrdinalIgnoreCase))
            {
                FlushManualDividersUpTo(stopBeforeRevIndexExclusive: null, maxCreatedTicksInclusive: msg.CreatedAtUtcTicks);
                string uKey = $"u:{msgIndex}:{msg.CreatedAtUtcTicks}";
                string uState = StudioReferenceImageStripBuilder.BuildChatUserMessageStateKey(
                    msg,
                    _session.TargetWidgetId,
                    themeCultureSalt) + $"|{msg.DecisionChanges.Count}|{msg.DecisionRevisionId}";
                activeKeys.Add(uKey);
                if (_retainedStreamItems.TryGetValue(uKey, out var cachedUser) &&
                    string.Equals(cachedUser.StateKey, uState, StringComparison.Ordinal))
                {
                    desiredChildren.Add(cachedUser.Element);
                    continue;
                }

                var userStack = new StackPanel { Spacing = 6 };
                string? targetLabel = !string.IsNullOrWhiteSpace(msg.TargetNodeLabel)
                    ? msg.TargetNodeLabel
                    : msg.TargetNodePath;
                if (!string.IsNullOrWhiteSpace(targetLabel))
                {
                    var targetRow = new StackPanel
                    {
                        Orientation = Orientation.Horizontal,
                        Spacing = 5
                    };
                    targetRow.Children.Add(new FontIcon
                    {
                        Glyph = "\uE81D",
                        FontSize = 10.5,
                        Foreground = StudioUiPrimitives.ThemeBrush(_shell, "AccentTextFillColorPrimaryBrush"),
                        VerticalAlignment = VerticalAlignment.Center
                    });
                    targetRow.Children.Add(new TextBlock
                    {
                        Text = targetLabel,
                        FontSize = 11,
                        Foreground = StudioUiPrimitives.ThemeBrush(_shell, "AccentTextFillColorPrimaryBrush"),
                        VerticalAlignment = VerticalAlignment.Center
                    });
                    userStack.Children.Add(targetRow);
                }

                if (msg.ReferenceImages.Count > 0)
                {
                    userStack.Children.Add(StudioReferenceImageStripBuilder.CreateChatBubbleThumbnailsRow(
                        _shell,
                        msg.ReferenceImages));
                }

                if (!string.IsNullOrWhiteSpace(msg.Text))
                {
                    userStack.Children.Add(new TextBlock
                    {
                        Text = msg.Text,
                        FontSize = 13,
                        LineHeight = 19,
                        TextWrapping = TextWrapping.Wrap,
                        IsTextSelectionEnabled = true
                    });
                }

                if (msg.DecisionChanges.Count > 0)
                {
                    var receipt = new Expander
                    {
                        Header = _loc.T("CustomWidget.Workshop.CoCreate.BriefButtonActive"),
                        IsExpanded = false,
                        Content = new TextBlock
                        {
                            Text = string.Join("\n", msg.DecisionChanges),
                            TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true
                        }
                    };
                    userStack.Children.Add(receipt);
                }

                Border userBubble = StudioUiPrimitives.CreateUserMessageBubbleChrome(
                    _shell,
                    userStack,
                    opacity: msg.IsSuperseded ? 0.52 : 1.0);
                _retainedStreamItems[uKey] = (uState, userBubble);
                desiredChildren.Add(userBubble);
                if (isNewlyAdded)
                {
                    FluentMotionHelper.PlayEntranceSlideAndFade(userBubble, offsetY: 6f, durationMs: 165);
                }

                continue;
            }

            if (_session.IsInPlaceGenerating &&
                _session.ActivePlanContinuation is { } activeCont &&
                string.Equals(msg.Id, activeCont.ClarifyMessageId, StringComparison.Ordinal))
            {
                // Transitional clarify turn is folded live into Phase 1 of the active 4-phase generation card.
                continue;
            }

            int linkedRevIndex = -1;
            if (!string.IsNullOrWhiteSpace(msg.LinkedRevisionId))
            {
                linkedRevIndex = _session.Revisions.FindIndex(r =>
                    string.Equals(r.RevisionId, msg.LinkedRevisionId, StringComparison.Ordinal));
            }
            if (linkedRevIndex >= 0)
            {
                FlushManualDividersUpTo(stopBeforeRevIndexExclusive: linkedRevIndex, maxCreatedTicksInclusive: null);
            }

            bool isFollowedByNewerTurn = msgIndex < _session.ChatMessages.Count - 1 ||
                                         (_session.IsInPlaceGenerating && _session.ActivePlanContinuation is null);
            string aKey = $"a:{msgIndex}:{msg.CreatedAtUtcTicks}:{msg.LinkedRevisionId}";
            string aState = $"{msg.Kind}|{msg.Text}|{msg.CandidateNote}|{msg.IsSuperseded}|{linkedRevIndex}|{linkedRevIndex == _session.RevisionIndex}|{isFollowedByNewerTurn}|{msg.SubmittedSummary}|{_session.IsAnyStudioJobRunning}|{msg.ExecutionSummary}|{msg.ExecutionSteps.Count}|{msg.PlanChecklist.Count}|{msg.Suggestions.Count}|{msg.ActionChips.Count}|{themeCultureSalt}";
            activeKeys.Add(aKey);
            if (_retainedStreamItems.TryGetValue(aKey, out var cachedAssistant) &&
                string.Equals(cachedAssistant.StateKey, aState, StringComparison.Ordinal))
            {
                desiredChildren.Add(cachedAssistant.Element);
                if (linkedRevIndex >= nextManualRevCursor)
                {
                    nextManualRevCursor = linkedRevIndex + 1;
                }
                continue;
            }

            bool isClarifyTurn = string.Equals(msg.Kind, "clarify", StringComparison.OrdinalIgnoreCase);
            bool hasClarifyCardPayload = (isClarifyTurn || msg.Kind == "proposal") && (msg.ClarifyQuestions.Count > 0 || msg.PlanChecklist.Count > 0);
            bool isActiveClarifyGate = isClarifyTurn && hasClarifyCardPayload &&
                                       string.IsNullOrWhiteSpace(msg.SubmittedSummary) &&
                                       !msg.IsSuperseded &&
                                       !isFollowedByNewerTurn;
            if (isActiveClarifyGate)
            {
                bool isZh = _loc.CurrentCultureName.StartsWith("zh", StringComparison.OrdinalIgnoreCase);
                UIElement clarifyCard = StudioClarifyCardBuilder.Build(_shell, msg, isZh, isFollowedByNewerTurn: false);
                UIElement? clarifySugWrap = BuildAssistantSuggestionsWrap(msg, isUnsupportedTurn: false);
                Border clarifyFrame = StudioProcessTraceView.BuildActiveClarifyPhaseFrame(
                    _shell,
                    msg,
                    CreateAssistantMessageBody(msg.Text),
                    clarifyCard,
                    clarifySugWrap);
                _retainedStreamItems[aKey] = (aState, clarifyFrame);
                desiredChildren.Add(clarifyFrame);
                if (isNewlyAdded)
                {
                    FluentMotionHelper.PlayEntranceSlideAndFade(clarifyFrame, offsetY: 6f, durationMs: 165);
                }
                continue;
            }

            bool isUnsupportedTurn = string.Equals(msg.Kind, "unsupported", StringComparison.OrdinalIgnoreCase);
            string badgeText = msg.Kind switch
            {
                "proposal" => _loc.T("CustomWidget.Workshop.CoCreate.KindProposal"),
                "answer" => _loc.T("CustomWidget.Workshop.CoCreate.KindAnswer"),
                "clarify" => _loc.T("CustomWidget.Workshop.CoCreate.KindClarify"),
                "unsupported" => _loc.T("CustomWidget.Workshop.CoCreate.KindUnsupported"),
                _ => linkedRevIndex >= 0
                    ? _loc.Format("CustomWidget.Workshop.CoCreate.KindEdit", linkedRevIndex + 1)
                    : _loc.T("CustomWidget.Workshop.History.AiChange")
            };

            var cardStack = new StackPanel { Spacing = 8 };
            var metaRow = new Grid { ColumnSpacing = 8 };
            metaRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            metaRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            metaRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var badgesRow = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 6,
                VerticalAlignment = VerticalAlignment.Center
            };
            badgesRow.Children.Add(new Border
            {
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(7, 2, 7, 2),
                Background = StudioUiPrimitives.ThemeBrush(
                    _shell,
                    isUnsupportedTurn ? "SystemFillColorCautionBackgroundBrush" : "SubtleFillColorSecondaryBrush"),
                VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock
                {
                    Text = badgeText,
                    FontSize = 11.5,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = StudioUiPrimitives.ThemeBrush(
                        _shell,
                        isUnsupportedTurn ? "SystemFillColorCautionBrush" : "AccentTextFillColorPrimaryBrush")
                }
            });
            if (msg.IsSuperseded)
            {
                badgesRow.Children.Add(new Border
                {
                    CornerRadius = new CornerRadius(4),
                    Padding = new Thickness(6, 2, 6, 2),
                    Background = StudioUiPrimitives.ThemeBrush(_shell, "SubtleFillColorTertiaryBrush"),
                    VerticalAlignment = VerticalAlignment.Center,
                    Child = new TextBlock
                    {
                        Text = _loc.T("CustomWidget.Workshop.CoCreate.SupersededTag"),
                        FontSize = 11,
                        Foreground = StudioUiPrimitives.ThemeBrush(_shell, "TextFillColorTertiaryBrush")
                    }
                });
            }
            metaRow.Children.Add(badgesRow);

            if (linkedRevIndex >= 0)
            {
                if (linkedRevIndex == _session.RevisionIndex)
                {
                    var curTag = new TextBlock
                    {
                        Text = _loc.T("CustomWidget.Workshop.CoCreate.CurrentRevTag"),
                        FontSize = 11.5,
                        Foreground = StudioUiPrimitives.ThemeBrush(_shell, "TextFillColorTertiaryBrush"),
                        VerticalAlignment = VerticalAlignment.Center
                    };
                    Grid.SetColumn(curTag, 2);
                    metaRow.Children.Add(curTag);
                }
                else
                {
                    int targetRev = linkedRevIndex;
                    var restoreBtn = new Button
                    {
                        Height = 24,
                        Padding = new Thickness(8, 0, 8, 0),
                        CornerRadius = new CornerRadius(6),
                        FontSize = 11.5,
                        IsEnabled = !_session.IsAnyStudioJobRunning,
                        Content = _loc.T("CustomWidget.Workshop.CoCreate.RestoreRevBtn")
                    };
                    restoreBtn.Click += (_, _) => SelectRevision(targetRev);
                    Grid.SetColumn(restoreBtn, 2);
                    metaRow.Children.Add(restoreBtn);
                }
            }

            cardStack.Children.Add(metaRow);

            cardStack.Children.Add(CreateAssistantMessageBody(msg.Text));
            var editDetails = new StackPanel { Spacing=8 };
            if (!string.IsNullOrWhiteSpace(msg.CandidateNote))
                editDetails.Children.Add(CreateAssistantMessageBody(msg.CandidateNote));

            if (!string.IsNullOrWhiteSpace(msg.LimitationNote))
            {
                var limitGrid = new Grid { ColumnSpacing = 7 };
                limitGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                limitGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                limitGrid.Children.Add(new FontIcon
                {
                    Glyph = "\uE946",
                    FontSize = 12,
                    Foreground = StudioUiPrimitives.ThemeBrush(_shell, "SystemFillColorCautionBrush"),
                    VerticalAlignment = VerticalAlignment.Top,
                    Margin = new Thickness(0, 2, 0, 0)
                });
                var limitText = new TextBlock
                {
                    Text = msg.LimitationNote,
                    FontSize = 11.5,
                    LineHeight = 16,
                    TextWrapping = TextWrapping.Wrap,
                    IsTextSelectionEnabled = true,
                    Foreground = StudioUiPrimitives.ThemeBrush(_shell, "TextFillColorSecondaryBrush")
                };
                Grid.SetColumn(limitText, 1);
                limitGrid.Children.Add(limitText);
                cardStack.Children.Add(new Border
                {
                    CornerRadius = new CornerRadius(6),
                    Padding = new Thickness(9, 6, 9, 6),
                    Background = StudioUiPrimitives.ThemeBrush(_shell, "SystemFillColorCautionBackgroundBrush"),
                    BorderThickness = new Thickness(1),
                    BorderBrush = StudioUiPrimitives.ThemeBrush(_shell, "DividerStrokeColorDefaultBrush"),
                    Child = limitGrid
                });
            }

            if (string.Equals(msg.Kind, "edit", StringComparison.OrdinalIgnoreCase) &&
                StudioProcessTraceView.BuildPlanChecklistSection(_shell, msg.PlanChecklist) is { } planChecklist)
            {
                cardStack.Children.Add(new Expander { Header=_loc.T("CustomWidget.Workshop.Plan.Title"), Content=planChecklist, HorizontalAlignment=HorizontalAlignment.Stretch, IsExpanded=false });
            }

            if (msg.DiffPills.Count > 0 || linkedRevIndex >= 0)
            {
                var diffWrap = new CustomWidgetWrapPanel { HorizontalSpacing = 6, VerticalSpacing = 4 };
                foreach (string pill in msg.DiffPills)
                {
                    string capturedPill = pill;
                    var pillBtn = new Button
                    {
                        CornerRadius = new CornerRadius(4),
                        Padding = new Thickness(7, 2, 7, 2),
                        MinHeight = 0,
                        MinWidth = 0,
                        BorderThickness = new Thickness(0),
                        Background = StudioUiPrimitives.ThemeBrush(_shell, "SubtleFillColorSecondaryBrush"),
                        Content = new TextBlock
                        {
                            Text = capturedPill,
                            FontSize = 11,
                            Foreground = StudioUiPrimitives.ThemeBrush(_shell, "TextFillColorSecondaryBrush")
                        }
                    };
                    pillBtn.PointerEntered += (_, _) =>
                    {
                        if (_session.SelectedTargetNode is null &&
                            _shell.StageViewport.PreviewContent is { } pc &&
                            TryResolveNodePathFromDiffPill(capturedPill) is { } hoverPath)
                        {
                            pc.SelectedNodePath = hoverPath;
                        }
                    };
                    pillBtn.PointerExited += (_, _) =>
                    {
                        if (_session.SelectedTargetNode is null &&
                            _shell.StageViewport.PreviewContent is { } pc)
                        {
                            pc.SelectedNodePath = null;
                        }
                    };
                    pillBtn.Click += (_, _) =>
                    {
                        if (_session.IsAnyStudioJobRunning)
                        {
                            return;
                        }

                        if (_shell.StageViewport.PreviewContent is { } pc &&
                            TryResolveNodePathFromDiffPill(capturedPill) is { } targetPath)
                        {
                            pc.SelectedNodePath = targetPath;
                        }
                        _ = _shell.PreviewTheme.PulseStageAsync();
                    };
                    diffWrap.Children.Add(pillBtn);
                }

                if (linkedRevIndex >= 0)
                {
                    var codeBtn = new Button
                    {
                        CornerRadius = new CornerRadius(4),
                        Padding = new Thickness(7, 2, 7, 2),
                        MinHeight = 0,
                        MinWidth = 0,
                        BorderThickness = new Thickness(0),
                        Background = StudioUiPrimitives.ThemeBrush(_shell, "SubtleFillColorTertiaryBrush"),
                        Content = StudioUiPrimitives.CreateSmallIconLabel("\uE943", _loc.T("CustomWidget.Workshop.More.ViewCode"))
                    };
                    codeBtn.Click += (_, _) => _ = StudioUiPrimitives.SafeInvokeAsync(
                        _shell,
                        "ChatDiffViewCode",
                        _shell.StageDialogs.ShowWorkspaceCodeViewerDialogAsync);
                    diffWrap.Children.Add(codeBtn);
                }

                if (diffWrap.Children.Count > 0)
                {
                    editDetails.Children.Add(diffWrap);
                }
            }

            if (editDetails.Children.Count > 0)
                cardStack.Children.Add(new Expander
                {
                    Header = _loc.T("CustomWidget.Workshop.Review.CandidateNote"),
                    Content = editDetails,
                    HorizontalAlignment = HorizontalAlignment.Stretch
                });

            if (hasClarifyCardPayload)
            {
                bool isZh = _loc.CurrentCultureName.StartsWith("zh", StringComparison.OrdinalIgnoreCase);
                cardStack.Children.Add(StudioClarifyCardBuilder.Build(_shell, msg, isZh, isFollowedByNewerTurn));
            }

            if (msg.Suggestions.Count > 0 &&
                (isClarifyTurn ||
                 string.Equals(msg.Kind, "answer", StringComparison.OrdinalIgnoreCase) ||
                 isUnsupportedTurn) &&
                (!isClarifyTurn || (string.IsNullOrWhiteSpace(msg.SubmittedSummary) && !isFollowedByNewerTurn)) &&
                BuildAssistantSuggestionsWrap(msg, isUnsupportedTurn) is { } sugElement)
            {
                cardStack.Children.Add(sugElement);
            }

            if (msg.ActionChips.Count > 0)
            {
                var actionWrap = new CustomWidgetWrapPanel { HorizontalSpacing = 6, VerticalSpacing = 6 };
                foreach (StudioActionChip chip in msg.ActionChips)
                {
                    if (chip.Kind == "confirm_brief_reset" && (_session.PendingBriefResetUpdate is null || msg.IsSuperseded || isFollowedByNewerTurn)) continue;
                    StudioActionChip capturedChip = chip;
                    Button actionBtn = StudioUiPrimitives.CreateChipButton(capturedChip.Label, "\uE8BD");
                    actionBtn.IsEnabled = !_session.IsAnyStudioJobRunning;
                    actionBtn.Click += (_, _) => _ = StudioUiPrimitives.SafeInvokeAsync(_shell, "ChatActionChip", async () =>
                    {
                        if (string.Equals(capturedChip.Kind, "zero_token_size", StringComparison.OrdinalIgnoreCase) &&
                            !string.IsNullOrWhiteSpace(capturedChip.TargetValue))
                        {
                            string[] dims = capturedChip.TargetValue.Split(['x', 'X', '×'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                            if (dims.Length == 2 &&
                                int.TryParse(dims[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int cw) &&
                                int.TryParse(dims[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int ch))
                            {
                                _shell.ApplyZeroTokenMetadataEdit(newSize: new CustomWidgetSizeSpec { Width = cw, Height = ch });
                                return;
                            }
                        }

                        if (string.Equals(capturedChip.Kind, "confirm_brief_reset", StringComparison.OrdinalIgnoreCase))
                        {
                            if (_session.PendingBriefResetUpdate is { } pendingReset)
                            {
                                CustomWidgetDesignBrief resetBrief = CustomWidgetStudioSessionStore.ApplyBriefUpdates(
                                    new CustomWidgetDesignBrief(),
                                    pendingReset);
                                _session.BriefMarkdown = CustomWidgetStudioSessionStore.FormatBriefMarkdown(
                                    resetBrief,
                                    preferEnglish: !Localized.IsActiveChinese);
                                _session.PendingBriefResetUpdate = null;
                            }
                            else
                            {
                                return;
                            }

                            _session.StampCurrentBrief();
                            if (_session.UncommittedEditCount == 0)
                            {
                                _session.UncommittedEditCount = 1;
                            }
                            _session.PersistActiveDraftIfDirty();
                            actionBtn.IsEnabled = false;
                            RefreshBriefButtonChrome();
                            RefreshSuggestionChips();
                            return;
                        }

                        if (!string.IsNullOrWhiteSpace(capturedChip.Prompt))
                        {
                            await _shell.Generation.BeginGenerationAsync(
                                capturedChip.Prompt,
                                isFromInspirationOrTemplate: string.IsNullOrWhiteSpace(_session.CurrentManifestJson));
                        }
                    });
                    actionWrap.Children.Add(actionBtn);
                }
                cardStack.Children.Add(actionWrap);
            }

            if (StudioProcessTraceView.BuildCompletedProcessExpander(_shell, msg, TryResolveNodePathFromDiffPill) is { } processExpander)
            {
                cardStack.Children.Add(processExpander);
            }

            var assistantBubble = new Border
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                CornerRadius = new CornerRadius(8, 8, 8, 2),
                Padding = new Thickness(13, 10, 13, 11),
                BorderThickness = new Thickness(1),
                BorderBrush = StudioUiPrimitives.ThemeBrush(_shell, "CardStrokeColorDefaultBrush"),
                Background = StudioUiPrimitives.ThemeBrush(_shell, "LayerFillColorAltBrush"),
                Opacity = msg.IsSuperseded ? 0.55 : 1.0,
                Child = cardStack
            };
            _retainedStreamItems[aKey] = (aState, assistantBubble);
            desiredChildren.Add(assistantBubble);
            if (linkedRevIndex >= nextManualRevCursor)
            {
                nextManualRevCursor = linkedRevIndex + 1;
            }
            if (isNewlyAdded)
            {
                FluentMotionHelper.PlayEntranceSlideAndFade(assistantBubble, offsetY: 6f, durationMs: 165);
            }
        }

        for (int r = nextManualRevCursor; r < _session.Revisions.Count; r++)
        {
            if (!aiLinkedRevIndices.Contains(r) &&
                string.Equals(_session.Revisions[r].Source, "manual", StringComparison.OrdinalIgnoreCase))
            {
                AppendRetainedManualDivider(r, _session.Revisions[r]);
            }
        }

        if (_retainedStreamItems.Count > activeKeys.Count)
        {
            foreach (string staleKey in _retainedStreamItems.Keys.Where(k => !activeKeys.Contains(k)).ToList())
            {
                _retainedStreamItems.Remove(staleKey);
            }
        }

        _lastRenderedChatMessageCount = _session.ChatMessages.Count;

        if (_session.IsInPlaceGenerating)
        {
            string pendingDisplay = !string.IsNullOrWhiteSpace(_session.PendingDisplayPrompt)
                ? _session.PendingDisplayPrompt!
                : _session.PendingPrompt;
            IReadOnlyList<StudioReferenceImageAttachment> inFlightImages = _shell.Generation.InFlightReferenceImages;
            if (_session.ActivePlanContinuation is null &&
                (!string.IsNullOrWhiteSpace(pendingDisplay) || inFlightImages.Count > 0))
            {
                var pendingUserStack = new StackPanel { Spacing = 6 };
                if (!string.IsNullOrWhiteSpace(_session.InFlightTargetNodeLabel))
                {
                    var pendingTargetRow = new StackPanel
                    {
                        Orientation = Orientation.Horizontal,
                        Spacing = 5
                    };
                    pendingTargetRow.Children.Add(new FontIcon
                    {
                        Glyph = "\uE81D",
                        FontSize = 10.5,
                        Foreground = StudioUiPrimitives.ThemeBrush(_shell, "AccentTextFillColorPrimaryBrush"),
                        VerticalAlignment = VerticalAlignment.Center
                    });
                    pendingTargetRow.Children.Add(new TextBlock
                    {
                        Text = _session.InFlightTargetNodeLabel,
                        FontSize = 11,
                        Foreground = StudioUiPrimitives.ThemeBrush(_shell, "AccentTextFillColorPrimaryBrush"),
                        VerticalAlignment = VerticalAlignment.Center
                    });
                    pendingUserStack.Children.Add(pendingTargetRow);
                }

                if (inFlightImages.Count > 0)
                {
                    pendingUserStack.Children.Add(StudioReferenceImageStripBuilder.CreateChatBubbleThumbnailsRow(
                        _shell,
                        inFlightImages));
                }

                if (!string.IsNullOrWhiteSpace(pendingDisplay))
                {
                    pendingUserStack.Children.Add(new TextBlock
                    {
                        Text = pendingDisplay,
                        FontSize = 13,
                        LineHeight = 19,
                        TextWrapping = TextWrapping.Wrap,
                        IsTextSelectionEnabled = true
                    });
                }

                desiredChildren.Add(StudioUiPrimitives.CreateUserMessageBubbleChrome(_shell, pendingUserStack));
            }

            Border activeWaitingCard = _session.WaitingKind == WaitingKind.AgentMcp
                ? BuildInPlaceAgentMcpWaitingCard()
                : BuildInPlaceDirectStreamingCard();
            activeWaitingCard.SizeChanged += (_, e) =>
            {
                if (!_session.IsInPlaceGenerating || !_chatStickToBottom)
                {
                    return;
                }

                if (Math.Abs(e.NewSize.Height - e.PreviousSize.Height) > 0.5)
                {
                    QueueStickyScrollToBottomChat();
                }
            };
            desiredChildren.Add(activeWaitingCard);
        }
        else
        {
            ClearDirectStreamingRefs();
        }

        bool preserveReadingOffset = !_chatStickToBottom && _chatStreamScroller is { VerticalOffset: > 0.5 };
        double savedReadingOffset = preserveReadingOffset ? _chatStreamScroller!.VerticalOffset : 0;

        ReconcilePanelChildren(_chatStreamPanel, desiredChildren);

        if (_chatStickToBottom)
        {
            QueueStickyScrollToBottomChat();
        }
        else if (preserveReadingOffset && _chatStreamScroller is { } readingScroller)
        {
            _shell.DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
            {
                if (_shell.IsClosed || _chatStickToBottom || !ReferenceEquals(_chatStreamScroller, readingScroller))
                {
                    return;
                }

                double targetOffset = Math.Clamp(savedReadingOffset, 0.0, readingScroller.ScrollableHeight);
                if (Math.Abs(readingScroller.VerticalOffset - targetOffset) > 1.0)
                {
                    _programmaticChatScrollDepth++;
                    try
                    {
                        readingScroller.ChangeView(null, targetOffset, null, disableAnimation: true);
                        _lastChatScrollOffset = targetOffset;
                        _lastChatScrollableHeight = readingScroller.ScrollableHeight;
                    }
                    finally
                    {
                        _programmaticChatScrollDepth--;
                    }
                }
            });
        }
    }

    private static void ReconcilePanelChildren(Panel panel, IReadOnlyList<UIElement> desired)
    {
        for (int i = 0; i < desired.Count; i++)
        {
            UIElement target = desired[i];
            if (i < panel.Children.Count && ReferenceEquals(panel.Children[i], target))
            {
                continue;
            }

            int existingIdx = panel.Children.IndexOf(target);
            if (existingIdx >= 0)
            {
                panel.Children.RemoveAt(existingIdx);
            }

            panel.Children.Insert(i, target);
        }

        while (panel.Children.Count > desired.Count)
        {
            panel.Children.RemoveAt(panel.Children.Count - 1);
        }
    }

    private UIElement? BuildAssistantSuggestionsWrap(StudioChatMessage msg, bool isUnsupportedTurn)
    {
        if (msg.Suggestions.Count == 0)
        {
            return null;
        }

        bool isHighlightedPivotTurn =
            string.Equals(msg.Kind, "clarify", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(msg.Kind, "unsupported", StringComparison.OrdinalIgnoreCase);

        var sugWrap = new CustomWidgetWrapPanel { HorizontalSpacing = 6, VerticalSpacing = 6 };
        foreach (string sug in msg.Suggestions)
        {
            string captured = sug;
            Button chip = isHighlightedPivotTurn
                ? StudioUiPrimitives.CreateHighlightedClarifyChipButton(_shell, captured, "\uE945")
                : StudioUiPrimitives.CreateChipButton(captured, null);
            chip.IsEnabled = !_session.IsAnyStudioJobRunning;
            chip.Click += (_, _) => _ = StudioUiPrimitives.SafeInvokeAsync(_shell, "ChatSuggestionChip", async () =>
            {
                CoreVirtualKeyStates shiftState = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift);
                bool editFirst = !isHighlightedPivotTurn || (shiftState & CoreVirtualKeyStates.Down) != 0;
                if (editFirst)
                {
                    if (_refineTextBox is not null)
                    {
                        _refineTextBox.Text = captured;
                        _refineTextBox.SelectionStart = _refineTextBox.Text.Length;
                        _refineTextBox.Focus(FocusState.Programmatic);
                    }
                    return;
                }

                await _shell.Generation.BeginGenerationAsync(
                    captured,
                    isFromInspirationOrTemplate: string.IsNullOrWhiteSpace(_session.CurrentManifestJson));
            });
            sugWrap.Children.Add(chip);
        }

        if (!isUnsupportedTurn)
        {
            return sugWrap;
        }

        var container = new StackPanel { Spacing = 6 };
        container.Children.Add(new TextBlock
        {
            Text = _loc.T("CustomWidget.Workshop.CoCreate.UnsupportedAlternativesHint"),
            FontSize = 11.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = StudioUiPrimitives.ThemeBrush(_shell, "TextFillColorSecondaryBrush"),
            Margin = new Thickness(0, 2, 0, -2)
        });
        container.Children.Add(sugWrap);
        return container;
    }

    private Border BuildInPlaceDirectStreamingCard()
    {
        ClearDirectStreamingRefs();
        if (DiscussionTitle is { } title)
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            row.Children.Add(new ProgressRing { IsActive = true, Width = 16, Height = 16 });
            row.Children.Add(new TextBlock { Text = title, VerticalAlignment = VerticalAlignment.Center });
            _discussionPreview = new TextBlock { TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true,
                Visibility = Visibility.Collapsed, FontSize = 13 };
            var column = new StackPanel { Spacing = 6 };
            column.Children.Add(row);
            column.Children.Add(_discussionPreview);
            return new Border { Padding = new Thickness(12, 8, 12, 8), Child = column };
        }
        TimeSpan curElapsed = TimeSpan.FromMilliseconds(Math.Max(0, Environment.TickCount64 - _directStartTickMs));
        _liveProcessTrace = new StudioProcessTraceView.LiveProcessTraceCard(
            _shell,
            initialStageTitle: ResolveDirectStageTitle(_session.InFlightStage, _directActiveProviderName),
            detectedWidgetName: _session.InFlightDetectedWidgetName,
            activeModelName: _directActiveModelName,
            initialElapsed: curElapsed,
            initialTokenTotal: _directLastTokenTotal,
            initialStage: _session.InFlightStage,
            initialSteps: _inFlightTraceSteps);
        return _liveProcessTrace.RootElement;
    }

    internal void RefreshDirectElapsedTick()
    {
        if (_liveProcessTrace is not null)
        {
            TimeSpan elapsed = TimeSpan.FromMilliseconds(Math.Max(0, Environment.TickCount64 - _directStartTickMs));
            _liveProcessTrace.UpdateElapsed(_directActiveModelName, elapsed, _directLastTokenTotal);
        }
    }

    internal void ClearDirectStreamingRefs()
    {
        _discussionPreview = null;
        if (_liveProcessTrace is { } trace)
        {
            trace.Deactivate();
            _liveProcessTrace = null;
        }
    }

    private Grid CreateManualRevisionDivider(int revIndex, StudioPersistedRevision rev)
    {
        var row = new Grid
        {
            ColumnSpacing = 10,
            Margin = new Thickness(0, 2, 0, 2)
        };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        row.Children.Add(new Border
        {
            Height = 1,
            VerticalAlignment = VerticalAlignment.Center,
            Background = StudioUiPrimitives.ThemeBrush(_shell, "DividerStrokeColorDefaultBrush")
        });

        var rightLine = new Border
        {
            Height = 1,
            VerticalAlignment = VerticalAlignment.Center,
            Background = StudioUiPrimitives.ThemeBrush(_shell, "DividerStrokeColorDefaultBrush")
        };
        Grid.SetColumn(rightLine, 2);
        row.Children.Add(rightLine);

        bool isCurrent = revIndex == _session.RevisionIndex;
        int capturedIndex = revIndex;
        string summary = ShortRevisionTitle(rev);
        var pillBtn = new Button
        {
            Height = 24,
            Padding = new Thickness(10, 0, 10, 0),
            CornerRadius = new CornerRadius(12),
            BorderThickness = new Thickness(1),
            BorderBrush = StudioUiPrimitives.ThemeBrush(_shell, isCurrent ? "AccentFillColorDefaultBrush" : "DividerStrokeColorDefaultBrush"),
            Background = StudioUiPrimitives.ThemeBrush(_shell, isCurrent ? "SubtleFillColorSecondaryBrush" : "SubtleFillColorTertiaryBrush"),
            IsEnabled = !_session.IsAnyStudioJobRunning,
            Content = new TextBlock
            {
                Text = $"v{revIndex + 1} · {summary}",
                FontSize = 11,
                FontWeight = isCurrent ? FontWeights.SemiBold : FontWeights.Normal,
                Foreground = StudioUiPrimitives.ThemeBrush(_shell, isCurrent ? "AccentTextFillColorPrimaryBrush" : "TextFillColorSecondaryBrush"),
                MaxWidth = 260,
                TextTrimming = TextTrimming.CharacterEllipsis
            }
        };
        pillBtn.Click += (_, _) => SelectRevision(capturedIndex);
        Grid.SetColumn(pillBtn, 1);
        row.Children.Add(pillBtn);
        return row;
    }

    internal sealed record ReconciledTraceEntry<TRow>(
        string Id,
        StudioStreamStepState State,
        string Label,
        TRow View);

    internal static void ReconcileTraceRows<TRow>(
        List<ReconciledTraceEntry<TRow>> cache,
        IReadOnlyList<StudioStreamStepItem> steps,
        Action renderEmptyState,
        Action clearEmptyStateIfPresent,
        Func<StudioStreamStepItem, TRow> createRow,
        Action<TRow, string> updateLabel,
        Action<TRow, StudioStreamStepState> updateState,
        Action<int, TRow> removeRowAt)
    {
        if (steps.Count == 0)
        {
            renderEmptyState();
            return;
        }

        if (cache.Count == 0)
        {
            clearEmptyStateIfPresent();
        }

        int sharedPrefix = Math.Min(cache.Count, steps.Count);
        int divergeIdx = sharedPrefix;
        for (int i = 0; i < sharedPrefix; i++)
        {
            if (!string.Equals(cache[i].Id, steps[i].Id, StringComparison.Ordinal))
            {
                divergeIdx = i;
                break;
            }
        }

        int removeFrom = Math.Min(divergeIdx, steps.Count);
        for (int i = cache.Count - 1; i >= removeFrom; i--)
        {
            TRow removed = cache[i].View;
            cache.RemoveAt(i);
            removeRowAt(i, removed);
        }

        for (int i = 0; i < steps.Count; i++)
        {
            StudioStreamStepItem step = steps[i];
            if (i < cache.Count)
            {
                ReconciledTraceEntry<TRow> entry = cache[i];
                bool labelChanged = !string.Equals(entry.Label, step.Label, StringComparison.Ordinal);
                if (labelChanged)
                {
                    updateLabel(entry.View, step.Label);
                }

                // Never recreate ProgressRing when an active Running row keeps Running state across streaming chunks.
                bool stateChanged = entry.State != step.State;
                if (stateChanged)
                {
                    updateState(entry.View, step.State);
                }

                if (labelChanged || stateChanged)
                {
                    cache[i] = entry with { State = step.State, Label = step.Label };
                }
            }
            else
            {
                TRow view = createRow(step);
                cache.Add(new ReconciledTraceEntry<TRow>(step.Id, step.State, step.Label, view));
            }
        }
    }

    private Border BuildInPlaceAgentMcpWaitingCard()
    {
        var column = new StackPanel { Spacing = 10 };

        var titleHeader = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
        titleHeader.Children.Add(new Border
        {
            Width = 30,
            Height = 30,
            CornerRadius = new CornerRadius(15),
            Background = StudioUiPrimitives.ThemeBrush(_shell, "SubtleFillColorSecondaryBrush"),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new FontIcon
            {
                Glyph = "\uE756",
                FontSize = 14,
                Foreground = StudioUiPrimitives.ThemeBrush(_shell, "AccentTextFillColorPrimaryBrush")
            }
        });
        titleHeader.Children.Add(new TextBlock
        {
            Text = _loc.T("CustomWidget.Workshop.AgentMcp.WaitingTitle"),
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
            TextWrapping = TextWrapping.Wrap
        });
        column.Children.Add(titleHeader);

        var steps = new StackPanel { Spacing = 8 };
        steps.Children.Add(StudioUiPrimitives.CreateStepRow(_shell, "1", _loc.T("CustomWidget.Workshop.AgentMcp.Step1")));
        steps.Children.Add(StudioUiPrimitives.CreateStepRow(_shell, "2", _loc.T("CustomWidget.Workshop.AgentMcp.Step2")));
        steps.Children.Add(StudioUiPrimitives.CreateStepRow(_shell, "\u2713", _loc.T("CustomWidget.Workshop.AgentMcp.Step3")));
        column.Children.Add(steps);

        if (_mcpActivityItems.Count > 0)
        {
            var activityStack = new StackPanel
            {
                Spacing = 4,
                Padding = new Thickness(8, 6, 8, 6)
            };
            foreach (string act in _mcpActivityItems)
            {
                var actRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
                actRow.Children.Add(new FontIcon
                {
                    Glyph = "\uE73E",
                    FontSize = 10.5,
                    Foreground = StudioUiPrimitives.ThemeBrush(_shell, "SystemFillColorSuccessBrush"),
                    VerticalAlignment = VerticalAlignment.Center
                });
                actRow.Children.Add(new TextBlock
                {
                    Text = act,
                    FontSize = 11.5,
                    Foreground = StudioUiPrimitives.ThemeBrush(_shell, "TextFillColorSecondaryBrush"),
                    TextWrapping = TextWrapping.Wrap,
                    VerticalAlignment = VerticalAlignment.Center
                });
                activityStack.Children.Add(actRow);
            }

            column.Children.Add(new Border
            {
                CornerRadius = new CornerRadius(6),
                Background = StudioUiPrimitives.ThemeBrush(_shell, "SubtleFillColorSecondaryBrush"),
                Child = activityStack
            });
        }

        var waitingRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8
        };
        waitingRow.Children.Add(new ProgressRing { IsActive = true, Width = 14, Height = 14 });
        ConnectedMcpClientInfo? connectedClient = DeskBoxAgentBridgeServer.LastMcpClient;
        string agentWaitStatus = connectedClient is not null
            ? $"{_loc.Format("CustomWidget.Workshop.Composer.McpLastClientFormat", connectedClient.ClientName)} · {_loc.T("CustomWidget.Workshop.AgentMcp.WaitingStatus")}"
            : _loc.T("CustomWidget.Workshop.AgentMcp.WaitingStatus");
        waitingRow.Children.Add(new TextBlock
        {
            Text = agentWaitStatus,
            Style = StudioUiPrimitives.TextStyle("CaptionTextBlockStyle"),
            Foreground = StudioUiPrimitives.ThemeBrush(_shell, "TextFillColorSecondaryBrush"),
            VerticalAlignment = VerticalAlignment.Center,
            TextWrapping = TextWrapping.Wrap
        });
        column.Children.Add(waitingRow);

        var actions = new CustomWidgetWrapPanel { HorizontalSpacing = 6, VerticalSpacing = 6 };
        string recopyLabel = _loc.T("CustomWidget.Workshop.AgentMcp.RecopyPrompt");
        var recopyBtn = new Button
        {
            Height = 30,
            Padding = new Thickness(12, 0, 12, 0),
            CornerRadius = new CornerRadius(6),
            Style = StudioUiPrimitives.AccentButtonStyle(),
            Content = StudioUiPrimitives.CreateSmallIconLabel("\uE8C8", recopyLabel)
        };
        recopyBtn.Click += (_, _) => _ = StudioUiPrimitives.SafeInvokeAsync(_shell, "RecopyAgentPrompt", async () =>
        {
            if (!string.IsNullOrEmpty(_shell.CommitAndWorkspace.LastSelfCopiedText))
            {
                _shell.SetClipboardText(_shell.CommitAndWorkspace.LastSelfCopiedText);
                recopyBtn.Content = "✓ " + _loc.T("CustomWidget.Native.Dialog.CopiedButton");
                await Task.Delay(1500);
                recopyBtn.Content = StudioUiPrimitives.CreateSmallIconLabel("\uE8C8", recopyLabel);
            }
        });
        actions.Children.Add(recopyBtn);

        var connectBtn = new Button
        {
            Height = 30,
            Padding = new Thickness(10, 0, 10, 0),
            CornerRadius = new CornerRadius(6),
            Content = StudioUiPrimitives.CreateSmallIconLabel("\uE943", _loc.T("CustomWidget.Workshop.Composer.QuickSetupMcp"))
        };
        connectBtn.Click += (_, _) => _ = StudioUiPrimitives.SafeInvokeAsync(
            _shell,
            "AgentWaitingQuickConnect",
            () => _shell.ChannelOnboarding.ShowAgentMcpQuickConnectDialogAsync(RefreshCoCreationStream));
        actions.Children.Add(connectBtn);

        var guideBtn = new Button
        {
            Height = 30,
            Padding = new Thickness(10, 0, 10, 0),
            CornerRadius = new CornerRadius(6),
            Content = StudioUiPrimitives.CreateSmallIconLabel("\uE897", _loc.T("CustomWidget.Workshop.GuideButton"))
        };
        guideBtn.Click += (_, _) => _shell.ChannelOnboarding.StartChannelStepTour(_session.ResolveEffectiveStudioChannel(out _));
        actions.Children.Add(guideBtn);

        var cancelBtn = new Button
        {
            Height = 30,
            Padding = new Thickness(10, 0, 10, 0),
            CornerRadius = new CornerRadius(6),
            Content = _loc.T("Common.Cancel")
        };
        cancelBtn.Click += (_, _) => _shell.CancelWaiting();
        actions.Children.Add(cancelBtn);
        column.Children.Add(actions);

        return new Border
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            CornerRadius = new CornerRadius(8, 8, 8, 2),
            Padding = new Thickness(14, 11, 14, 12),
            BorderThickness = new Thickness(1),
            BorderBrush = StudioUiPrimitives.ThemeBrush(_shell, "CardStrokeColorDefaultBrush"),
            Background = StudioUiPrimitives.ThemeBrush(_shell, "LayerFillColorAltBrush"),
            Child = column
        };
    }

    private async Task ShowEarlierMessagesAsync(string pageId)
    {
        if (_shell.IsDialogOpen || _shell.ShellRootGrid.XamlRoot is null) return;
        _shell.IsDialogOpen = true;
        try
        {
            var rows = new StackPanel { Spacing = 12 };
            var scroll = new ScrollViewer { Content = rows, MaxHeight = 440 };
            var dialog = new ContentDialog
            {
                XamlRoot = _shell.ShellRootGrid.XamlRoot,
                RequestedTheme = StudioUiPrimitives.GetStudioExplicitTheme(_shell),
                Title = _loc.T("CustomWidget.Workshop.Memory.Earlier"),
                Content = scroll, CloseButtonText = _loc.T("Common.Close"),
                PrimaryButtonText = _loc.T("CustomWidget.Workshop.Memory.Earlier")
            };
            var visited = new HashSet<string>(StringComparer.Ordinal);
            string? widgetId = _session.TargetWidgetId;
            var store = _shell.SessionStore;
            async Task ReadPageAsync(string id)
            {
                dialog.IsPrimaryButtonEnabled = false;
                visited.Add(id);
                var page = await Task.Run(() => store.ReadHistoryPage(widgetId, id));
                rows.Children.Clear();
                foreach (var message in page)
                {
                    string speaker = message.Role == "user" ? _loc.T("CustomWidget.Workshop.Memory.You") : "AI";
                    string? revisionId = message.DecisionRevisionId ?? message.LinkedRevisionId ?? message.BaseRevisionId;
                    int version = _session.Revisions.FindIndex(r => r.RevisionId == revisionId);
                    string versionLabel = version < 0 ? "" : $" · v{version + 1}";
                    var parts = new List<string> { $"{speaker}{versionLabel}  {message.Text}" };
                    parts.AddRange(message.ClarifyQuestions.SelectMany(q => q.Options.Select(o => $"{q.Header} · {o.Label}  {o.Value}")));
                    parts.AddRange(message.PlanChecklist);
                    parts.AddRange(message.DecisionChanges);
                    if (!string.IsNullOrWhiteSpace(message.SubmittedSummary)) parts.Add(message.SubmittedSummary);
                    rows.Children.Add(new TextBlock
                    {
                        Text = string.Join("\n", parts), TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true
                    });
                    if (message.ReferenceImages.Count > 0)
                        rows.Children.Add(StudioReferenceImageStripBuilder.CreateChatBubbleThumbnailsRow(_shell, message.ReferenceImages));
                }
                pageId = page.FirstOrDefault()?.EarlierPageId ?? string.Empty;
                dialog.IsPrimaryButtonEnabled = pageId.Length > 0 && !visited.Contains(pageId);
                scroll.ChangeView(null, 0, null, true);
            }
            await ReadPageAsync(pageId);
            if (_shell.IsClosed) return;
            dialog.PrimaryButtonClick += async (_, e) =>
            {
                e.Cancel = true;
                var deferral = e.GetDeferral();
                try { await StudioUiPrimitives.SafeInvokeAsync(_shell, "ReadEarlierMessages", () => ReadPageAsync(pageId)); }
                finally { deferral.Complete(); }
            };
            await dialog.ShowAsync();
        }
        finally { _shell.IsDialogOpen = false; }
    }

    internal Flyout BuildDesignBriefFlyout()
    {
        var flyout = new Flyout { Placement = FlyoutPlacementMode.BottomEdgeAlignedRight };
        var stack = new StackPanel { Spacing = 10, Width = 356 };

        stack.Children.Add(new TextBlock
        {
            Text = _loc.T("CustomWidget.Workshop.CoCreate.BriefDialogTitle"),
            FontSize = 14,
            FontWeight = FontWeights.SemiBold
        });
        stack.Children.Add(new TextBlock
        {
            Text = _loc.T("CustomWidget.Workshop.CoCreate.BriefDialogDesc"),
            Style = StudioUiPrimitives.TextStyle("CaptionTextBlockStyle"),
            Foreground = StudioUiPrimitives.ThemeBrush(_shell, "TextFillColorSecondaryBrush"),
            TextWrapping = TextWrapping.Wrap
        });

        var editor = new TextBox
        {
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            MinHeight = 156,
            MaxHeight = 280,
            MaxLength = CustomWidgetStudioSessionStore.MaxStoredBriefBytes,
            PlaceholderText = _loc.T("CustomWidget.Workshop.CoCreate.BriefPlaceholder")
        };
        ScrollViewer.SetVerticalScrollBarVisibility(editor, ScrollBarVisibility.Auto);
        stack.Children.Add(editor);

        var choices = new Grid { ColumnSpacing = 6 };
        choices.ColumnDefinitions.Add(new ColumnDefinition());
        choices.ColumnDefinitions.Add(new ColumnDefinition());
        choices.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        choices.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var scopes = new[] { "layout", "style", "behavior", "" };
        var boxes = new List<CheckBox>();
        foreach (string label in new[] { "Layout", "Style", "Behavior", "Selection" })
        {
            int index = boxes.Count;
            var box = new CheckBox
            {
                Content = new TextBlock { Text = _loc.T("CustomWidget.Workshop.Lock." + label), TextWrapping = TextWrapping.Wrap },
                MinWidth = 0, HorizontalAlignment = HorizontalAlignment.Stretch
            };
            Grid.SetRow(box,index / 2);
            Grid.SetColumn(box,index % 2);
            boxes.Add(box);
            choices.Children.Add(box);
            box.Click += (_, _) =>
            {
                if (scopes[index].Length == 0) return;
                editor.Text = WidgetEditConstraints.Toggle(editor.Text, scopes[index], box.IsChecked == true,
                    !_loc.CurrentCultureName.StartsWith("zh",StringComparison.OrdinalIgnoreCase));
                RefreshLocks();
            };
        }
        stack.Children.Add(choices);

        void RefreshLocks()
        {
            var active = WidgetEditConstraints.Read(editor.Text);
            bool full = CustomWidgetStudioSessionStore.ParseBriefMarkdown(editor.Text).PinnedConstraints.Count >=
                CustomWidgetStudioSessionStore.MaxBulletsPerBriefSection;
            for (int i=0; i<scopes.Length; i++)
            {
                bool locked = active.Contains(scopes[i],StringComparer.Ordinal);
                boxes[i].IsChecked = locked;
                boxes[i].IsEnabled = scopes[i].Length > 0 && (!full || locked);
            }
        }
        editor.TextChanged += (_,_) => RefreshLocks();

        void CommitBriefText()
        {
            string trimmed = editor.Text?.Trim() ?? string.Empty;
            if (string.Equals(trimmed, _session.BriefMarkdown, StringComparison.Ordinal))
            {
                return;
            }

            _session.BriefMarkdown = trimmed;
            _session.StampCurrentBrief();
            if (_session.UncommittedEditCount == 0 && (_session.IsEditMode || !string.IsNullOrWhiteSpace(_session.BriefMarkdown)))
            {
                _session.UncommittedEditCount = 1;
            }
            _session.PersistActiveDraftIfDirty();
            RefreshBriefButtonChrome();
            RefreshSuggestionChips();
        }

        var footer = new Grid { ColumnSpacing = 8 };
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var clearBtn = new Button
        {
            Content = _loc.T("CustomWidget.Workshop.CoCreate.BriefClear")
        };
        clearBtn.Click += (_, _) => editor.Text = string.Empty;
        footer.Children.Add(clearBtn);

        var pin = new Button { Content = _loc.T("CustomWidget.Workshop.Memory.Pin"), HorizontalAlignment = HorizontalAlignment.Center };
        pin.Click += (_, _) =>
        {
            if (_session.ChatMessages.LastOrDefault(m => m.Role == "user" && !m.IsSuperseded && !StudioContextCompactor.IsRepairMessage(m)) is not { } user) return;
            var brief = CustomWidgetStudioSessionStore.ParseBriefMarkdown(editor.Text);
            string text = CustomWidgetWorkshopFlow.SummarizePrompt(user.Text, 120);
            if (brief.PinnedConstraints.Contains(text, StringComparer.OrdinalIgnoreCase)) return;
            if (brief.PinnedConstraints.Count >= CustomWidgetStudioSessionStore.MaxBulletsPerBriefSection) return;
            editor.Text = CustomWidgetStudioSessionStore.FormatBriefMarkdown(
                brief with { PinnedConstraints = [.. brief.PinnedConstraints, text] }, !_loc.CurrentCultureName.StartsWith("zh", StringComparison.OrdinalIgnoreCase));
            int index = _session.ChatMessages.IndexOf(user);
            _session.ChatMessages[index] = user with
            {
                DecisionChanges = [.. user.DecisionChanges, "📌 " + text],
                DecisionRevisionId = _session.Revisions.ElementAtOrDefault(_session.RevisionIndex)?.RevisionId
            };
            CommitBriefText();
        };
        Grid.SetColumn(pin, 1);
        footer.Children.Add(pin);

        var saveBtn = new Button
        {
            Style = StudioUiPrimitives.AccentButtonStyle(),
            MinWidth = 88,
            Content = _loc.T("CustomWidget.Workshop.Footer.Save")
        };
        saveBtn.Click += (_, _) =>
        {
            CommitBriefText();
            flyout.Hide();
        };
        Grid.SetColumn(saveBtn, 2);
        footer.Children.Add(saveBtn);
        stack.Children.Add(footer);

        StudioUiPrimitives.BindFlyoutToStudioTheme(_shell, flyout, stack);
        flyout.Opening += (_, _) =>
        {
            scopes[3] = "";
            if (_session.SelectedTargetNode is { } picked && _session.CurrentManifestJson is { Length:>0 } raw &&
                CustomWidgetManifestParser.Parse(raw).Manifest is { } manifest &&
                StudioManifestInspector.FindManifestNodeByPath(manifest,picked.NodePath)?.Id is { Length:>0 } id)
            {
                if (manifest.ComponentOrigins?.TryGetValue(id,out var origin) == true) id = origin.InstanceId;
                if (JsonNode.Parse(raw)?["elements"]?[id] is JsonObject) scopes[3] = "#" + id;
            }
            ToolTipService.SetToolTip(boxes[3],scopes[3]);
            editor.Text = _session.BriefMarkdown;
            RefreshLocks();
            pin.IsEnabled = _session.ChatMessages.Any(m => m.Role == "user" && !m.IsSuperseded && !StudioContextCompactor.IsRepairMessage(m)) &&
                            CustomWidgetStudioSessionStore.ParseBriefMarkdown(editor.Text).PinnedConstraints.Count < CustomWidgetStudioSessionStore.MaxBulletsPerBriefSection;
        };
        flyout.Closed += (_, _) => CommitBriefText();

        flyout.Content = stack;
        return flyout;
    }

    internal async Task ConfirmAndClearCoCreationHistoryAsync()
    {
        if (_shell.IsDialogOpen || _shell.IsClosed || _shell.ShellRootGrid.XamlRoot is null)
        {
            return;
        }

        _shell.IsDialogOpen = true;
        ContentDialogResult res;
        try
        {
            var dialog = new ContentDialog
            {
                XamlRoot = _shell.ShellRootGrid.XamlRoot,
                RequestedTheme = StudioUiPrimitives.GetStudioExplicitTheme(_shell),
                Title = _loc.T("CustomWidget.Workshop.CoCreate.ClearHistoryConfirmTitle"),
                Content = new TextBlock
                {
                    Text = _loc.T("CustomWidget.Workshop.CoCreate.ClearHistoryConfirmBody"),
                    TextWrapping = TextWrapping.Wrap
                },
                PrimaryButtonText = _loc.T("CustomWidget.Workshop.CoCreate.ClearHistory"),
                CloseButtonText = _loc.T("Common.Cancel"),
                DefaultButton = ContentDialogButton.Close
            };
            if (Application.Current.Resources.TryGetValue("DefaultContentDialogStyle", out object? style) &&
                style is Style dialogStyle)
            {
                dialog.Style = dialogStyle;
            }

            res = await dialog.ShowAsync();
        }
        finally
        {
            _shell.IsDialogOpen = false;
        }

        if (res != ContentDialogResult.Primary)
        {
            return;
        }

        if (_session.IsEditMode && !string.IsNullOrWhiteSpace(_session.TargetWidgetId))
        {
            _sessionStore.ClearWidgetCoCreationHistory(_session.TargetWidgetId!);
        }
        else
        {
            _session.DiscardActiveDraftCleanly();
        }

        string? curManifest = _session.CurrentManifestJson;
        string? curLogicJs = _session.CurrentLogicJs;
        CustomWidgetLocaleCatalog? curLocales = _session.CurrentLocales;
        _session.BriefMarkdown = string.Empty;
        _session.ChatMessages.Clear();
        _session.Revisions.Clear();
        _session.RevisionIndex = -1;
        if (!string.IsNullOrWhiteSpace(curManifest))
        {
            _session.AddRevision(
                curManifest!,
                _loc.T("CustomWidget.Workshop.History.Current"),
                isAiChange: false,
                source: "manual",
                isCommitted: _session.IsEditMode,
                markDirty: !_session.IsEditMode,
                logicJs: curLogicJs,
                hasExplicitLogicJs: true,
                locales: curLocales,
                hasExplicitLocales: true);
        }

        _shell.StageViewport.ShowPreviewPage(justLoaded: false);
        _shell.ShowPageMessage(
            InfoBarSeverity.Success,
            string.Empty,
            _loc.T("CustomWidget.Workshop.CoCreate.HistoryCleared"),
            null);
    }

    internal void StepRevision(int delta) => SelectRevision(_session.RevisionIndex + delta);

    internal void SelectRevision(int target)
    {
        if (_session.IsAnyStudioJobRunning || target < 0 || target >= _session.Revisions.Count || _shell.StageViewport.PreviewVm is null)
        {
            return;
        }

        _session.SelectRevisionIndex(target);
        _session.InvalidateI18nSyncPlanCache();
        _shell.StageViewport.ApplyLivePreviewUpdateInPlace();
    }

    internal void RefreshRevisionChrome()
    {
        if (_undoButton is not null)
        {
            _undoButton.IsEnabled = !_session.IsAnyStudioJobRunning && _session.RevisionIndex > 0;
        }

        if (_redoButton is not null)
        {
            _redoButton.IsEnabled = !_session.IsAnyStudioJobRunning && _session.RevisionIndex < _session.Revisions.Count - 1;
        }

        if (_revisionsMenuButton is not null)
        {
            string revMenuText = _loc.Format("CustomWidget.Workshop.CoCreate.RevisionsMenu", Math.Max(1, _session.RevisionIndex + 1));
            _revisionsMenuButton.Content = StudioUiPrimitives.CreateSmallIconLabel("\uE81C", revMenuText);
            AutomationProperties.SetName(_revisionsMenuButton, revMenuText);
        }

        RefreshBriefButtonChrome();
        RefreshCoCreationStream();
    }

    private string ResolveDirectStageTitle(AiGenerationStage stage, string providerName) => stage switch
    {
        AiGenerationStage.Connecting => _loc.Format("CustomWidget.Workshop.Stream.StageConnecting", providerName),
        AiGenerationStage.Thinking => _loc.T("CustomWidget.Workshop.Stream.StageThinking"),
        AiGenerationStage.ReadingWorkspace => _loc.T("CustomWidget.Workshop.Stream.StepReadWorkspace"),
        AiGenerationStage.InspectingCapabilities => _loc.T("CustomWidget.AiApi.Stage.InspectingCapabilities"),
        AiGenerationStage.ProbingApi => _loc.T("CustomWidget.AiApi.Stage.ProbingApi"),
        AiGenerationStage.GeneratingJson or AiGenerationStage.PatchingWorkspace => _loc.T("CustomWidget.Workshop.Stream.StageGenerating"),
        AiGenerationStage.Validating => _loc.T("CustomWidget.Workshop.Stream.StageValidating"),
        AiGenerationStage.AutoRepairing => _loc.T("CustomWidget.Workshop.Stream.StageRepairing"),
        _ => _loc.T("CustomWidget.Workshop.Direct.Title")
    };

    private static string FormatDirectStageWithDetectedName(string stageTitle, string? detectedWidgetName) =>
        string.IsNullOrWhiteSpace(detectedWidgetName)
            ? stageTitle
            : $"{stageTitle} · {detectedWidgetName.Trim()}";

    private void QueueStickyScrollToBottomChat()
    {
        if (_pendingChatStickyScrollQueued || !_chatStickToBottom)
        {
            return;
        }

        _pendingChatStickyScrollQueued = true;
        _shell.DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            _pendingChatStickyScrollQueued = false;
            if (_shell.IsClosed || !_chatStickToBottom || _chatStreamScroller is not { } scroller)
            {
                return;
            }

            ScrollToBottomExact(scroller, ref _programmaticChatScrollDepth);
        });
    }

    private void ScrollToBottomExact(ScrollViewer scroller, ref int programmaticDepth)
    {
        programmaticDepth++;
        try
        {
            scroller.ChangeView(null, double.MaxValue, null, disableAnimation: true);
            if (ReferenceEquals(scroller, _chatStreamScroller))
            {
                _lastChatScrollOffset = scroller.ScrollableHeight;
                _lastChatScrollableHeight = scroller.ScrollableHeight;
            }
        }
        finally
        {
            programmaticDepth--;
        }
    }

    internal void AttachScrollerWheelHandoff(ScrollViewer innerScroller, Action<bool>? setStickToBottom = null)
    {
        innerScroller.PointerWheelChanged += (_, e) =>
        {
            var props = e.GetCurrentPoint(innerScroller).Properties;
            if (props.IsHorizontalMouseWheel)
            {
                return;
            }

            int delta = props.MouseWheelDelta;
            if (delta == 0)
            {
                return;
            }

            if (delta > 0 && innerScroller.ScrollableHeight > 1.0)
            {
                setStickToBottom?.Invoke(false);
            }

            bool canScrollInnerUp = delta > 0 && innerScroller.VerticalOffset > 0.5;
            bool canScrollInnerDown = delta < 0 && (innerScroller.ScrollableHeight - innerScroller.VerticalOffset) > 0.5;
            if (innerScroller.ScrollableHeight > 1.0 && (canScrollInnerUp || canScrollInnerDown))
            {
                return;
            }

            if (_chatStreamScroller is { ScrollableHeight: > 0.5 } outer)
            {
                if (delta > 0)
                {
                    _chatStickToBottom = false;
                }

                double step = -(delta / 120.0) * 72.0;
                double nextOffset = Math.Clamp(outer.VerticalOffset + step, 0.0, outer.ScrollableHeight);
                _programmaticChatScrollDepth++;
                try
                {
                    outer.ChangeView(null, nextOffset, null, disableAnimation: true);
                }
                finally
                {
                    _programmaticChatScrollDepth--;
                }

                _chatStickToBottom = (outer.ScrollableHeight - nextOffset) <= 24.0;
                e.Handled = true;
            }
        };
    }

    internal void UpdateDirectStreamProgress(AiGenerationStreamProgress progress)
    {
        _session.InFlightStage = progress.Stage;
        _directActiveModelName = progress.Model;
        _directLastCharTotal = progress.ReasoningChars + progress.ContentChars;
        int thinkTokens = progress.ThinkingTokens > 0
            ? progress.ThinkingTokens
            : (progress.ReasoningChars > 0 ? Math.Max(1, StreamingTurnAccumulator.EstimateTokenCount(progress.ThinkingText)) : 0);
        int contentTokens = progress.ContentTokens > 0
            ? progress.ContentTokens
            : (progress.ContentChars > 0 ? Math.Max(1, StreamingTurnAccumulator.EstimateTokenCount(progress.ContentText)) : 0);
        int totalOutTokens = progress.TotalOutputTokens > 0
            ? progress.TotalOutputTokens
            : thinkTokens + contentTokens;
        _directLastTokenTotal = totalOutTokens;

        if (DiscussionTitle is null && !string.IsNullOrWhiteSpace(progress.DetectedWidgetName))
        {
            _session.InFlightDetectedWidgetName = progress.DetectedWidgetName;
            if (_shell.PreviewTheme.BlueprintTitleText is not null)
            {
                _shell.PreviewTheme.BlueprintTitleText.Text = progress.DetectedWidgetName;
            }
            if (_shell.StageViewport.NameText is not null && string.IsNullOrWhiteSpace(_session.CurrentManifestJson))
            {
                _shell.StageViewport.NameText.Text = progress.DetectedWidgetName;
            }
        }

        string stageTitle = DiscussionTitle ?? ResolveDirectStageTitle(progress.Stage, progress.ProviderName);
        if (_shell.StageViewport.StageGeneratingStatusText is not null)
        {
            _shell.StageViewport.StageGeneratingStatusText.Text = stageTitle;
        }

        if (progress.Steps is { Count: > 0 } steps)
        {
            _inFlightTraceSteps = steps;
        }

        if (_discussionPreview is { } preview && !string.IsNullOrWhiteSpace(progress.ReplyPreview))
        {
            preview.Text = progress.ReplyPreview;
            preview.Visibility = Visibility.Visible;
        }
        _liveProcessTrace?.UpdateProgress(
            progress,
            stageTitle,
            _session.InFlightDetectedWidgetName,
            _inFlightTraceSteps,
            _directLastTokenTotal);
    }

    internal void ClearMcpActivities() => _mcpActivityItems.Clear();

    internal void RecordMcpActivity(string op, string detail)
    {
        string label = op switch
        {
            "mcp_hello" => string.IsNullOrWhiteSpace(detail)
                ? "MCP client connected"
                : _loc.Format("CustomWidget.Workshop.Composer.McpLastClientFormat", detail),
            "studio_context" => "deskbox_get_studio_context",
            "list" or "get" => "deskbox_list_widgets",
            "upsert" => string.Equals(detail, "commit=true", StringComparison.Ordinal)
                ? "deskbox_upsert_widget (commit)"
                : "deskbox_upsert_widget (stage)",
            "stage_commit" => "deskbox_upsert_widget (commit)",
            "capture_preview" => "deskbox_capture_widget_preview",
            "push" or "push_data" => "deskbox_push_widget_data",
            _ => op
        };

        if (_mcpActivityItems.Count > 0 && string.Equals(_mcpActivityItems[^1], label, StringComparison.Ordinal))
        {
            return;
        }

        if (_mcpActivityItems.Count >= 8)
        {
            _mcpActivityItems.RemoveAt(0);
        }
        _mcpActivityItems.Add(label);

        if (_session.IsInPlaceGenerating && _session.WaitingKind == WaitingKind.AgentMcp)
        {
            RefreshCoCreationStream();
        }
    }

    private static FrameworkElement CreateAssistantMessageBody(string? rawText)
    {
        string text = rawText ?? string.Empty;
        // A single unformatted sentence doesn't need a document tree.
        if (text.Length <= 160 && text.AsSpan().IndexOfAny("\n\r\t#*_`~[]<>|-=+@:\\") < 0 &&
            !text.StartsWith("    ", StringComparison.Ordinal) &&
            (text.Length == 0 || !char.IsDigit(text.TrimStart().FirstOrDefault())) &&
            !text.Contains("www.", StringComparison.OrdinalIgnoreCase))
        {
            return new TextBlock { Text = text, FontSize = 13, LineHeight = 19,
                TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true };
        }

        return new MarkdownDocumentView(new MarkdownDocumentService(), enableWidgetShadow: false)
        {
            FontSize = 13,
            UseInternalScrollViewer = false,
            Markdown = text
        };
    }

    internal string? TryResolveNodePathFromDiffPill(string pill)
    {
        string? manifestJson = _session.CurrentManifestJson;
        if (string.IsNullOrWhiteSpace(pill) || string.IsNullOrWhiteSpace(manifestJson))
        {
            return null;
        }

        CustomWidgetManifest? manifest = CustomWidgetManifestParser.Parse(manifestJson).Manifest;
        if (manifest is null)
        {
            return null;
        }

        string? targetId = null;
        int hashIdx = pill.IndexOf('#');
        if (hashIdx >= 0 && hashIdx + 1 < pill.Length)
        {
            int end = hashIdx + 1;
            while (end < pill.Length && (char.IsLetterOrDigit(pill[end]) || pill[end] is '_' or '-'))
            {
                end++;
            }
            if (end > hashIdx + 1)
            {
                targetId = pill[(hashIdx + 1)..end];
            }
        }

        if (!string.IsNullOrWhiteSpace(targetId))
        {
            return StudioManifestInspector.FindMatchingNodePath(
                manifest,
                node => string.Equals(node.Id, targetId, StringComparison.OrdinalIgnoreCase));
        }

        string rootPath = manifest.View.NodePath;
        return StudioManifestInspector.FindMatchingNodePath(
            manifest,
            node => !string.IsNullOrWhiteSpace(node.Type) &&
                    !string.Equals(node.NodePath, rootPath, StringComparison.Ordinal) &&
                    pill.Contains(node.Type, StringComparison.OrdinalIgnoreCase));
    }

    internal string FormatDirectStatsText(
        string model,
        TimeSpan elapsed,
        int liveOutputTokens,
        long promptTokens = 0,
        long cachedPromptTokens = 0,
        long completionTokens = 0)
    {
        string timeText = $"{(int)elapsed.TotalMinutes:D2}:{elapsed.Seconds:D2}";
        string shortModel = model.Contains('/') ? model[(model.LastIndexOf('/') + 1)..] : model;
        if (shortModel.Length > 20)
        {
            shortModel = shortModel[..20] + "…";
        }

        if (promptTokens + completionTokens > 0)
        {
            int cachePct = promptTokens > 0 && cachedPromptTokens > 0
                ? (int)Math.Clamp(Math.Round(cachedPromptTokens * 100.0 / promptTokens), 0, 100)
                : 0;
            string promptStr = StreamingTurnAccumulator.FormatCompactTokenCount(promptTokens);
            string compStr = StreamingTurnAccumulator.FormatCompactTokenCount(completionTokens);
            string tokenText = cachePct > 0
                ? $"↑{promptStr} ({cachePct}%⚡) · ↓{compStr} tokens"
                : $"↑{promptStr} · ↓{compStr} tokens";
            return string.IsNullOrWhiteSpace(shortModel)
                ? $"{timeText} · {tokenText}"
                : $"{shortModel} · {timeText} · {tokenText}";
        }

        if (liveOutputTokens > 0)
        {
            return _loc.Format(
                "CustomWidget.Workshop.Stream.StatsWithChars",
                shortModel,
                timeText,
                StreamingTurnAccumulator.FormatCompactTokensWithUnit(liveOutputTokens));
        }

        return string.IsNullOrWhiteSpace(shortModel)
            ? timeText
            : $"{shortModel} · {timeText}";
    }

    internal void ClearPreviewElementRefs()
    {
        _chatStreamScroller = null;
        _chatStreamPanel = null;
        _stageHealthDiagnosticBar = null;
        _suggestionChipsPanel = null;
        _targetNodePillBorder = null;
        _targetNodePillText = null;
        _refineTextBox = null;
        _refineSubmitButton = null;
        _applyInPlaceButton = null;
        _commitButton = null;
        _briefHeaderButton = null;
        _undoButton = null;
        _redoButton = null;
        _revisionsMenuButton = null;
        _retainedStreamHostPanel = null;
        _retainedStreamItems.Clear();
        ClearDirectStreamingRefs();
    }

    internal void ResetRenderState()
    {
        _lastRenderedChatMessageCount = 0;
        _chatStickToBottom = true;
        _lastChatScrollOffset = 0;
        _lastChatScrollableHeight = 0;
        _pendingChatStickyScrollQueued = false;
        _inFlightTraceSteps = [];
        _mcpActivityItems.Clear();
        _retainedStreamItems.Clear();
        ClearDirectStreamingRefs();
    }

    public void Dispose()
    {
        _healthRepair?.Dispose();
        ClearPreviewElementRefs();
        ResetRenderState();
    }
}
