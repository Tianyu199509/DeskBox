using System.ComponentModel;
using DeskBox.Platform;
using DeskBox.Services;
using DeskBox.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.System;

namespace DeskBox.Controls.Todo;

public sealed partial class TodoQuickAddBar : UserControl, INotifyPropertyChanged
{
    private TodoWidgetViewModel? _viewModel;
    private bool _isComposerOpen;

    public TodoQuickAddBar()
    {
        InitializeComponent();
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public event EventHandler? SubmitRequested;
    internal bool ContinueAfterSave { get; private set; }

    private void Submit(bool keepOpen)
    {
        if (_viewModel is null || InlineComposerTextBox is null ||
            Helpers.ImeCompositionGuard.IsActivelyComposing(InlineComposerTextBox)) return;
        // Text composition may have finished one dispatcher turn before x:Bind.
        if (_viewModel.InputText != InlineComposerTextBox.Text)
            _viewModel.InputText = InlineComposerTextBox.Text;
        if (!CanSaveDraft) return;
        ContinueAfterSave = keepOpen;
        SubmitRequested?.Invoke(this, EventArgs.Empty);
    }

    public event EventHandler? ExpandRequested;

    public event EventHandler? EscapeUnfocusRequested;

    public event EventHandler<FrameworkElement>? DueDateFlyoutRequested;

    public event EventHandler<FrameworkElement>? RecurrenceFlyoutRequested;

    public bool IsComposerOpen => _isComposerOpen;

    public TodoWidgetViewModel? ViewModel
    {
        get => _viewModel;
        set
        {
            if (ReferenceEquals(_viewModel, value))
            {
                return;
            }

            if (_viewModel is not null)
            {
                _viewModel.PropertyChanged -= ViewModel_PropertyChanged;
            }

            _viewModel = value;
            if (_viewModel is not null)
            {
                _viewModel.PropertyChanged += ViewModel_PropertyChanged;
            }

            RaiseAllBindings();
        }
    }

    private bool _hideEmptyEntry;
    internal void HideEmptyEntry(bool hidden)
    {
        if (_hideEmptyEntry == hidden) return;
        _hideEmptyEntry = hidden;
        RaisePropertyChanged(nameof(CollapsedButtonVisibility));
    }

    public Visibility CollapsedButtonVisibility =>
        _isComposerOpen || (_hideEmptyEntry && string.IsNullOrEmpty(_viewModel?.InputText))
            ? Visibility.Collapsed : Visibility.Visible;

    public Visibility ExpandedCardVisibility =>
        _isComposerOpen ? Visibility.Visible : Visibility.Collapsed;

    public string InputText
    {
        get => _viewModel?.InputText ?? string.Empty;
        set
        {
            if (InlineComposerTextBox is not null &&
                Helpers.ImeCompositionGuard.IsActivelyComposing(InlineComposerTextBox)) return;
            if (_viewModel is not null && !string.Equals(_viewModel.InputText, value, StringComparison.Ordinal))
            {
                _viewModel.InputText = value;
                RaisePropertyChanged(nameof(CanSaveDraft));
                RaisePropertyChanged(nameof(SaveButtonOpacity));
                RaisePropertyChanged(nameof(CollapsedCardText));
            }
        }
    }

    public string PlaceholderText => _viewModel?.AddPlaceholderText ?? string.Empty;

    public string CollapsedCardText
    {
        get
        {
            string draft = _viewModel?.InputText?.Trim() ?? string.Empty;
            if (string.IsNullOrEmpty(draft))
            {
                return PlaceholderText;
            }

            int newlineIndex = draft.IndexOfAny(['\r', '\n']);
            return newlineIndex >= 0 ? draft[..newlineIndex] : draft;
        }
    }

    public bool CanSaveDraft => !string.IsNullOrWhiteSpace(_viewModel?.InputText)
        && _viewModel.ScheduleDraft.Current.Issue == Helpers.ScheduleIssue.None;

    public double SaveButtonOpacity => CanSaveDraft ? 1.0 : 0.38;

    public double InputFontSize => _viewModel?.TextSize ?? SettingsService.DefaultTextSize;

    public double SecondaryFontSize => _viewModel?.SecondaryTextSize ?? (SettingsService.DefaultTextSize - 1);

    public string ImportantGlyph => _viewModel?.DraftImportantGlyph ?? "\uE734";

    public Visibility ImportantActiveVisibility => _viewModel?.DraftImportant == true
        ? Visibility.Visible
        : Visibility.Collapsed;

    public Visibility ImportantInactiveVisibility => _viewModel?.DraftImportant == true
        ? Visibility.Collapsed
        : Visibility.Visible;

    public string ImportantTooltipText => _viewModel?.DraftImportantTooltipText ?? string.Empty;

    public string DueDateTooltipText => _viewModel?.DraftDueDateText ?? string.Empty;

    public string DueDateChipText => _viewModel?.DraftDueDateActive == true
        ? _viewModel.DraftDueDateText
        : string.Empty;

    public Visibility DueDateChipVisibility => _viewModel?.DraftDueDateActive == true
        ? Visibility.Visible
        : Visibility.Collapsed;

    public string RecurrenceTooltipText => _viewModel?.DraftRecurrenceTooltipText ?? string.Empty;

    public string RecurrenceChipText => _viewModel?.DraftRecurrenceActive == true
        ? _viewModel.DraftRecurrenceText
        : string.Empty;

    public Visibility RecurrenceChipVisibility => _viewModel?.DraftRecurrenceActive == true
        ? Visibility.Visible
        : Visibility.Collapsed;

    public string ExpandTooltipText => _viewModel?.ExpandInputTooltipText ?? string.Empty;

    public string HintText => _viewModel?.QuickComposerHintText ?? string.Empty;

    public string CancelTooltipText => _viewModel?.Localization.T("Content.KeepDraft") ?? string.Empty;

    public string SaveTooltipText => _viewModel?.Localization.T("Common.Save") ?? string.Empty;
    public string ContinueText => _viewModel?.Localization.T("Content.SaveNext") ?? string.Empty;

    private void SaveNext_Click(object sender, RoutedEventArgs args) => Submit(keepOpen: true);

    private void KeepTextOnly_Click(object sender, RoutedEventArgs args)
    {
        if (_viewModel is not { } model) return;
        model.ScheduleDraft.SetDue(null, false);
        model.RefreshScheduleDraft();
        InlineComposerTextBox.Focus(FocusState.Programmatic);
    }

    public string ClearChipTooltipText => _viewModel?.ClearSearchText ?? string.Empty;

    public void FocusInput()
    {
        OpenComposer(focus: true);
    }

    private void EnsureInlineComposerRealized()
    {
        if (InlineComposerCard is null)
        {
            _ = FindName(nameof(InlineComposerCard));
            if (InlineComposerTextBox is not null)
                InlineComposerTextBox.TextCompositionEnded += ComposerCompositionEnded;
            Bindings.Update();
        }
    }

    public void OpenComposer(bool focus = true)
    {
        EnsureInlineComposerRealized();
        UpdateSchedule();
        if (!_isComposerOpen)
        {
            _isComposerOpen = true;
            RaisePropertyChanged(nameof(IsComposerOpen));
            RaisePropertyChanged(nameof(CollapsedButtonVisibility));
            RaisePropertyChanged(nameof(ExpandedCardVisibility));
        }

        if (focus && InlineComposerTextBox is not null)
        {
            DeskBox.Platform.InteractionBreadcrumbRecorder.Record("todo-quick-add", "open-composer");
            DeskBox.Helpers.ImeCompositionGuard.AttachAncestors(InlineComposerTextBox);
            DeskBox.Views.WidgetWindowBase.TryActivateOwnerForKeyboardInput(this, "todo-quick-add");
            if (DispatcherQueue is { } dispatcher)
            {
                dispatcher.TryEnqueue(() =>
                {
                    if (_isComposerOpen && InlineComposerTextBox is not null)
                    {
                        InlineComposerTextBox.Focus(FocusState.Programmatic);
                        InlineComposerTextBox.SelectionStart = InlineComposerTextBox.Text.Length;
                        InlineComposerTextBox.SelectionLength = 0;
                    }
                });
            }
            else
            {
                InlineComposerTextBox.Focus(FocusState.Programmatic);
                InlineComposerTextBox.SelectionStart = InlineComposerTextBox.Text.Length;
                InlineComposerTextBox.SelectionLength = 0;
            }
        }
    }

    public void CloseComposer(bool clearDraft)
    {
        if (clearDraft)
        {
            if (_viewModel is not null)
            {
                _viewModel.InputText = string.Empty;
                _viewModel.ResetDraftComposerState(clearMetadata: true);
            }
            else if (InlineComposerTextBox is not null)
            {
                InlineComposerTextBox.Text = string.Empty;
            }
        }

        if (_isComposerOpen)
        {
            _isComposerOpen = false;
            RaisePropertyChanged(nameof(IsComposerOpen));
            RaisePropertyChanged(nameof(CollapsedButtonVisibility));
            RaisePropertyChanged(nameof(ExpandedCardVisibility));
            RaisePropertyChanged(nameof(CollapsedCardText));
            RaisePropertyChanged(nameof(CanSaveDraft));
            RaisePropertyChanged(nameof(SaveButtonOpacity));
        }
    }

    private void ComposerCompositionEnded(TextBox sender, TextCompositionEndedEventArgs args)
    {
        var model = _viewModel;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_isComposerOpen && _viewModel == model && !Helpers.ImeCompositionGuard.IsActivelyComposing(sender))
                InputText = sender.Text;
        });
    }

    public void ReleaseVisualHandlers()
    {
        if (InlineComposerTextBox is not null)
            InlineComposerTextBox.TextCompositionEnded -= ComposerCompositionEnded;
        ViewModel = null;
    }

    private void UpdateSchedule()
    {
        if (_viewModel is not { } model || InlineComposerCard is null) return;
        TodoSchedulePresenter.Update(TodoScheduleHost, model.ScheduleDraft, model.Localization,
            model.SettingsService?.Settings.Todo, () =>
            {
                model.RefreshScheduleDraft();
                InlineComposerTextBox.Focus(FocusState.Programmatic);
            }, TodoSchedulePart.Quick);
        ManualDueSlot.Visibility = ManualRepeatSlot.Visibility =
            TodoScheduleHost.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
        var draft = model.ScheduleDraft.Current;
        string advice = draft.Issue switch
        {
            Helpers.ScheduleIssue.Conflict => model.Localization.T("Todo.Schedule.ConflictHelp"),
            Helpers.ScheduleIssue.Invalid => model.Localization.T("Todo.Schedule.InvalidHelp"),
            Helpers.ScheduleIssue.Choice or Helpers.ScheduleIssue.Vague => model.Localization.T("Todo.Schedule.ChoiceHelp"),
            _ when draft.Due.HasValue && draft.Source != draft.Title => model.Localization.Format("Todo.Schedule.TitlePreview", draft.Title),
            _ when model.SelectedFilter == TodoFilter.Today && !draft.Visible && !model.ScheduleDraft.CanChooseDate
                => model.Localization.T("Todo.Schedule.TodayDefault"),
            _ => model.QuickComposerHintText
        };
        if (draft.Issue == Helpers.ScheduleIssue.None && draft.Timed &&
            draft.ReminderPreview(model.SettingsService?.Settings.Todo, model.Localization) is { } preview)
            advice += " · " + preview;
        ScheduleAdvice.Visibility = Visibility.Visible;
        ScheduleExplanation.Text = advice;
        ToolTipService.SetToolTip(ScheduleExplanation,advice);
        KeepTextOnlyButton.Content = model.Localization.T("Todo.Schedule.KeepText");
        KeepTextOnlyButton.Visibility = draft.Issue != Helpers.ScheduleIssue.None ||
            (draft.Due.HasValue && draft.Source != draft.Title) ||
            (!draft.Visible && !model.ScheduleDraft.CanChooseDate && model.SelectedFilter == TodoFilter.Today && draft.Source.Length > 0)
            ? Visibility.Visible : Visibility.Collapsed;
        RaisePropertyChanged(nameof(ContinueText));
    }

    private void ViewModel_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case null:
            case "":
                RaiseAllBindings();
                break;
            case nameof(TodoWidgetViewModel.ScheduleDraft):
            case nameof(TodoWidgetViewModel.SelectedFilter):
                UpdateSchedule();
                RaisePropertyChanged(nameof(CanSaveDraft));
                RaisePropertyChanged(nameof(SaveButtonOpacity));
                break;
            case nameof(TodoWidgetViewModel.InputText):
                RaisePropertyChanged(nameof(CollapsedButtonVisibility));
                RaisePropertyChanged(nameof(InputText));
                RaisePropertyChanged(nameof(CanSaveDraft));
                RaisePropertyChanged(nameof(SaveButtonOpacity));
                RaisePropertyChanged(nameof(CollapsedCardText));
                break;
            case nameof(TodoWidgetViewModel.AddPlaceholderText):
                RaisePropertyChanged(nameof(PlaceholderText));
                RaisePropertyChanged(nameof(CollapsedCardText));
                break;
            case nameof(TodoWidgetViewModel.TextSize):
            case nameof(TodoWidgetViewModel.SecondaryTextSize):
                RaisePropertyChanged(nameof(InputFontSize));
                RaisePropertyChanged(nameof(SecondaryFontSize));
                break;
            case nameof(TodoWidgetViewModel.DraftImportant):
            case nameof(TodoWidgetViewModel.DraftImportantGlyph):
            case nameof(TodoWidgetViewModel.DraftImportantTooltipText):
                RaisePropertyChanged(nameof(ImportantGlyph));
                RaisePropertyChanged(nameof(ImportantActiveVisibility));
                RaisePropertyChanged(nameof(ImportantInactiveVisibility));
                RaisePropertyChanged(nameof(ImportantTooltipText));
                break;
            case nameof(TodoWidgetViewModel.DraftDueDate):
            case nameof(TodoWidgetViewModel.DraftHasDueTime):
            case nameof(TodoWidgetViewModel.DraftDueDateText):
            case nameof(TodoWidgetViewModel.DraftDueDateActive):
                RaisePropertyChanged(nameof(DueDateTooltipText));
                RaisePropertyChanged(nameof(DueDateChipText));
                RaisePropertyChanged(nameof(DueDateChipVisibility));
                break;
            case nameof(TodoWidgetViewModel.DraftRecurrenceMode):
            case nameof(TodoWidgetViewModel.DraftRecurrenceText):
            case nameof(TodoWidgetViewModel.DraftRecurrenceTooltipText):
            case nameof(TodoWidgetViewModel.DraftRecurrenceActive):
                RaisePropertyChanged(nameof(RecurrenceTooltipText));
                RaisePropertyChanged(nameof(RecurrenceChipText));
                RaisePropertyChanged(nameof(RecurrenceChipVisibility));
                break;
            case nameof(TodoWidgetViewModel.ExpandInputTooltipText):
                RaisePropertyChanged(nameof(ExpandTooltipText));
                break;
            case nameof(TodoWidgetViewModel.QuickComposerHintText):
            case nameof(TodoWidgetViewModel.EditorEnterBehavior):
                RaisePropertyChanged(nameof(HintText));
                break;
            case nameof(TodoWidgetViewModel.CancelText):
                RaisePropertyChanged(nameof(CancelTooltipText));
                break;
            case nameof(TodoWidgetViewModel.DetailSaveText):
                RaisePropertyChanged(nameof(SaveTooltipText));
                break;
            case nameof(TodoWidgetViewModel.ClearSearchText):
                RaisePropertyChanged(nameof(ClearChipTooltipText));
                break;
        }
    }

    private void AddTaskCardButton_Click(object sender, RoutedEventArgs e)
    {
        OpenComposer(focus: true);
    }

    private void InlineComposerTextBox_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        DeskBox.Views.WidgetWindowBase.TryActivateOwnerForKeyboardInput(this, "todo-quick-add");
        DeskBox.Helpers.ImeCompositionGuard.AttachAncestors(InlineComposerTextBox);
    }

    private void InlineComposerTextBox_PreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        // Ignore IME composition confirmation/cancellation key events (VK_PROCESSKEY = 229 + 95ms post-end grace).
        if (DeskBox.Helpers.ImeCompositionGuard.IsImeCompositionKeyEvent(e))
        {
            return;
        }

        if (e.Key == VirtualKey.Enter)
        {
            bool ctrl = Win32Helper.IsKeyPressed(VirtualKey.Control);
            bool shift = Win32Helper.IsKeyPressed(VirtualKey.Shift);
            string enterBehavior = _viewModel?.EditorEnterBehavior ?? SettingsService.EditorEnterBehaviorCtrlEnterSaves;

            if (!shift && (ctrl || SettingsService.ShouldSubmitEditorOnEnter(enterBehavior, ctrl)))
            {
                if (enterBehavior == SettingsService.EditorEnterBehaviorEnterSaves && ctrl)
                {
                    // In EnterSaves mode, Ctrl+Enter inserts a newline explicitly.
                    e.Handled = true;
                    InsertNewLineAtSelection();
                    return;
                }

                e.Handled = true;
                if (!string.IsNullOrWhiteSpace(InlineComposerTextBox.Text))
                {
                    if (_viewModel?.ScheduleDraft.Current.Issue != Helpers.ScheduleIssue.None &&
                        TodoSchedulePresenter.FocusChoice(TodoScheduleHost)) return;
                    if (!e.KeyStatus.WasKeyDown) Submit(keepOpen: true);
                }

                return;
            }

            if (enterBehavior == SettingsService.EditorEnterBehaviorEnterSaves && ctrl)
            {
                e.Handled = true;
                InsertNewLineAtSelection();
                return;
            }

            return;
        }

        if (e.Key == VirtualKey.Escape)
        {
            e.Handled = true;
            bool isEmpty = string.IsNullOrWhiteSpace(InlineComposerTextBox.Text) &&
                           _viewModel?.DraftImportant != true &&
                           _viewModel?.DraftDueDate is null &&
                           _viewModel?.DraftRecurrenceActive != true;
            CloseComposer(clearDraft: isEmpty);
            EscapeUnfocusRequested?.Invoke(this, EventArgs.Empty);
        }
    }

    private void InsertNewLineAtSelection()
    {
        string text = InlineComposerTextBox.Text ?? string.Empty;
        int start = Math.Clamp(InlineComposerTextBox.SelectionStart, 0, text.Length);
        int length = Math.Clamp(InlineComposerTextBox.SelectionLength, 0, text.Length - start);
        InlineComposerTextBox.Text = string.Concat(
            text.AsSpan(0, start),
            "\r",
            text.AsSpan(start + length));
        InlineComposerTextBox.SelectionStart = start + 1;
        InlineComposerTextBox.SelectionLength = 0;
    }

    private void QuickDueDateButton_Click(object sender, RoutedEventArgs e)
    {
        DueDateFlyoutRequested?.Invoke(this, QuickDueDateButton);
    }

    private void ClearDraftDueDateButton_Click(object sender, RoutedEventArgs e)
    {
        if (_viewModel is null)
        {
            return;
        }

        _viewModel.SetDraftDueDate(null, hasDueTime: false);
        FocusInput();
    }

    private void QuickRecurrenceButton_Click(object sender, RoutedEventArgs e)
    {
        RecurrenceFlyoutRequested?.Invoke(this, QuickRecurrenceButton);
    }

    private void ClearDraftRecurrenceButton_Click(object sender, RoutedEventArgs e)
    {
        if (_viewModel is null)
        {
            return;
        }

        _viewModel.SetDraftRecurrenceMode(DeskBox.Models.TodoRecurrenceMode.None);
        FocusInput();
    }

    private void QuickImportantButton_Click(object sender, RoutedEventArgs e)
    {
        if (_viewModel is null)
        {
            return;
        }

        _viewModel.DraftImportant = !_viewModel.DraftImportant;
        FocusInput();
    }

    private void ExpandToDetailButton_Click(object sender, RoutedEventArgs e)
    {
        CloseComposer(clearDraft: false);
        ExpandRequested?.Invoke(this, EventArgs.Empty);
    }

    private void InlineComposerCancelButton_Click(object sender, RoutedEventArgs e)
    {
        CloseComposer(clearDraft: string.IsNullOrWhiteSpace(InlineComposerTextBox?.Text));
        EscapeUnfocusRequested?.Invoke(this, EventArgs.Empty);
    }

    private void InlineComposerSaveButton_Click(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(InlineComposerTextBox.Text))
        {
            Submit(keepOpen: false);
        }
    }

    private void RaiseAllBindings()
    {
        RaisePropertyChanged(nameof(IsComposerOpen));
        RaisePropertyChanged(nameof(CollapsedButtonVisibility));
        RaisePropertyChanged(nameof(ExpandedCardVisibility));
        RaisePropertyChanged(nameof(InputText));
        RaisePropertyChanged(nameof(PlaceholderText));
        RaisePropertyChanged(nameof(CollapsedCardText));
        RaisePropertyChanged(nameof(CanSaveDraft));
        RaisePropertyChanged(nameof(SaveButtonOpacity));
        RaisePropertyChanged(nameof(InputFontSize));
        RaisePropertyChanged(nameof(SecondaryFontSize));
        RaisePropertyChanged(nameof(ImportantGlyph));
        RaisePropertyChanged(nameof(ImportantActiveVisibility));
        RaisePropertyChanged(nameof(ImportantInactiveVisibility));
        RaisePropertyChanged(nameof(ImportantTooltipText));
        RaisePropertyChanged(nameof(DueDateTooltipText));
        RaisePropertyChanged(nameof(DueDateChipText));
        RaisePropertyChanged(nameof(DueDateChipVisibility));
        RaisePropertyChanged(nameof(RecurrenceTooltipText));
        RaisePropertyChanged(nameof(RecurrenceChipText));
        RaisePropertyChanged(nameof(RecurrenceChipVisibility));
        RaisePropertyChanged(nameof(ExpandTooltipText));
        RaisePropertyChanged(nameof(HintText));
        RaisePropertyChanged(nameof(CancelTooltipText));
        RaisePropertyChanged(nameof(SaveTooltipText));
        RaisePropertyChanged(nameof(ClearChipTooltipText));
    }

    private void RaisePropertyChanged(string propertyName) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}
