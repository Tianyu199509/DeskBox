using CommunityToolkit.Mvvm.ComponentModel;
using DeskBox.Models;
using DeskBox.Services;
using Microsoft.UI.Xaml;

namespace DeskBox.ViewModels;

public sealed partial class QuickCaptureItemViewModel : ObservableObject
{
    public const int MaxDisplaySourceCharacters = 4 * 1024;

    private readonly LocalizationService _localizationService;
    private QuickCaptureItem _model;
    private bool _showPinnedSortControls;
    private bool _canMovePinnedUp;
    private bool _canMovePinnedDown;
    private bool _isCopySelected;
    private bool _isDetailSelected;
    private double _textSize;
    private double _contentTextSize;
    private double _iconSize;
    private string _searchText;
    private string? _displayText;
    private static readonly MarkdownDocumentService s_markdownService = new();

    public QuickCaptureItemViewModel(
        QuickCaptureItem model,
        LocalizationService localizationService,
        double textSize,
        double iconSize,
        string? searchText,
        double? contentTextSize = null,
        bool showPinnedSortControls = false,
        bool canMovePinnedUp = false,
        bool canMovePinnedDown = false)
    {
        _model = model;
        _localizationService = localizationService;
        _textSize = textSize;
        _contentTextSize = contentTextSize ?? textSize;
        _iconSize = iconSize;
        _searchText = NormalizeSearchText(searchText);
        _showPinnedSortControls = showPinnedSortControls;
        _canMovePinnedUp = canMovePinnedUp;
        _canMovePinnedDown = canMovePinnedDown;
        RefreshAttachments();
    }

    public string Id => _model.Id;

    public string Body => _model.Body;

    public TextContentFormat ContentFormat => _model.ContentFormat;

    public string CopyText => string.IsNullOrWhiteSpace(Body)
        ? Title ?? string.Empty
        : Body;

    public string? Title => _model.Title;

    public Visibility TitleVisibility => string.IsNullOrWhiteSpace(Title)
        ? Visibility.Collapsed
        : Visibility.Visible;

    public string? Url => _model.Url;

    private bool HasDisplayBody => !string.IsNullOrWhiteSpace(CopyText) &&
                                   !(Type == QuickCaptureItemType.Image &&
                                     string.Equals(CopyText, "Image", StringComparison.Ordinal));

    public string DisplayText => _displayText ??= CreateDisplayText();

    public int HighlightStartIndex => GetHighlightStartIndex();

    public int HighlightLength => string.IsNullOrEmpty(_searchText) || HighlightStartIndex < 0
        ? 0
        : _searchText.Length;

    public Visibility HighlightVisibility => HighlightLength > 0 ? Visibility.Visible : Visibility.Collapsed;

    public string? ImagePath => _model.ImagePath;

    public IReadOnlyList<TodoAttachmentViewModel> Attachments { get; private set; } = [];

    private object[]? _cachedImageAttachmentItemsSource;

    public IReadOnlyList<TodoAttachmentViewModel> ImageAttachments { get; private set; } = [];

    // ItemsControl.ItemsSource is object-valued at the WinRT ABI boundary.
    // Project the typed image list so the legacy window remains Native AOT safe.
    public object[] ImageAttachmentItemsSource => _cachedImageAttachmentItemsSource ??= ImageAttachments.Cast<object>().ToArray();

    public TodoAttachmentViewModel? PrimaryImageAttachment => ImageAttachments.FirstOrDefault();

    public Visibility ImageAttachmentsVisibility => ImageAttachments.Count > 0
        ? Visibility.Visible
        : Visibility.Collapsed;

    public Visibility ListImagePreviewVisibility => PrimaryImageAttachment is not null
        ? Visibility.Visible
        : Visibility.Collapsed;

    public Visibility AttachmentSummaryVisibility => Attachments.Count > 0
        ? Visibility.Visible
        : Visibility.Collapsed;

    public string AttachmentSummaryText => Attachments.Count.ToString();

    public Uri? ImagePreviewUri =>
        Type == QuickCaptureItemType.Image &&
        !string.IsNullOrWhiteSpace(ImagePath) &&
        Uri.TryCreate(ImagePath, UriKind.Absolute, out var uri)
            ? uri
            : null;

    public bool IsPinned => _model.IsPinned;

    public bool IsRecent => _model.IsRecent;

    public QuickCaptureAppearancePreset AppearancePreset => _model.AppearancePreset;

    public QuickCaptureSourceKind SourceKind => _model.SourceKind;

    public IReadOnlyList<string> Tags => _model.Tags ?? [];

    public QuickCaptureItemType Type => _model.Type;

    public string TypeGlyph => Type switch
    {
        QuickCaptureItemType.Link => "\uE774",
        QuickCaptureItemType.Image => "\uEB9F",
        _ => "\uE8A5"
    };

    public Visibility ImagePreviewVisibility =>
        Type == QuickCaptureItemType.Image && !string.IsNullOrWhiteSpace(ImagePath)
            ? Visibility.Visible
            : Visibility.Collapsed;

    public Visibility TextPreviewVisibility =>
        Type != QuickCaptureItemType.Image || HasDisplayBody
            ? Visibility.Visible
            : Visibility.Collapsed;

    public string PinTooltip => IsPinned
        ? _localizationService.T("QuickCapture.Unpin")
        : _localizationService.T("QuickCapture.Pin");

    public Visibility PinnedSortControlsVisibility => _showPinnedSortControls ? Visibility.Visible : Visibility.Collapsed;

    public bool CanMovePinnedUp => _canMovePinnedUp;

    public bool CanMovePinnedDown => _canMovePinnedDown;

    public string MoveUpTooltip => _localizationService.T("QuickCapture.MoveUp");

    public string MoveDownTooltip => _localizationService.T("QuickCapture.MoveDown");

    public bool IsCopySelected
    {
        get => _isCopySelected;
        set
        {
            if (SetProperty(ref _isCopySelected, value))
            {
                OnPropertyChanged(nameof(CopySelectionVisibility));
            }
        }
    }

    public Visibility CopySelectionVisibility => IsCopySelected ? Visibility.Visible : Visibility.Collapsed;

    public bool IsDetailSelected
    {
        get => _isDetailSelected;
        set
        {
            if (SetProperty(ref _isDetailSelected, value))
            {
                OnPropertyChanged(nameof(DetailSelectionVisibility));
            }
        }
    }

    public Visibility DetailSelectionVisibility => IsDetailSelected
        ? Visibility.Visible
        : Visibility.Collapsed;

    public string UpdatedAtText => FormatRelativeTimestamp(_model.UpdatedAt, _localizationService);

    public string CreatedAtText => FormatRelativeTimestamp(_model.CreatedAt, _localizationService);

    public double TextSize => _textSize;

    public double ContentTextSize => _contentTextSize;

    public double ContentSecondaryTextSize => Math.Max(SettingsService.MinTextSize, _contentTextSize - 1.5);

    public double ContentDetailHeaderTextSize => Math.Max(SettingsService.MinTextSize, _contentTextSize - 1);

    public double ContentTitleTextSize => Math.Min(SettingsService.MaxTextSize + 2, _contentTextSize + 3);

    public double SecondaryTextSize => Math.Max(SettingsService.MinTextSize - 1, _textSize - 2);

    public double IconSize => _iconSize;

    public double TypeIconSize => Math.Max(11, Math.Round(_iconSize * 0.52));

    public double ActionIconSize => Math.Max(10, Math.Round(_iconSize * 0.42));

    public QuickCaptureItem ToModel() => new()
    {
        Id = _model.Id,
        Type = _model.Type,
        Body = _model.Body,
        ContentFormat = _model.ContentFormat,
        Title = _model.Title,
        Url = _model.Url,
        ImagePath = _model.ImagePath,
        ContentHash = _model.ContentHash,
        Attachments = _model.Attachments?.Select(attachment => attachment.Clone()).ToList() ?? [],
        IsPinned = _model.IsPinned,
        IsRecent = _model.IsRecent,
        IsDeleted = _model.IsDeleted,
        AppearancePreset = _model.AppearancePreset,
        SourceKind = _model.SourceKind,
        Tags = _model.Tags is null ? [] : [.. _model.Tags],
        ArchivedAt = _model.ArchivedAt,
        SortOrder = _model.SortOrder,
        PinnedSortOrder = _model.PinnedSortOrder,
        CreatedAt = _model.CreatedAt,
        UpdatedAt = _model.UpdatedAt,
        DeviceId = _model.DeviceId,
        PopoutX = _model.PopoutX,
        PopoutY = _model.PopoutY,
        PopoutWidth = _model.PopoutWidth,
        PopoutHeight = _model.PopoutHeight
    };

    public void Update(QuickCaptureItem model)
    {
        var old = _model;
        _model = model;

        bool attachmentsChanged = !(old.Attachments ?? []).Select(GetAttachmentSignature)
            .SequenceEqual((model.Attachments ?? []).Select(GetAttachmentSignature), StringComparer.Ordinal);
        if (attachmentsChanged)
        {
            RefreshAttachments();
            OnPropertyChanged(nameof(Attachments));
            OnPropertyChanged(nameof(ImageAttachments));
            OnPropertyChanged(nameof(ImageAttachmentItemsSource));
            OnPropertyChanged(nameof(PrimaryImageAttachment));
            OnPropertyChanged(nameof(ImageAttachmentsVisibility));
            OnPropertyChanged(nameof(ListImagePreviewVisibility));
            OnPropertyChanged(nameof(AttachmentSummaryVisibility));
            OnPropertyChanged(nameof(AttachmentSummaryText));
        }

        if (old.Body != model.Body || old.Type != model.Type || old.ContentFormat != model.ContentFormat)
        {
            _displayText = null;
            OnPropertyChanged(nameof(Body));
            OnPropertyChanged(nameof(CopyText));
            OnPropertyChanged(nameof(DisplayText));
            OnPropertyChanged(nameof(HighlightStartIndex));
            OnPropertyChanged(nameof(HighlightLength));
            OnPropertyChanged(nameof(HighlightVisibility));
            OnPropertyChanged(nameof(ContentFormat));
        }

        if (old.Url != model.Url)
        {
            OnPropertyChanged(nameof(Url));
        }

        if (old.ImagePath != model.ImagePath || old.Type != model.Type)
        {
            OnPropertyChanged(nameof(ImagePath));
            OnPropertyChanged(nameof(ImagePreviewUri));
            OnPropertyChanged(nameof(ImagePreviewVisibility));
            OnPropertyChanged(nameof(TextPreviewVisibility));
        }

        if (old.IsPinned != model.IsPinned)
        {
            OnPropertyChanged(nameof(IsPinned));
            OnPropertyChanged(nameof(PinTooltip));
        }

        if (old.IsRecent != model.IsRecent)
        {
            OnPropertyChanged(nameof(IsRecent));
        }

        if (old.Type != model.Type)
        {
            OnPropertyChanged(nameof(Type));
            OnPropertyChanged(nameof(TypeGlyph));
        }

        if (old.Title != model.Title)
        {
            _displayText = null;
            OnPropertyChanged(nameof(Title));
            OnPropertyChanged(nameof(TitleVisibility));
            OnPropertyChanged(nameof(CopyText));
            OnPropertyChanged(nameof(DisplayText));
            OnPropertyChanged(nameof(HighlightStartIndex));
            OnPropertyChanged(nameof(HighlightLength));
            OnPropertyChanged(nameof(HighlightVisibility));
            OnPropertyChanged(nameof(TextPreviewVisibility));
        }

        if (old.AppearancePreset != model.AppearancePreset)
        {
            OnPropertyChanged(nameof(AppearancePreset));
        }

        if (old.SourceKind != model.SourceKind)
        {
            OnPropertyChanged(nameof(SourceKind));
        }

        if (!(old.Tags ?? []).SequenceEqual(model.Tags ?? [], StringComparer.CurrentCultureIgnoreCase))
        {
            OnPropertyChanged(nameof(Tags));
        }

        if (old.UpdatedAt != model.UpdatedAt)
        {
            OnPropertyChanged(nameof(UpdatedAtText));
        }

        if (old.CreatedAt != model.CreatedAt)
        {
            OnPropertyChanged(nameof(CreatedAtText));
        }

        NotifyOptimizationPropertiesChanged(old, model);
    }

    public void UpdateSearchText(string? searchText)
    {
        string normalizedSearchText = NormalizeSearchText(searchText);
        if (string.Equals(_searchText, normalizedSearchText, StringComparison.Ordinal))
        {
            return;
        }

        _searchText = normalizedSearchText;
        OnPropertyChanged(nameof(HighlightStartIndex));
        OnPropertyChanged(nameof(HighlightLength));
        OnPropertyChanged(nameof(HighlightVisibility));
        OnPropertyChanged(nameof(SearchKeyword));
    }

    public void UpdateAppearance(double textSize, double iconSize, double? contentTextSize = null)
    {
        double nextContentTextSize = contentTextSize ?? textSize;
        if (Math.Abs(_textSize - textSize) < 0.01 &&
            Math.Abs(_iconSize - iconSize) < 0.01 &&
            Math.Abs(_contentTextSize - nextContentTextSize) < 0.01)
        {
            return;
        }

        _textSize = textSize;
        _iconSize = iconSize;
        _contentTextSize = nextContentTextSize;
        OnPropertyChanged(nameof(TextSize));
        OnPropertyChanged(nameof(SecondaryTextSize));
        OnPropertyChanged(nameof(ContentTextSize));
        OnPropertyChanged(nameof(ContentSecondaryTextSize));
        OnPropertyChanged(nameof(ContentDetailHeaderTextSize));
        OnPropertyChanged(nameof(ContentTitleTextSize));
        OnPropertyChanged(nameof(IconSize));
        OnPropertyChanged(nameof(TypeIconSize));
        OnPropertyChanged(nameof(ActionIconSize));
    }

    public void UpdatePinnedSortState(bool showControls, bool canMoveUp, bool canMoveDown)
    {
        if (_showPinnedSortControls == showControls &&
            _canMovePinnedUp == canMoveUp &&
            _canMovePinnedDown == canMoveDown)
        {
            return;
        }

        _showPinnedSortControls = showControls;
        _canMovePinnedUp = canMoveUp;
        _canMovePinnedDown = canMoveDown;
        OnPropertyChanged(nameof(PinnedSortControlsVisibility));
        OnPropertyChanged(nameof(PinnedBadgeVisibility));
        OnPropertyChanged(nameof(CanMovePinnedUp));
        OnPropertyChanged(nameof(CanMovePinnedDown));
    }

    private static string NormalizeSearchText(string? searchText)
    {
        return string.IsNullOrWhiteSpace(searchText)
            ? string.Empty
            : searchText.Trim();
    }

    private int GetHighlightStartIndex()
    {
        if (string.IsNullOrEmpty(_searchText))
        {
            return -1;
        }

        return SettingsSearchMatcher.FoldTurkishI(DisplayText)
            .IndexOf(SettingsSearchMatcher.FoldTurkishI(_searchText), StringComparison.OrdinalIgnoreCase);
    }

    private string CreateDisplayText()
    {
        if (Type == QuickCaptureItemType.Image && !HasDisplayBody)
        {
            return _localizationService.T("QuickCapture.ImageItem");
        }

        string source = CopyText;
        bool isTruncated = source.Length > MaxDisplaySourceCharacters;
        if (isTruncated)
        {
            int previewLength = MaxDisplaySourceCharacters;
            if (previewLength > 0 && char.IsHighSurrogate(source[previewLength - 1]))
            {
                previewLength--;
            }

            source = source[..previewLength];
        }

        string displayText = ContentFormat == TextContentFormat.Markdown
            ? StripMarkdownForPreview(source)
            : source;
        return isTruncated ? $"{displayText}…" : displayText;
    }

    internal static string StripMarkdownForPreview(string? markdown)
    {
        if (string.IsNullOrEmpty(markdown))
        {
            return string.Empty;
        }

        string source = markdown.Contains('\0', StringComparison.Ordinal)
            ? markdown.Replace("\0", string.Empty, StringComparison.Ordinal)
            : markdown;
        var sb = new System.Text.StringBuilder(source.Length);
        bool inFence = false;
        char fenceChar = '\0';
        int lineStart = 0;

        while (lineStart <= source.Length)
        {
            int lineEnd = source.IndexOf('\n', lineStart);
            ReadOnlySpan<char> rawLine = lineEnd >= 0
                ? source.AsSpan(lineStart, lineEnd - lineStart)
                : source.AsSpan(lineStart);
            if (!rawLine.IsEmpty && rawLine[^1] == '\r')
            {
                rawLine = rawLine[..^1];
            }

            ReadOnlySpan<char> trimmedStart = rawLine.TrimStart();
            if (trimmedStart.Length >= 3 &&
                ((trimmedStart[0] == '`' && trimmedStart[1] == '`' && trimmedStart[2] == '`') ||
                 (trimmedStart[0] == '~' && trimmedStart[1] == '~' && trimmedStart[2] == '~')))
            {
                if (!inFence)
                {
                    inFence = true;
                    fenceChar = trimmedStart[0];
                }
                else if (trimmedStart[0] == fenceChar)
                {
                    inFence = false;
                }
            }
            else if (inFence)
            {
                AppendCollapsedHorizontalWhitespace(sb, rawLine);
                AppendSingleNewline(sb);
            }
            else if (!trimmedStart.IsEmpty)
            {
                ReadOnlySpan<char> content = StripMarkdownLinePrefix(trimmedStart, out string? prefixToken);
                if (prefixToken is not null)
                {
                    sb.Append(prefixToken);
                }

                AppendMarkdownInlinePlainText(sb, content);
                AppendSingleNewline(sb);
            }

            if (lineEnd < 0)
            {
                break;
            }

            lineStart = lineEnd + 1;
        }

        string result = sb.ToString();
        if (result.Contains('&', StringComparison.Ordinal))
        {
            result = System.Net.WebUtility.HtmlDecode(result);
        }

        return CollapsePreviewWhitespace(result);
    }

    private static ReadOnlySpan<char> StripMarkdownLinePrefix(
        ReadOnlySpan<char> line,
        out string? prefixToken)
    {
        prefixToken = null;
        while (!line.IsEmpty && line[0] == '>')
        {
            line = line[1..].TrimStart();
        }

        int hashes = 0;
        while (hashes < line.Length && hashes < 6 && line[hashes] == '#')
        {
            hashes++;
        }

        if (hashes > 0 && hashes < line.Length && char.IsWhiteSpace(line[hashes]))
        {
            return line[(hashes + 1)..].TrimStart();
        }

        bool strippedListMarker = false;
        if (line.Length >= 2 &&
            (line[0] is '-' or '*' or '+') &&
            char.IsWhiteSpace(line[1]))
        {
            line = line[2..].TrimStart();
            strippedListMarker = true;
        }
        else
        {
            int digits = 0;
            while (digits < line.Length && char.IsAsciiDigit(line[digits]))
            {
                digits++;
            }

            if (digits > 0 &&
                digits + 1 < line.Length &&
                line[digits] is '.' or ')' &&
                char.IsWhiteSpace(line[digits + 1]))
            {
                line = line[(digits + 2)..].TrimStart();
                strippedListMarker = true;
            }
        }

        if (strippedListMarker &&
            line.Length >= 3 &&
            line[0] == '[' &&
            line[2] == ']' &&
            (line.Length == 3 || char.IsWhiteSpace(line[3])))
        {
            char mark = line[1];
            if (mark is ' ' or 'x' or 'X')
            {
                prefixToken = mark is 'x' or 'X' ? "\u2611 " : "\u2610 ";
                return line.Length > 3 ? line[4..].TrimStart() : ReadOnlySpan<char>.Empty;
            }
        }

        return line;
    }

    private static void AppendMarkdownInlinePlainText(
        System.Text.StringBuilder sb,
        ReadOnlySpan<char> span)
    {
        int i = 0;
        while (i < span.Length)
        {
            char c = span[i];
            if (c == '\\' && i + 1 < span.Length && char.IsPunctuation(span[i + 1]))
            {
                sb.Append(span[i + 1]);
                i += 2;
                continue;
            }

            if (c == '`')
            {
                int ticks = 1;
                while (i + ticks < span.Length && span[i + ticks] == '`')
                {
                    ticks++;
                }

                int close = FindMatchingBackticks(span, i + ticks, ticks);
                if (close >= 0)
                {
                    sb.Append(span.Slice(i + ticks, close - (i + ticks)));
                    i = close + ticks;
                    continue;
                }
            }

            if (c == '!' && i + 1 < span.Length && span[i + 1] == '[' &&
                TryReadMarkdownBracketLink(span, i + 1, out ReadOnlySpan<char> alt, out int afterImg))
            {
                AppendMarkdownInlinePlainText(sb, alt);
                i = afterImg;
                continue;
            }

            if (c == '[' &&
                TryReadMarkdownBracketLink(span, i, out ReadOnlySpan<char> label, out int afterLink))
            {
                AppendMarkdownInlinePlainText(sb, label);
                i = afterLink;
                continue;
            }

            if (c is '*' or '_' or '~')
            {
                int run = 1;
                while (i + run < span.Length && span[i + run] == c)
                {
                    run++;
                }

                if (c != '~' || run == 2)
                {
                    i += run;
                    continue;
                }
            }

            if (c == '|')
            {
                sb.Append(' ');
                i++;
                continue;
            }

            sb.Append(c);
            i++;
        }
    }

    private static int FindMatchingBackticks(ReadOnlySpan<char> span, int start, int ticks)
    {
        for (int idx = start; idx <= span.Length - ticks; idx++)
        {
            if (span[idx] != '`')
            {
                continue;
            }

            int count = 1;
            while (idx + count < span.Length && span[idx + count] == '`')
            {
                count++;
            }

            if (count == ticks)
            {
                return idx;
            }

            idx += count - 1;
        }

        return -1;
    }

    private static bool TryReadMarkdownBracketLink(
        ReadOnlySpan<char> span,
        int openBracketIndex,
        out ReadOnlySpan<char> label,
        out int nextIndex)
    {
        label = default;
        nextIndex = openBracketIndex;
        int depth = 1;
        int closeBracket = -1;
        for (int i = openBracketIndex + 1; i < span.Length; i++)
        {
            if (span[i] == '\\' && i + 1 < span.Length)
            {
                i++;
                continue;
            }

            if (span[i] == '[')
            {
                depth++;
            }
            else if (span[i] == ']' && --depth == 0)
            {
                closeBracket = i;
                break;
            }
        }

        if (closeBracket < 0 || closeBracket + 1 >= span.Length || span[closeBracket + 1] != '(')
        {
            return false;
        }

        int parenDepth = 1;
        for (int j = closeBracket + 2; j < span.Length; j++)
        {
            if (span[j] == '\\' && j + 1 < span.Length)
            {
                j++;
                continue;
            }

            if (span[j] == '(')
            {
                parenDepth++;
            }
            else if (span[j] == ')' && --parenDepth == 0)
            {
                label = span.Slice(openBracketIndex + 1, closeBracket - openBracketIndex - 1);
                nextIndex = j + 1;
                return true;
            }
        }

        return false;
    }

    private static void AppendCollapsedHorizontalWhitespace(
        System.Text.StringBuilder sb,
        ReadOnlySpan<char> span)
    {
        bool prevSpace = false;
        for (int i = 0; i < span.Length; i++)
        {
            char c = span[i];
            if (char.IsWhiteSpace(c))
            {
                if (!prevSpace)
                {
                    sb.Append(' ');
                    prevSpace = true;
                }
            }
            else
            {
                sb.Append(c);
                prevSpace = false;
            }
        }
    }

    private static void AppendSingleNewline(System.Text.StringBuilder sb)
    {
        while (sb.Length > 0 && sb[^1] == ' ')
        {
            sb.Length--;
        }

        if (sb.Length > 0 && sb[^1] != '\n')
        {
            sb.Append('\n');
        }
    }

    private static string CollapsePreviewWhitespace(string text)
    {
        if (text.Length == 0)
        {
            return string.Empty;
        }

        var sb = new System.Text.StringBuilder(text.Length);
        bool prevSpace = false;
        bool prevNewline = true;
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (c == '\r')
            {
                continue;
            }

            if (c == '\n')
            {
                while (sb.Length > 0 && sb[^1] == ' ')
                {
                    sb.Length--;
                }

                if (!prevNewline && sb.Length > 0)
                {
                    sb.Append('\n');
                    prevNewline = true;
                }

                prevSpace = false;
                continue;
            }

            if (char.IsWhiteSpace(c))
            {
                if (!prevSpace && !prevNewline)
                {
                    sb.Append(' ');
                    prevSpace = true;
                }

                continue;
            }

            sb.Append(c);
            prevSpace = false;
            prevNewline = false;
        }

        while (sb.Length > 0 && (sb[^1] == ' ' || sb[^1] == '\n'))
        {
            sb.Length--;
        }

        return sb.ToString();
    }

    public void ReleaseAttachmentThumbnails()
    {
        foreach (TodoAttachmentViewModel attachment in Attachments)
        {
            attachment.ReleaseThumbnail();
        }
    }

    private void RefreshAttachments()
    {
        Attachments = (_model.Attachments ?? [])
            .Select(attachment => new TodoAttachmentViewModel(attachment, TodoAttachmentViewModel.QuickCapturePreviewCacheScope))
            .ToList();
        ImageAttachments = Attachments
            .Where(attachment => attachment.IsImage)
            .ToList();
        _cachedImageAttachmentItemsSource = null;
    }

    private static string GetAttachmentSignature(TodoAttachment attachment)
    {
        return $"{attachment.Id}\0{attachment.FilePath}\0{attachment.DisplayName}\0{attachment.Type}\0{attachment.StorageMode}";
    }
}
