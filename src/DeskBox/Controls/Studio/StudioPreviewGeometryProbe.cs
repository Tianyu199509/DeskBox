using DeskBox.Controls.WidgetContents;
using DeskBox.Services;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;

namespace DeskBox.Controls.Studio;

/// <summary>Axis-aligned text glyph box in widget-content coordinates (UI-free, unit-testable).</summary>
internal readonly record struct StudioProbeTextBox(
    double X,
    double Y,
    double Width,
    double Height,
    string Text,
    string? ElementId,
    int TreeEnter,
    int TreeExit,
    bool CanClipHorizontally,
    bool CanClipVertically)
{
    public double Right => X + Width;

    public double Bottom => Y + Height;

    public double Area => Math.Max(0, Width) * Math.Max(0, Height);

    public bool IsAncestorOrDescendantOf(StudioProbeTextBox other) =>
        (TreeEnter <= other.TreeEnter && other.TreeExit <= TreeExit) ||
        (other.TreeEnter <= TreeEnter && TreeExit <= other.TreeExit);
}

/// <summary>
/// Studio-preview-only runtime geometry probe (render-tree verification). After the preview renders, it walks the
/// realized WinUI visual tree, collects visible text glyph boxes relative to the widget content root and reports
/// overlapping text (<c>layout.render_overlap</c>) and text clipped by the widget bounds (<c>layout.render_clipped</c>).
/// Runs debounced on the UI thread, never on desktop widgets.
/// </summary>
internal sealed class StudioPreviewGeometryProbe : IDisposable
{
    public const string RenderOverlapCode = "layout.render_overlap";
    public const string RenderClippedCode = "layout.render_clipped";

    private const int ProbeDebounceMs = 450;
    private const int MaxTextElements = 400;
    private const int MaxIssuesPerKind = 3;
    private const double MinOverlapAreaPx = 24;
    private const double MinOverlapFraction = 0.3;
    private const double MinClipPx = 4;
    private const double MinClipFraction = 0.15;
    private const int MaxSnippetLength = 24;

    private static readonly HashSet<Type> OpaqueInputControlTypes =
    [
        typeof(TextBox), typeof(PasswordBox), typeof(RichEditBox), typeof(ComboBox), typeof(AutoSuggestBox),
        typeof(NumberBox), typeof(DatePicker), typeof(TimePicker), typeof(CalendarDatePicker), typeof(CalendarView),
        typeof(ColorPicker), typeof(RatingControl), typeof(ToggleSwitch)
    ];

    private readonly DispatcherQueue _dispatcherQueue;
    private readonly Func<string?> _cultureProvider;
    private readonly Action _onFindingsChanged;
    private DispatcherQueueTimer? _timer;
    private CustomWidgetContent? _content;
    private string _requestedKey = string.Empty;
    private string _latestKey = string.Empty;
    private string _latestSignature = string.Empty;
    private IReadOnlyList<CustomWidgetHealthIssue> _latestIssues = Array.Empty<CustomWidgetHealthIssue>();
    private bool _isDisposed;

    public StudioPreviewGeometryProbe(
        DispatcherQueue dispatcherQueue,
        Func<string?> cultureProvider,
        Action onFindingsChanged)
    {
        _dispatcherQueue = dispatcherQueue;
        _cultureProvider = cultureProvider;
        _onFindingsChanged = onFindingsChanged;
    }

    public IReadOnlyList<CustomWidgetHealthIssue> LatestIssues => _latestIssues;

    public bool MatchesManifest(string? manifestJson) =>
        !string.IsNullOrEmpty(_latestKey) &&
        string.Equals(_latestKey, BuildManifestKey(manifestJson), StringComparison.Ordinal);

    /// <summary>
    /// Tracks the preview content for <paramref name="manifestJson"/>, schedules a debounced probe and returns
    /// <paramref name="report"/> merged with runtime findings that belong to the same manifest (stale findings from a
    /// previous revision are never merged).
    /// </summary>
    public CustomWidgetHealthReport? TrackAndMerge(
        CustomWidgetContent? content,
        string? manifestJson,
        CustomWidgetHealthReport? report)
    {
        string key = BuildManifestKey(manifestJson);
        if (_isDisposed || !_dispatcherQueue.HasThreadAccess)
        {
            return string.Equals(key, _latestKey, StringComparison.Ordinal)
                ? MergeIntoReport(report, _latestIssues)
                : MergeIntoReport(report, Array.Empty<CustomWidgetHealthIssue>());
        }

        AttachContent(content);
        _requestedKey = key;
        if (content is null)
        {
            _timer?.Stop();
        }
        else
        {
            ScheduleProbe();
        }

        return string.Equals(_requestedKey, _latestKey, StringComparison.Ordinal)
            ? MergeIntoReport(report, _latestIssues)
            : MergeIntoReport(report, Array.Empty<CustomWidgetHealthIssue>());
    }

    /// <summary>Replaces previous runtime render findings inside <paramref name="report"/> with <paramref name="runtimeIssues"/>.</summary>
    public static CustomWidgetHealthReport? MergeIntoReport(
        CustomWidgetHealthReport? report,
        IReadOnlyList<CustomWidgetHealthIssue> runtimeIssues)
    {
        if (report is null)
        {
            return null;
        }

        bool hasStale = report.Issues.Any(static i => IsRuntimeRenderCode(i.Code));
        if (!hasStale && runtimeIssues.Count == 0)
        {
            return report;
        }

        var merged = new List<CustomWidgetHealthIssue>(report.Issues.Count + runtimeIssues.Count);
        merged.AddRange(report.Issues.Where(static i => !IsRuntimeRenderCode(i.Code)));
        merged.AddRange(runtimeIssues);
        return report with { Issues = merged };
    }

    public static bool IsRuntimeRenderCode(string? code) =>
        string.Equals(code, RenderOverlapCode, StringComparison.Ordinal) ||
        string.Equals(code, RenderClippedCode, StringComparison.Ordinal) ||
        code?.StartsWith("visual.", StringComparison.Ordinal) == true;

    /// <summary>Pure geometry analysis over collected text boxes (no WinUI dependency).</summary>
    internal static IReadOnlyList<CustomWidgetHealthIssue> AnalyzeTextGeometry(
        IReadOnlyList<StudioProbeTextBox> boxes,
        double rootWidth,
        double rootHeight,
        string? cultureName)
    {
        if (boxes.Count == 0 || rootWidth < 1 || rootHeight < 1)
        {
            return Array.Empty<CustomWidgetHealthIssue>();
        }

        bool isZh = !string.IsNullOrWhiteSpace(cultureName) &&
                    cultureName.StartsWith("zh", StringComparison.OrdinalIgnoreCase);
        string sizeLabel = $"{Math.Round(rootWidth)}×{Math.Round(rootHeight)}";

        var overlaps = new List<(int A, int B, double Area)>();
        for (int a = 0; a < boxes.Count; a++)
        {
            StudioProbeTextBox ba = boxes[a];
            for (int b = a + 1; b < boxes.Count; b++)
            {
                StudioProbeTextBox bb = boxes[b];
                double w = Math.Min(ba.Right, bb.Right) - Math.Max(ba.X, bb.X);
                double h = Math.Min(ba.Bottom, bb.Bottom) - Math.Max(ba.Y, bb.Y);
                if (w <= 0 || h <= 0)
                {
                    continue;
                }

                double area = w * h;
                double smaller = Math.Min(ba.Area, bb.Area);
                if (area < MinOverlapAreaPx || smaller <= 0 || area < smaller * MinOverlapFraction)
                {
                    continue;
                }

                if (ba.IsAncestorOrDescendantOf(bb))
                {
                    continue;
                }

                overlaps.Add((a, b, area));
            }
        }

        var issues = new List<CustomWidgetHealthIssue>();
        foreach ((int a, int b, double area) in overlaps.OrderByDescending(static o => o.Area).Take(MaxIssuesPerKind))
        {
            StudioProbeTextBox ba = boxes[a];
            StudioProbeTextBox bb = boxes[b];
            string nameA = DescribeBox(ba);
            string nameB = DescribeBox(bb);
            issues.Add(new CustomWidgetHealthIssue(
                Code: RenderOverlapCode,
                Message: isZh
                    ? $"预览实测（{sizeLabel}）：文本 {nameA} 与 {nameB} 在渲染结果中重叠约 {Math.Round(area)}px²。"
                    : $"Rendered preview ({sizeLabel}): text {nameA} overlaps {nameB} by ~{Math.Round(area)}px².",
                SuggestedPrompt: isZh
                    ? $"请调整 {nameA} 与 {nameB} 所在容器的布局（显式 row/column、间距、换行或改用纵向排列），确保文字不再互相覆盖。"
                    : $"Rework the layout around {nameA} and {nameB} (explicit row/column, spacing, wrapping or vertical stacking) so the texts no longer overlap.",
                IsWarning: true,
                Path: ResolvePath(ba.ElementId ?? bb.ElementId)));
        }

        var clipped = new List<(int Index, double Px, string Side)>();
        for (int i = 0; i < boxes.Count; i++)
        {
            StudioProbeTextBox box = boxes[i];
            if (box.Area <= 0)
            {
                continue;
            }

            double left = box.CanClipHorizontally ? Math.Max(0, -box.X) : 0;
            double right = box.CanClipHorizontally ? Math.Max(0, box.Right - rootWidth) : 0;
            double top = box.CanClipVertically ? Math.Max(0, -box.Y) : 0;
            double bottom = box.CanClipVertically ? Math.Max(0, box.Bottom - rootHeight) : 0;
            double worst = Math.Max(Math.Max(left, right), Math.Max(top, bottom));
            if (worst < MinClipPx)
            {
                continue;
            }

            double visibleW = Math.Max(0, Math.Min(box.Right, box.CanClipHorizontally ? rootWidth : box.Right) - Math.Max(box.X, box.CanClipHorizontally ? 0 : box.X));
            double visibleH = Math.Max(0, Math.Min(box.Bottom, box.CanClipVertically ? rootHeight : box.Bottom) - Math.Max(box.Y, box.CanClipVertically ? 0 : box.Y));
            double hiddenFraction = 1 - ((visibleW * visibleH) / box.Area);
            if (hiddenFraction < MinClipFraction)
            {
                continue;
            }

            string side = worst == right ? "right" : worst == bottom ? "bottom" : worst == left ? "left" : "top";
            clipped.Add((i, worst, side));
        }

        foreach ((int index, double px, string side) in clipped.OrderByDescending(static c => c.Px).Take(MaxIssuesPerKind))
        {
            StudioProbeTextBox box = boxes[index];
            string name = DescribeBox(box);
            string sideLabel = isZh
                ? side switch { "right" => "右侧", "bottom" => "底部", "left" => "左侧", _ => "顶部" }
                : side;
            issues.Add(new CustomWidgetHealthIssue(
                Code: RenderClippedCode,
                Message: isZh
                    ? $"预览实测（{sizeLabel}）：文本 {name} 超出组件{sideLabel}可见区域约 {Math.Round(px)}px，会被裁切。"
                    : $"Rendered preview ({sizeLabel}): text {name} extends ~{Math.Round(px)}px past the widget's {sideLabel} edge and is clipped.",
                SuggestedPrompt: isZh
                    ? $"请让 {name} 完整显示在组件内：允许换行/maxLines、缩短文案、减小字号或调整所在容器宽度/列宽。"
                    : $"Keep {name} fully inside the widget: allow wrapping/maxLines, shorten the copy, reduce font size or widen its container/column.",
                IsWarning: true,
                Path: ResolvePath(box.ElementId)));
        }

        return issues;
    }

    public void Dispose()
    {
        if (_isDisposed)
        {
            return;
        }

        _isDisposed = true;
        _timer?.Stop();
        _timer = null;
        AttachContent(null);
    }

    private void AttachContent(CustomWidgetContent? content)
    {
        if (ReferenceEquals(_content, content))
        {
            return;
        }

        if (_content is not null)
        {
            _content.SizeChanged -= OnContentSizeChanged;
            _content.Unloaded -= OnContentUnloaded;
        }

        _content = content;
        if (_content is not null)
        {
            _content.SizeChanged += OnContentSizeChanged;
            _content.Unloaded += OnContentUnloaded;
        }
    }

    private void OnContentSizeChanged(object sender, SizeChangedEventArgs e) => ScheduleProbe();

    private void OnContentUnloaded(object sender, RoutedEventArgs e) => _timer?.Stop();

    private void ScheduleProbe()
    {
        if (_isDisposed || _content is null)
        {
            return;
        }

        if (_timer is null)
        {
            _timer = _dispatcherQueue.CreateTimer();
            _timer.IsRepeating = false;
            _timer.Interval = TimeSpan.FromMilliseconds(ProbeDebounceMs);
            _timer.Tick += (_, _) => RunProbe();
        }

        _timer.Stop();
        _timer.Start();
    }

    internal bool MeasureCurrent(CustomWidgetContent content)
    {
        if (!ReferenceEquals(content, _content) || !content.HasCurrentPreviewLayout) return false;
        _timer?.Stop();
        return RunProbe();
    }

    private bool RunProbe()
    {
        if (_isDisposed ||
            _content is not { IsLoaded: true, Visibility: Visibility.Visible } content ||
            content.XamlRoot is null || content.ActualHeight <= 0 || content.ActualWidth <= 0)
        {
            return false;
        }

        IReadOnlyList<CustomWidgetHealthIssue> issues;
        try
        {
            double width = content.ActualWidth;
            double height = content.ActualHeight;
            List<StudioProbeTextBox> boxes = CollectTextBoxes(content, content.Renderer.SnapshotElementIdsByElement());
            string culture = _cultureProvider() ?? "en-US";
            issues = AnalyzeTextGeometry(boxes, width, height, culture);
            var visual = WidgetPreviewInspection.Read(content, content.Renderer, content.ViewModel.Manifest, culture, visualOnly: true);
            if (visual.Measured && !visual.Incomplete && visual.Visual.Findings.Count > 0)
                issues = [.. issues, .. visual.Visual.ForStudio(culture)];
        }
        catch (Exception ex)
        {
            // The probe is advisory telemetry: a failed walk must never disturb the Studio preview.
            System.Diagnostics.Debug.WriteLine($"[StudioPreviewGeometryProbe] probe failed: {ex.Message}");
            return false;
        }

        string signature = string.Join('\n', issues.Select(static i => $"{i.Code}|{i.Message}"));
        bool keyChanged = !string.Equals(_latestKey, _requestedKey, StringComparison.Ordinal);
        bool findingsChanged = !string.Equals(signature, _latestSignature, StringComparison.Ordinal);
        _latestKey = _requestedKey;
        _latestSignature = signature;
        _latestIssues = issues;
        if (keyChanged || findingsChanged)
        {
            _onFindingsChanged();
        }
        return true;
    }

    internal static List<StudioProbeTextBox> CollectTextBoxes(
        FrameworkElement root,
        IReadOnlyDictionary<FrameworkElement, string> idsByElement)
    {
        var boxes = new List<StudioProbeTextBox>();
        int tick = 0;

        void Walk(DependencyObject node, string? ownerId, bool scrollsX, bool scrollsY, int depth)
        {
            if (boxes.Count >= MaxTextElements || depth > 96)
            {
                return;
            }

            if (node is UIElement ui && (ui.Visibility != Visibility.Visible || ui.Opacity <= 0.01))
            {
                return;
            }

            if (node is FrameworkElement fe && idsByElement.TryGetValue(fe, out string? id))
            {
                ownerId = id;
            }

            if (node is Control control && OpaqueInputControlTypes.Contains(control.GetType()))
            {
                // Input controls compose internal placeholder/content text by design; skip their templates.
                return;
            }

            if (node is ScrollViewer sv)
            {
                scrollsX |= sv.HorizontalScrollMode != ScrollMode.Disabled &&
                            sv.HorizontalScrollBarVisibility != ScrollBarVisibility.Disabled;
                scrollsY |= sv.VerticalScrollMode != ScrollMode.Disabled &&
                            sv.VerticalScrollBarVisibility != ScrollBarVisibility.Disabled;
            }

            int enter = tick++;
            int boxIndex = -1;
            if (node is TextBlock or RichTextBlock)
            {
                boxIndex = TryAddTextBox((FrameworkElement)node, root, ownerId, enter, scrollsX, scrollsY, boxes);
            }

            int count = VisualTreeHelper.GetChildrenCount(node);
            for (int i = 0; i < count; i++)
            {
                Walk(VisualTreeHelper.GetChild(node, i), ownerId, scrollsX, scrollsY, depth + 1);
            }

            int exit = tick++;
            if (boxIndex >= 0)
            {
                boxes[boxIndex] = boxes[boxIndex] with { TreeExit = exit };
            }
        }

        Walk(root, ownerId: null, scrollsX: false, scrollsY: false, depth: 0);
        return boxes;
    }

    private static int TryAddTextBox(
        FrameworkElement element,
        FrameworkElement root,
        string? ownerId,
        int enter,
        bool scrollsX,
        bool scrollsY,
        List<StudioProbeTextBox> boxes)
    {
        string text = element switch
        {
            TextBlock tb => tb.Text ?? string.Empty,
            RichTextBlock rtb => ExtractRichText(rtb),
            _ => string.Empty
        };
        if (!HasMeaningfulText(text) || element.ActualWidth < 0.5 || element.ActualHeight < 0.5)
        {
            return -1;
        }

        Thickness margin = element.Margin;
        double glyphW = Math.Clamp(element.DesiredSize.Width - margin.Left - margin.Right, 0, element.ActualWidth);
        double glyphH = Math.Clamp(element.DesiredSize.Height - margin.Top - margin.Bottom, 0, element.ActualHeight);
        if (glyphW < 0.5 || glyphH < 0.5)
        {
            return -1;
        }

        TextAlignment alignment = element switch
        {
            TextBlock tb => tb.TextAlignment,
            RichTextBlock rtb => rtb.TextAlignment,
            _ => TextAlignment.Left
        };
        double offsetX = alignment switch
        {
            TextAlignment.Center => (element.ActualWidth - glyphW) / 2,
            TextAlignment.Right or TextAlignment.End => element.ActualWidth - glyphW,
            _ => 0
        };

        Rect bounds = element.TransformToVisual(root).TransformBounds(new Rect(offsetX, 0, glyphW, glyphH));
        // Invisible text beyond the scroll viewport cannot cover a sibling footer.
        // Intersect each nested viewport independently. Retain the original extent
        // on non-scrollable axes so real clipping is still reported.
        if (scrollsX || scrollsY)
        {
            for (var parent=VisualTreeHelper.GetParent(element); parent is not null && parent!=root;
                 parent=VisualTreeHelper.GetParent(parent))
            {
                if (parent is not ScrollViewer sv) continue;
                var slot=sv.TransformToVisual(root).TransformBounds(new Rect(0,0,sv.ActualWidth,sv.ActualHeight));
                if (sv.HorizontalScrollMode==ScrollMode.Disabled || sv.HorizontalScrollBarVisibility==ScrollBarVisibility.Disabled)
                    slot=new Rect(bounds.X,slot.Y,bounds.Width,slot.Height);
                if (sv.VerticalScrollMode==ScrollMode.Disabled || sv.VerticalScrollBarVisibility==ScrollBarVisibility.Disabled)
                    slot=new Rect(slot.X,bounds.Y,slot.Width,bounds.Height);
                bounds=WidgetPreviewInspection.Intersection(slot,bounds);
                if (bounds.Height<0.5 || bounds.Width<0.5) return -1;
            }
        }
        boxes.Add(new StudioProbeTextBox(
            bounds.X,
            bounds.Y,
            bounds.Width,
            bounds.Height,
            text,
            ownerId,
            enter,
            int.MaxValue,
            CanClipHorizontally: !scrollsX,
            CanClipVertically: !scrollsY));
        return boxes.Count - 1;
    }

    private static string ExtractRichText(RichTextBlock rtb)
    {
        var parts = new List<string>();
        foreach (Microsoft.UI.Xaml.Documents.Block block in rtb.Blocks)
        {
            if (block is Microsoft.UI.Xaml.Documents.Paragraph paragraph)
            {
                foreach (Microsoft.UI.Xaml.Documents.Inline inline in paragraph.Inlines)
                {
                    if (inline is Microsoft.UI.Xaml.Documents.Run run && !string.IsNullOrEmpty(run.Text))
                    {
                        parts.Add(run.Text);
                    }
                }
            }
        }

        return string.Concat(parts);
    }

    private static bool HasMeaningfulText(string text)
    {
        foreach (char c in text)
        {
            // Private-use glyphs are icon fonts (Segoe Fluent Icons), not readable text.
            if (char.IsLetterOrDigit(c) && c is < '\uE000' or > '\uF8FF')
            {
                return true;
            }
        }

        return false;
    }

    private static string DescribeBox(StudioProbeTextBox box)
    {
        string snippet = box.Text.Replace('\n', ' ').Replace('\r', ' ').Trim();
        if (snippet.Length > MaxSnippetLength)
        {
            snippet = snippet[..MaxSnippetLength] + "…";
        }

        return string.IsNullOrWhiteSpace(box.ElementId)
            ? $"\"{snippet}\""
            : $"\"{snippet}\" (#{box.ElementId})";
    }

    private static string? ResolvePath(string? elementId) =>
        string.IsNullOrWhiteSpace(elementId) ? null : $"$.elements.{elementId}";

    private static string BuildManifestKey(string? manifestJson) =>
        string.IsNullOrEmpty(manifestJson)
            ? string.Empty
            : $"{manifestJson.Length}:{string.GetHashCode(manifestJson, StringComparison.Ordinal)}";
}
