using DeskBox.Services.DragDrop;
using System.Runtime.InteropServices;
using DeskBox.Controls;
using DeskBox.Controls.WidgetContents;
using DeskBox.Helpers;
using DeskBox.Models;
using DeskBox.Platform;
using DeskBox.Services;
using DeskBox.ViewModels;
using Microsoft.UI;
using Microsoft.UI.Dispatching;
using DispatcherQueue = Microsoft.UI.Dispatching.DispatcherQueue;
using DispatcherQueueTimer = Microsoft.UI.Dispatching.DispatcherQueueTimer;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.Windows.Storage.Pickers;
using Windows.ApplicationModel.DataTransfer;
using Windows.Foundation;
using Windows.Storage;
using Windows.System;
using WinRT.Interop;

namespace DeskBox.Views;

/// <summary>
/// Standalone Quick Capture note pop-out / desktop sticky reference window and
/// compact Quick Jot floating capture surface.
/// Decoupled from DefView desktop-band widget hiding so pinned reference notes
/// stay visible above active applications whenever Always-on-Top is enabled.
/// </summary>
public sealed partial class QuickCapturePopoutWindow : Window
{
    private const int PopoutDesiredWidth = 460;
    private const int PopoutDesiredHeight = 520;
    private const int PopoutMinWidth = 280;
    private const int PopoutMinHeight = 220;
    private const int QuickJotDesiredWidth = 480;
    private const int QuickJotDesiredHeight = 270;
    private const int QuickJotMinWidth = 340;
    private const int QuickJotMinHeight = 200;
    private const int AutoSaveDelayMs = 600;
    private const int BoundsSaveDelayMs = 500;
    private const int CascadeOffsetPixels = 28;
    private const int CascadeCollisionTolerancePixels = 8;
    private const int CopyFeedbackDurationMs = 1200;
    private const int ImageDecodeWidth = 1200;
    private const uint WmGetMinMaxInfo = 0x0024;
    private const uint WmNcDestroy = 0x0082;
    private static readonly UIntPtr WindowSubclassId = new(0xD05C0B48);

    private readonly QuickCaptureService _quickCaptureService;
    private readonly SettingsService _settingsService;
    private readonly ThemeService _themeService;
    private readonly LocalizationService _localizationService;
    private readonly MarkdownDocumentService _markdownService = new();
    private readonly AppWindow _appWindow;
    private readonly IntPtr _hWnd;
    private readonly Win32Helper.SubclassProc _windowSubclassProc;
    private readonly DispatcherQueueTimer _autoSaveTimer;
    private readonly DispatcherQueueTimer _boundsSaveTimer;
    private readonly SemaphoreSlim _saveGate = new(1, 1);
    private readonly List<DroppedFilePath> _pendingQuickJotAttachments = [];
    private readonly Windows.Graphics.PointInt32[] _existingWindowPositions;
    private readonly bool _isQuickJotMode;

    private string? _itemId;
    private QuickCaptureItem? _item;
    private QuickCaptureAppearancePreset _appearancePreset = QuickCaptureAppearancePreset.Default;
    private TextContentFormat _contentFormat = TextContentFormat.Markdown;
    private QuickJotFocusReturn _returnFocus;
    private bool _isEditing;
    private bool _suppressEditorChanges;
    private bool _suppressBoundsTracking = true;
    private bool _appliedSavedBounds;
    private bool _hasUnsavedChanges;
    private string? _editSourceBody;
    private long _editorGeneration;
    private long _loadGeneration;
    private NoteSaveFeedback? _conflictReceipt;
    private bool _quickJotCommitted;
    private bool _shutdownFlushed;
    private bool _isSubclassInstalled;
    private bool _isClosed;
    private long _imageLoadVersion;
    private int _copyFeedbackVersion;
    private DoubleTappedEventHandler? _readerDoubleTappedHandler;
    private readonly QuickCaptureMaterialBrushCache _materialBrushCache = new();

    public QuickCapturePopoutWindow(
        string? itemId,
        bool startAlwaysOnTop,
        bool startEditing,
        QuickCaptureService quickCaptureService,
        SettingsService settingsService,
        ThemeService themeService,
        LocalizationService localizationService,
        IntPtr previousForegroundHwnd = default,
        IReadOnlyList<Windows.Graphics.PointInt32>? existingWindowPositions = null,
        (double X, double Y, double Width, double Height)? initialQuickJotBounds = null)
    {
        ArgumentNullException.ThrowIfNull(quickCaptureService);
        ArgumentNullException.ThrowIfNull(settingsService);
        ArgumentNullException.ThrowIfNull(themeService);
        ArgumentNullException.ThrowIfNull(localizationService);

        _itemId = string.IsNullOrWhiteSpace(itemId) ? null : itemId;
        _isQuickJotMode = _itemId is null;
        _returnFocus = QuickJotFocusReturn.Capture(previousForegroundHwnd);
        _quickCaptureService = quickCaptureService;
        _quickCaptureService.TrackEditor(this, () => !_isClosed && _isEditing ? _itemId : null);
        _settingsService = settingsService;
        _themeService = themeService;
        _localizationService = localizationService;

        InitializeComponent();
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);

        _windowSubclassProc = CallbackDepth.WrapSubclassProc(WindowSubclassProc);
        _hWnd = WindowNative.GetWindowHandle(this);
        _ = WindowWheelAndFocusGuard.Attach(this, _hWnd, () => RootGrid);
        WindowId windowId = Win32Interop.GetWindowIdFromWindow(_hWnd);
        _appWindow = AppWindow.GetFromWindowId(windowId);
        AppBranding.ApplyWindowIcon(_appWindow);
        InstallMinimumSizeHook();

        if (_appWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.IsResizable = true;
            presenter.IsMaximizable = !_isQuickJotMode;
            presenter.IsMinimizable = !_isQuickJotMode;
            presenter.IsAlwaysOnTop = _isQuickJotMode || startAlwaysOnTop;
        }

        _existingWindowPositions = existingWindowPositions?.ToArray() ?? [];

        _autoSaveTimer = DispatcherQueue.CreateTimer();
        _autoSaveTimer.Interval = TimeSpan.FromMilliseconds(AutoSaveDelayMs);
        _autoSaveTimer.IsRepeating = false;
        _autoSaveTimer.Tick += AutoSaveTimer_Tick;

        _boundsSaveTimer = DispatcherQueue.CreateTimer();
        _boundsSaveTimer.Interval = TimeSpan.FromMilliseconds(BoundsSaveDelayMs);
        _boundsSaveTimer.IsRepeating = false;
        _boundsSaveTimer.Tick += BoundsSaveTimer_Tick;

        _themeService.TrackWindow(this);
        _localizationService.LanguageChanged += OnLanguageChanged;
        _settingsService.SettingsChanged += OnSettingsChanged;
        _quickCaptureService.Changed += OnQuickCaptureChanged;
        _appWindow.Changed += AppWindow_Changed;
        if (_isQuickJotMode) _appWindow.Closing += QuickJotClosing;
        RootGrid.ActualThemeChanged += RootGrid_ActualThemeChanged;
        Closed += OnWindowClosed;

        PopoutMarkdownView.AttachmentResolver = ResolveAttachmentPath;
        PopoutMarkdownView.AttachmentOpenRequested += PopoutMarkdownView_AttachmentOpenRequested;
        _readerDoubleTappedHandler = new DoubleTappedEventHandler(ReaderEditorHost_DoubleTapped);
        ReaderEditorHost.AddHandler(UIElement.DoubleTappedEvent, _readerDoubleTappedHandler, handledEventsToo: true);
        RootGrid.DragStarting += OnIntraWindowDragStarting;
        RootGrid.DropCompleted += OnIntraWindowDropCompleted;
        PopoutMarkdownEditor.DragStarting += OnIntraWindowDragStarting;
        PopoutMarkdownEditor.DropCompleted += OnIntraWindowDropCompleted;
        PopoutMarkdownView.DragStarting += OnIntraWindowDragStarting;
        PopoutMarkdownView.DropCompleted += OnIntraWindowDropCompleted;

        PopoutMarkdownEditor.TextResolver = _localizationService.T;
        PopoutMarkdownEditor.EditorTextChanged += PopoutMarkdownEditor_EditorTextChanged;
        PopoutMarkdownEditor.TextTruncated += PopoutTextRejected;
        PopoutMarkdownEditor.CommitRequested += PopoutMarkdownEditor_CommitRequested;
        PopoutMarkdownEditor.CancelRequested += PopoutMarkdownEditor_CancelRequested;
        PopoutMarkdownEditor.RichPasteRequested += PopoutMarkdownEditor_RichPasteRequested;

        _isEditing = _isQuickJotMode || startEditing;
        (double X, double Y, double Width, double Height)? savedBounds = null;
        if (_isQuickJotMode)
        {
            savedBounds = initialQuickJotBounds;
        }
        else if (_itemId is not null && _quickCaptureService.TryGetCachedPopoutBounds(_itemId, out var cachedBounds))
        {
            savedBounds = cachedBounds;
            _appliedSavedBounds = true;
        }

        ResizeAndPosition(windowId, savedBounds);
        _suppressBoundsTracking = false;
        ApplyTitleBarColors();
        ApplyWindowChromeBorder();
        ApplyEditorSettings();
        ApplyLocalizedText();
        UpdateAlwaysOnTopVisual();
        lock (s_openWindowsGate)
        {
            s_openWindows.Add(this);
        }

        if (_isQuickJotMode)
        {
            _contentFormat = ResolvePreferredEditorFormat();
            ApplyMaterialSurface();
            RefreshPresentation();
        }
        else
        {
            _ = LoadItemAsync(initialLoad: true);
        }
    }

    public IntPtr WindowHandle => _hWnd;

    public string? ItemId => _itemId;

    public bool IsQuickJot => _isQuickJotMode;

    public bool IsClosed => _isClosed;

    public bool IsAlwaysOnTop =>
        _appWindow.Presenter is OverlappedPresenter { IsAlwaysOnTop: true };

    internal Windows.Graphics.PointInt32 CurrentPosition => _appWindow.Position;

    internal event Action<(double X, double Y, double Width, double Height)>? QuickJotBoundsUpdated;

    public event EventHandler? WindowClosed;

    internal void EnterEditModeIfNeeded()
    {
        if (!_isClosed && !_isQuickJotMode && !_isEditing)
        {
            BeginEditing();
        }
    }

    public void SetAlwaysOnTop(bool alwaysOnTop)
    {
        if (_isClosed)
        {
            return;
        }

        if (_appWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.IsAlwaysOnTop = alwaysOnTop;
        }

        UpdateAlwaysOnTopVisual();
    }

    public void ShowAndFocus(IntPtr previousForegroundHwnd = default)
    {
        if (_isClosed)
        {
            return;
        }

        if (previousForegroundHwnd != IntPtr.Zero && previousForegroundHwnd != _hWnd)
        {
            _returnFocus = QuickJotFocusReturn.Capture(previousForegroundHwnd);
        }

        _appWindow.Show();
        if (!IsAlwaysOnTop)
        {
            Win32Helper.BringWindowTemporarilyToFront(_hWnd);
        }

        DeskBox.Helpers.TransientInputFocusGuard.ActivateWindowAndFocusIsland(this, _hWnd, clearNoActivate: false);

        if (_isEditing)
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                if (!_isClosed && _isEditing)
                {
                    PopoutMarkdownEditor.FocusEditor(moveCaretToEnd: _isQuickJotMode);
                }
            });
        }
    }

    private async Task LoadItemAsync(bool initialLoad)
    {
        if (_isClosed || string.IsNullOrWhiteSpace(_itemId))
        {
            return;
        }

        long request = ++_loadGeneration;
        var notes = await _quickCaptureService.GetLinkedNotesAsync([_itemId]);
        if (_isClosed || request != _loadGeneration ||
            (!initialLoad && _hasUnsavedChanges))
        {
            return;
        }

        notes.TryGetValue(_itemId, out var found);
        if (found is null)
        {
            Close();
            return;
        }

        _item = found;
        if (initialLoad &&
            !_appliedSavedBounds &&
            found is
            {
                PopoutX: double savedX,
                PopoutY: double savedY,
                PopoutWidth: double savedW,
                PopoutHeight: double savedH
            } &&
            double.IsFinite(savedX) &&
            double.IsFinite(savedY) &&
            double.IsFinite(savedW) &&
            double.IsFinite(savedH) &&
            savedW > 0 &&
            savedH > 0)
        {
            _appliedSavedBounds = true;
            _suppressBoundsTracking = true;
            try
            {
                WindowId windowId = Win32Interop.GetWindowIdFromWindow(_hWnd);
                ResizeAndPosition(windowId, (savedX, savedY, savedW, savedH));
            }
            finally
            {
                _suppressBoundsTracking = false;
            }
        }

        if (initialLoad || !_hasUnsavedChanges)
        {
            _appearancePreset = found.AppearancePreset;
            _contentFormat = found.ContentFormat;
            if (_isEditing)
            {
                _editSourceBody = found.Body;
                SetEditorText(found.Body);
            }
        }

        ApplyLocalizedText();
        ApplyMaterialSurface();
        RefreshAttachments();
        RefreshPresentation();
    }

    private void OnQuickCaptureChanged()
    {
        if (_isClosed || _isQuickJotMode)
        {
            return;
        }

        DispatcherQueue.TryEnqueue(() =>
        {
            if (!_isClosed && !_hasUnsavedChanges)
            {
                _ = LoadItemAsync(initialLoad: false);
            }
        });
    }

    private void OnSettingsChanged()
    {
        if (_isClosed)
        {
            return;
        }

        DispatcherQueue.TryEnqueue(() =>
        {
            if (!_isClosed)
            {
                ApplyEditorSettings();
                ApplyLocalizedText();
                RefreshPresentation();
            }
        });
    }

    private void OnLanguageChanged()
    {
        if (_isClosed)
        {
            return;
        }

        DispatcherQueue.TryEnqueue(() =>
        {
            if (!_isClosed)
            {
                ApplyLocalizedText();
                UpdateAlwaysOnTopVisual();
            }
        });
    }

    private void ApplyEditorSettings()
    {
        var qc = _settingsService.Settings.QuickCapture;
        double contentFontSize = SettingsService.NormalizeTextSize(
            qc.QuickCaptureContentTextSize > 0
                ? qc.QuickCaptureContentTextSize
                : _settingsService.Settings.WidgetShell.TextSize);
        PopoutMarkdownView.FontSize = contentFontSize;
        PopoutMarkdownView.AllowRemoteImages = qc.QuickCaptureAllowRemoteImages;
        PopoutMarkdownEditor.EditorFontSize = contentFontSize;
        PopoutMarkdownEditor.EditorEnterBehavior =
            SettingsService.NormalizeEditorEnterBehavior(qc.QuickCaptureEditorEnterBehavior);
    }

    private bool IsEnterSavesActive =>
        SettingsService.NormalizeEditorEnterBehavior(
            _settingsService.Settings.QuickCapture.QuickCaptureEditorEnterBehavior) ==
        SettingsService.EditorEnterBehaviorEnterSaves;

    private TextContentFormat ResolvePreferredEditorFormat()
    {
        return string.Equals(
            SettingsService.NormalizeQuickCaptureFormat(
                _settingsService.Settings.QuickCapture.QuickCaptureDefaultFormat),
            SettingsService.QuickCaptureFormatPlainText,
            StringComparison.Ordinal)
            ? TextContentFormat.PlainText
            : TextContentFormat.Markdown;
    }

    private void ApplyLocalizedText()
    {
        if (_isQuickJotMode)
        {
            Title = _localizationService.T("QuickCapture.QuickJotTitle");
            WindowTitleText.Text = Title;
            PopoutMarkdownEditor.PlaceholderText = _localizationService.T("QuickCapture.QuickJotPlaceholder");
            QuickJotSaveButton.Content = _localizationService.T("Common.Save");
        }
        else
        {
            string noteTitle = _item is not null
                ? ResolveWindowTitle(_item)
                : _localizationService.T("QuickCapture.Name");
            Title = noteTitle;
            WindowTitleText.Text = noteTitle;
            PopoutMarkdownEditor.PlaceholderText = _localizationService.T("QuickCapture.Detail.BodyPlaceholder");
        }

        EditCaption.Text = _localizationService.T("QuickCapture.Edit");
        DoneCaption.Text = _localizationService.T("Common.Save");
        SetButtonAccessibility(EditButton, EditCaption.Text);
        SetButtonAccessibility(DoneButton, DoneCaption.Text);
        SetButtonAccessibility(AppearanceButton, _localizationService.T("QuickCapture.Detail.Appearance"));
        SetButtonAccessibility(AddAttachmentButton, _localizationService.T("QuickCapture.AddFile"));
        SetButtonAccessibility(CopyButton, _localizationService.T("Common.Copy"));
        PopoutAttachmentStrip.RemoveAutomationName = _localizationService.T("QuickCapture.Detail.RemoveAttachment");
    }

    private string ResolveWindowTitle(QuickCaptureItem item)
    {
        if (!string.IsNullOrWhiteSpace(item.Title))
        {
            return item.Title.Trim();
        }

        string plain = item.ContentFormat == TextContentFormat.Markdown
            ? _markdownService.ToPlainText(item.Body ?? string.Empty)
            : (item.Body ?? string.Empty);
        string? firstLine = plain
            .Replace("\r\n", "\n", StringComparison.Ordinal)
            .Split('\n')
            .Select(line => line.Trim())
            .FirstOrDefault(line => line.Length > 0);
        if (string.IsNullOrWhiteSpace(firstLine))
        {
            return _localizationService.T("QuickCapture.Name");
        }

        return firstLine.Length > 36 ? $"{firstLine[..36]}…" : firstLine;
    }

    private void UpdateAlwaysOnTopVisual()
    {
        bool pinnedTop = IsAlwaysOnTop;
        AlwaysOnTopIcon.IsPinned = pinnedTop;
        string tooltip = _localizationService.T(pinnedTop
            ? "QuickCapture.UnpinOnTop"
            : "QuickCapture.PinOnTop");
        SetButtonAccessibility(AlwaysOnTopButton, tooltip);
    }

    private static void SetButtonAccessibility(Button button, string text)
    {
        AutomationProperties.SetName(button, text);
        ToolTipService.SetToolTip(button, text);
    }

    private void ApplyMaterialSurface()
    {
        bool isDark = RootGrid.ActualTheme == ElementTheme.Dark;
        ContentMaterialSurface.Background =
            _materialBrushCache.GetSurfaceBrush(_appearancePreset, isDark) ??
            NeutralInteractionBrush.ResolveThemedResource("CardBackgroundFillColorDefaultBrush", RootGrid) ??
            new SolidColorBrush(Colors.Transparent);
    }

    private void RefreshPresentation()
    {
        if (_isClosed)
        {
            return;
        }

        if (_isQuickJotMode)
        {
            EditButton.Visibility = Visibility.Collapsed;
            DoneButton.Visibility = Visibility.Collapsed;
            CopyButton.Visibility = Visibility.Collapsed;
            AddAttachmentButton.Visibility = Visibility.Visible;
            QuickJotSaveButton.Visibility = Visibility.Visible;
            PopoutMarkdownView.Visibility = Visibility.Collapsed;
            PopoutMarkdownEditor.Visibility = Visibility.Visible;
            PopoutMarkdownEditor.ShowFormattingToolbar = _contentFormat == TextContentFormat.Markdown;
            StatusTimestampText.Text = _pendingQuickJotAttachments.Count > 0
                ? $"📎 {_pendingQuickJotAttachments.Count}"
                : string.Empty;
            RefreshAttachments();
            return;
        }

        QuickJotSaveButton.Visibility = Visibility.Collapsed;
        EditButton.Visibility = !_isEditing ? Visibility.Visible : Visibility.Collapsed;
        DoneButton.Visibility = _isEditing ? Visibility.Visible : Visibility.Collapsed;
        AddAttachmentButton.Visibility = _isEditing ? Visibility.Visible : Visibility.Collapsed;
        CopyButton.Visibility = Visibility.Visible;

        string currentBody = _isEditing
            ? PopoutMarkdownEditor.Text
            : (_item?.Body ?? string.Empty);
        bool hasPrimaryImage = _item?.Type == QuickCaptureItemType.Image &&
                               _item.SourceKind is QuickCaptureSourceKind.Clipboard or QuickCaptureSourceKind.Image &&
                               !string.IsNullOrWhiteSpace(_item.ImagePath) &&
                               File.Exists(_item.ImagePath);
        bool showText = _isEditing ||
                        !hasPrimaryImage ||
                        (!string.IsNullOrWhiteSpace(currentBody) &&
                         !string.Equals(currentBody.Trim(), "Image", StringComparison.OrdinalIgnoreCase));

        PrimaryImageHost.Visibility = hasPrimaryImage ? Visibility.Visible : Visibility.Collapsed;
        PrimaryImageRow.Height = hasPrimaryImage
            ? new GridLength(showText ? 2 : 1, GridUnitType.Star)
            : new GridLength(0);
        BodyRow.Height = showText ? new GridLength(1, GridUnitType.Star) : new GridLength(0);

        PopoutMarkdownView.Markdown = currentBody;
        PopoutMarkdownView.ContentFormat = _contentFormat;
        PopoutMarkdownView.AreTaskListsInteractive = _contentFormat == TextContentFormat.Markdown;
        PopoutMarkdownView.Visibility = !_isEditing && showText ? Visibility.Visible : Visibility.Collapsed;

        PopoutMarkdownEditor.ShowFormattingToolbar = _contentFormat == TextContentFormat.Markdown;
        PopoutMarkdownEditor.Visibility = _isEditing && showText ? Visibility.Visible : Visibility.Collapsed;

        if (_item is not null)
        {
            StatusTimestampText.Text = _localizationService.Format(
                "QuickCapture.Detail.Created",
                _item.CreatedAt.ToLocalTime().ToString("yyyy/M/d HH:mm", System.Globalization.CultureInfo.InvariantCulture));
        }

        _ = LoadPrimaryImageAsync(hasPrimaryImage ? _item!.ImagePath : null);
    }

    private void RefreshAttachments()
    {
        IReadOnlyList<TodoAttachmentViewModel> attachments = _isQuickJotMode
            ? _pendingQuickJotAttachments
                .Select(file => new TodoAttachmentViewModel(new TodoAttachment
                {
                    FilePath = file.Path,
                    DisplayName = file.DisplayName,
                    Type = AttachmentStorageService.GetAttachmentType(file.Path)
                }))
                .ToArray()
            : (_item?.Attachments ?? [])
                .Select(att => new TodoAttachmentViewModel(att, TodoAttachmentViewModel.QuickCapturePreviewCacheScope))
                .ToArray();

        PopoutAttachmentStrip.ItemsSource = attachments.Cast<object>().ToArray();
        PopoutAttachmentStrip.CanRemove = _isEditing;
        PopoutAttachmentStrip.Visibility = attachments.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private async Task LoadPrimaryImageAsync(string? path)
    {
        long version = ++_imageLoadVersion;
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            PrimaryImage.Source = null;
            return;
        }

        try
        {
            using var stream = DeskBox.Platform.ClipboardStorageFileOps.OpenReadRandomAccessStream(path);
            var bitmap = new BitmapImage { DecodePixelWidth = ImageDecodeWidth };
            await bitmap.SetSourceAsync(stream);
            if (!_isClosed && version == _imageLoadVersion)
            {
                PrimaryImage.Source = bitmap;
            }
        }
        catch
        {
            if (!_isClosed && version == _imageLoadVersion)
            {
                PrimaryImage.Source = null;
            }
        }
    }

    private string? ResolveAttachmentPath(string attachmentId) =>
        _item?.Attachments.FirstOrDefault(att =>
            string.Equals(att.Id, attachmentId, StringComparison.Ordinal))?.FilePath;

    private void SetEditorText(string value)
    {
        PopoutMarkdownEditor.ResetPasteTarget();
        _suppressEditorChanges = true;
        try
        {
            PopoutMarkdownEditor.Text = value ?? string.Empty;
        }
        finally
        {
            _suppressEditorChanges = false;
        }
    }

    private void EditButton_Click(object sender, RoutedEventArgs e)
    {
        BeginEditing(GetPreviewVerticalScrollRatio());
    }

    private void ReaderEditorHost_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        if (_isClosed || _isEditing || _item is null)
        {
            return;
        }

        double ratio = ComputeReaderClickProportionalRatio(e);
        e.Handled = true;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (!_isClosed)
            {
                _ = BeginEditing(ratio);
            }
        });
    }

    private bool BeginEditing(double? proportionalVerticalRatio = null)
    {
        if (_isEditing || _item is null)
        {
            return false;
        }

        _contentFormat = _item.ContentFormat;
        _editSourceBody = _item.Body;
        SetEditorText(_item.Body);
        _isEditing = true;
        RefreshAttachments();
        RefreshPresentation();
        DispatcherQueue.TryEnqueue(() =>
        {
            if (!_isClosed && _isEditing)
            {
                if (proportionalVerticalRatio is double ratio)
                {
                    PopoutMarkdownEditor.FocusEditorAtProportionalPosition(ratio);
                }
                else
                {
                    PopoutMarkdownEditor.FocusEditor(moveCaretToEnd: false);
                }
            }
        });
        return true;
    }

    private double ComputeReaderClickProportionalRatio(DoubleTappedRoutedEventArgs e)
    {
        try
        {
            ScrollViewer? sv = FindVisualDescendant<ScrollViewer>(PopoutMarkdownView);
            double clickY = Math.Max(0, e.GetPosition(PopoutMarkdownView).Y);
            if (sv is not null && sv.ExtentHeight > 1)
            {
                return Math.Clamp((sv.VerticalOffset + clickY) / sv.ExtentHeight, 0.0, 1.0);
            }

            if (PopoutMarkdownView.ActualHeight > 1)
            {
                return Math.Clamp(clickY / PopoutMarkdownView.ActualHeight, 0.0, 1.0);
            }
        }
        catch
        {
        }

        return 0.0;
    }

    private double GetPreviewVerticalScrollRatio()
    {
        if (FindVisualDescendant<ScrollViewer>(PopoutMarkdownView) is { ScrollableHeight: > 0 } sv)
        {
            return Math.Clamp(sv.VerticalOffset / sv.ScrollableHeight, 0.0, 1.0);
        }

        return 0.0;
    }

    private void RestorePreviewVerticalScrollRatio(double ratio)
    {
        double clamped = double.IsFinite(ratio) ? Math.Clamp(ratio, 0.0, 1.0) : 0.0;
        if (clamped <= 0)
        {
            return;
        }

        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            if (_isClosed || _isEditing)
            {
                return;
            }

            if (FindVisualDescendant<ScrollViewer>(PopoutMarkdownView) is { ScrollableHeight: > 0 } sv)
            {
                sv.ChangeView(null, clamped * sv.ScrollableHeight, null, disableAnimation: true);
            }
        });
    }

    private static T? FindVisualDescendant<T>(DependencyObject? root) where T : DependencyObject
    {
        if (root is null)
        {
            return null;
        }

        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            DependencyObject child = VisualTreeHelper.GetChild(root, i);
            if (child is T typed)
            {
                return typed;
            }

            if (FindVisualDescendant<T>(child) is { } nested)
            {
                return nested;
            }
        }

        return null;
    }

    private async void DoneButton_Click(object sender, RoutedEventArgs e)
    {
        await SaveAsync(completeEditing: true);
    }

    private async void QuickJotSaveButton_Click(object sender, RoutedEventArgs e)
    {
        await CommitQuickJotAndCloseAsync();
    }

    private void AlwaysOnTopButton_Click(object sender, RoutedEventArgs e)
    {
        SetAlwaysOnTop(!IsAlwaysOnTop);
    }

    private void AppearanceButton_Click(object sender, RoutedEventArgs e)
    {
        var flyout = new MenuFlyout { ShouldConstrainToRootBounds = false };
        foreach ((QuickCaptureAppearancePreset preset, string key) in new[]
                 {
                     (QuickCaptureAppearancePreset.Default, "QuickCapture.Material.Default"),
                     (QuickCaptureAppearancePreset.Paper, "QuickCapture.Material.Paper"),
                     (QuickCaptureAppearancePreset.StickyYellow, "QuickCapture.Material.Yellow"),
                     (QuickCaptureAppearancePreset.Rose, "QuickCapture.Material.Rose"),
                     (QuickCaptureAppearancePreset.Mint, "QuickCapture.Material.Mint"),
                     (QuickCaptureAppearancePreset.MistBlue, "QuickCapture.Material.Blue")
                 })
        {
            var menuItem = new ToggleMenuFlyoutItem
            {
                Text = _localizationService.T(key),
                IsChecked = _appearancePreset == preset
            };
            menuItem.Click += async (_, _) =>
            {
                _appearancePreset = preset;
                ApplyMaterialSurface();
                if (!_isQuickJotMode && _item is not null)
                {
                    _hasUnsavedChanges = true;
                    await SaveAsync(completeEditing: false);
                }
            };
            flyout.Items.Add(menuItem);
        }

        flyout.ShowAt(AppearanceButton);
    }

    private async void CopyButton_Click(object sender, RoutedEventArgs e)
    {
        if (_item is null)
        {
            return;
        }

        string text = _isEditing ? PopoutMarkdownEditor.Text : _item.Body;
        if (string.IsNullOrWhiteSpace(text))
        {
            return;
        }

        try
        {
            var pkg = new DataPackage();
            pkg.SetText(text);
            if (!await Platform.ClipboardAccess.TryWriteAsync(pkg)) return;
            DeskBoxClipboardWriteScope.MarkWrite(text: text);
            if (_isClosed) return;
        }
        catch (Exception ex)
        {
            App.Log($"[QuickCapturePopout] Copy failed: {ex.Message}");
            return;
        }

        int token = ++_copyFeedbackVersion;
        CopyButtonIcon.Glyph = "\uE73E";
        await Task.Delay(CopyFeedbackDurationMs);
        if (!_isClosed && token == _copyFeedbackVersion)
        {
            CopyButtonIcon.Glyph = "\uE8C8";
        }
    }

    private async void AddAttachmentButton_Click(object sender, RoutedEventArgs e)
    {
        var current = CaptureAttachmentTarget();
        if (!current()) return;
        try
        {
            IReadOnlyList<string> picked = await FileOpenPickerService.PickMultipleFilesAsync(
                _hWnd,
                [],
                PickerLocationId.Desktop);
            if (!current()) return;
            DroppedFilePath[] files = picked
                .Where(path => !string.IsNullOrWhiteSpace(path) && File.Exists(path))
                .Select(path => new DroppedFilePath(path, Path.GetFileName(path), ForceManagedCopy: false))
                .ToArray();
            if (files.Length == 0)
            {
                return;
            }

            await AttachDroppedFilesAsync(files, current);
        }
        catch (Exception ex)
        {
            App.Log($"[QuickCapturePopout] Add attachment failed: {ex.Message}");
        }
    }

    private Func<bool> CaptureAttachmentTarget()
    {
        var id = _itemId;
        var editing = _isEditing;
        var session = PopoutMarkdownEditor.PasteSession;
        return () => !_isClosed && !_quickJotCommitted && id == _itemId &&
            editing == _isEditing && session == PopoutMarkdownEditor.PasteSession;
    }

    private async Task<bool> AttachDroppedFilesAsync(IReadOnlyList<DroppedFilePath> files, Func<bool>? stillEditing = null)
    {
        stillEditing ??= CaptureAttachmentTarget();
        if (files.Count == 0 || !stillEditing()) return false;

        if (_isQuickJotMode)
        {
            if (!await QuickCapturePaste.AppendToDraftAsync(_pendingQuickJotAttachments, files, null, stillEditing))
                return false;
            RefreshAttachments();
            RefreshPresentation();
            return true;
        }

        if (_item is { } target)
        {
            bool copyLinked = SettingsService.NormalizeAttachmentStorageMode(
                _settingsService.Settings.QuickCapture.AttachmentStorageMode) == SettingsService.AttachmentStorageModeCopy;
            string[] regularPaths = files.Where(f => !f.ForceManagedCopy).Select(f => f.Path).ToArray();
            string[] managedPaths = files.Where(f => f.ForceManagedCopy).Select(f => f.Path).ToArray();
            QuickCaptureItem? updated = null;
            if (regularPaths.Length > 0)
            {
                updated = await _quickCaptureService.AddAttachmentsAsync(target.Id, regularPaths, copyLinked);
            }

            if (managedPaths.Length > 0)
            {
                try
                {
                    updated = await _quickCaptureService.AddAttachmentsAsync(target.Id, managedPaths, copyToManagedStorage: true) ?? updated;
                }
                finally
                {
                    QuickCapturePaste.Release(files);
                }
            }

            if (updated is not null && _item?.Id == target.Id && stillEditing())
            {
                _item = updated;
                RefreshAttachments();
                RefreshPresentation();
            }
            return updated is not null;
        }
        return false;
    }

    private void PopoutMarkdownEditor_EditorTextChanged(object? sender, EventArgs e)
    {
        if (_suppressEditorChanges || !_isEditing || _isQuickJotMode)
        {
            return;
        }

        _editorGeneration++;
        _hasUnsavedChanges = true;
        _autoSaveTimer.Stop();
        _autoSaveTimer.Start();
    }

    private async void AutoSaveTimer_Tick(DispatcherQueueTimer sender, object args)
    {
        sender.Stop();
        if (!_isClosed && !_isQuickJotMode && _hasUnsavedChanges)
        {
            try
            {
                await SaveAsync(completeEditing: false);
            }
            catch (Exception ex)
            {
                App.Log($"[QuickCapturePopout] Auto-save failed: {ex.Message}");
            }
        }
    }

    private async void PopoutMarkdownEditor_CommitRequested(object? sender, EventArgs e)
    {
        if (_isQuickJotMode)
        {
            await CommitQuickJotAndCloseAsync();
            return;
        }

        await SaveAsync(completeEditing: true);
    }

    private async void PopoutMarkdownEditor_CancelRequested(object? sender, EventArgs e)
    {
        if (_isQuickJotMode)
        {
            await CommitQuickJotAndCloseAsync();
            return;
        }

        if (_isEditing)
        {
            await SaveAsync(completeEditing: true);
        }
    }

    private async void PopoutMarkdownEditor_RichPasteRequested(
        object? sender, MarkdownClipboardPasteEventArgs e)
    {
        if (_isClosed || !_isEditing || sender is not MarkdownSourceEditor editor) return;
        var id = _itemId;
        var current = CaptureAttachmentTarget();

        var deferral = e.GetDeferral();
        try
        {
            using var paste = await QuickCapturePaste.ReadAttachmentsAsync(e.DataView);
            if (!current() || paste.IsEmpty) return;
            if (_isQuickJotMode)
            {
                if (!await paste.AppendToDraftAsync(_pendingQuickJotAttachments, current)) return;
                RefreshAttachments();
                RefreshPresentation();
            }
            else if (id is not null && _item?.Id == id)
            {
                if (paste.Image is { } png)
                {
                    var updated = await _quickCaptureService.AddImageBytesAttachmentAsync(id, png);
                    if (!current() || updated is null || updated.Id != id) return;
                    _item = updated;
                    RefreshAttachments();
                    RefreshPresentation();
                }
                else if (!await AttachDroppedFilesAsync(paste.Files, current)) return;
            }
            e.Handled = true;
        }
        catch (Exception ex)
        {
            App.Log($"[QuickCapturePopout] Rich paste failed hr=0x{ex.HResult:X8}");
            if (current()) PopoutWarning("Common.OperationFailedRetry");
        }
        finally { deferral.Complete(); }
    }

    private void PopoutTextRejected(object? sender, EventArgs e) => PopoutWarning("QuickCapture.BodyTooLong");

    private void PopoutWarning(string key) =>
        DesktopToastHudService.Shared.TryShow(new DesktopToastRequest("note-edit-error",
            _localizationService.T(key), DesktopToastSeverity.Warning, DesktopToastPriority.ContextualGuide), _settingsService);

    private void PresentConflict()
    {
        if (_isClosed) return;
        _conflictReceipt ??= new NoteSaveFeedback(PopoutReceiptHost, _localizationService.T("Common.Close"));
        _conflictReceipt.Show(_localizationService.T("Content.NoteConflict"),
            _localizationService.T("Content.SaveCopy"), () => _ = SaveConflictCopyAsync());
    }

    private async Task SaveConflictCopyAsync()
    {
        _autoSaveTimer.Stop();
        await _saveGate.WaitAsync();
        try
        {
            if (_isClosed || _item is null || !_isEditing || !_hasUnsavedChanges) return;
            string text = PopoutMarkdownEditor.ReadForSave(_editSourceBody);
            if (text.Length > QuickCaptureService.MaxItemBodyCharacters || string.IsNullOrWhiteSpace(text))
            {
                PopoutWarning(text.Length > QuickCaptureService.MaxItemBodyCharacters
                    ? "QuickCapture.BodyTooLong" : "QuickCapture.EmptyEdit");
                PresentConflict();
                return;
            }
            long generation = _editorGeneration;
            var copy = await _quickCaptureService.AddDetailedItemWithResultAsync(
                _item.Title, text, _appearancePreset, _contentFormat);
            if (_isClosed) return;
            if (!copy.Saved || copy.Item is null || generation != _editorGeneration ||
                text != PopoutMarkdownEditor.ReadForSave(_editSourceBody))
            {
                PresentConflict();
                return;
            }
            _hasUnsavedChanges = false;
            _isEditing = false;
            SetEditorText(string.Empty);
            await LoadItemAsync(initialLoad: false);
            if (!_isClosed) _conflictReceipt?.Show(_localizationService.T("Content.ConflictCopy"));
        }
        catch (Exception error)
        {
            App.Log($"[QuickCapturePopout] Could not create copy hr=0x{error.HResult:X8}");
            PresentConflict();
        }
        finally { _saveGate.Release(); }
    }

    private async Task PreserveClosingEditAsync(QuickCaptureItem snapshot, string text,
        QuickCaptureAppearancePreset appearance, TextContentFormat format)
    {
        try
        {
            var saved = await _quickCaptureService.UpdateItemDetailsWithResultAsync(
                snapshot.Id, snapshot.Title, text, appearance, format, _editSourceBody ?? snapshot.Body);
            if (!saved.Saved && saved.Conflict && text.Length <= QuickCaptureService.MaxItemBodyCharacters)
            {
                var copy = await _quickCaptureService.AddDetailedItemWithResultAsync(
                    snapshot.Title, text, appearance, format);
                PopoutWarning(copy.Saved ? "Content.ConflictCopy" : "Content.WriteFailed");
            }
            else if (!saved.Saved) PopoutWarning("Content.WriteFailed");
        }
        catch (Exception e) { App.Log($"[QuickCapturePopout] Closing edit failed hr=0x{e.HResult:X8}"); }
    }

    private async Task<bool> SaveAsync(bool completeEditing)
    {
        if (_isQuickJotMode || _item is null)
        {
            return false;
        }

        double? exitScrollRatio = completeEditing && _isEditing
            ? PopoutMarkdownEditor.GetVerticalScrollRatio()
            : null;

        _autoSaveTimer.Stop();
        await _saveGate.WaitAsync();
        try
        {
            long version = _editorGeneration;
            string body = _isEditing ? PopoutMarkdownEditor.ReadForSave(_editSourceBody) : _item.Body;
            if (_hasUnsavedChanges && string.IsNullOrWhiteSpace(body))
            {
                PopoutWarning("QuickCapture.EmptyEdit");
                return false;
            }
            if (!string.IsNullOrWhiteSpace(body))
            {
                QuickCaptureWriteResult result = await _quickCaptureService.UpdateItemDetailsWithResultAsync(
                    _item.Id,
                    _item.Title,
                    body,
                    _appearancePreset,
                    _contentFormat,
                    _editSourceBody ?? _item.Body);
                if (!result.Saved || result.Item is null)
                {
                    if (result.Conflict) PresentConflict();
                    else PopoutWarning(result.WasTruncated ? "QuickCapture.BodyTooLong" : "Content.WriteFailed");
                    return false;
                }
                _conflictReceipt?.Hide();
                _item = result.Item;
                _editSourceBody = result.Item.Body;
                _hasUnsavedChanges = _editorGeneration != version;
                if (_hasUnsavedChanges) return false;
            }

            if (completeEditing)
            {
                _isEditing = false;
                SetEditorText(string.Empty);
            }

            ApplyLocalizedText();
            ApplyMaterialSurface();
            RefreshAttachments();
            RefreshPresentation();
            if (exitScrollRatio is double ratio)
            {
                RestorePreviewVerticalScrollRatio(ratio);
            }

            return true;
        }
        catch (Exception ex)
        {
            App.Log($"[QuickCapturePopout] Save failed: {ex.Message}");
            return false;
        }
        finally
        {
            _saveGate.Release();
        }
    }

    internal Task PendingPersistence { get; private set; } = Task.CompletedTask;
    private bool _allowQuickJotClose;

    private void QuickJotClosing(AppWindow sender, AppWindowClosingEventArgs e)
    {
        if (_allowQuickJotClose || _shutdownFlushed || _isClosed) return;
        // Do not close the last editable copy before its write succeeds.
        e.Cancel = true;
        if (!_quickJotCommitted)
            DispatcherQueue.TryEnqueue(() =>
            {
                if (!_isClosed && !_shutdownFlushed) _ = CommitQuickJotAndCloseAsync();
            });
    }

    private Task CommitQuickJotAndCloseAsync() =>
        _quickJotCommitted || _isClosed ? PendingPersistence :
            PendingPersistence = CommitQuickJotCoreAsync();

    private async Task CommitQuickJotCoreAsync()
    {
        // A second Enter/Done while the write is pending must not dispose
        // the editor or its temporary attachments underneath that write.
        if (_quickJotCommitted) return;

        var returnFocus = _returnFocus;
        string body = PopoutMarkdownEditor.ReadForSave(null);
        DroppedFilePath[] filesSnapshot = _pendingQuickJotAttachments.ToArray();
        if (string.IsNullOrWhiteSpace(body) && filesSnapshot.Length == 0)
        {
            _quickJotCommitted = true;
            CloseAndRestorePreviousFocus(returnFocus);
            return;
        }

        _quickJotCommitted = true;
        PopoutMarkdownEditor.IsReadOnly = true;
        await _saveGate.WaitAsync();
        try
        {
            await PersistQuickJotPayloadCoreAsync(
                body,
                filesSnapshot,
                _appearancePreset,
                _contentFormat,
                createdItem =>
                {
                    _item = createdItem;
                    _itemId = createdItem.Id;
                });
            _pendingQuickJotAttachments.Clear();
            if (!_isClosed) SetEditorText(string.Empty);
        }
        catch (Exception ex)
        {
            if (_item is null)
            {
                if (_isClosed || _shutdownFlushed)
                {
                    await RecoverQuickJotAsync(body, filesSnapshot, _contentFormat, ex);
                    return;
                }
                _quickJotCommitted = false;
                PopoutMarkdownEditor.IsReadOnly = false;
                App.Log($"[QuickCapturePopout] Quick Jot retained hr=0x{ex.HResult:X8}");
                DesktopToastHudService.Shared.TryShow(new DesktopToastRequest(
                    "quick-jot-save-error", _localizationService.T("Common.OperationFailedRetry"),
                    DesktopToastSeverity.Warning, DesktopToastPriority.ContextualGuide), _settingsService);
                return;
            }
            else
            {
                // Primary item was already created before a secondary step failed;
                // keep _quickJotCommitted = true so OnWindowClosed does not create a duplicate card.
                _pendingQuickJotAttachments.Clear();
            }

            App.Log($"[QuickCapturePopout] Quick Jot commit failed: {ex.Message}");
        }
        finally
        {
            _saveGate.Release();
        }

        CloseAndRestorePreviousFocus(returnFocus);
    }

    private async Task PersistQuickJotPayloadCoreAsync(
        string body,
        IReadOnlyList<DroppedFilePath> filesSnapshot,
        QuickCaptureAppearancePreset appearance,
        TextContentFormat format,
        Action<QuickCaptureItem>? onItemCreated = null)
    {
        bool copyLinked = SettingsService.NormalizeAttachmentStorageMode(
            _settingsService.Settings.QuickCapture.AttachmentStorageMode) == SettingsService.AttachmentStorageModeCopy;
        var result = await _quickCaptureService.AddComposedItemAsync(
            null, body, appearance, format, false, filesSnapshot, copyLinked);
        if (!result.Saved || result.Item is null) throw new IOException("Quick Jot write failed.");
        onItemCreated?.Invoke(result.Item);
        QuickCapturePaste.Release(filesSnapshot);
    }

    private void CloseAndRestorePreviousFocus(QuickJotFocusReturn target)
    {
        if (_isClosed) return;
        nint beforeClose = Win32Helper.GetForegroundWindow();
        _allowQuickJotClose = true;
        try { Close(); }
        finally { _allowQuickJotClose = false; }
        if (target == _returnFocus) target.TryRestore(_hWnd, beforeClose, _isClosed);
    }

    private async void PopoutMarkdownView_TaskToggleRequested(
        object? sender,
        MarkdownTaskToggleRequestedEventArgs e)
    {
        if (_item is null ||
            _contentFormat != TextContentFormat.Markdown ||
            !_markdownService.TryToggleTask(_item.Body, e.TaskIndex, out string updated))
        {
            return;
        }

        QuickCaptureWriteResult res = await _quickCaptureService.UpdateItemDetailsWithResultAsync(
            _item.Id,
            _item.Title,
            updated,
            _appearancePreset,
            _contentFormat, _item.Body);
        if (res.Saved && res.Item is not null)
        {
            _item = res.Item;
            RefreshPresentation();
        }
    }

    private async void PopoutMarkdownView_AttachmentOpenRequested(
        object? sender,
        MarkdownAttachmentRequestedEventArgs e)
    {
        string? path = ResolveAttachmentPath(e.AttachmentId);
        if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
        {
            await LaunchAttachmentFileAsync(path);
        }
    }

    private async void PopoutAttachmentStrip_OpenRequested(object? sender, AttachmentTileEventArgs e)
    {
        if (File.Exists(e.Attachment.FilePath))
        {
            await LaunchAttachmentFileAsync(e.Attachment.FilePath);
        }
    }

    private async void PopoutAttachmentStrip_RemoveRequested(object? sender, AttachmentTileEventArgs e)
    {
        if (!_isEditing)
        {
            return;
        }

        if (_isQuickJotMode)
        {
            if (!_quickJotCommitted) QuickCapturePaste.Remove(_pendingQuickJotAttachments, e.Attachment.FilePath);
            RefreshPresentation();
            return;
        }

        if (_item is not null)
        {
            var current = CaptureAttachmentTarget();
            QuickCaptureItem? updated = await _quickCaptureService.DeleteAttachmentAsync(_item.Id, e.Attachment.Id);
            if (updated is not null && current())
            {
                _item = updated;
                RefreshAttachments();
                RefreshPresentation();
            }
        }
    }

    private async Task LaunchAttachmentFileAsync(string path)
    {
        try
        {
            _ = await ShellLaunchService.OpenPathAsync(path, _hWnd);
        }
        catch (Exception ex)
        {
            App.Log($"[QuickCapturePopout] Open attachment failed: {ex.Message}");
        }
    }

    internal static bool CanImportExternalDrop(DataPackageView? dataView)
    {
        if (dataView is null)
        {
            return false;
        }

        if (DeskBoxDragData.TryGetTodoDragItems(dataView) is { Count: > 0 })
        {
            return true;
        }

        return DeskBoxDragData.HasDroppedFiles(dataView) ||
               dataView.Contains(StandardDataFormats.WebLink) ||
               dataView.Contains(DeskBoxDragData.TextFormat) ||
               dataView.Contains(StandardDataFormats.Text);
    }

    private bool _isIntraWindowDragActive;

    private void OnIntraWindowDragStarting(UIElement sender, DragStartingEventArgs args)
    {
        _isIntraWindowDragActive = true;
    }

    private void OnIntraWindowDropCompleted(UIElement sender, DropCompletedEventArgs args)
    {
        _isIntraWindowDragActive = false;
    }

    private bool IsSelfNoteDrag(DataPackageView? dataView)
    {
        if (_isIntraWindowDragActive && Win32Helper.IsAnyMouseButtonDown())
        {
            return true;
        }

        if (_isIntraWindowDragActive && !Win32Helper.IsAnyMouseButtonDown())
        {
            _isIntraWindowDragActive = false;
        }

        if (dataView is null || string.IsNullOrWhiteSpace(_itemId))
        {
            return false;
        }

        IReadOnlyList<QuickCaptureItem>? draggedItems = DeskBoxDragData.TryGetQuickCaptureDragItems(dataView);
        return draggedItems is { Count: > 0 } &&
               draggedItems.All(entry => string.Equals(entry.Id, _itemId, StringComparison.Ordinal));
    }

    private void RootGrid_DragOver(object sender, DragEventArgs e)
    {
        if (IsSelfNoteDrag(e.DataView))
        {
            e.AcceptedOperation = DataPackageOperation.None;
            e.Handled = true;
            return;
        }

        if (DeskBoxDragData.TryGetTodoDragItems(e.DataView) is { Count: > 0 })
        {
            e.AcceptedOperation = DeskBoxDragData.ResolveInternalMetadataOperation(e.AllowedOperations);
            e.Handled = true;
            return;
        }

        if (DeskBoxDragData.HasDroppedFiles(e.DataView))
        {
            NativeFileOleSession.Current?.Observe(e.DataView, NativeFileOleSession.Host(RootGrid));
            e.AcceptedOperation = DeskBoxDragData.GetFileAssociationOperation(
                e.DataView,
                e.AllowedOperations);
            e.Handled = true;
            return;
        }

        if (e.DataView.Contains(StandardDataFormats.WebLink) ||
            e.DataView.Contains(DeskBoxDragData.TextFormat) ||
            e.DataView.Contains(StandardDataFormats.Text))
        {
            e.AcceptedOperation = DataPackageOperation.Copy;
            e.Handled = true;
        }
    }

    private async void RootGrid_Drop(object sender, DragEventArgs e)
    {
        if (IsSelfNoteDrag(e.DataView))
        {
            e.AcceptedOperation = DataPackageOperation.None;
            e.Handled = true;
            return;
        }

        if (!CanImportExternalDrop(e.DataView))
        {
            return;
        }

        e.Handled = true;
        var current = CaptureAttachmentTarget();
        if (NativeFileOleSession.Current != null)
        {
            string? original = _itemId;
            NativeFileOleSession.TryReceive(e, original ?? "quick-jot", NativeFileOleSession.Host(RootGrid),
                () => RootGrid.IsLoaded && current(),
                selection => AttachDroppedFilesAsync(selection.Files, current));
            return;
        }
        if (NativeFileOleSession.IsRetired(e)) return;
        DataPackageOperation allowedOperations = e.AllowedOperations;
        var deferral = e.GetDeferral();
        DroppedFileBatch? batch = null;
        try
        {
            e.AcceptedOperation = DataPackageOperation.None;
            if (!current()) return;
            if (DeskBoxDragData.TryGetTodoDragItems(e.DataView) is { Count: > 0 } todoItems)
            {
                var droppedAttachmentPaths = new List<DroppedFilePath>();
                var formattedBlocks = new List<string>();
                foreach (TodoItem todoItem in todoItems)
                {
                    (_, string formattedBody, _) = QuickCaptureTagParser.FormatTodoForQuickCapture(todoItem);
                    if (!string.IsNullOrWhiteSpace(formattedBody))
                    {
                        formattedBlocks.Add(formattedBody);
                    }

                    foreach (TodoAttachment att in todoItem.Attachments ?? [])
                    {
                        if (!string.IsNullOrWhiteSpace(att.FilePath) &&
                            (File.Exists(att.FilePath) || Directory.Exists(att.FilePath)))
                        {
                            droppedAttachmentPaths.Add(new DroppedFilePath(
                                att.FilePath,
                                string.IsNullOrWhiteSpace(att.DisplayName) ? Path.GetFileName(att.FilePath) : att.DisplayName,
                                ForceManagedCopy: false));
                        }
                    }
                }

                string combinedMarkdown = string.Join(Environment.NewLine + Environment.NewLine, formattedBlocks);
                await AppendDroppedTextToWindowAsync(combinedMarkdown, forceMarkdown: true);
                if (!current()) return;
                if (droppedAttachmentPaths.Count > 0 && !await AttachDroppedFilesAsync(droppedAttachmentPaths, current)) return;

                e.AcceptedOperation = DeskBoxDragData.ResolveInternalMetadataOperation(allowedOperations);
                return;
            }

            if (DeskBoxDragData.HasDroppedFiles(e.DataView))
            {
                batch = await DeskBoxDragData.TryGetDroppedFilesAsync(e.DataView);
                if (batch.SkippedCount > 0 || !current()) return;
                e.AcceptedOperation = await AttachDroppedFilesAsync(batch.Files, current)
                    ? DeskBoxDragData.GetFileAssociationDropCompletionOperation(
                        e.DataView,
                        allowedOperations,
                        "quick-capture-popout")
                    : DataPackageOperation.None;

                return;
            }

            string? droppedText = await DeskBoxDragData.TryGetTextAsync(e.DataView);
            if (current() && !string.IsNullOrWhiteSpace(droppedText))
            {
                await AppendDroppedTextToWindowAsync(droppedText, forceMarkdown: false);
                e.AcceptedOperation = DataPackageOperation.Copy;
                return;
            }

            e.AcceptedOperation = DataPackageOperation.None;
        }
        catch (Exception ex)
        {
            e.AcceptedOperation = DataPackageOperation.None;
            App.Log($"[QuickCapturePopout] Drop failed: {ex.Message}");
        }
        finally
        {
            batch?.Dispose();
            deferral.Complete();
        }
    }

    private async Task AppendDroppedTextToWindowAsync(string droppedText, bool forceMarkdown)
    {
        if (string.IsNullOrWhiteSpace(droppedText))
        {
            return;
        }

        if (_isQuickJotMode || _isEditing)
        {
            if (forceMarkdown)
            {
                _contentFormat = TextContentFormat.Markdown;
                PopoutMarkdownEditor.ShowFormattingToolbar = true;
            }

            TextBox tb = PopoutMarkdownEditor.SourceTextBox;
            string existing = tb.Text ?? string.Empty;
            string prefix = existing.Length > 0 && !existing.EndsWith('\r') && !existing.EndsWith('\n')
                ? MarkdownListContinuationHelper.DetectEditorNewline(existing) +
                  MarkdownListContinuationHelper.DetectEditorNewline(existing)
                : string.Empty;
            string insertion = prefix + droppedText.Trim();
            tb.Select(existing.Length, 0);
            tb.SelectedText = insertion;
            tb.Select((tb.Text ?? string.Empty).Length, 0);
            if (!_isQuickJotMode)
            {
                _hasUnsavedChanges = true;
                await SaveAsync(completeEditing: false);
            }

            return;
        }

        if (_item is not null)
        {
            string existing = _item.Body ?? string.Empty;
            string updatedBody = string.IsNullOrWhiteSpace(existing)
                ? droppedText.Trim()
                : string.Concat(existing.TrimEnd(), Environment.NewLine, Environment.NewLine, droppedText.Trim());
            TextContentFormat nextFormat = forceMarkdown ? TextContentFormat.Markdown : _contentFormat;
            QuickCaptureWriteResult res = await _quickCaptureService.UpdateItemDetailsWithResultAsync(
                _item.Id,
                _item.Title,
                updatedBody,
                _appearancePreset,
                nextFormat, existing);
            if (res.Saved && res.Item is not null)
            {
                _item = res.Item;
                _contentFormat = res.Item.ContentFormat;
                RefreshPresentation();
            }
        }
    }

    private async Task PersistTerminalQuickJotAsync(string body, DroppedFilePath[] files,
        QuickCaptureAppearancePreset appearance, TextContentFormat format)
    {
        try { await PersistQuickJotPayloadCoreAsync(body, files, appearance, format); }
        catch (Exception ex) { await RecoverQuickJotAsync(body, files, format, ex); }
    }

    private static async Task RecoverQuickJotAsync(string body, DroppedFilePath[] files,
        TextContentFormat format, Exception error)
    {
        App.Log($"[QuickCapturePopout] Closing quick jot failed hr=0x{error.HResult:X8} attachments={files.Length}");
        try
        {
            string directory = DeskBoxDataPathService.Current.RecoveryDirectory;
            await Task.Run(() => QuickJotRecovery.PreserveAsync(directory, body, format, files));
            App.Log("[QuickCapturePopout] Closing draft retained in the local quick-jot recovery directory.");
        }
        catch (Exception ex)
        {
            App.Log($"[QuickCapturePopout] Failed to retain closing draft hr=0x{ex.HResult:X8}. Kept staged files.");
        }
    }

    private async void RootGrid_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (DeskBox.Helpers.ImeCompositionGuard.IsImeCompositionKeyEvent(e))
        {
            return;
        }

        bool ctrl = Win32Helper.IsKeyPressed(VirtualKey.Control);
        bool shift = Win32Helper.IsKeyPressed(VirtualKey.Shift);
        if (_isQuickJotMode &&
            e.Key == VirtualKey.Enter &&
            !(IsEnterSavesActive && shift) &&
            SettingsService.ShouldSubmitEditorOnEnter(PopoutMarkdownEditor.EditorEnterBehavior, ctrl))
        {
            e.Handled = true;
            await CommitQuickJotAndCloseAsync();
            return;
        }

        if (e.Key == VirtualKey.Escape)
        {
            if (_isQuickJotMode)
            {
                e.Handled = true;
                await CommitQuickJotAndCloseAsync();
            }
            else if (_isEditing)
            {
                e.Handled = true;
                await SaveAsync(completeEditing: true);
            }
        }
    }

    private void RootGrid_PointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        if (!Win32Helper.IsKeyPressed(VirtualKey.Control))
        {
            return;
        }

        int delta = e.GetCurrentPoint(RootGrid).Properties.MouseWheelDelta;
        if (delta == 0)
        {
            return;
        }

        var qc = _settingsService.Settings.QuickCapture;
        double current = SettingsService.NormalizeTextSize(
            qc.QuickCaptureContentTextSize > 0
                ? qc.QuickCaptureContentTextSize
                : _settingsService.Settings.WidgetShell.TextSize);
        double next = SettingsService.NormalizeTextSize(current + (delta > 0 ? 1.0 : -1.0));
        if (Math.Abs(next - current) > 0.01)
        {
            qc.QuickCaptureContentTextSize = next;
            _settingsService.SaveDebounced();
        }

        e.Handled = true;
    }

    private void RootGrid_ActualThemeChanged(FrameworkElement sender, object args)
    {
        ApplyTitleBarColors();
        ApplyWindowChromeBorder();
        ApplyMaterialSurface();
    }

    private void ApplyWindowChromeBorder()
    {
        if (WindowsCompatibilityService.IsWindows11OrLater)
        {
            RootGrid.BorderThickness = new Thickness(0);
            RootGrid.BorderBrush = null;
            return;
        }

        RootGrid.BorderThickness = new Thickness(1);
        RootGrid.BorderBrush =
            NeutralInteractionBrush.ResolveThemedResource("SurfaceStrokeColorFlyoutBrush", RootGrid) ??
            NeutralInteractionBrush.ResolveThemedResource("CardStrokeColorDefaultBrush", RootGrid) ??
            new SolidColorBrush(Windows.UI.Color.FromArgb(0x66, 0x80, 0x80, 0x80));
    }

    private void ApplyTitleBarColors()
    {
        bool isDark = NeutralInteractionBrush.IsDarkTheme(RootGrid);
        Win32Helper.SetWindowTheme(_hWnd, isDark);
        WindowShellState.TryApplyExtendedTitleBarButtonColors(_appWindow, isDark, syncProcessWideWin10Resources: false);
    }

    private void AppWindow_Changed(AppWindow sender, AppWindowChangedEventArgs args)
    {
        if (_isClosed || _suppressBoundsTracking)
        {
            return;
        }

        if (args.DidPositionChange || args.DidSizeChange)
        {
            _boundsSaveTimer.Stop();
            _boundsSaveTimer.Start();
        }
    }

    private async void BoundsSaveTimer_Tick(DispatcherQueueTimer sender, object args)
    {
        sender.Stop();
        if (_isClosed || _suppressBoundsTracking)
        {
            return;
        }

        if (TryCaptureCurrentWindowBounds(out var bounds))
        {
            if (_isQuickJotMode)
            {
                QuickJotBoundsUpdated?.Invoke(bounds);
            }
            else if (!string.IsNullOrWhiteSpace(_itemId))
            {
                try
                {
                    await _quickCaptureService.UpdatePopoutBoundsAsync(
                        _itemId,
                        bounds.X,
                        bounds.Y,
                        bounds.Width,
                        bounds.Height);
                }
                catch (Exception ex)
                {
                    App.Log($"[QuickCapturePopout] Bounds auto-save failed: {ex.Message}");
                }
            }
        }
    }

    private bool TryCaptureCurrentWindowBounds(
        out (double X, double Y, double Width, double Height) bounds)
    {
        bounds = default;
        if (_hWnd == IntPtr.Zero || !Win32Helper.IsWindow(_hWnd))
        {
            return false;
        }

        if (_appWindow.Presenter is OverlappedPresenter
            {
                State: OverlappedPresenterState.Maximized or OverlappedPresenterState.Minimized
            })
        {
            return false;
        }

        Windows.Graphics.PointInt32 pos = _appWindow.Position;
        Windows.Graphics.SizeInt32 size = _appWindow.Size;
        if (size.Width <= 0 || size.Height <= 0)
        {
            return false;
        }

        double scale = Win32Helper.GetDpiScaleForWindow(_hWnd, RootGrid.XamlRoot);
        double normalizedScale = double.IsFinite(scale) && scale > 0 ? scale : 1.0;
        double logicalWidth = Math.Round(size.Width / normalizedScale, 1);
        double logicalHeight = Math.Round(size.Height / normalizedScale, 1);
        bounds = (pos.X, pos.Y, logicalWidth, logicalHeight);
        return true;
    }

    private void ResizeAndPosition(
        WindowId windowId,
        (double X, double Y, double Width, double Height)? savedBounds = null)
    {
        int desiredW = _isQuickJotMode ? QuickJotDesiredWidth : PopoutDesiredWidth;
        int desiredH = _isQuickJotMode ? QuickJotDesiredHeight : PopoutDesiredHeight;
        int minW = _isQuickJotMode ? QuickJotMinWidth : PopoutMinWidth;
        int minH = _isQuickJotMode ? QuickJotMinHeight : PopoutMinHeight;

        if (savedBounds is { } saved &&
            double.IsFinite(saved.X) &&
            double.IsFinite(saved.Y) &&
            double.IsFinite(saved.Width) &&
            double.IsFinite(saved.Height) &&
            saved.Width > 0 &&
            saved.Height > 0)
        {
            // Pass 1: locate target monitor from saved position (falling back to nearest valid monitor
            // if a previously used display was disconnected) and move there first so the HWND acquires
            // that monitor's DPI context.
            var targetPoint = new Windows.Graphics.PointInt32(
                (int)Math.Round(saved.X),
                (int)Math.Round(saved.Y));
            DisplayArea targetDisplay = DisplayArea.GetFromPoint(targetPoint, DisplayAreaFallback.Nearest);
            Windows.Graphics.RectInt32 targetWorkArea = targetDisplay.WorkArea;

            int pass1X = Math.Clamp(
                targetPoint.X,
                targetWorkArea.X,
                Math.Max(targetWorkArea.X, targetWorkArea.X + targetWorkArea.Width - minW));
            int pass1Y = Math.Clamp(
                targetPoint.Y,
                targetWorkArea.Y,
                Math.Max(targetWorkArea.Y, targetWorkArea.Y + targetWorkArea.Height - minH));
            _appWindow.Move(new Windows.Graphics.PointInt32(pass1X, pass1Y));

            // Pass 2: read target monitor DpiScale and size by logicalSize * scale, clamped to work area.
            double targetScale = Win32Helper.GetDpiScaleForWindow(_hWnd, RootGrid.XamlRoot);
            if (!double.IsFinite(targetScale) || targetScale <= 0)
            {
                targetScale = Win32Helper.GetDpiScaleForPoint(pass1X + 16, pass1Y + 16);
            }

            int logicalW = Math.Max(minW, (int)Math.Round(saved.Width));
            int logicalH = Math.Max(minH, (int)Math.Round(saved.Height));
            int finalWidth = Math.Clamp(
                ToPhysicalPixels(logicalW, targetScale),
                ToPhysicalPixels(minW, targetScale),
                Math.Max(ToPhysicalPixels(minW, targetScale), targetWorkArea.Width - ToPhysicalPixels(16, targetScale)));
            int finalHeight = Math.Clamp(
                ToPhysicalPixels(logicalH, targetScale),
                ToPhysicalPixels(minH, targetScale),
                Math.Max(ToPhysicalPixels(minH, targetScale), targetWorkArea.Height - ToPhysicalPixels(16, targetScale)));

            int finalX = Math.Clamp(
                targetPoint.X,
                targetWorkArea.X,
                Math.Max(targetWorkArea.X, targetWorkArea.X + targetWorkArea.Width - finalWidth));
            int finalY = Math.Clamp(
                targetPoint.Y,
                targetWorkArea.Y,
                Math.Max(targetWorkArea.Y, targetWorkArea.Y + targetWorkArea.Height - finalHeight));

            if (!_isQuickJotMode)
            {
                (finalX, finalY) = ApplyCascadeOffset(finalX, finalY, finalWidth, finalHeight, targetWorkArea);
            }

            _appWindow.MoveAndResize(new Windows.Graphics.RectInt32(finalX, finalY, finalWidth, finalHeight));
            return;
        }

        DisplayArea displayArea = DisplayArea.GetFromWindowId(windowId, DisplayAreaFallback.Primary);
        Windows.Graphics.RectInt32 workArea = displayArea.WorkArea;
        double scale = Win32Helper.GetDpiScaleForWindow(_hWnd, RootGrid.XamlRoot);

        int width = Math.Clamp(
            ToPhysicalPixels(desiredW, scale),
            ToPhysicalPixels(minW, scale),
            Math.Max(ToPhysicalPixels(minW, scale), workArea.Width - ToPhysicalPixels(48, scale)));
        int height = Math.Clamp(
            ToPhysicalPixels(desiredH, scale),
            ToPhysicalPixels(minH, scale),
            Math.Max(ToPhysicalPixels(minH, scale), workArea.Height - ToPhysicalPixels(48, scale)));

        int x = workArea.X + Math.Max(0, (workArea.Width - width) / 2);
        int y = _isQuickJotMode
            ? workArea.Y + Math.Max(0, (int)((workArea.Height - height) * 0.30))
            : workArea.Y + Math.Max(0, (workArea.Height - height) / 2);

        if (!_isQuickJotMode)
        {
            (x, y) = ApplyCascadeOffset(x, y, width, height, workArea);
        }

        _appWindow.MoveAndResize(new Windows.Graphics.RectInt32(x, y, width, height));
    }

    private (int X, int Y) ApplyCascadeOffset(
        int candidateX,
        int candidateY,
        int width,
        int height,
        Windows.Graphics.RectInt32 workArea)
    {
        if (_existingWindowPositions.Length == 0)
        {
            return (candidateX, candidateY);
        }

        int maxX = Math.Max(workArea.X, workArea.X + workArea.Width - width);
        int maxY = Math.Max(workArea.Y, workArea.Y + workArea.Height - height);
        int x = candidateX;
        int y = candidateY;

        for (int attempt = 0; attempt < 12; attempt++)
        {
            bool collides = false;
            foreach (Windows.Graphics.PointInt32 openPos in _existingWindowPositions)
            {
                if (Math.Abs(openPos.X - x) <= CascadeCollisionTolerancePixels &&
                    Math.Abs(openPos.Y - y) <= CascadeCollisionTolerancePixels)
                {
                    collides = true;
                    break;
                }
            }

            if (!collides)
            {
                break;
            }

            int nextX = x + CascadeOffsetPixels;
            int nextY = y + CascadeOffsetPixels;
            if (nextX > maxX || nextY > maxY)
            {
                nextX = workArea.X + CascadeOffsetPixels;
                nextY = workArea.Y + CascadeOffsetPixels;
            }

            x = Math.Clamp(nextX, workArea.X, maxX);
            y = Math.Clamp(nextY, workArea.Y, maxY);
        }

        return (x, y);
    }

    internal void FlushPendingEditsForShutdown(bool endingSession = false)
    {
        if (_shutdownFlushed)
        {
            return;
        }

        _shutdownFlushed = true;
        _autoSaveTimer.Stop();
        _boundsSaveTimer.Stop();

        string editorText = PopoutMarkdownEditor.ReadForSave(_editSourceBody);
        if (_isQuickJotMode)
        {
            if (_quickJotCommitted && (!endingSession || PendingPersistence.IsCompleted))
            {
                return;
            }

            string trimmed = _contentFormat == TextContentFormat.Markdown ? editorText : editorText.Trim();
            DroppedFilePath[] files = _pendingQuickJotAttachments.ToArray();
            if (string.IsNullOrWhiteSpace(trimmed) && files.Length == 0)
            {
                return;
            }

            var pending = _quickJotCommitted ? PendingPersistence : null;
            _quickJotCommitted = true;
            _pendingQuickJotAttachments.Clear();
            QuickCaptureAppearancePreset appearance = _appearancePreset;
            TextContentFormat format = _contentFormat;
            if (endingSession)
            {
                bool copy = SettingsService.NormalizeAttachmentStorageMode(
                    _settingsService.Settings.QuickCapture.AttachmentStorageMode) == SettingsService.AttachmentStorageModeCopy;
                PendingPersistence = new QuickCaptureEndSessionDraft(trimmed, appearance, format, files, CopyLinked: copy)
                    .PersistAsync(_quickCaptureService, pending);
            }
            else PendingPersistence = PersistTerminalQuickJotAsync(trimmed, files, appearance, format);
            return;
        }

        if (_hasUnsavedChanges && _item is { } item && !string.IsNullOrWhiteSpace(editorText))
        {
            _hasUnsavedChanges = false;
            PendingPersistence = endingSession
                ? new QuickCaptureEndSessionDraft(editorText, _appearancePreset, _contentFormat, [],
                    ItemId: item.Id, Title: item.Title, ExpectedBody: _editSourceBody ?? item.Body)
                    .PersistAsync(_quickCaptureService)
                : PreserveClosingEditAsync(item, editorText, _appearancePreset, _contentFormat);
        }
    }

    private static readonly Lock s_openWindowsGate = new();
    private static readonly HashSet<QuickCapturePopoutWindow> s_openWindows = [];

    internal static QuickCapturePopoutWindow? TryFindOpenByHandle(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero)
        {
            return null;
        }

        lock (s_openWindowsGate)
        {
            foreach (QuickCapturePopoutWindow candidate in s_openWindows)
            {
                if (!candidate._isClosed && candidate._hWnd == hwnd)
                {
                    return candidate;
                }
            }
        }

        return null;
    }

    internal async Task<bool> AcceptElevatedDroppedFilesAsync(
        IReadOnlyList<string> paths,
        bool forceManagedCopy = false)
    {
        if (_isClosed || paths.Count == 0)
        {
            return false;
        }

        DroppedFilePath[] files = paths
            .Where(static p => !string.IsNullOrWhiteSpace(p) && (File.Exists(p) || Directory.Exists(p)))
            .Select(p => new DroppedFilePath(
                p,
                Path.GetFileName(p.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)),
                ForceManagedCopy: forceManagedCopy))
            .ToArray();
        if (files.Length == 0)
        {
            return false;
        }

        return await AttachDroppedFilesAsync(files);
    }

    private void AllowElevatedLegacyFileDrops()
    {
        if (_hWnd == IntPtr.Zero || !Win32Helper.IsWindow(_hWnd))
        {
            return;
        }

        Win32Helper.AllowShellDragDropMessages(_hWnd);
        _ = Win32Helper.EnumChildWindows(
            _hWnd,
            static (childWindow, _) =>
            {
                Span<char> className = stackalloc char[128];
                int length = Win32Helper.GetClassName(childWindow, className);
                if (length > 0 && className[..length].SequenceEqual("Microsoft.UI.Content.DesktopChildSiteBridge"))
                {
                    Win32Helper.AllowShellDragDropMessageFilterOnly(childWindow);
                }

                return true;
            },
            IntPtr.Zero);
    }

    private void InstallMinimumSizeHook()
    {
        _isSubclassInstalled = Win32Helper.SetWindowSubclass(
            _hWnd,
            _windowSubclassProc,
            WindowSubclassId,
            UIntPtr.Zero);
        if (DragDropPermissionService.IsCurrentProcessElevatedCached())
        {
            AllowElevatedLegacyFileDrops();
        }
    }

    private void RemoveMinimumSizeHook()
    {
        if (!_isSubclassInstalled)
        {
            return;
        }

        Win32Helper.RemoveWindowSubclass(_hWnd, _windowSubclassProc, WindowSubclassId);
        _isSubclassInstalled = false;
    }

    private IntPtr WindowSubclassProc(
        IntPtr hWnd,
        uint message,
        UIntPtr wParam,
        IntPtr lParam,
        UIntPtr subclassId,
        UIntPtr refData)
    {
        if (message == Win32Helper.WM_DROPFILES)
        {
            IReadOnlyList<string> rawPaths = Win32Helper.GetDroppedFilePathsAndScreenPoint(
                (IntPtr)wParam,
                hWnd,
                out _,
                out _);
            IReadOnlyList<string> stagedPaths =
                DropStagingFileOps.StageExternalTempDropPathsWithOrigins(
                    rawPaths,
                    hasShellIdList: false,
                    out _,
                    out bool stagedAny,
                    out _);
            if (stagedPaths.Count > 0)
            {
                _ = DispatcherQueue.TryEnqueue(async () =>
                {
                    try
                    {
                        await AcceptElevatedDroppedFilesAsync(stagedPaths, forceManagedCopy: stagedAny);
                    }
                    finally
                    {
                        if (!_isQuickJotMode && !stagedAny)
                        {
                            DropStagingFileOps.CleanupConsumedStagedPaths(stagedPaths);
                        }
                    }
                });
            }

            return IntPtr.Zero;
        }

        if (message == 0x0210u /* WM_PARENTNOTIFY */ &&
            ((uint)wParam & 0xFFFFu) == 1u /* WM_CREATE */ &&
            DragDropPermissionService.IsCurrentProcessElevatedCached())
        {
            _ = DispatcherQueue.TryEnqueue(() =>
            {
                if (!_isClosed)
                {
                    AllowElevatedLegacyFileDrops();
                }
            });
        }

        if (message == WmGetMinMaxInfo && lParam != IntPtr.Zero)
        {
            int minW = _isQuickJotMode ? QuickJotMinWidth : PopoutMinWidth;
            int minH = _isQuickJotMode ? QuickJotMinHeight : PopoutMinHeight;
            return WindowShellState.ApplyMinTrackSizeWithWorkAreaClamp(
                hWnd,
                message,
                wParam,
                lParam,
                Win32Helper.GetDpiScaleForWindow(_hWnd, RootGrid.XamlRoot),
                minW,
                minH);
        }

        if (message == WmNcDestroy)
        {
            RemoveMinimumSizeHook();
        }

        return Win32Helper.DefSubclassProc(hWnd, message, wParam, lParam);
    }

    private void OnWindowClosed(object sender, WindowEventArgs args)
    {
        if (_isClosed)
        {
            return;
        }

        _isClosed = true;
        lock (s_openWindowsGate)
        {
            s_openWindows.Remove(this);
        }

        _autoSaveTimer.Stop();
        _autoSaveTimer.Tick -= AutoSaveTimer_Tick;
        _boundsSaveTimer.Stop();
        _boundsSaveTimer.Tick -= BoundsSaveTimer_Tick;

        // Capture all editor, dirty, attachment, and window-bounds state AND release title bar
        // extensions + XAML handlers synchronously BEFORE the first await!
        string editorText = PopoutMarkdownEditor.ReadForSave(_editSourceBody);
        string trimmedQuickJotText = _contentFormat == TextContentFormat.Markdown ? editorText : editorText.Trim();
        DroppedFilePath[] quickJotFiles = _pendingQuickJotAttachments.ToArray();
        bool shouldAutoSaveQuickJot =
            _isQuickJotMode &&
            !_quickJotCommitted &&
            (!string.IsNullOrWhiteSpace(trimmedQuickJotText) || quickJotFiles.Length > 0);
        if (shouldAutoSaveQuickJot)
        {
            _quickJotCommitted = true;
            _pendingQuickJotAttachments.Clear();
        }

        QuickCaptureItem? itemSnapshot = _item;
        string? itemIdSnapshot = _itemId;
        bool shouldSavePopoutEdit =
            !_isQuickJotMode &&
            _hasUnsavedChanges &&
            itemSnapshot is not null &&
            !string.IsNullOrWhiteSpace(editorText);
        if (shouldSavePopoutEdit)
        {
            _hasUnsavedChanges = false;
        }

        QuickCaptureAppearancePreset appearanceSnapshot = _appearancePreset;
        TextContentFormat formatSnapshot = _contentFormat;
        bool hasCapturedBounds = TryCaptureCurrentWindowBounds(out var capturedBounds);
        if (hasCapturedBounds && _isQuickJotMode)
        {
            QuickJotBoundsUpdated?.Invoke(capturedBounds);
        }

        WindowsCompatibilityService.ReleaseTitleBarExtensions(this, _appWindow);
        SystemBackdrop = null;
        _appWindow.Changed -= AppWindow_Changed;
        if (_isQuickJotMode) _appWindow.Closing -= QuickJotClosing;
        _localizationService.LanguageChanged -= OnLanguageChanged;
        _settingsService.SettingsChanged -= OnSettingsChanged;
        _quickCaptureService.Changed -= OnQuickCaptureChanged;
        RootGrid.ActualThemeChanged -= RootGrid_ActualThemeChanged;
        Closed -= OnWindowClosed;

        if (_readerDoubleTappedHandler is not null)
        {
            ReaderEditorHost.RemoveHandler(UIElement.DoubleTappedEvent, _readerDoubleTappedHandler);
            _readerDoubleTappedHandler = null;
        }

        RootGrid.DragStarting -= OnIntraWindowDragStarting;
        RootGrid.DropCompleted -= OnIntraWindowDropCompleted;
        PopoutMarkdownEditor.DragStarting -= OnIntraWindowDragStarting;
        PopoutMarkdownEditor.DropCompleted -= OnIntraWindowDropCompleted;
        PopoutMarkdownView.DragStarting -= OnIntraWindowDragStarting;
        PopoutMarkdownView.DropCompleted -= OnIntraWindowDropCompleted;

        PopoutMarkdownView.AttachmentOpenRequested -= PopoutMarkdownView_AttachmentOpenRequested;
        PopoutMarkdownView.TaskToggleRequested -= PopoutMarkdownView_TaskToggleRequested;
        PopoutMarkdownView.AttachmentResolver = null;
        PopoutMarkdownView.ReleaseVisualHandlers();

        PopoutMarkdownEditor.EditorTextChanged -= PopoutMarkdownEditor_EditorTextChanged;
        PopoutMarkdownEditor.TextTruncated -= PopoutTextRejected;
        PopoutMarkdownEditor.CommitRequested -= PopoutMarkdownEditor_CommitRequested;
        PopoutMarkdownEditor.CancelRequested -= PopoutMarkdownEditor_CancelRequested;
        PopoutMarkdownEditor.RichPasteRequested -= PopoutMarkdownEditor_RichPasteRequested;
        PopoutMarkdownEditor.ReleaseVisualHandlers();
        PopoutAttachmentStrip.OpenRequested -= PopoutAttachmentStrip_OpenRequested;
        PopoutAttachmentStrip.RemoveRequested -= PopoutAttachmentStrip_RemoveRequested;
        PopoutAttachmentStrip.ReleaseVisualHandlers();
        PrimaryImage.Source = null;

        RemoveMinimumSizeHook();
        _materialBrushCache.Clear();
        RootGrid.Children.Clear();
        try
        {
            Content = null;
        }
        catch (Exception ex)
        {
            App.LogVerbose($"[QuickCapturePopout] Content detach on close ignored: {ex.Message}");
        }

        WindowClosed?.Invoke(this, EventArgs.Empty);
        _ = PersistCloseStateAsync(
            shouldAutoSaveQuickJot,
            trimmedQuickJotText,
            quickJotFiles,
            shouldSavePopoutEdit,
            itemSnapshot,
            editorText,
            appearanceSnapshot,
            formatSnapshot,
            hasCapturedBounds,
            itemIdSnapshot,
            capturedBounds);
    }

    private async Task PersistCloseStateAsync(
        bool shouldAutoSaveQuickJot,
        string trimmedQuickJotText,
        DroppedFilePath[] quickJotFiles,
        bool shouldSavePopoutEdit,
        QuickCaptureItem? itemSnapshot,
        string editorText,
        QuickCaptureAppearancePreset appearanceSnapshot,
        TextContentFormat formatSnapshot,
        bool hasCapturedBounds,
        string? itemIdSnapshot,
        (double X, double Y, double Width, double Height) capturedBounds)
    {
        try
        {
            if (shouldAutoSaveQuickJot)
            {
                await PersistTerminalQuickJotAsync(
                    trimmedQuickJotText,
                    quickJotFiles,
                    appearanceSnapshot,
                    formatSnapshot);
            }
            else if (shouldSavePopoutEdit && itemSnapshot is not null)
            {
                await PreserveClosingEditAsync(itemSnapshot, editorText, appearanceSnapshot, formatSnapshot);
            }

            if (hasCapturedBounds && !_isQuickJotMode && !string.IsNullOrWhiteSpace(itemIdSnapshot))
            {
                await _quickCaptureService.UpdatePopoutBoundsAsync(
                    itemIdSnapshot,
                    capturedBounds.X,
                    capturedBounds.Y,
                    capturedBounds.Width,
                    capturedBounds.Height);
            }
        }
        catch (Exception ex)
        {
            App.Log($"[QuickCapturePopout] Close persistence failed: {ex.Message}");
        }
    }

    private static int ToPhysicalPixels(int logicalPixels, double scale)
    {
        double normalizedScale = double.IsFinite(scale) && scale > 0 ? scale : 1.0;
        return Math.Max(1, (int)Math.Round(logicalPixels * normalizedScale, MidpointRounding.AwayFromZero));
    }
}
