using DeskBox.Models;
using DeskBox.ViewModels;
using DeskBox.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.ApplicationModel.DataTransfer;

namespace DeskBox.Controls.WidgetContents;

public sealed partial class QuickCaptureSurfaceContent
{
    private ContentActionBar? _notesBar;
    private readonly ReadingPositions<QuickCaptureItemViewModel> _notePositions = new(row => row.Id);
    private int NoteScope => ViewModel.ShowArchived ? 2 : ViewModel.IsPinnedView ? 1 : 0;
    private ContentReceipt? _noteResult;
    private Grid NoteResultSlot => ListPage.Visibility == Visibility.Collapsed &&
        NoteDetailReceiptHost is { } host ? host : NoteReceiptHost;

    private ContentReceipt NoteResult => _noteResult ??= new ContentReceipt(NoteResultSlot, T("Common.Close"));
    private bool HasInlineDraft => !string.IsNullOrWhiteSpace(InlineComposerTextBox?.Text) || _pendingInlineAttachments.Count != 0;
    private bool UseNoteBar => Config.Metadata.GetValueOrDefault("QuickCapture.Header") != "Classic" &&
        ViewModel.TabBarVisibility == Visibility.Visible && ViewModel.RecordsTabVisibility == Visibility.Visible &&
        ViewModel.PinnedTabVisibility == Visibility.Visible;

    private void EmptyNoteAction_Click(object sender, RoutedEventArgs args)
    {
        if (ViewModel.HasSearchText || ViewModel.HasActiveFilter || ViewModel.RecordCount > 0)
        {
            ViewModel.CollapseSearch();
            ViewModel.ClearFilters();
            OpenNoteView(0);
            return;
        }
        var (title, body) = WidgetFirstRunGuideFactory.CreateQuickCaptureGuide(_localizationService);
        // Render the example as a reading preview, never insert it into the store.
        ContentActionBar.Example((FrameworkElement)sender, title,
            new MarkdownDocumentService().ToPlainText(body), ViewModel.AddNoteText, OpenInlineComposer);
    }

    private void UpdateInlineDestination()
    {
        if (InlineDestination is null || !_isInlineComposerOpen) return;
        bool pin = ViewModel.IsPinnedView && !ViewModel.ShowArchived;
        var tag = ViewModel.ShowArchived ? null : ViewModel.ActiveTagFilter;
        InlineDestination.Visibility = pin || tag is not null ? Visibility.Visible : Visibility.Collapsed;
        if (pin && InlinePinChoice.Visibility != Visibility.Visible) InlinePinChoice.IsChecked = true;
        InlinePinChoice.Visibility = pin ? Visibility.Visible : Visibility.Collapsed;
        InlinePinChoice.Content = ViewModel.PinnedTabText;
        ContentActionBar.Name(InlinePinChoice, T("QuickCapture.Pin"));
        if ((string?)InlineTagChoice.Tag != tag) InlineTagChoice.IsChecked = true;
        InlineTagChoice.Tag = tag;
        InlineTagChoice.Visibility = tag is null ? Visibility.Collapsed : Visibility.Visible;
        InlineTagLabel.Text = "#" + tag;
        if (tag is not null) ContentActionBar.Name(InlineTagChoice, InlineTagLabel.Text);
    }

    private async Task RevealSavedNoteAsync(string id)
    {
        var previous = (ViewModel.SelectedView, ViewModel.ActiveTagFilter, ViewModel.ShowArchived,
            ViewModel.SearchText, ViewModel.IsSearchExpanded);
        string? first = ItemsList.ItemsPanelRoot is ItemsStackPanel { FirstVisibleIndex: >= 0 } stack &&
            stack.FirstVisibleIndex < ViewModel.Items.Count ? ViewModel.Items[stack.FirstVisibleIndex].Id : null;
        await RevealItemAsync(id);
        if (_isDisposed) return;
        NoteResult.Show(T("QuickCapture.Saved"), T("Content.Back"), () => _ = RunAsync(async () =>
        {
            await NavigateBackFromDetailAsync();
            if (_isDisposed || _detailHasUnsavedChanges) return;
            ViewModel.SelectedView = previous.SelectedView;
            ViewModel.ActiveTagFilter = previous.ActiveTagFilter;
            ViewModel.ShowArchived = previous.ShowArchived;
            if (previous.IsSearchExpanded) ViewModel.ExpandSearch();
            ViewModel.SearchText = previous.SearchText;
            await ViewModel.RefreshItemsAsync();
            if (!_isDisposed && first is not null && ViewModel.Items.FirstOrDefault(i => i.Id == first) is { } anchor)
                ItemsList.ScrollIntoView(anchor, ScrollIntoViewAlignment.Leading);
        }));
    }

    private void RefreshNoteHeader()
    {
        if (_isDisposed || !IsLoaded || NoteActionHost is null) return;
        UpdateInlineDestination();
        bool compact = UseNoteBar;
        NoteLegacyHeader.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
        NoteActionHost.Visibility = compact ? Visibility.Visible : Visibility.Collapsed;
        UpdateInlineComposerPresentation();
        if (!compact) return;
        if (_notesBar is null)
        {
            _notesBar = new ContentActionBar(NoteActionHost, OpenNoteView, ExpandAndFocusSearch, NoteMenu, OpenInlineComposer);
            for (int i = 0; i < 2; i++)
            {
                var tab = _notesBar.Tab(i);
                tab.Tag = i == 0 ? "Records" : "Pinned";
                tab.AllowDrop = true;
                tab.DragOver += QuickCaptureTab_DragOver;
                tab.Drop += QuickCaptureTab_Drop;
            }
        }
        _notesBar.SetTabs(ViewModel.RecordsTabLabelText, ViewModel.PinnedTabLabelText, T("QuickCapture.ArchivedFilter"),
            ViewModel.ShowArchived ? 2 : ViewModel.IsPinnedView ? 1 : 0, ViewModel.SegmentTextSize,
            ViewModel.SearchPlaceholderText, T("Content.ViewMenu"), HasInlineDraft ? T("Content.ResumeDraft") : ViewModel.AddNoteText, HasInlineDraft);
    }

    private void OpenNoteView(int index) => _ = RunAsync(async () =>
    {
        await FlushPendingDetailSaveAsync();
        if (_isDisposed || _detailHasUnsavedChanges) return;
        if (index != NoteScope)
        {
            _notePositions.Leave(NoteScope, ItemsList, ViewModel.Items);
            _notePositions.Enter(index);
        }
        await SwitchViewAsync(index == 1 ? QuickCaptureViewMode.Pinned : QuickCaptureViewMode.Records);
        if (_isDisposed || _detailHasUnsavedChanges) return;
        if (ViewModel.ShowArchived != (index == 2))
        {
            ClearDetailForViewChange();
            ViewModel.ShowArchived = index == 2;
        }
        RefreshNoteHeader();
    });

    private void NoteMenu(FrameworkElement anchor)
    {
        var menu = new MenuFlyout();
        ContentActionBar.Command(menu, ViewModel.RecordsTabText, () => OpenNoteView(0), !ViewModel.ShowArchived && !ViewModel.IsPinnedView);
        ContentActionBar.Command(menu, ViewModel.PinnedTabText, () => OpenNoteView(1), ViewModel.IsPinnedView);
        ContentActionBar.Command(menu, T("QuickCapture.ArchivedFilter") + $"   {ViewModel.ArchivedCount}", () => OpenNoteView(2), ViewModel.ShowArchived);
        ContentActionBar.Command(menu, ViewModel.SearchPlaceholderText, ExpandAndFocusSearch);
        if (ViewModel.HasActiveFilter) ContentActionBar.Command(menu, T("Content.ClearFilter"), ViewModel.ClearFilters);
        if (ViewModel.AvailableTags.Count > 0)
        {
            menu.Items.Add(new MenuFlyoutSeparator());
            var tags = new MenuFlyoutSubItem { Text = T("QuickCapture.Tags") };
            foreach (var tag in ViewModel.AvailableTags)
            {
                var row = new MenuFlyoutItem { Text = "#" + tag };
                if (ViewModel.ActiveTagFilter == tag) row.Icon = new FontIcon { Glyph = "\uE73E", FontSize = 13 };
                row.Click += (_, _) => ViewModel.ToggleTagFilter(tag);
                tags.Items.Add(row);
            }
            menu.Items.Add(tags);
        }
        menu.Items.Add(new MenuFlyoutSeparator());
        ContentActionBar.Command(menu, T("Content.Density"), ViewModel.ToggleListDensity, ViewModel.DenseList);
        CaptureShortcutEditor.AddTo(menu, anchor, WidgetKind.QuickCapture, RelatedManager?.CaptureHotkeys, T);
        ContentActionBar.Command(menu, T("Content.ClassicHeader"), () =>
        {
            Config.Metadata["QuickCapture.Header"] = UseNoteBar ? "Classic" : "Compact";
            _settingsService.SaveDebounced();
            RefreshNoteHeader();
            RebuildFilterChipBar();
        }, !UseNoteBar);
        menu.ShowAt(anchor);
    }

    private void NoteLegacyHeader_ContextRequested(UIElement sender, Microsoft.UI.Xaml.Input.ContextRequestedEventArgs args)
    {
        args.Handled = true;
        NoteMenu(NoteLegacyHeader);
    }

    private string? _editBaseBody;
    private bool _blockAutoRetry;

    private void NotifySaveFailure()
    {
        _blockAutoRetry = true;
        var id = _detailItem?.Id;
        NoteResult.Show(T("Content.WriteFailed"), T("Content.Retry"), () =>
        {
            if (!_isDisposed && _isDetailEditing && id == _detailItem?.Id)
                _ = RunAsync(() => SaveDetailAsync(completeEditing: false));
        });
    }

    private void ShowNoteConflict()
    {
        _blockAutoRetry = true;
        var originalId = _detailItem?.Id;
        NoteResult.Show(T("Content.NoteConflict"), T("Content.SaveCopy"),
            () => _ = RunAsync(() => SaveConflictCopyAsync(originalId)));
    }

    private async Task SaveConflictCopyAsync(string? originalId)
    {
        if (_isDisposed || !_isDetailEditing || originalId is null || originalId != _detailItem?.Id) return;
        string body = DetailMarkdownEditor.ReadForSave(_editBaseBody);
        if (body.Length > QuickCaptureService.MaxItemBodyCharacters)
        {
            ShowLongNoteWarning(body);
            return;
        }
        long revision = _detailEditRevision;
        QuickCaptureWriteResult result;
        try
        {
            result = await ViewModel.AddDetailedItemWithResultAsync(
                _detailItem.Title, body, _detailAppearance, _detailContentFormat);
        }
        catch (Exception error)
        {
            App.Log($"[QuickCapture] Could not save a copy hr=0x{error.HResult:X8}");
            if (!_isDisposed) ShowNoteConflict();
            return;
        }
        if (_isDisposed || originalId != _detailItem?.Id) return;
        if (!result.Saved || result.Item is null || revision != _detailEditRevision ||
            body != DetailMarkdownEditor.ReadForSave(_editBaseBody))
        {
            ShowNoteConflict();
            return;
        }
        _detailSavedRevision = revision;
        _detailHasUnsavedChanges = false;
        _isDetailEditing = false;
        _blockAutoRetry = false;
        await RevealItemAsync(result.Item.Id);
        if (!_isDisposed) NoteResult.Show(T("Content.ConflictCopy"));
    }

    private void ShowLongNoteWarning(string body)
    {
        _blockAutoRetry = true;
        RaiseFeedback(T("QuickCapture.BodyTooLong"), WidgetFeedbackSeverity.Warning, "quick-body-too-long",
            T("Common.Copy"), async () =>
            {
                var package = new DataPackage { RequestedOperation = DataPackageOperation.Copy };
                package.SetText(body);
                if (await Platform.ClipboardAccess.TryWriteAsync(package)) DeskBoxClipboardWriteScope.MarkText(body);
                else NoteResult.Show(T("QuickCapture.CopyFailed"));
            });
    }

    private void NoteSaveNext_Click(object sender, RoutedEventArgs e) => _ = RunAsync(() => CommitInlineComposerAsync(true));

    private void NoteFormat_Click(object sender, RoutedEventArgs args)
    {
        var editor = InlineComposerTextBox;
        if (editor is null) return;
        int start = editor.SelectionStart, length = editor.SelectionLength;
        string original = editor.Text;
        var menu = new MenuFlyout();
        foreach (var (name, command) in new[]
        {
            ("Bold", MarkdownEditCommand.Bold), ("Heading", MarkdownEditCommand.Heading),
            ("Task", MarkdownEditCommand.Task), ("List", MarkdownEditCommand.List),
            ("Code", MarkdownEditCommand.Code)
        })
        {
            ContentActionBar.Command(menu, T("Markdown.Editor." + name), () =>
            {
                if (_isDisposed || editor.Text != original ||
                    !MarkdownEditCommandEngine.TryCreateEdit(original, start, length, command, out var edit)) return;
                editor.Focus(FocusState.Programmatic);
                editor.Select(edit.Start,edit.Length);
                editor.SelectedText = edit.Replacement;
                editor.Select(edit.SelectionStart,edit.SelectionLength);
            });
        }
        menu.ShowAt(NoteFormatButton);
    }
}
