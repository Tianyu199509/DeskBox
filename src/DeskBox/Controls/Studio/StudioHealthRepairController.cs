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
/// Studio health card + "repair all" loop (P0-4) and the commit gate for blocking issues.
/// Replaces the old "show topIssue, fix one at a time" card: the card shows "N issues" with an expandable,
/// grouped list, and "Repair all" runs build-prompt → generate → re-evaluate in one cancelable task while the
/// issue count strictly decreases (max <see cref="StudioHealthRepairPlanner.MaxRepairRounds"/> rounds). A round
/// that increases the issue count is rolled back to the previous revision automatically.
/// </summary>
internal sealed class StudioHealthRepairController : IDisposable
{
    private readonly CustomWidgetStudioWindow _shell;
    private LocalizationService _loc => _shell.Localization;
    private StudioSessionController _session => _shell.Session;

    private CancellationTokenSource? _loopCts;
    private (int Round, int Remaining)? _progress;
    private bool _isExpanded;
    private string? _renderedSignature;

    internal StudioHealthRepairController(CustomWidgetStudioWindow shell)
    {
        _shell = shell;
    }

    internal bool IsRepairAllRunning => _loopCts is not null;
    internal int ActiveRepairRound => _progress?.Round ?? 0;

    /// <summary>Issues on the revision currently on stage (health issues + this revision's validation warnings).</summary>
    internal List<StudioRepairIssueItem> CollectCurrentIssues()
    {
        bool diagnosticsBelongToCurrentRevision =
            !string.IsNullOrWhiteSpace(_session.CurrentManifestJson) &&
            string.Equals(_session.LastBrokenJson, _session.CurrentManifestJson, StringComparison.Ordinal);
        return StudioHealthRepairPlanner.CollectIssues(
            _session.LatestHealthReport,
            _session.LastDiagnostics,
            diagnosticsBelongToCurrentRevision);
    }

    /// <summary>Renders the health card into <paramref name="host"/>. Skips the rebuild when nothing changed (no flicker).</summary>
    internal void Render(Border host, bool suppress, bool isUserFork)
    {
        if (IsRepairAllRunning && _progress is { } progress)
        {
            RenderIfChanged(host, $"run|{progress.Round}|{progress.Remaining}", () => BuildProgressContent(progress.Round, progress.Remaining));
            host.IsHitTestVisible = true;
            host.Opacity = 1.0;
            return;
        }

        if (suppress)
        {
            Hide(host);
            return;
        }

        List<StudioRepairIssueItem> issues = CollectCurrentIssues();
        if (issues.Count == 0)
        {
            CustomWidgetHealthIssue? i18nIssue = isUserFork
                ? null
                : _session.LatestHealthReport?.Issues.FirstOrDefault(static i =>
                    string.Equals(i.Code, StudioHealthRepairPlanner.I18nIncompleteCode, StringComparison.OrdinalIgnoreCase));
            if (i18nIssue is null)
            {
                Hide(host);
                return;
            }

            RenderIfChanged(host, "i18n|" + i18nIssue.Message, () => BuildI18nContent(i18nIssue));
        }
        else
        {
            string signature = "issues|" + _isExpanded + "|" + string.Join("\u001f", issues.Select(static i => i.Code + ":" + i.Message));
            RenderIfChanged(host, signature, () => BuildIssuesContent(host, issues));
        }

        host.IsHitTestVisible = !_session.IsAnyStudioJobRunning;
        host.Opacity = _session.IsAnyStudioJobRunning ? 0.55 : 1.0;
    }

    private void RenderIfChanged(Border host, string signature, Func<UIElement> build)
    {
        if (host.Child is null || !string.Equals(_renderedSignature, signature, StringComparison.Ordinal))
        {
            host.Child = build();
            _renderedSignature = signature;
        }

        host.Visibility = Visibility.Visible;
    }

    private void Hide(Border host)
    {
        host.Child = null;
        host.Visibility = Visibility.Collapsed;
        _renderedSignature = null;
    }

    private UIElement BuildIssuesContent(Border host, IReadOnlyList<StudioRepairIssueItem> issues)
    {
        bool hasBlocking = StudioHealthRepairPlanner.HasBlockingIssues(issues);
        var root = new StackPanel { Spacing = 6 };

        var header = new Grid { ColumnSpacing = 8 };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        header.Children.Add(new FontIcon
        {
            Glyph = "\uE7BA",
            FontSize = 13,
            Foreground = StudioUiPrimitives.ThemeBrush(_shell, hasBlocking || issues.Any(static i => !i.IsWarning)
                ? "SystemFillColorCriticalBrush"
                : "SystemFillColorCautionBrush"),
            VerticalAlignment = VerticalAlignment.Center
        });

        string summary = issues.Count == 1
            ? issues[0].Message
            : _loc.Format("CustomWidget.Workshop.RepairAll.IssueCount", issues.Count);
        if (hasBlocking && issues.Count > 1)
        {
            summary += " · " + _loc.Format("CustomWidget.Workshop.RepairAll.BlockingCount", issues.Count(static i => i.IsBlocking));
        }

        var summaryText = new TextBlock
        {
            Text = summary,
            FontSize = 12,
            LineHeight = 16,
            Foreground = StudioUiPrimitives.ThemeBrush(_shell, "TextFillColorPrimaryBrush"),
            TextWrapping = TextWrapping.Wrap,
            MaxLines = 2,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center
        };
        ToolTipService.SetToolTip(summaryText, summary);
        Grid.SetColumn(summaryText, 1);
        header.Children.Add(summaryText);

        if (issues.Count > 1)
        {
            string toggleLabel = _loc.T(_isExpanded
                ? "CustomWidget.Workshop.RepairAll.HideDetails"
                : "CustomWidget.Workshop.RepairAll.ShowDetails");
            var toggleBtn = new Button
            {
                Height = 26,
                Padding = new Thickness(8, 0, 8, 0),
                CornerRadius = new CornerRadius(6),
                FontSize = 11.5,
                Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
                BorderThickness = new Thickness(0),
                VerticalAlignment = VerticalAlignment.Center,
                Content = StudioUiPrimitives.CreateSmallIconLabel(_isExpanded ? "\uE70E" : "\uE70D", toggleLabel)
            };
            AutomationProperties.SetName(toggleBtn, toggleLabel);
            toggleBtn.Click += (_, _) =>
            {
                _isExpanded = !_isExpanded;
                _renderedSignature = null;
                _shell.ChatPanel.RefreshSuggestionChips();
            };
            Grid.SetColumn(toggleBtn, 2);
            header.Children.Add(toggleBtn);
        }

        string fixLabel = issues.Count == 1
            ? _loc.T("CustomWidget.Workshop.Health.AutoFixBtn")
            : _loc.T("CustomWidget.Workshop.RepairAll.Button");
        var fixBtn = new Button
        {
            Content = fixLabel,
            Height = 26,
            Padding = new Thickness(10, 0, 10, 0),
            CornerRadius = new CornerRadius(6),
            FontSize = 11.5,
            VerticalAlignment = VerticalAlignment.Center,
            Style = hasBlocking ? StudioUiPrimitives.AccentButtonStyle() : null
        };
        AutomationProperties.SetName(fixBtn, fixLabel);
        fixBtn.Click += (_, _) => _ = StudioUiPrimitives.SafeInvokeAsync(_shell, "HealthRepairAll", RunRepairAllAsync);
        Grid.SetColumn(fixBtn, 3);
        header.Children.Add(fixBtn);
        root.Children.Add(header);

        if (_isExpanded && issues.Count > 1)
        {
            root.Children.Add(BuildGroupedIssueList(issues));
        }

        return root;
    }

    private UIElement BuildGroupedIssueList(IReadOnlyList<StudioRepairIssueItem> issues)
    {
        const int maxItemsPerGroup = 6;
        var list = new StackPanel { Spacing = 6, Padding = new Thickness(21, 0, 4, 2) };
        foreach (StudioRepairIssueGroup group in StudioHealthRepairPlanner.GroupIssues(issues))
        {
            var groupStack = new StackPanel { Spacing = 2 };
            var titleRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            titleRow.Children.Add(new TextBlock
            {
                Text = $"{group.Code} ×{group.Items.Count}",
                FontSize = 11,
                FontWeight = FontWeights.SemiBold,
                FontFamily = new FontFamily("Consolas, Cascadia Mono, monospace"),
                Foreground = StudioUiPrimitives.ThemeBrush(_shell, group.IsBlocking
                    ? "SystemFillColorCriticalBrush"
                    : "TextFillColorSecondaryBrush")
            });
            groupStack.Children.Add(titleRow);

            IEnumerable<string> lines = group.Items
                .Select(static i => string.IsNullOrWhiteSpace(i.ElementId) ? i.Message : $"#{i.ElementId} — {i.Message}")
                .Distinct(StringComparer.Ordinal)
                .ToList();
            int shown = 0;
            foreach (string line in lines.Take(maxItemsPerGroup))
            {
                groupStack.Children.Add(new TextBlock
                {
                    Text = "• " + line,
                    FontSize = 11.5,
                    TextWrapping = TextWrapping.Wrap,
                    MaxLines = 2,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    Foreground = StudioUiPrimitives.ThemeBrush(_shell, "TextFillColorSecondaryBrush")
                });
                shown++;
            }

            int remaining = lines.Count() - shown;
            if (remaining > 0)
            {
                groupStack.Children.Add(new TextBlock
                {
                    Text = _loc.Format("CustomWidget.Workshop.RepairAll.MoreItems", remaining),
                    FontSize = 11,
                    Foreground = StudioUiPrimitives.ThemeBrush(_shell, "TextFillColorTertiaryBrush")
                });
            }

            list.Children.Add(groupStack);
        }

        return new ScrollViewer
        {
            MaxHeight = 190,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = list
        };
    }

    private UIElement BuildProgressContent(int round, int remaining)
    {
        var grid = new Grid { ColumnSpacing = 8 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        grid.Children.Add(new ProgressRing
        {
            IsActive = true,
            Width = 14,
            Height = 14,
            VerticalAlignment = VerticalAlignment.Center
        });

        string text = _loc.Format(
            "CustomWidget.Workshop.RepairAll.Progress",
            round,
            StudioHealthRepairPlanner.MaxRepairRounds,
            remaining);
        var progressText = new TextBlock
        {
            Text = text,
            FontSize = 12,
            Foreground = StudioUiPrimitives.ThemeBrush(_shell, "TextFillColorPrimaryBrush"),
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center
        };
        AutomationProperties.SetLiveSetting(progressText, Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Polite);
        Grid.SetColumn(progressText, 1);
        grid.Children.Add(progressText);

        string cancelLabel = _loc.T("CustomWidget.Workshop.RepairAll.Cancel");
        var cancelBtn = new Button
        {
            Height = 26,
            Padding = new Thickness(10, 0, 10, 0),
            CornerRadius = new CornerRadius(6),
            FontSize = 11.5,
            VerticalAlignment = VerticalAlignment.Center,
            Content = StudioUiPrimitives.CreateSmallIconLabel("\uE71A", cancelLabel)
        };
        AutomationProperties.SetName(cancelBtn, cancelLabel);
        cancelBtn.Click += (_, _) => CancelRepairAll();
        Grid.SetColumn(cancelBtn, 2);
        grid.Children.Add(cancelBtn);
        return grid;
    }

    private UIElement BuildI18nContent(CustomWidgetHealthIssue issue)
    {
        var grid = new Grid { ColumnSpacing = 8 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.Children.Add(new FontIcon
        {
            Glyph = "\uE7BA",
            FontSize = 13,
            Foreground = StudioUiPrimitives.ThemeBrush(_shell, "SystemFillColorCautionBrush"),
            VerticalAlignment = VerticalAlignment.Center
        });
        var msg = new TextBlock
        {
            Text = issue.Message,
            FontSize = 12,
            LineHeight = 16,
            TextWrapping = TextWrapping.Wrap,
            MaxLines = 2,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center
        };
        ToolTipService.SetToolTip(msg, issue.Message);
        Grid.SetColumn(msg, 1);
        grid.Children.Add(msg);

        var fixBtn = new Button
        {
            Content = _loc.T("CustomWidget.Workshop.Health.AutoFixBtn"),
            Height = 26,
            Padding = new Thickness(10, 0, 10, 0),
            CornerRadius = new CornerRadius(6),
            FontSize = 11.5,
            VerticalAlignment = VerticalAlignment.Center
        };
        fixBtn.Click += (_, _) => _ = StudioUiPrimitives.SafeInvokeAsync(_shell, "HealthDiagnosticI18nFix", async () =>
        {
            string[]? existingLocaleCodes = _session.CurrentLocales?.Locales.Keys.ToArray();
            await _shell.LocaleCenter.RunIncrementalI18nBatchAsync(
                existingLocaleCodes is { Length: > 0 } ? existingLocaleCodes : null);
        });
        Grid.SetColumn(fixBtn, 2);
        grid.Children.Add(fixBtn);
        return grid;
    }

    internal void CancelRepairAll()
    {
        if (_loopCts is null)
        {
            return;
        }

        _loopCts.Cancel();
        if (_session.IsInPlaceGenerating)
        {
            _shell.CancelWaiting();
        }
    }

    /// <summary>
    /// Repair loop: build the combined prompt → generate → re-evaluate health; repeat while issues remain and
    /// the count strictly decreases (max 3 rounds). A regressing round is rolled back automatically.
    /// </summary>
    internal async Task RunRepairAllAsync()
    {
        if (_loopCts is not null || _session.IsAnyStudioJobRunning)
        {
            return;
        }

        if (!string.IsNullOrWhiteSpace(_session.CurrentManifestJson))
        {
            _session.LatestHealthReport = _shell.BuildCurrentHealthReport(_session.CurrentManifestJson);
        }

        List<StudioRepairIssueItem> initialIssues = CollectCurrentIssues();
        if (initialIssues.Count == 0)
        {
            return;
        }

        string firstDisplay = initialIssues.Count == 1
            ? _loc.Format("CustomWidget.Workshop.CoCreate.AutoFixDisplayFormat", initialIssues[0].Message)
            : _loc.Format("CustomWidget.Workshop.RepairAll.RoundDisplay", 1, StudioHealthRepairPlanner.MaxRepairRounds, initialIssues.Count);

        // External agents (MCP) run outside this process: the loop cannot observe their result, so hand off once.
        if (_session.ResolveEffectiveStudioChannel(out _) != StudioAiChannelKind.DirectApi)
        {
            string handoffPrompt = _shell.Generation.BuildCombinedHealthAndDiagnosticsRepairPrompt(null, diagnosticsForCurrentRevisionOnly: true);
            await _shell.Generation.BeginGenerationAsync(handoffPrompt, displayPrompt: firstDisplay);
            return;
        }

        var cts = new CancellationTokenSource();
        _loopCts = cts;
        int issueCountBefore = initialIssues.Count;
        int round = 0;
        try
        {
            while (true)
            {
                round++;
                _progress = (round, issueCountBefore);
                _shell.ChatPanel.RefreshSuggestionChips();

                int revisionIndexBefore = _session.RevisionIndex;
                int revisionCountBefore = _session.Revisions.Count;
                string? manifestBefore = _session.CurrentManifestJson;
                string? logicBefore = _session.CurrentLogicJs;
                string? brokenJsonBefore = _session.LastBrokenJson;
                string? brokenLogicBefore = _session.LastBrokenLogicJs;
                IReadOnlyList<CustomWidgetValidationDiagnostic> diagnosticsBefore = _session.LastDiagnostics.ToList();

                string prompt = _shell.Generation.BuildCombinedHealthAndDiagnosticsRepairPrompt(null, diagnosticsForCurrentRevisionOnly: true);
                string display = round == 1
                    ? firstDisplay
                    : _loc.Format("CustomWidget.Workshop.RepairAll.RoundDisplay", round, StudioHealthRepairPlanner.MaxRepairRounds, issueCountBefore);
                await _shell.Generation.BeginGenerationAsync(prompt, displayPrompt: display);

                if (_shell.IsClosed)
                {
                    return;
                }

                if (cts.IsCancellationRequested)
                {
                    ShowResult(InfoBarSeverity.Informational, _loc.T("CustomWidget.Workshop.RepairAll.Stopped"));
                    return;
                }

                bool producedNewRevision =
                    _session.Revisions.Count != revisionCountBefore ||
                    !string.Equals(manifestBefore, _session.CurrentManifestJson, StringComparison.Ordinal) ||
                    !string.Equals(logicBefore, _session.CurrentLogicJs, StringComparison.Ordinal);
                if (!producedNewRevision)
                {
                    // The turn failed, was stopped from the chat stream, or answered without editing; the failure
                    // surface of that turn already explains why, so just stop the loop quietly.
                    return;
                }

                // Let the in-place preview update settle so measured layout feeds the health analyzer.
                await Task.Delay(350);
                if (_shell.IsClosed || cts.IsCancellationRequested)
                {
                    return;
                }

                _session.LatestHealthReport = _shell.BuildCurrentHealthReport(_session.CurrentManifestJson);
                int issueCountAfter = CollectCurrentIssues().Count;
                StudioRepairLoopDecision decision = StudioHealthRepairPlanner.DecideAfterRound(
                    round,
                    StudioHealthRepairPlanner.MaxRepairRounds,
                    issueCountBefore,
                    issueCountAfter);
                _shell.HostBridge.Log(
                    $"[Studio] RepairAll round={round} before={issueCountBefore} after={issueCountAfter} decision={decision}");

                switch (decision)
                {
                    case StudioRepairLoopDecision.Continue:
                        issueCountBefore = issueCountAfter;
                        continue;
                    case StudioRepairLoopDecision.Resolved:
                        ShowResult(InfoBarSeverity.Success, _loc.T("CustomWidget.Workshop.RepairAll.Resolved"));
                        return;
                    case StudioRepairLoopDecision.NoProgress:
                        ShowResult(InfoBarSeverity.Warning, _loc.Format("CustomWidget.Workshop.RepairAll.NoProgress", issueCountAfter));
                        return;
                    case StudioRepairLoopDecision.RoundLimitReached:
                        ShowResult(InfoBarSeverity.Informational, _loc.Format("CustomWidget.Workshop.RepairAll.RoundLimit", round, issueCountAfter));
                        return;
                    case StudioRepairLoopDecision.Regressed:
                        RollBackRegressedRound(
                            round,
                            issueCountBefore,
                            issueCountAfter,
                            revisionIndexBefore,
                            brokenJsonBefore,
                            brokenLogicBefore,
                            diagnosticsBefore);
                        return;
                }
            }
        }
        finally
        {
            if (ReferenceEquals(_loopCts, cts))
            {
                _loopCts = null;
            }

            cts.Dispose();
            _progress = null;
            _renderedSignature = null;
            if (!_shell.IsClosed)
            {
                _shell.ChatPanel.RefreshSuggestionChips();
            }
        }
    }

    private void RollBackRegressedRound(
        int round,
        int countBefore,
        int countAfter,
        int revisionIndexBefore,
        string? brokenJsonBefore,
        string? brokenLogicBefore,
        IReadOnlyList<CustomWidgetValidationDiagnostic> diagnosticsBefore)
    {
        int regressedIndex = _session.RevisionIndex;
        string? regressedBrokenJson = _session.LastBrokenJson;
        string? regressedBrokenLogic = _session.LastBrokenLogicJs;
        IReadOnlyList<CustomWidgetValidationDiagnostic> regressedDiagnostics = _session.LastDiagnostics.ToList();

        _shell.ChatPanel.SelectRevision(revisionIndexBefore);
        bool rolledBack = _session.RevisionIndex == revisionIndexBefore && regressedIndex != revisionIndexBefore;
        if (!rolledBack)
        {
            ShowResult(InfoBarSeverity.Warning, _loc.Format("CustomWidget.Workshop.RepairAll.RegressedManual", round, countBefore, countAfter));
            return;
        }

        _session.LastBrokenJson = brokenJsonBefore;
        _session.LastBrokenLogicJs = brokenLogicBefore;
        _session.LastDiagnostics = diagnosticsBefore;
        _session.LatestHealthReport = _shell.BuildCurrentHealthReport(_session.CurrentManifestJson);
        _shell.ChatPanel.RefreshRevisionChrome();

        string keepLabel = _loc.T("CustomWidget.Workshop.RepairAll.KeepNewVersion");
        var keepBtn = new Button { Content = keepLabel };
        AutomationProperties.SetName(keepBtn, keepLabel);
        keepBtn.Click += (_, _) =>
        {
            _shell.ChatPanel.SelectRevision(regressedIndex);
            _session.LastBrokenJson = regressedBrokenJson;
            _session.LastBrokenLogicJs = regressedBrokenLogic;
            _session.LastDiagnostics = regressedDiagnostics;
            _session.LatestHealthReport = _shell.BuildCurrentHealthReport(_session.CurrentManifestJson);
            _shell.ChatPanel.RefreshRevisionChrome();
            _shell.ChatPanel.RefreshSuggestionChips();
            if (_shell.PageInfoBar is not null)
            {
                _shell.PageInfoBar.IsOpen = false;
            }
        };
        _shell.ShowPageMessage(
            InfoBarSeverity.Warning,
            _loc.T("CustomWidget.Workshop.RepairAll.Button"),
            _loc.Format("CustomWidget.Workshop.RepairAll.Regressed", round, countBefore, countAfter),
            keepBtn);
    }

    private void ShowResult(InfoBarSeverity severity, string message) =>
        _shell.ShowPageMessage(severity, _loc.T("CustomWidget.Workshop.RepairAll.Button"), message, null);

    /// <summary>
    /// Commit gate: when the revision on stage has blocking issues (overlap / collision / fixed-row overflow /
    /// unreachable elements / vertical overflow), ask before placing it on the desktop.
    /// Returns <c>true</c> when the commit should proceed.
    /// </summary>
    internal async Task<bool> ConfirmCommitDespiteBlockingIssuesAsync()
    {
        if (IsRepairAllRunning || _shell.IsDialogOpen || string.IsNullOrWhiteSpace(_session.CurrentManifestJson))
        {
            return !IsRepairAllRunning;
        }

        _session.LatestHealthReport = _shell.BuildCurrentHealthReport(_session.CurrentManifestJson);
        List<StudioRepairIssueItem> blocking = CollectCurrentIssues().Where(static i => i.IsBlocking).ToList();
        if (blocking.Count == 0)
        {
            return true;
        }

        var body = new StackPanel { Spacing = 8, MaxWidth = 460 };
        body.Children.Add(new TextBlock
        {
            Text = _loc.Format("CustomWidget.Workshop.CommitGate.Body", blocking.Count),
            TextWrapping = TextWrapping.Wrap
        });
        var list = new StackPanel { Spacing = 3 };
        foreach (StudioRepairIssueGroup group in StudioHealthRepairPlanner.GroupIssues(blocking).Take(5))
        {
            string line = group.Items.Count > 1
                ? $"• {group.Items[0].Message} (×{group.Items.Count})"
                : $"• {group.Items[0].Message}";
            list.Children.Add(new TextBlock
            {
                Text = line,
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap,
                MaxLines = 3,
                TextTrimming = TextTrimming.CharacterEllipsis,
                Foreground = StudioUiPrimitives.ThemeBrush(_shell, "TextFillColorSecondaryBrush")
            });
        }

        body.Children.Add(new ScrollViewer
        {
            MaxHeight = 200,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Content = list
        });

        ContentDialogResult choice;
        _shell.IsDialogOpen = true;
        try
        {
            var dialog = new ContentDialog
            {
                XamlRoot = _shell.ShellRootGrid.XamlRoot,
                RequestedTheme = StudioUiPrimitives.GetStudioExplicitTheme(_shell),
                Title = _loc.T("CustomWidget.Workshop.CommitGate.Title"),
                Content = body,
                PrimaryButtonText = _loc.T("CustomWidget.Workshop.CommitGate.FixFirst"),
                SecondaryButtonText = _loc.T("CustomWidget.Workshop.CommitGate.PlaceAnyway"),
                CloseButtonText = _loc.T("Common.Cancel"),
                DefaultButton = ContentDialogButton.Primary
            };
            if (Application.Current.Resources.TryGetValue("DefaultContentDialogStyle", out object? style) &&
                style is Style dialogStyle)
            {
                dialog.Style = dialogStyle;
            }

            choice = await dialog.ShowAsync();
        }
        finally
        {
            _shell.IsDialogOpen = false;
        }

        switch (choice)
        {
            case ContentDialogResult.Primary:
                _ = StudioUiPrimitives.SafeInvokeAsync(_shell, "CommitGateRepairAll", RunRepairAllAsync);
                return false;
            case ContentDialogResult.Secondary:
                _shell.HostBridge.Log($"[Studio] CommitGate override blocking={blocking.Count}");
                return true;
            default:
                return false;
        }
    }

    public void Dispose()
    {
        _loopCts?.Cancel();
        _loopCts = null;
    }
}
