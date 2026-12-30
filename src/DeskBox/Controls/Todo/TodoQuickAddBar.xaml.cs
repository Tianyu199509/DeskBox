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
    private readonly EditorCompositionSession _composition = new();

    public TodoQuickAddBar()
    {
        InitializeComponent();
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public event EventHandler<bool>? SubmitRequested;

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

            _composition.Reset();
            _viewModel = value;
            if (_viewModel is not null)
            {
                _viewModel.PropertyChanged += ViewModel_PropertyChanged;
            }

            RaiseAllBindings();
        }
    }

    public Visibility CollapsedButtonVisibility =>
        _isComposerOpen ? Visibility.Collapsed : Visibility.Visible;

    public Visibility ExpandedCardVisibility =>
        _isComposerOpen ? Visibility.Visible : Visibility.Collapsed;

    public string InputText
    {
        get => _viewModel?.InputText ?? string.Empty;
        set
        {
            if (_composition.Active) return;
            if (_viewModel is not null && !string.Equals(_viewModel.InputText, value, StringComparison.Ordinal))
            {
                _viewModel.InputText = value;
            }
        }
    }

    public string PlaceholderText => _viewModel?.AddPlaceholderText ?? string.Empty;

    private bool HasDraft => _viewModel is { } vm &&
        (!string.IsNullOrWhiteSpace(vm.InputText) || vm.DraftImportant ||
         vm.DraftDueDate is not null || vm.DraftRecurrenceActive);

    public string CollapsedCardText => HasDraft
        ? _viewModel!.Localization.T("Search.Resume.Todo")
        : PlaceholderText;

    public string CollapsedActionGlyph => HasDraft ? "\uE70F" : "\uE710";

    public Visibility EmptyHintVisibility => _isComposerOpen || (HasDraft && _viewModel?.HasSearchQuery != true)
        ? Visibility.Collapsed : Visibility.Visible;

    private void RefreshEntryAction()
    {
        RaisePropertyChanged(nameof(CollapsedCardText));
        RaisePropertyChanged(nameof(CollapsedActionGlyph));
        RaisePropertyChanged(nameof(EmptyHintVisibility));
    }

    public bool CanSaveDraft => !string.IsNullOrWhiteSpace(_viewModel?.InputText)
        && _viewModel.ScheduleDraft.Current.Issue == Helpers.ScheduleIssue.None;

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

    public string CancelTooltipText => _viewModel?.CancelText ?? string.Empty;

    public string SaveTooltipText => _viewModel?.DetailSaveText ?? string.Empty;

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
            Bindings.Update();
        }
        if (InlineComposerTextBox is not null)
            _composition.Attach(InlineComposerTextBox, SynchronizeCommittedInput);
    }

    public void OpenComposer(bool focus = true)
    {
        EnsureInlineComposerRealized();
        UpdateSchedule();
        if (!_isComposerOpen)
        {
            _isComposerOpen = true;
            RaisePropertyChanged(nameof(EmptyHintVisibility));
            RaisePropertyChanged(nameof(IsComposerOpen));
            RaisePropertyChanged(nameof(CollapsedButtonVisibility));
            RaisePropertyChanged(nameof(ExpandedCardVisibility));
            if (focus) Helpers.WidgetEditorMotion.Reveal(InlineComposerCard);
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
        _composition.Reset();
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
            Helpers.WidgetEditorMotion.Reset(InlineComposerCard);
            _isComposerOpen = false;
            RaisePropertyChanged(nameof(IsComposerOpen));
            RaisePropertyChanged(nameof(CollapsedButtonVisibility));
            RaisePropertyChanged(nameof(ExpandedCardVisibility));
            RefreshEntryAction();
            RaisePropertyChanged(nameof(CanSaveDraft));
        }
    }

    private void SynchronizeCommittedInput(TextBox sender)
    {
        if (_isComposerOpen && !_composition.Active && sender == InlineComposerTextBox)
            InputText = sender.Text;
    }

    public void ReleaseVisualHandlers()
    {
        _composition.Detach();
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
                UpdateSchedule();
                RaisePropertyChanged(nameof(CanSaveDraft));
                break;
            case nameof(TodoWidgetViewModel.InputText):
                RaisePropertyChanged(nameof(InputText));
                RaisePropertyChanged(nameof(CanSaveDraft));
                if (!_isComposerOpen) RefreshEntryAction();
                break;
            case nameof(TodoWidgetViewModel.HasSearchQuery):
                RaisePropertyChanged(nameof(EmptyHintVisibility));
                break;
            case nameof(TodoWidgetViewModel.AddPlaceholderText):
                RaisePropertyChanged(nameof(PlaceholderText));
                RefreshEntryAction();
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
                if (!_isComposerOpen) RefreshEntryAction();
                break;
            case nameof(TodoWidgetViewModel.DraftDueDate):
            case nameof(TodoWidgetViewModel.DraftHasDueTime):
            case nameof(TodoWidgetViewModel.DraftDueDateText):
            case nameof(TodoWidgetViewModel.DraftDueDateActive):
                RaisePropertyChanged(nameof(DueDateTooltipText));
                RaisePropertyChanged(nameof(DueDateChipText));
                RaisePropertyChanged(nameof(DueDateChipVisibility));
                if (!_isComposerOpen) RefreshEntryAction();
                break;
            case nameof(TodoWidgetViewModel.DraftRecurrenceMode):
            case nameof(TodoWidgetViewModel.DraftRecurrenceText):
            case nameof(TodoWidgetViewModel.DraftRecurrenceTooltipText):
            case nameof(TodoWidgetViewModel.DraftRecurrenceActive):
                RaisePropertyChanged(nameof(RecurrenceTooltipText));
                RaisePropertyChanged(nameof(RecurrenceChipText));
                RaisePropertyChanged(nameof(RecurrenceChipVisibility));
                if (!_isComposerOpen) RefreshEntryAction();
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
        if (_composition.Ignores(e))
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
                if (!e.KeyStatus.WasKeyDown && !string.IsNullOrWhiteSpace(InlineComposerTextBox.Text))
                {
                    SynchronizeCommittedInput(InlineComposerTextBox);
                    if (_viewModel?.ScheduleDraft.Current.Issue != Helpers.ScheduleIssue.None &&
                        TodoSchedulePresenter.FocusChoice(TodoScheduleHost)) return;
                    SubmitRequested?.Invoke(this, false);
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
        if (TrySynchronizeForExpansion()) ExpandRequested?.Invoke(this, EventArgs.Empty);
    }

    internal bool TrySynchronizeForExpansion()
    {
        if (!_isComposerOpen || _composition.Active || InlineComposerTextBox is null) return false;
        SynchronizeCommittedInput(InlineComposerTextBox);
        return true;
    }

    private void InlineComposerCancelButton_Click(object sender, RoutedEventArgs e)
    {
        CloseComposer(clearDraft: true);
        EscapeUnfocusRequested?.Invoke(this, EventArgs.Empty);
    }

    private void InlineComposerSaveButton_Click(object sender, RoutedEventArgs e)
    {
        SynchronizeCommittedInput(InlineComposerTextBox);
        if (!_composition.Active && CanSaveDraft)
        {
            SubmitRequested?.Invoke(this, true);
        }
    }

    private void RaiseAllBindings()
    {
        RaisePropertyChanged(nameof(IsComposerOpen));
        RaisePropertyChanged(nameof(CollapsedButtonVisibility));
        RaisePropertyChanged(nameof(ExpandedCardVisibility));
        RaisePropertyChanged(nameof(InputText));
        RaisePropertyChanged(nameof(PlaceholderText));
        RefreshEntryAction();
        RaisePropertyChanged(nameof(CanSaveDraft));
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
