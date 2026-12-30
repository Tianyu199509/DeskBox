using DeskBox.Contracts;
using DeskBox.Helpers;
using DeskBox.Models;
using DeskBox.Services;
using Microsoft.UI.Xaml;

namespace DeskBox.ViewModels;

public sealed partial class QuickCaptureItemViewModel
{
    internal string PreviewSnippet()
    {
        string key = SearchKeyword;
        if (string.IsNullOrWhiteSpace(key) ||
            DisplayTitleLine.Contains(key, StringComparison.OrdinalIgnoreCase))
        {
            return DisplaySummaryText;
        }

        // Prefer the rendered text so a matching task or link doesn't expose
        // Markdown delimiters or fragments of an adjacent line in the card.
        string source = DisplayText;
        int match = source.IndexOf(key, StringComparison.OrdinalIgnoreCase);
        bool raw = match < 0;
        if (raw)
        {
            // A search may match beyond the bounded preview.
            source = Body;
            match = source.IndexOf(key, StringComparison.OrdinalIgnoreCase);
            if (match < 0)
            {
                return DisplaySummaryText;
            }
        }

        int start = Math.Max(0, match - 10);
        int previousBreak = source.AsSpan(start, match - start).LastIndexOfAny('\r', '\n');
        if (previousBreak >= 0) start += previousBreak + 1;
        if (start > 0 && char.IsLowSurrogate(source[start])) start--;
        int length = Math.Min(source.Length - start, Math.Min(512, key.Length + 100));
        int nextBreak = source.AsSpan(start, length).IndexOfAny('\r', '\n');
        if (nextBreak >= 0) length = nextBreak;
        if (length > 0 && char.IsHighSurrogate(source[start + length - 1])) length--;

        string sample = source.Substring(start, length);
        if (raw && ContentFormat == TextContentFormat.Markdown)
        {
            string rendered = StripMarkdownForPreview(sample);
            if (rendered.Contains(key, StringComparison.OrdinalIgnoreCase)) sample = rendered;
        }

        return start > 0 && source[start - 1] is not ('\r' or '\n') ? "…" + sample : sample;
    }

    private string? _cachedTitleLine;
    private string? _cachedSummaryLine;

    public bool IsArchived => _model.ArchivedAt.HasValue;

    public DateTimeOffset? ArchivedAt => _model.ArchivedAt;

    public Visibility PinnedBadgeVisibility =>
        IsPinned && !_showPinnedSortControls ? Visibility.Visible : Visibility.Collapsed;

    public Visibility ArchivedBadgeVisibility =>
        IsArchived ? Visibility.Visible : Visibility.Collapsed;

    public string DisplayTitleLine
    {
        get
        {
            EnsureSplitDisplayLines();
            return _cachedTitleLine!;
        }
    }

    public string DisplaySummaryText
    {
        get
        {
            EnsureSplitDisplayLines();
            return _cachedSummaryLine!;
        }
    }

    public bool HasDisplaySummary => !string.IsNullOrWhiteSpace(DisplaySummaryText);

    public Visibility DisplaySummaryVisibility =>
        HasDisplaySummary ? Visibility.Visible : Visibility.Collapsed;

    private (int Completed, int Total)? _checklistStats;

    public (int Completed, int Total) ChecklistStats =>
        _checklistStats ??= ContentFormat == TextContentFormat.Markdown
            ? QuickCaptureTagParser.ExtractChecklistStats(_model.Body)
            : (0, 0);

    public bool HasChecklist => ChecklistStats.Total > 0;

    public string ChecklistBadgeText
    {
        get
        {
            (int completed, int total) = ChecklistStats;
            return total > 0 ? $"{completed}/{total}" : string.Empty;
        }
    }

    public Visibility ChecklistBadgeVisibility =>
        HasChecklist ? Visibility.Visible : Visibility.Collapsed;

    public bool HasTags => Tags.Count > 0;

    public string TagsSummaryText
    {
        get
        {
            if (Tags.Count == 0)
            {
                return string.Empty;
            }

            const int maxShown = 2;
            string joined = string.Join(" ", Tags.Take(maxShown).Select(tag => $"#{tag}"));
            return Tags.Count > maxShown
                ? $"{joined} +{Tags.Count - maxShown}"
                : joined;
        }
    }

    public Visibility TagsVisibility =>
        HasTags ? Visibility.Visible : Visibility.Collapsed;

    public string SearchKeyword => _searchText;

    public string TimestampTooltipText
    {
        get
        {
            string created = _localizationService.Format(
                "QuickCapture.Detail.Created",
                _model.CreatedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture));
            if ((_model.UpdatedAt - _model.CreatedAt).Duration() < TimeSpan.FromSeconds(2))
            {
                return created;
            }

            string updated = _model.UpdatedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture);
            return $"{created}\n{updated}";
        }
    }

    public void RefreshRelativeTimestamps()
    {
        OnPropertyChanged(nameof(CreatedAtText));
        OnPropertyChanged(nameof(UpdatedAtText));
    }

    public void RefreshLocalization()
    {
        _displayText = null;
        InvalidateSplitDisplayLines();
        OnPropertyChanged(nameof(DisplayText));
        OnPropertyChanged(nameof(DisplayTitleLine));
        OnPropertyChanged(nameof(DisplaySummaryText));
        OnPropertyChanged(nameof(HasDisplaySummary));
        OnPropertyChanged(nameof(DisplaySummaryVisibility));
        OnPropertyChanged(nameof(PinTooltip));
        OnPropertyChanged(nameof(MoveUpTooltip));
        OnPropertyChanged(nameof(MoveDownTooltip));
        OnPropertyChanged(nameof(CreatedAtText));
        OnPropertyChanged(nameof(UpdatedAtText));
        OnPropertyChanged(nameof(TimestampTooltipText));
    }

    internal void InvalidateSplitDisplayLines()
    {
        _cachedTitleLine = null;
        _cachedSummaryLine = null;
        _checklistStats = null;
    }

    internal void NotifyOptimizationPropertiesChanged(QuickCaptureItem old, QuickCaptureItem current)
    {
        if (old.Body != current.Body ||
            old.Title != current.Title ||
            old.Type != current.Type ||
            old.ContentFormat != current.ContentFormat)
        {
            InvalidateSplitDisplayLines();
            OnPropertyChanged(nameof(DisplayTitleLine));
            OnPropertyChanged(nameof(DisplaySummaryText));
            OnPropertyChanged(nameof(HasDisplaySummary));
            OnPropertyChanged(nameof(DisplaySummaryVisibility));
            OnPropertyChanged(nameof(ChecklistStats));
            OnPropertyChanged(nameof(HasChecklist));
            OnPropertyChanged(nameof(ChecklistBadgeText));
            OnPropertyChanged(nameof(ChecklistBadgeVisibility));
        }

        if (old.IsPinned != current.IsPinned)
        {
            OnPropertyChanged(nameof(PinnedBadgeVisibility));
        }

        if (old.ArchivedAt != current.ArchivedAt)
        {
            OnPropertyChanged(nameof(IsArchived));
            OnPropertyChanged(nameof(ArchivedAt));
            OnPropertyChanged(nameof(ArchivedBadgeVisibility));
        }

        if (!(old.Tags ?? []).SequenceEqual(current.Tags ?? [], StringComparer.CurrentCultureIgnoreCase))
        {
            OnPropertyChanged(nameof(HasTags));
            OnPropertyChanged(nameof(TagsSummaryText));
            OnPropertyChanged(nameof(TagsVisibility));
        }

        if (old.CreatedAt != current.CreatedAt || old.UpdatedAt != current.UpdatedAt)
        {
            OnPropertyChanged(nameof(TimestampTooltipText));
        }
    }

    internal static string FormatRelativeTimestamp(
        DateTimeOffset timestamp,
        LocalizationService localizationService)
    {
        DateTimeOffset local = timestamp.ToLocalTime();
        DateTimeOffset now = DateTimeOffset.Now;
        TimeSpan elapsed = now - local;

        if (elapsed >= TimeSpan.Zero)
        {
            if (elapsed.TotalSeconds < 60)
            {
                return localizationService.T("QuickCapture.JustNow");
            }

            if (elapsed.TotalMinutes < 60)
            {
                int minutes = Math.Max(1, (int)Math.Floor(elapsed.TotalMinutes));
                return localizationService.Format("QuickCapture.MinutesAgoFormat", minutes);
            }
        }

        if (local.Date == now.Date)
        {
            return local.ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture);
        }

        if (local.Year == now.Year)
        {
            return local.ToString("MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture);
        }

        return local.ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture);
    }

    private void EnsureSplitDisplayLines()
    {
        if (_cachedTitleLine is not null && _cachedSummaryLine is not null)
        {
            return;
        }

        string explicitTitle = (_model.Title ?? string.Empty).Trim();
        string fullDisplay = DisplayText ?? string.Empty;
        string[] nonEmptyLines = fullDisplay
            .Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n')
            .Split('\n')
            .Select(line => line.Trim())
            .Where(line => line.Length > 0)
            .ToArray();

        if (!string.IsNullOrWhiteSpace(explicitTitle))
        {
            _cachedTitleLine = explicitTitle;
            if (nonEmptyLines.Length == 0)
            {
                _cachedSummaryLine = string.Empty;
                return;
            }

            int startIndex = string.Equals(nonEmptyLines[0], explicitTitle, StringComparison.OrdinalIgnoreCase)
                ? 1
                : 0;
            _cachedSummaryLine = string.Join("\n", nonEmptyLines.Skip(startIndex).Take(QuickCaptureOptionKinds.MaxItemPreviewLineCount));
            return;
        }

        if (nonEmptyLines.Length == 0)
        {
            _cachedTitleLine = fullDisplay.Trim();
            _cachedSummaryLine = string.Empty;
            return;
        }

        _cachedTitleLine = nonEmptyLines[0];
        _cachedSummaryLine = nonEmptyLines.Length > 1
            ? string.Join("\n", nonEmptyLines.Skip(1).Take(QuickCaptureOptionKinds.MaxItemPreviewLineCount))
            : string.Empty;
    }
}
