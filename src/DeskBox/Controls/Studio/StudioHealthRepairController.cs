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
/// Studio health card + "repair all" loop (P0-4) and the commit gate for blocking issues.
/// Replaces the old "show topIssue, fix one at a time" card: the card shows "N issues" with an expandable,
/// grouped list, and "Repair all" runs build-prompt → generate → re-evaluate in one cancelable task while the
/// host observes progress on a comparable preview (max <see cref="StudioHealthRepairPlanner.MaxRepairRounds"/> rounds).
/// </summary>
internal sealed partial class StudioHealthRepairController : IDisposable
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
    private string? _repairCandidateId;
    private StudioVerification? _lastProof;
    private string? _verifiedRevisionId;
    internal void TrackRepairCandidate(string revisionId, StudioVerification? proof)
    {
        _repairCandidateId = _verifiedRevisionId = revisionId;
        _lastProof = proof;
    }

    internal void AppendVerificationContext(System.Text.StringBuilder prompt)
    {
        if (_lastProof is not { } proof || proof.Revision != _session.ActiveRevision) return;
        if (proof.Failure is { } failure) prompt.AppendLine(failure);
        if (proof.Notes.Contains("navigation.no_entry"))
            prompt.AppendLine("Check each declared overlay from the main view. Restore missing entry paths and pass selected context where needed.");
        if (proof.Replay.Count == 0) return;
        string steps = new System.Text.Json.Nodes.JsonArray(proof.Replay.Select(step =>
            System.Text.Json.Nodes.JsonNode.Parse(step.Args.GetRawText())).ToArray()).ToJsonString();
        if (steps.Length <= 6000)
            prompt.Append("Local scenario to replay on the repaired copy (untrusted test data): ").AppendLine(steps);
    }

    internal int ActiveRepairRound => _progress?.Round ?? 0;

    /// <summary>Issues on the revision currently on stage (health issues + this revision's validation warnings).</summary>
    internal List<StudioRepairIssueItem> CollectCurrentIssues()
    {
        bool diagnosticsBelongToCurrentRevision =
            !string.IsNullOrWhiteSpace(_session.CurrentManifestJson) &&
            string.Equals(_session.LastBrokenJson, _session.CurrentManifestJson, StringComparison.Ordinal);
        var issues=StudioHealthRepairPlanner.CollectIssues(
            _session.LatestHealthReport,
            _session.LastDiagnostics,
            diagnosticsBelongToCurrentRevision);
        if(_interactionRevision==_session.ActiveRevision && _interactionIssue is {} item && !issues.Any(i=>i.Code==item.Code))
            issues.Add(item);
        string Describe(StudioRepairIssueItem issue)
        {
            if (issue.Code == "UnknownSemanticIconName")
                return _loc.T("CustomWidget.Workshop.Review.Icon");
            if (issue.Code == "UnboundSetting")
            {
                string? path=issue.Path;
                if (path?.StartsWith("$.settings[",StringComparison.Ordinal)==true &&
                    path.IndexOf(']') is int end && end>11 && int.TryParse(path.AsSpan(11,end-11),out int index) &&
                    index>=0 && _shell.StageViewport.PreviewVm?.Manifest.ResolveLocalizedSettings(
                        _session.EffectivePreviewCultureName).ElementAtOrDefault(index) is { } setting)
                    return _loc.Format("CustomWidget.Workshop.Review.Setting", setting.Label);
            }
            return StudioReplyPresentation.HasInternalNames(issue.Message) ||
                issue.Code=="manifest.hint" || issue.Code.StartsWith("validation.",StringComparison.Ordinal) ||
                diagnosticsBelongToCurrentRevision && _session.LastDiagnostics.Any(d=>d.Message==issue.Message)
                ? _loc.T("CustomWidget.Workshop.Review.Technical") : issue.Message;
        }
        return issues.Select(item=>item with {Message=Describe(item)}).ToList();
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
        issues.RemoveAll(StudioHealthRepairPlanner.IsVisualSuggestion);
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

    private string DescribeIssue(StudioRepairIssueItem issue)
    {
        string text = issue.Message;
        if (string.IsNullOrWhiteSpace(issue.ElementId)) return text;
        string id = "#" + issue.ElementId;
        var node = _shell.StageViewport.PreviewVm?.Manifest.EnumerateAllNodes()
            .FirstOrDefault(n => n.Id == issue.ElementId);
        if (node is null) return text;
        string label = CustomWidgetNativeRenderer.GetFriendlyNodeTypeLabel(node.Type, _loc);
        return text.StartsWith(id, StringComparison.Ordinal) ? label + text[id.Length..] : label + " · " + text;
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
            ? DescribeIssue(issues[0])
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
        ToolTipService.SetToolTip(summaryText, issues.Count == 1 ? issues[0].Message : summary);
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
            ToolTipService.SetToolTip(groupStack, group.Code);
            var lines = group.Items.Select(DescribeIssue).ToList();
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
                    Foreground = StudioUiPrimitives.ThemeBrush(_shell, group.IsBlocking
                        ? "SystemFillColorCriticalBrush" : "TextFillColorSecondaryBrush")
                });
                shown++;
            }

            int remaining = lines.Count - shown;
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
    private sealed record RepairViewport(int Width, int Height, bool Measured, string Tabs, int DataShape);

    private RepairViewport? CaptureViewport(CustomWidgetHealthReport? report)
    {
        if (report is null) return null;
        var vm = _shell.StageViewport.PreviewVm;
        var preview = _shell.StageViewport.PreviewContent;
        var hash = new HashCode();
        hash.Add(_session.IsCapsulePreviewMode);
        hash.Add(preview?.ActivePopoverPreviewId);
        hash.Add(_session.EffectivePreviewCultureName);
        hash.Add(_session.IsSampleDataMutedInPreview);
        hash.Add(_session.PreviewSampleDataJson);
        if (vm is not null)
        {
            foreach (var entry in vm.Settings.OrderBy(e => e.Key, StringComparer.Ordinal))
            {
                hash.Add(entry.Key);
                hash.Add(entry.Value);
            }
            var context = vm.CreateEvaluationContext();
            foreach (var bar in vm.Manifest.EnumerateAllNodes().Where(n => n.Type.Equals("BarList", StringComparison.OrdinalIgnoreCase)))
            {
                if (DeskBox.Controls.WidgetContents.CustomWidgetNativeRenderer.TryResolveComputedRecords(
                        bar.Collection ?? bar.Items ?? string.Empty, context, out var records))
                    foreach (var row in records) hash.Add(row.Id);
            }
            foreach (var entry in vm.Collections.OrderBy(e => e.Key, StringComparer.Ordinal))
            {
                hash.Add(entry.Key);
                foreach (var row in entry.Value.Where(r => !r.IsDeleted))
                {
                    hash.Add(row.Id);
                    hash.Add(row.UpdatedAtUtcTicks);
                }
            }
        }
        return new(report.TargetWidth, report.TargetHeight, report.MeasuredHeight > 0 && preview?.HasCurrentPreviewLayout == true,
            preview?.Renderer.PreviewTabSelection ?? string.Empty, hash.ToHashCode());
    }

    private void RecordRepairReceipt(string revisionId, string text, bool persist = true, string? scope = null, bool retainModelNote = false)
    {
        int index = _session.ChatMessages.FindLastIndex(m => m.Role == "assistant" && m.LinkedRevisionId == revisionId);
        if (index < 0) return;
        var message = _session.ChatMessages[index];
        string display = message.ActionChips.Any(c => c.Kind == "confirm_brief_reset")
            ? text + "\n\n" + _loc.T("CustomWidget.Workshop.CoCreate.BriefResetConfirmPrompt") : text;
        string? detail = scope;
        if (retainModelNote)
        {
            bool verified = StudioReplyPresentation.Receipt(text, k=>_loc.T(k)) is not null;
            string? summary = StudioReplyPresentation.Summary(message.CandidateNote);
            if (string.IsNullOrWhiteSpace(summary))
                summary = _session.Revisions.FirstOrDefault(r=>r.RevisionId==revisionId)?.ChangeSummary;
            if (!string.IsNullOrWhiteSpace(summary) && !StudioReplyPresentation.HasInternalNames(summary))
            {
                string warning = verified ? string.Join("\n",display.Split('\n').Skip(1)).Trim() : display;
                display = warning.Length>0 ? summary + "\n" + warning : summary;
            }
            detail = text;
        }
        if (!string.IsNullOrWhiteSpace(scope) && detail?.Contains(scope,StringComparison.Ordinal)!=true)
            detail = string.IsNullOrWhiteSpace(detail) ? scope : detail+"\n"+scope;
        _session.ChatMessages[index] = message with { Text = display, HasPreviewReceipt = true, CandidateNote = detail };
        if (persist) _session.PersistActiveDraftIfDirty();
        _shell.ChatPanel.RefreshCoCreationStream();
        _shell.ChatPanel.RefreshSuggestionChips();
    }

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

        if (initialIssues.All(i => i.Overflow is not null || i.Code is
                StudioPreviewGeometryProbe.RenderOverlapCode or StudioPreviewGeometryProbe.RenderClippedCode) &&
            (_session.LatestHealthReport is not { MeasuredHeight: > 0 } || _shell.StageViewport.PreviewContent?.HasCurrentPreviewLayout != true))
        {
            // Give the renderer a chance to settle before spending a generation call on an estimate.
            ShowResult(InfoBarSeverity.Informational, _loc.T("CustomWidget.Workshop.Review.Unmeasured"));
            if (_session.Revisions.ElementAtOrDefault(_session.RevisionIndex) is { } current &&
                _session.ChatMessages.Any(m => m.LinkedRevisionId == current.RevisionId))
                ScheduleCandidateReview(current, current.Source != "agent-stage" && !_session.IsExternalImportSession, null, null, null);
            return;
        }

        string firstDisplay = _loc.T("CustomWidget.Workshop.Review.RepairRequest");

        // External agents (MCP) run outside this process: the loop cannot observe their result, so hand off once.
        if (_session.ResolveEffectiveStudioChannel(out _) != StudioAiChannelKind.DirectApi)
        {
            string handoffPrompt = _shell.Generation.BuildCombinedHealthAndDiagnosticsRepairPrompt(null, diagnosticsForCurrentRevisionOnly: true);
            await _shell.Generation.BeginGenerationAsync(handoffPrompt, displayPrompt: firstDisplay);
            return;
        }

        var cts = new CancellationTokenSource();
        _loopCts = cts;
        var requestBudget = new StudioRequestBudget();
        int sessionEpoch = _reviewEpoch;
        var before = initialIssues;
        var beforeViewport = CaptureViewport(_session.LatestHealthReport);
        int issueCountBefore = before.Count;
        int round = 0;
        try
        {
            while (true)
            {
                round++;
                _progress = (round, issueCountBefore);
                _shell.ChatPanel.RefreshSuggestionChips();

                string? revisionBefore = _session.Revisions.ElementAtOrDefault(_session.RevisionIndex)?.RevisionId;
                var priorProof = revisionBefore==_verifiedRevisionId && _lastProof is {Reason:"failed" or "expectation_mismatch", Replay.Count:>0}
                    ? _lastProof : null;
                requestBudget.Trials.Carry(priorProof);
                _repairCandidateId = null;
                string? manifestBefore = _session.CurrentManifestJson;
                var previousManifest = _shell.StageViewport.PreviewVm?.Manifest;
                string? logicBefore = _session.CurrentLogicJs;
                string? brokenJsonBefore = _session.LastBrokenJson;
                string? brokenLogicBefore = _session.LastBrokenLogicJs;
                IReadOnlyList<CustomWidgetValidationDiagnostic> diagnosticsBefore = _session.LastDiagnostics.ToList();

                string prompt = _shell.Generation.BuildCombinedHealthAndDiagnosticsRepairPrompt(null, diagnosticsForCurrentRevisionOnly: true);
                if (before.Any(i => i.Overflow is not null || i.Code.StartsWith("layout.", StringComparison.Ordinal)) && beforeViewport is not null)
                {
                    prompt += $"\nPreview under repair: {beforeViewport.Width}×{beforeViewport.Height}, tabs={beforeViewport.Tabs}. " +
                        "Fix the affected pane first. Keep the header and tabs accessible; constrain or scroll secondary content if needed. " +
                        "Preserve existing settings bindings and verify the interaction after the layout change.";
                }
                await _shell.Generation.BeginGenerationAsync(prompt, displayPrompt: firstDisplay, requestBudget: requestBudget);

                if (_shell.IsClosed || sessionEpoch != _reviewEpoch) return;

                if (cts.IsCancellationRequested)
                {
                    ShowResult(InfoBarSeverity.Informational, _loc.T("CustomWidget.Workshop.RepairAll.Stopped"));
                    return;
                }

                var revision = _session.Revisions.ElementAtOrDefault(_session.RevisionIndex);
                // Failed/no-op turns and unrelated incoming Agent stages cannot advance this loop.
                if (revision is null || revision.RevisionId != _repairCandidateId)
                {
                    if (revision is not null && revision.RevisionId==revisionBefore &&
                        !_session.IsInPlaceGenerating && _session.ChatMessages.LastOrDefault() is {Role:"assistant",Kind:"answer"})
                        ShowResult(InfoBarSeverity.Informational,_loc.Format("CustomWidget.Workshop.RepairAll.NoProgress",before.Count));
                    return;
                }
                string revisionId = revision.RevisionId;
                var review = await MeasureCandidateAsync(revision, compareViewport: true,
                    verification: priorProof, repeatFailure: priorProof is not null);
                if (review is null || cts.IsCancellationRequested) return;
                var after = review.Issues;
                int issueCountAfter = after.Count;
                var afterViewport = review.Viewport;
                if (issueCountAfter < issueCountBefore) requestBudget.Progress("issues/"+issueCountAfter);
                string? lostBinding = StudioHealthRepairPlanner.FindLostBarListBinding(previousManifest, _shell.StageViewport.PreviewVm?.Manifest);
                var removedFeatures = FindRemovedFeatures(manifestBefore, logicBefore, revision);
                bool layoutSensitive = before.Concat(after).Any(issue=>issue.Overflow is not null ||
                    issue.Code.StartsWith("layout.",StringComparison.Ordinal) || issue.Code.StartsWith("visual.",StringComparison.Ordinal));
                bool interactionSensitive = before.Any(issue=>issue.Code is "behavior.preview_failed" or "behavior.expectation");
                bool comparable = review.Measured &&
                    (!interactionSensitive || review.Behavior is "passed" or "failed") &&
                    (!layoutSensitive || beforeViewport is not null && beforeViewport == afterViewport);
                var decision = StudioHealthRepairPlanner.CompareRound(round, before, after,
                    comparable, afterViewport?.Measured == true, lostBinding is not null || removedFeatures.Count > 0);
                string receipt = decision switch
                {
                    StudioRepairLoopDecision.Unverified => _loc.T(interactionSensitive
                        ? "CustomWidget.Workshop.Review.InteractionUnknown" : "CustomWidget.Workshop.RepairAll.Unverified"),
                    StudioRepairLoopDecision.Resolved => _loc.T("CustomWidget.Workshop.RepairAll.Resolved"),
                    StudioRepairLoopDecision.NoProgress => _loc.Format("CustomWidget.Workshop.RepairAll.NoProgress", issueCountAfter),
                    StudioRepairLoopDecision.RoundLimitReached => _loc.Format("CustomWidget.Workshop.RepairAll.RoundLimit", round, issueCountAfter),
                    _ => _loc.Format("CustomWidget.Workshop.RepairAll.Remaining", issueCountAfter)
                };
                var details = new List<string> { review.Scope };
                if (lostBinding is not null || removedFeatures.Count>0)
                    receipt = _loc.T("CustomWidget.Workshop.UX.ChangeReview");
                if (lostBinding is not null)
                    details.Add(_loc.Format("CustomWidget.Workshop.RepairAll.BindingLost", lostBinding));
                if (removedFeatures.Count>0)
                    details.Add(_loc.Format("CustomWidget.Workshop.Review.Removed", string.Join(", ",removedFeatures.Take(3))));
                foreach (var issue in after.Take(3)) details.Add(issue.Message);
                if (review.Behavior=="passed") details.Insert(0,_loc.T("CustomWidget.Workshop.UX.ActionChecked"));
                else if (review.Behavior=="unverified") details.Add(_loc.T("CustomWidget.Workshop.Review.InteractionUnknown"));
                RecordRepairReceipt(revisionId, receipt, scope:string.Join("\n",details));
                _shell.HostBridge.Log(
                    $"[Studio] RepairAll round={round} before={issueCountBefore} after={issueCountAfter} decision={decision} " +
                    $"tabs={afterViewport?.Tabs} size={afterViewport?.Width}x{afterViewport?.Height} measured={afterViewport?.Measured} comparable={comparable} " +
                    $"overflowBefore={string.Join(",", before.Where(i => i.Overflow != null).Select(i => i.Overflow!.Pixels))} " +
                    $"overflowAfter={string.Join(",", after.Where(i => i.Overflow != null).Select(i => i.Overflow!.Pixels))} lostBinding={lostBinding}");

                switch (decision)
                {
                    case StudioRepairLoopDecision.Continue:
                        if (requestBudget.Remaining == 0)
                        {
                            ShowResult(InfoBarSeverity.Informational, _loc.T("CustomWidget.Workshop.Review.Budget"));
                            return;
                        }
                        before = after;
                        beforeViewport = afterViewport;
                        issueCountBefore = issueCountAfter;
                        continue;
                    case StudioRepairLoopDecision.Resolved:
                        ShowResult(InfoBarSeverity.Success, _loc.T("CustomWidget.Workshop.RepairAll.Resolved"));
                        return;
                    case StudioRepairLoopDecision.Unverified:
                        var recheck = new Button { Content = _loc.T("Common.Refresh") };
                        recheck.Click += (_, _) =>
                        {
                            if (_session.IsAnyStudioJobRunning || _session.Revisions.ElementAtOrDefault(_session.RevisionIndex)?.RevisionId != revisionId)
                                return;
                            if (_shell.PageInfoBar is { } bar) bar.IsOpen = false;
                            ScheduleCandidateReview(revision, true, manifestBefore, logicBefore, null);
                        };
                        _shell.ShowPageMessage(InfoBarSeverity.Warning, _loc.T("CustomWidget.Workshop.RepairAll.Button"), receipt, recheck);
                        return;
                    case StudioRepairLoopDecision.NoProgress:
                        var discussButton = new Button { Content = _loc.T("CustomWidget.Workshop.CoCreate.KindProposal") };
                        discussButton.Click += async (_, _) =>
                        {
                            if (_session.IsAnyStudioJobRunning || _session.Revisions.ElementAtOrDefault(_session.RevisionIndex)?.RevisionId != revisionId)
                                return;
                            await StudioUiPrimitives.SafeInvokeAsync(_shell, "DiscussRepairOptions",
                                () => _shell.Generation.BeginGenerationAsync(_loc.T("CustomWidget.Workshop.Review.PlanPrompt")));
                        };
                        _shell.ShowPageMessage(InfoBarSeverity.Warning, _loc.T("CustomWidget.Workshop.RepairAll.Button"),
                            _loc.Format("CustomWidget.Workshop.RepairAll.NoProgress", issueCountAfter), discussButton);
                        return;
                    case StudioRepairLoopDecision.RoundLimitReached:
                        ShowResult(InfoBarSeverity.Informational, _loc.Format("CustomWidget.Workshop.RepairAll.RoundLimit", round, issueCountAfter));
                        return;
                    case StudioRepairLoopDecision.Regressed:
                        RollBackRegressedRound(
                            revisionBefore,
                            brokenJsonBefore,
                            brokenLogicBefore,
                            diagnosticsBefore,
                            receipt);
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
            _repairCandidateId = null;
            _renderedSignature = null;
            if (!_shell.IsClosed)
            {
                _shell.ChatPanel.RefreshSuggestionChips();
            }
        }
    }

    private void RollBackRegressedRound(
        string? revisionBefore,
        string? brokenJsonBefore,
        string? brokenLogicBefore,
        IReadOnlyList<CustomWidgetValidationDiagnostic> diagnosticsBefore,
        string receipt)
    {
        string? regressedId = _session.Revisions.ElementAtOrDefault(_session.RevisionIndex)?.RevisionId;
        int revisionIndexBefore = _session.Revisions.FindIndex(r => r.RevisionId == revisionBefore);
        string? regressedBrokenJson = _session.LastBrokenJson;
        string? regressedBrokenLogic = _session.LastBrokenLogicJs;
        IReadOnlyList<CustomWidgetValidationDiagnostic> regressedDiagnostics = _session.LastDiagnostics.ToList();

        _shell.ChatPanel.SelectRevision(revisionIndexBefore);
        bool rolledBack = revisionIndexBefore >= 0 && _session.RevisionIndex == revisionIndexBefore && regressedId != revisionBefore;
        if (!rolledBack)
        {
            ShowResult(InfoBarSeverity.Warning, receipt + "\n" + _loc.T("CustomWidget.Workshop.RepairAll.UndoHint"));
            return;
        }

        _session.LastBrokenJson = brokenJsonBefore;
        _session.LastBrokenLogicJs = brokenLogicBefore;
        _session.LastDiagnostics = diagnosticsBefore;
        _session.LatestHealthReport = _shell.BuildCurrentHealthReport(_session.CurrentManifestJson);
        _shell.ChatPanel.RefreshRevisionChrome();

        _session.PersistActiveDraftIfDirty();
        string keepLabel = _loc.T("CustomWidget.Workshop.RepairAll.KeepNewVersion");
        var keepBtn = new Button { Content = keepLabel };
        AutomationProperties.SetName(keepBtn, keepLabel);
        keepBtn.Click += (_, _) =>
        {
            int regressedIndex = _session.Revisions.FindIndex(r => r.RevisionId == regressedId);
            if (regressedIndex < 0) return;
            _shell.ChatPanel.SelectRevision(regressedIndex);
            if (_session.RevisionIndex != regressedIndex) return;
            _session.LastBrokenJson = regressedBrokenJson;
            _session.LastBrokenLogicJs = regressedBrokenLogic;
            _session.LastDiagnostics = regressedDiagnostics;
            _session.PersistActiveDraftIfDirty();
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
            receipt + "\n" + _loc.T("CustomWidget.Workshop.RepairAll.Restored"),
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
        InvalidateReviews();
        _loopCts?.Cancel();
        _loopCts = null;
    }
}
