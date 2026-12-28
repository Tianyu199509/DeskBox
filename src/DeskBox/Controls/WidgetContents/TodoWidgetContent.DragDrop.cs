using DeskBox.Services.DragDrop;
using System.ComponentModel;
using DeskBox.Services;
using DeskBox.Helpers;
using DeskBox.Models;
using DeskBox.ViewModels;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.ApplicationModel.DataTransfer;
using Windows.System;

namespace DeskBox.Controls.WidgetContents;

public sealed partial class TodoWidgetContent
{
    private void RedColorFilterButton_Click(object sender, RoutedEventArgs e)
    {
        SelectColorFilter(TodoColorFilter.Red);
    }

    private void OrangeColorFilterButton_Click(object sender, RoutedEventArgs e)
    {
        SelectColorFilter(TodoColorFilter.Orange);
    }

    private void YellowColorFilterButton_Click(object sender, RoutedEventArgs e)
    {
        SelectColorFilter(TodoColorFilter.Yellow);
    }

    private void GreenColorFilterButton_Click(object sender, RoutedEventArgs e)
    {
        SelectColorFilter(TodoColorFilter.Green);
    }

    private void BlueColorFilterButton_Click(object sender, RoutedEventArgs e)
    {
        SelectColorFilter(TodoColorFilter.Blue);
    }

    private void PurpleColorFilterButton_Click(object sender, RoutedEventArgs e)
    {
        SelectColorFilter(TodoColorFilter.Purple);
    }

    private void TealColorFilterButton_Click(object sender, RoutedEventArgs e)
    {
        SelectColorFilter(TodoColorFilter.Teal);
    }

    private void PinkColorFilterButton_Click(object sender, RoutedEventArgs e)
    {
        SelectColorFilter(TodoColorFilter.Pink);
    }

    private void ColorFilterButton_DragStarting(UIElement sender, DragStartingEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string colorMarker } ||
            TodoItem.NormalizeColorMarker(colorMarker) is null)
        {
            e.Cancel = true;
            return;
        }

        // 颜色是进程内状态，走字段直传：OLE 自定义格式只能异步读（Drop 里
        // 无 deferral 的 await 曾致丢/挂），且拖过桌面时会被 shell 逐格式
        // 探测（0x8000FFFF 崩溃向量）。镜像 _draggedTodoItemId 先例。
        _draggedColorMarker = colorMarker;
        e.AllowedOperations = DataPackageOperation.Link;
        e.Data.RequestedOperation = DataPackageOperation.Link;
        if (ViewModel is { WidgetId.Length: > 0 })
        {
            e.Data.Properties[DeskBoxDragData.SourceWidgetIdProperty] = ViewModel.WidgetId;
        }
        e.Data.Properties.Title = App.Current.LocalizationService.T(
            TodoItem.GetColorMarkerLocalizationKey(colorMarker));
    }

    private void ColorFilterButton_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (DragDropPermissionService.IsCurrentProcessElevatedCached())
        {
            return;
        }

        if (sender is Button button &&
            e.GetCurrentPoint(button).Properties.IsLeftButtonPressed)
        {
            _pressedColorFilterButton = button;
            _colorFilterDragStartPoint = e.GetCurrentPoint(RootGrid).Position;
        }
    }

    private PointerEventHandler? _colorFilterPointerPressedHandler;
    private PointerEventHandler? _colorFilterPointerMovedHandler;

    private void RegisterColorFilterHandledEvents()
    {
        if (_colorFilterHandledEventsRegistered)
        {
            return;
        }

        _colorFilterHandledEventsRegistered = true;
        _colorFilterPointerPressedHandler ??= new PointerEventHandler(ColorFilterButton_PointerPressed);
        _colorFilterPointerMovedHandler ??= new PointerEventHandler(ColorFilterButton_PointerMoved);
        foreach (Button button in new[]
                 {
                     RedColorFilterButton,
                     OrangeColorFilterButton,
                     YellowColorFilterButton,
                     GreenColorFilterButton,
                     BlueColorFilterButton,
                     PurpleColorFilterButton,
                     TealColorFilterButton,
                     PinkColorFilterButton
                 })
        {
            button.AddHandler(
                UIElement.PointerPressedEvent,
                _colorFilterPointerPressedHandler,
                handledEventsToo: true);
            button.AddHandler(
                UIElement.PointerMovedEvent,
                _colorFilterPointerMovedHandler,
                handledEventsToo: true);
        }
    }

    private void UnregisterColorFilterHandledEvents()
    {
        if (!_colorFilterHandledEventsRegistered)
        {
            return;
        }

        _colorFilterHandledEventsRegistered = false;
        foreach (Button button in new[]
                 {
                     RedColorFilterButton,
                     OrangeColorFilterButton,
                     YellowColorFilterButton,
                     GreenColorFilterButton,
                     BlueColorFilterButton,
                     PurpleColorFilterButton,
                     TealColorFilterButton,
                     PinkColorFilterButton
                 })
        {
            if (_colorFilterPointerPressedHandler is not null)
            {
                button.RemoveHandler(
                    UIElement.PointerPressedEvent,
                    _colorFilterPointerPressedHandler);
            }

            if (_colorFilterPointerMovedHandler is not null)
            {
                button.RemoveHandler(
                    UIElement.PointerMovedEvent,
                    _colorFilterPointerMovedHandler);
            }
        }

        _colorFilterPointerPressedHandler = null;
        _colorFilterPointerMovedHandler = null;
    }

    private async void ColorFilterButton_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (_isStartingColorFilterDrag ||
            DragDropPermissionService.IsCurrentProcessElevatedCached() ||
            sender is not Button button ||
            !ReferenceEquals(button, _pressedColorFilterButton))
        {
            return;
        }

        var point = e.GetCurrentPoint(RootGrid);
        if (!point.Properties.IsLeftButtonPressed)
        {
            _pressedColorFilterButton = null;
            return;
        }

        double deltaX = point.Position.X - _colorFilterDragStartPoint.X;
        double deltaY = point.Position.Y - _colorFilterDragStartPoint.Y;
        if ((deltaX * deltaX) + (deltaY * deltaY) < 25)
        {
            return;
        }

        _isStartingColorFilterDrag = true;
        _suppressColorFilterClickUntil = DateTimeOffset.UtcNow.AddMilliseconds(500);
        e.Handled = true;
        // 常开日志：色点拖拽一旦在原生管线内炸掉会带走整个进程且无堆栈
        // （#528/#565 两次定案都丢了帧），起点和落点必须留在日志里。
        string dragColor = button.Tag as string ?? "unknown";
        App.Log($"[Todo] Color marker drag start color={dragColor}");
        try
        {
            DataPackageOperation outcome = await button.StartDragAsync(e.GetCurrentPoint(button));
            App.Log($"[Todo] Color marker drag completed color={dragColor} outcome={outcome}");
        }
        catch (Exception ex)
        {
            App.Log($"[Todo] Failed to start color marker drag color={dragColor}: {ex.Message}");
        }
        finally
        {
            _suppressColorFilterClickUntil = DateTimeOffset.UtcNow.AddMilliseconds(350);
            _pressedColorFilterButton = null;
            _isStartingColorFilterDrag = false;
            // StartDragAsync 返回即拖拽已终结（无论落点）：清掉进程内标记兜底。
            _draggedColorMarker = null;
            OutboundDragCompleted?.Invoke(this, EventArgs.Empty);
        }
    }

    private void ColorFilterButton_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        _pressedColorFilterButton = null;
    }

    private void ColorFilterButton_PointerCaptureLost(object sender, PointerRoutedEventArgs e)
    {
        if (!_isStartingColorFilterDrag)
        {
            _pressedColorFilterButton = null;
        }
    }

    private void TodoItem_DragOver(object sender, DragEventArgs e)
    {
        if (sender is Border
            {
                DataContext: TodoItemViewModel
            } &&
            !string.IsNullOrWhiteSpace(_draggedTodoItemId))
        {
            e.Handled = true;
            if (TryResolveTodoListReorderTarget(
                    e.GetPosition(TodoListView),
                    out Border? resolvedBorder,
                    out TodoItemViewModel? resolvedTarget,
                    out bool insertAfter) &&
                resolvedBorder is not null &&
                resolvedTarget is not null)
            {
                e.AcceptedOperation =
                    DeskBoxDragData.ResolveInternalMetadataOperation(
                        e.AllowedOperations);
                e.DragUIOverride.IsGlyphVisible = true;
                ApplyTodoReorderDropState(
                    resolvedBorder,
                    active: true,
                    insertAfter);
            }
            else
            {
                e.AcceptedOperation = DataPackageOperation.None;
                ClearTodoReorderDropState();
            }

            return;
        }

        ClearTodoReorderDropState();

        if (_draggedColorMarker is not null)
        {
            e.Handled = true;
            e.AcceptedOperation = DataPackageOperation.Link;
            e.DragUIOverride.IsGlyphVisible = true;
            SetTodoItemHoverState(sender as DependencyObject, true);
            return;
        }

        if (DeskBoxDragData.HasDroppedFiles(e.DataView))
        {
            e.Handled = true;
            e.AcceptedOperation =
                DeskBoxDragData.GetFileAssociationOperation(
                    e.DataView,
                    e.AllowedOperations);
            ApplyFileAssociationDragFeedback(e);
            SetTodoItemHoverState(sender as DependencyObject, true);
        }
    }

    private void TodoItem_DragLeave(object sender, DragEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(_draggedTodoItemId) &&
            sender is Border)
        {
            e.Handled = true;
            ClearTodoReorderDropState();
            return;
        }

        if (_draggedColorMarker is not null ||
            DeskBoxDragData.HasDroppedFiles(e.DataView))
        {
            e.Handled = true;
            SetTodoItemHoverState(sender as DependencyObject, false);
        }

        ResetTodoReorderVisualState();
    }

    private async void TodoItem_Drop(object sender, DragEventArgs e)
    {
        if (sender is not Border { DataContext: TodoItemViewModel item } border ||
            ViewModel is null)
        {
            e.AcceptedOperation = DataPackageOperation.None;
            ResetTodoReorderVisualState();
            return;
        }

        if (!string.IsNullOrWhiteSpace(_draggedTodoItemId))
        {
            await DropTodoItemAtRowAsync(border, item, e);
            return;
        }

        if (_draggedColorMarker is { } dragColor)
        {
            e.Handled = true;
            SetTodoItemHoverState(border, false);
            // 同步取走标记再 yield：拖拽事务随时可能在首个 await 后终结。
            _draggedColorMarker = null;
            string? colorMarker = TodoItem.NormalizeColorMarker(dragColor);
            if (colorMarker is null)
            {
                e.AcceptedOperation = DataPackageOperation.None;
                ResetTodoReorderVisualState();
                return;
            }

            // 存盘要 await：deferral 保住拖拽事务与源侧结果；ResilientJsonStore
            // 只重试一种 IOException，其余存盘异常在 async void 里上抛即全局
            // 故障，catch 收敛为日志。
            var colorDeferral = e.GetDeferral();
            try
            {
                await ViewModel.SetColorMarkerAsync(item.Id, colorMarker);
                App.Log($"[Todo] Color marker drop applied color={colorMarker}");
                e.AcceptedOperation = DataPackageOperation.Link;
            }
            catch (Exception ex)
            {
                App.Log($"[Todo] Color marker drop failed color={colorMarker}: {ex.Message}");
                e.AcceptedOperation = DataPackageOperation.None;
            }
            finally
            {
                colorDeferral.Complete();
                ResetTodoReorderVisualState();
            }
            return;
        }

        if (!DeskBoxDragData.HasDroppedFiles(e.DataView))
        {
            ResetTodoReorderVisualState();
            return;
        }

        e.Handled = true;
        SetTodoItemHoverState(border, false);
        if (NativeFileOleSession.Current != null)
        {
            var model = ViewModel;
            string rowId = item.Id;
            NativeFileOleSession.TryReceive(e, model.WidgetId, NativeFileOleSession.Host(this),
                () => !_isDisposed && IsLoaded && border.IsLoaded && ReferenceEquals(model, ViewModel) &&
                    ReferenceEquals(border.DataContext, item) && item.Id == rowId,
                batch => ImportNativeDroppedFilesAsync(batch.Files, item));
            ResetTodoReorderVisualState();
            return;
        }
        if (NativeFileOleSession.IsRetired(e)) return;
        DataPackageOperation allowedOperations = e.AllowedOperations;
        var deferral = e.GetDeferral();
        try
        {
            using DroppedFileBatch batch = await DeskBoxDragData.TryGetDroppedFilesAsync(e.DataView);
            if (batch.SkippedCount != 0 || !CanAttachAll(batch.Files))
            {
                e.AcceptedOperation = DataPackageOperation.None;
                return;
            }
            int addedCount = await ViewModel.AddDroppedAttachmentsAsync(item.Id, batch.Files);
            e.AcceptedOperation = addedCount > 0
                ? DeskBoxDragData.GetFileAssociationDropCompletionOperation(e.DataView, allowedOperations, ViewModel.WidgetId)
                : DataPackageOperation.None;
        }
        catch (Exception ex)
        {
            App.Log($"[Todo] Failed to attach dropped files: {ex}");
            e.AcceptedOperation = DataPackageOperation.None;
        }
        finally
        {
            deferral.Complete();
            ResetTodoReorderVisualState();
        }
    }

    private void SelectColorFilter(TodoColorFilter filter)
    {
        if (DateTimeOffset.UtcNow <= _suppressColorFilterClickUntil)
        {
            return;
        }

        if (ViewModel is null)
        {
            return;
        }

        ViewModel.SetColorFilter(ViewModel.SelectedColorFilter == filter
            ? TodoColorFilter.All
            : filter);
        RefreshFilterButtons();
    }

    private void SelectFilter(TodoFilter filter)
    {
        if (ViewModel is null)
        {
            return;
        }

        if (ViewModel.SelectedFilter == filter)
        {
            RefreshFilterButtons();
            return;
        }

        _taskPositions.Leave((int)ViewModel.SelectedFilter, TodoListView, ViewModel.VisibleItems);
        ViewModel.SetFilter(filter);
        _taskPositions.Enter((int)filter);
        _taskPositions.Restore(TodoListView, ViewModel.VisibleItems);
        RefreshFilterButtons();
    }

    private void RefreshFilterButtons()
    {
        if (TodoFilterSegmented is null || ViewModel is null)
        {
            return;
        }

        int selectedIndex = GetFilterSegmentIndex(ViewModel.SelectedFilter);
        if (TodoFilterSegmented.SelectedIndex != selectedIndex)
        {
            TodoFilterSegmented.SelectedIndex = selectedIndex;
        }

        ApplyColorFilterButtonState(RedColorFilterButton, ViewModel.SelectedColorFilter == TodoColorFilter.Red);
        ApplyColorFilterButtonState(OrangeColorFilterButton, ViewModel.SelectedColorFilter == TodoColorFilter.Orange);
        ApplyColorFilterButtonState(YellowColorFilterButton, ViewModel.SelectedColorFilter == TodoColorFilter.Yellow);
        ApplyColorFilterButtonState(GreenColorFilterButton, ViewModel.SelectedColorFilter == TodoColorFilter.Green);
        ApplyColorFilterButtonState(BlueColorFilterButton, ViewModel.SelectedColorFilter == TodoColorFilter.Blue);
        ApplyColorFilterButtonState(PurpleColorFilterButton, ViewModel.SelectedColorFilter == TodoColorFilter.Purple);
        ApplyColorFilterButtonState(TealColorFilterButton, ViewModel.SelectedColorFilter == TodoColorFilter.Teal);
        ApplyColorFilterButtonState(PinkColorFilterButton, ViewModel.SelectedColorFilter == TodoColorFilter.Pink);
    }

    private TodoFilter GetSelectedSegmentFilter() =>
        DeskBox.Controls.Todo.TodoFilterBarController.GetFilterFromSegmentIndex(
            TodoFilterSegmented?.SelectedIndex);

    private static int GetFilterSegmentIndex(TodoFilter filter) =>
        DeskBox.Controls.Todo.TodoFilterBarController.GetSegmentIndex(filter);

    private void ApplyColorFilterButtonState(Button button, bool isSelected)
    {
        button.Style = (Style)Resources[isSelected
            ? "TodoColorFilterSelectedButtonStyle"
            : "TodoColorFilterButtonStyle"];
    }

    private async void ItemCompletionCheckBox_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel is null ||
            sender is not CheckBox checkBox ||
            checkBox.DataContext is not TodoItemViewModel item)
        {
            return;
        }

        bool updated = await SetCompletedWithFeedbackAsync(item, checkBox.IsChecked == true);
        if (updated)
        {
            SynchronizeTodoCompletionCheckBox(item);
            DispatcherQueue.TryEnqueue(() => SynchronizeTodoCompletionCheckBox(item));
        }
        else if (ReferenceEquals(checkBox.DataContext, item))
        {
            checkBox.IsChecked = item.IsCompleted;
        }

    }

    private async void ImportantItemButton_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel is null ||
            sender is not FrameworkElement element ||
            element.DataContext is not TodoItemViewModel item)
        {
            return;
        }

        await SetImportantWithFeedbackAsync(item, !item.IsImportant);
    }

    private async void DeleteItemButton_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel is null ||
            sender is not FrameworkElement element ||
            element.DataContext is not TodoItemViewModel item)
        {
            return;
        }

        await DeleteItemAsync(item);
    }

    private void RecurringHistoryToggleButton_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel is null ||
            sender is not FrameworkElement element ||
            element.DataContext is not TodoItemViewModel item)
        {
            return;
        }

        ViewModel.ToggleRecurringHistoryGroup(item);
    }

    private void TodoListView_DragItemsStarting(object sender, DragItemsStartingEventArgs e)
    {
        var draggedItem = e.Items.OfType<TodoItemViewModel>().FirstOrDefault();
        var selectedItems = GetSelectedCopyItemsInVisibleOrder();
        _draggedTodoItemIds.Clear();
        if (draggedItem is not null &&
            selectedItems.Count > 1 &&
            selectedItems.Contains(draggedItem))
        {
            _draggedTodoItemId = null;
            _draggedTodoItemIds.AddRange(selectedItems.Select(item => item.Id));
            TodoListView.CanReorderItems = false;
            string text = TodoClipboardFormatter.FormatBatch(
                selectedItems,
                App.Current.LocalizationService);
            if (string.IsNullOrWhiteSpace(text))
            {
                _draggedTodoItemIds.Clear();
                e.Cancel = true;
                ResetTodoReorderVisualState();
                return;
            }

            DeskBoxDragData.SetTodoDragItems(
                e.Data,
                selectedItems.Select(item => TodoWidgetStore.CloneItem(item.Item)).ToArray());
            DeskBoxDragData.SetText(e.Data, text, DeskBoxDragData.SourceTodo);
            if (ViewModel is { WidgetId.Length: > 0 })
            {
                e.Data.Properties[DeskBoxDragData.SourceWidgetIdProperty] = ViewModel.WidgetId;
            }
            // Export drags are copy-only: advertising Move would let a Win10
            // Explorer drop move backing files (and still prompts the picker).
            e.Data.RequestedOperation = DataPackageOperation.Copy;
            e.Data.Properties.Title = App.Current.LocalizationService.Format("Todo.CopiedCount", selectedItems.Count);
            return;
        }

        if (selectedItems.Count > 0)
        {
            ClearCopySelection();
        }

        _draggedTodoItemId = draggedItem?.Id;
        if (draggedItem is not null)
        {
            _draggedTodoItemIds.Add(draggedItem.Id);
            // The list is a sorted projection. Keep WinUI's
            // native reordering disabled and persist the row-drop position in
            // TodoItem_Drop instead.
            TodoListView.CanReorderItems = false;
            DeskBoxDragData.SetTodoDragItems(
                e.Data,
                [TodoWidgetStore.CloneItem(draggedItem.Item)]);
            DeskBoxDragData.SetText(
                e.Data,
                TodoClipboardFormatter.FormatSingle(draggedItem, App.Current.LocalizationService),
                DeskBoxDragData.SourceTodo);
            if (ViewModel is { WidgetId.Length: > 0 })
            {
                e.Data.Properties[DeskBoxDragData.SourceWidgetIdProperty] = ViewModel.WidgetId;
            }
            e.Data.RequestedOperation = DataPackageOperation.Copy;
        }
        else
        {
            _draggedTodoItemIds.Clear();
            e.Cancel = true;
            ResetTodoReorderVisualState();
        }
    }

    private void TodoTab_DragOver(object sender, DragEventArgs e)
    {
        if (ViewModel is null ||
            _draggedTodoItemIds.Count == 0 ||
            sender is not FrameworkElement { Tag: string tag } ||
            !TryGetTodoTabDropTarget(tag, out TodoFilter target) ||
            !ViewModel.CanApplyTabDrop(_draggedTodoItemIds, target))
        {
            e.AcceptedOperation = DataPackageOperation.None;
            return;
        }

        e.Handled = true;
        e.AcceptedOperation =
            DeskBoxDragData.ResolveInternalMetadataOperation(
                e.AllowedOperations);
        e.DragUIOverride.IsGlyphVisible = true;
        e.DragUIOverride.Caption = App.Current.LocalizationService.T(
            DeskBox.Controls.Todo.TodoFilterBarController.GetTabDropCaptionKey(target));
    }

    private async void TodoTab_Drop(object sender, DragEventArgs e)
    {
        if (ViewModel is null ||
            _draggedTodoItemIds.Count == 0 ||
            sender is not FrameworkElement { Tag: string tag } ||
            !TryGetTodoTabDropTarget(tag, out TodoFilter target) ||
            !ViewModel.CanApplyTabDrop(_draggedTodoItemIds, target))
        {
            e.AcceptedOperation = DataPackageOperation.None;
            return;
        }

        e.Handled = true;
        DataPackageOperation allowedOperations = e.AllowedOperations;
        var deferral = e.GetDeferral();
        try
        {
            int changedCount = await ViewModel.ApplyTabDropAsync(_draggedTodoItemIds.ToArray(), target);
            e.AcceptedOperation = changedCount > 0
                ? DeskBoxDragData.ResolveInternalMetadataOperation(allowedOperations)
                : DataPackageOperation.None;
            if (changedCount > 0)
            {
                SelectFilter(target);
                ShowUndoToast(
                    App.Current.LocalizationService.Format("Todo.DropTab.Applied", changedCount),
                    clearUndoOnHide: false);
            }
        }
        catch (Exception ex)
        {
            App.Log($"[Todo] Tab drop failed: {ex}");
            e.AcceptedOperation = DataPackageOperation.None;
        }
        finally
        {
            deferral.Complete();
        }
    }

    private static bool TryGetTodoTabDropTarget(string tag, out TodoFilter target) =>
        DeskBox.Controls.Todo.TodoFilterBarController.TryGetTabDropTarget(tag, out target);

    private void ClearSubscribedTodoRows() =>
        _rowVisuals.ClearSubscribedRows(TodoItem_PropertyChanged);

    private void TodoItem_Loaded(object sender, RoutedEventArgs args)
    {
        if (sender is FrameworkElement row) InitializeTaskRow(row);
    }

    private void TodoItem_Unloaded(object sender, RoutedEventArgs args)
    {
        if (sender is FrameworkElement row)
            _rowVisuals.DetachRow(row, TodoItem_PropertyChanged);
    }

    private void TodoItem_DataContextChanged(FrameworkElement sender, DataContextChangedEventArgs args)
    {
        if (sender.IsLoaded) InitializeTaskRow(sender);
    }

    private void InitializeTaskRow(FrameworkElement sender)
    {
        if (_isDisposed || !_rowVisuals.AttachRow(sender, TodoItem_PropertyChanged, out TodoItemViewModel? item) ||
            item is null)
        {
            return;
        }

        SetTodoItemHoverState(sender, false);
        if (sender is Border border)
        {
            ApplyTodoReorderDropState(
                border,
                active: false,
                insertAfter: false);
            _elevatedReorderController?.ApplyRealizedRowOpacity(border, item);
        }

        var parts = _rowVisuals.GetOrResolveParts(
            sender,
            static root => new DeskBox.Controls.Todo.TodoRowVisualController.RowVisualParts(
                FindVisualChild<Border>(root, "TodoItemHoverBackground"),
                FindVisualChild<Border>(root, "TodoItemActionHost"),
                FindVisualChild<CheckBox>(root, "TodoCompletionCheckBox")));
        if ((parts.CompletionCheckBox ?? FindVisualChild<CheckBox>(sender, "TodoCompletionCheckBox")) is { } checkBox)
        {
            checkBox.IsChecked = item.IsCompleted;
        }

        ApplyHostFocusSelectionVisualToRow(sender);
    }

    private Task DropTodoItemAtRowAsync(
        Border border,
        TodoItemViewModel targetItem,
        DragEventArgs e)
    {
        if (TryResolveTodoListReorderTarget(
                e.GetPosition(TodoListView),
                out Border? resolvedBorder,
                out TodoItemViewModel? resolvedTarget,
                out bool insertAfter) &&
            resolvedBorder is not null &&
            resolvedTarget is not null)
        {
            return CommitTodoReorderDropAsync(resolvedBorder, resolvedTarget, insertAfter, e);
        }

        bool fallbackInsertAfter = e.GetPosition(border).Y >= border.ActualHeight / 2;
        return CommitTodoReorderDropAsync(border, targetItem, fallbackInsertAfter, e);
    }

    private async Task CommitTodoReorderDropAsync(
        Border border,
        TodoItemViewModel targetItem,
        bool insertAfter,
        DragEventArgs e)
    {
        e.Handled = true;
        string? draggedItemId = _draggedTodoItemId;
        if (ViewModel is null ||
            string.IsNullOrWhiteSpace(draggedItemId) ||
            ViewModel.FindItem(draggedItemId) is not { } draggedTodoItem ||
            !ViewModel.CanReorderItemsTogether(draggedTodoItem, targetItem))
        {
            e.AcceptedOperation = DataPackageOperation.None;
            ClearTodoReorderDropState();
            return;
        }

        int targetIndex = TodoDragPackage.ResolveManualDropTargetIndex(
            ViewModel.VisibleItems,
            draggedItemId,
            targetItem.Id,
            insertAfter);
        if (targetIndex < 0)
        {
            e.AcceptedOperation = DataPackageOperation.None;
            ClearTodoReorderDropState();
            return;
        }

        DataPackageOperation allowedOperations = e.AllowedOperations;
        ApplyTodoReorderDropState(
            border,
            active: false,
            insertAfter: false);
        var deferral = e.GetDeferral();
        try
        {
            bool persisted = await ViewModel.MoveItemAsync(
                draggedItemId,
                targetIndex);
            e.AcceptedOperation = persisted
                ? DeskBoxDragData.ResolveInternalMetadataOperation(allowedOperations)
                : DataPackageOperation.None;
        }
        catch (Exception ex)
        {
            App.Log($"[Todo] Reorder failed: {ex}");
            e.AcceptedOperation = DataPackageOperation.None;
        }
        finally
        {
            ApplyTodoReorderDropState(
                border,
                active: false,
                insertAfter: false);
            deferral.Complete();
        }
    }

    private bool TryResolveTodoListReorderTarget(
        Windows.Foundation.Point listPosition,
        out Border? targetBorder,
        out TodoItemViewModel? targetItem,
        out bool insertAfter)
    {
        targetBorder = null;
        targetItem = null;
        insertAfter = false;
        if (ViewModel is null ||
            string.IsNullOrWhiteSpace(_draggedTodoItemId) ||
            ViewModel.FindItem(_draggedTodoItemId) is not { } draggedTodoItem)
        {
            return false;
        }

        return ListReorderGeometry.TryResolveRealizedListTarget(
            TodoListView,
            "TodoItemRoot",
            listPosition.Y,
            candidate => ViewModel.CanReorderItemsTogether(draggedTodoItem, candidate),
            out targetBorder,
            out targetItem,
            out insertAfter,
            static item => string.IsNullOrEmpty(item.ActiveRecurringHistoryGroupKey) ? null : item.ActiveRecurringHistoryGroupKey);
    }

    private void ApplyTodoReorderDropState(
        Border border,
        bool active,
        bool insertAfter) =>
        _rowVisuals.ApplyReorderDropState(border, active, insertAfter);

    private void ClearTodoReorderDropState() =>
        _rowVisuals.ClearReorderDropState();

    internal bool HasActiveReorderDrag =>
        !string.IsNullOrWhiteSpace(_draggedTodoItemId) ||
        _draggedTodoItemIds.Count > 0 ||
        _elevatedReorderController?.IsDragging == true;

    internal bool HasActiveOutboundDrag =>
        _draggedTodoItemIds.Count > 0 ||
        _isStartingColorFilterDrag ||
        _draggedColorMarker is not null;

    internal bool HasActiveInternalPointerInteraction =>
        _isBoxSelecting ||
        _isStartingColorFilterDrag ||
        _draggedColorMarker is not null ||
        _isDetailTitleHeightDragging;

    internal event EventHandler? OutboundDragCompleted;

    private void ClearStaleTodoOutboundDrag(bool raiseCompleted = true)
    {
        bool wasActive = HasActiveOutboundDrag;
        _draggedTodoItemId = null;
        _draggedTodoItemIds.Clear();
        _isStartingColorFilterDrag = false;
        _draggedColorMarker = null;
        _pressedColorFilterButton = null;
        FileDragSourceGuardDataObject.ClearActiveManagedRoot();
        ResetTodoReorderVisualState();
        if (wasActive && raiseCompleted)
        {
            OutboundDragCompleted?.Invoke(this, EventArgs.Empty);
        }
    }

    private bool CanStartElevatedTodoReorder() =>
        !_isDisposed &&
        ViewModel is not null &&
        !HasActiveInlineEdit &&
        !HasActiveInlineOverlay &&
        !_isBoxSelecting;

    private bool CanReorderTodoItemsInElevatedSession(
        TodoItemViewModel draggedItem,
        TodoItemViewModel candidate) =>
        ViewModel?.CanReorderItemsTogether(draggedItem, candidate) == true;

    private void OnElevatedTodoDragStarted(TodoItemViewModel draggedItem)
    {
        _ = draggedItem;
        _selectionPointerPressed = false;
        if (HasCopySelection())
        {
            ClearCopySelection();
        }
    }

    private async Task CommitElevatedTodoReorderAsync(
        TodoItemViewModel draggedItem,
        TodoItemViewModel targetItem,
        bool insertAfter)
    {
        if (ViewModel is null ||
            !ViewModel.CanReorderItemsTogether(draggedItem, targetItem))
        {
            return;
        }

        int targetIndex = TodoDragPackage.ResolveManualDropTargetIndex(
            ViewModel.VisibleItems,
            draggedItem.Id,
            targetItem.Id,
            insertAfter);
        if (targetIndex < 0)
        {
            return;
        }

        await ViewModel.MoveItemAsync(draggedItem.Id, targetIndex);
    }

    private void TodoListView_DragItemsCompleted(
        ListViewBase sender,
        DragItemsCompletedEventArgs args)
    {
        bool wasDragging = _draggedTodoItemIds.Count > 0 || !string.IsNullOrWhiteSpace(_draggedTodoItemId);
        _draggedTodoItemId = null;
        _draggedTodoItemIds.Clear();
        ResetTodoReorderVisualState();
        if (wasDragging)
        {
            OutboundDragCompleted?.Invoke(this, EventArgs.Empty);
        }
    }

    private Border? _colorDropHoveredBorder;

    private void SetActiveColorDropHoverBorder(Border? border)
    {
        if (ReferenceEquals(_colorDropHoveredBorder, border))
        {
            return;
        }

        if (_colorDropHoveredBorder is { } previous)
        {
            SetTodoItemHoverState(previous, false);
        }

        _colorDropHoveredBorder = border;
        if (border is not null)
        {
            SetTodoItemHoverState(border, true);
        }
    }

    private void RootGrid_DragOver(object sender, DragEventArgs e)
    {
        if (_draggedTodoItemIds.Count > 0 || _draggedColorMarker is not null)
        {
            SetActiveColorDropHoverBorder(null);
            ResetTodoReorderVisualState();
            e.AcceptedOperation = DataPackageOperation.None;
            e.Handled = true;
            return;
        }

        ResetTodoReorderVisualState();
        HandleExternalDragOver(e);
    }

    private void TodoListView_DragOver(object sender, DragEventArgs e)
    {
        if (_draggedTodoItemIds.Count > 0)
        {
            e.Handled = true;
            if (TryResolveTodoListReorderTarget(
                    e.GetPosition(TodoListView),
                    out Border? targetBorder,
                    out _,
                    out bool insertAfter) &&
                targetBorder is not null)
            {
                e.AcceptedOperation =
                    DeskBoxDragData.ResolveInternalMetadataOperation(
                        e.AllowedOperations);
                e.DragUIOverride.IsGlyphVisible = true;
                ApplyTodoReorderDropState(
                    targetBorder,
                    active: true,
                    insertAfter);
            }
            else
            {
                e.AcceptedOperation = DataPackageOperation.None;
                ClearTodoReorderDropState();
            }

            return;
        }

        if (_draggedColorMarker is not null)
        {
            e.Handled = true;
            if (ListReorderGeometry.TryResolveRealizedListTarget<TodoItemViewModel>(
                    TodoListView,
                    "TodoItemRoot",
                    e.GetPosition(TodoListView).Y,
                    static _ => true,
                    out Border? colorBorder,
                    out _,
                    out _) &&
                colorBorder is not null)
            {
                e.AcceptedOperation = DataPackageOperation.Link;
                e.DragUIOverride.IsGlyphVisible = true;
                SetActiveColorDropHoverBorder(colorBorder);
            }
            else
            {
                e.AcceptedOperation = DataPackageOperation.None;
                SetActiveColorDropHoverBorder(null);
            }

            return;
        }

        ResetTodoReorderVisualState();
        HandleExternalDragOver(e);
    }

    private async void TodoListView_Drop(object sender, DragEventArgs e)
    {
        if (_draggedColorMarker is { } dragColor)
        {
            e.Handled = true;
            SetActiveColorDropHoverBorder(null);
            _draggedColorMarker = null;
            string? colorMarker = TodoItem.NormalizeColorMarker(dragColor);
            if (colorMarker is null ||
                ViewModel is null ||
                !ListReorderGeometry.TryResolveRealizedListTarget<TodoItemViewModel>(
                    TodoListView,
                    "TodoItemRoot",
                    e.GetPosition(TodoListView).Y,
                    static _ => true,
                    out Border? colorBorder,
                    out TodoItemViewModel? colorTargetItem,
                    out _) ||
                colorTargetItem is null)
            {
                e.AcceptedOperation = DataPackageOperation.None;
                ResetTodoReorderVisualState();
                return;
            }

            SetTodoItemHoverState(colorBorder, false);
            var colorDeferral = e.GetDeferral();
            try
            {
                await ViewModel.SetColorMarkerAsync(colorTargetItem.Id, colorMarker);
                e.AcceptedOperation = DataPackageOperation.Link;
            }
            catch (Exception ex)
            {
                App.Log($"[Todo] Color marker list drop failed color={colorMarker}: {ex.Message}");
                e.AcceptedOperation = DataPackageOperation.None;
            }
            finally
            {
                colorDeferral.Complete();
            }

            return;
        }

        if (_draggedTodoItemIds.Count == 0)
        {
            return;
        }

        e.Handled = true;
        if (TryResolveTodoListReorderTarget(
                e.GetPosition(TodoListView),
                out Border? targetBorder,
                out TodoItemViewModel? targetItem,
                out bool insertAfter) &&
            targetBorder is not null &&
            targetItem is not null)
        {
            await CommitTodoReorderDropAsync(
                targetBorder,
                targetItem,
                insertAfter,
                e);
            return;
        }

        e.AcceptedOperation = DataPackageOperation.None;
        ResetTodoReorderVisualState();
    }

    private void ExternalTodoDrag_DragLeave(object sender, DragEventArgs e)
    {
        SetActiveColorDropHoverBorder(null);
        ResetTodoReorderVisualState();
    }

    private void HandleExternalDragOver(DragEventArgs e)
    {
        if (ViewModel is null)
        {
            e.AcceptedOperation = DataPackageOperation.None;
            return;
        }

        bool hasQuickCaptureItems =
            DeskBoxDragData.TryGetQuickCaptureDragItems(e.DataView) is { Count: > 0 };
        bool hasDroppedFiles = !hasQuickCaptureItems && DeskBoxDragData.HasDroppedFiles(e.DataView);
        bool supported =
            hasQuickCaptureItems ||
            hasDroppedFiles ||
            e.DataView.Contains(DeskBoxDragData.TextFormat) ||
            e.DataView.Contains(StandardDataFormats.Text) ||
            e.DataView.Contains(StandardDataFormats.WebLink);
        e.AcceptedOperation = supported
            ? hasDroppedFiles
                ? DeskBoxDragData.GetFileAssociationOperation(
                    e.DataView,
                    e.AllowedOperations)
                : DataPackageOperation.Copy
            : DataPackageOperation.None;
        if (hasDroppedFiles)
        {
            ApplyFileAssociationDragFeedback(e);
        }
        else
        {
            e.DragUIOverride.IsGlyphVisible = supported;
        }
        e.Handled = supported;
    }

    private static void SuppressNativeFileDragOverride(DragEventArgs e)
    {
        e.DragUIOverride.IsContentVisible = false;
        e.DragUIOverride.IsGlyphVisible = false;
        e.DragUIOverride.IsCaptionVisible = false;
    }

    private static void ApplyFileAssociationDragFeedback(DragEventArgs e)
    {
        if (!DeskBoxDragData.IsInternalFileDrag(e.DataView) &&
            NativeDropTarget.HasAnyActiveShellDragWindow)
        {
            SuppressNativeFileDragOverride(e);
            return;
        }

        e.DragUIOverride.IsContentVisible = true;
        e.DragUIOverride.IsGlyphVisible = true;
        e.DragUIOverride.IsCaptionVisible = true;
        e.DragUIOverride.Caption = App.Current.LocalizationService.T(
            "Widget.Compact.TodoDropHint");
    }

    private async void RootGrid_Drop(object sender, DragEventArgs e)
    {
        if (_draggedTodoItemIds.Count > 0 && !DeskBox.Platform.Win32Helper.IsAnyMouseButtonDown())
        {
            ClearStaleTodoOutboundDrag(raiseCompleted: true);
        }

        if (_draggedTodoItemIds.Count > 0)
        {
            return;
        }

        e.Handled = true;
        if (NativeFileOleSession.Current != null && ViewModel is { } model)
        {
            bool detailOpen = model.IsDetailPageOpen;
            var selected = detailOpen ? model.SelectedDetailItem : null;
            NativeFileOleSession.TryReceive(e, model.WidgetId, NativeFileOleSession.Host(this),
                () => !_isDisposed && IsLoaded && ReferenceEquals(model, ViewModel) &&
                    detailOpen == model.IsDetailPageOpen && (!detailOpen ||
                        selected != null && ReferenceEquals(selected, model.SelectedDetailItem)),
                batch => ImportNativeDroppedFilesAsync(batch.Files, selected));
            ResetTodoReorderVisualState();
            return;
        }
        if (NativeFileOleSession.IsRetired(e)) return;
        DataPackageOperation allowedOperations = e.AllowedOperations;
        var deferral = e.GetDeferral();
        try
        {
            bool wasQuickCaptureDrag = DeskBoxDragData.TryGetQuickCaptureDragItems(e.DataView) is { Count: > 0 };
            e.AcceptedOperation = await ImportExternalDropAsync(e.DataView)
                ? !wasQuickCaptureDrag && DeskBoxDragData.HasDroppedFiles(e.DataView)
                    ? DeskBoxDragData.GetFileAssociationDropCompletionOperation(e.DataView, allowedOperations, ViewModel?.WidgetId)
                    : DataPackageOperation.Copy
                : DataPackageOperation.None;
        }
        catch (Exception ex)
        {
            App.Log($"[Todo] RootGrid_Drop failed: {ex}");
            e.AcceptedOperation = DataPackageOperation.None;
        }
        finally
        {
            deferral.Complete();
            ResetTodoReorderVisualState();
        }
    }

    internal static bool CanImportExternalDropData(DataPackageView dataView)
    {
        return DeskBoxDragData.TryGetQuickCaptureDragItems(dataView) is { Count: > 0 } ||
               DeskBoxDragData.HasDroppedFiles(dataView) ||
               dataView.Contains(DeskBoxDragData.TextFormat) ||
               dataView.Contains(StandardDataFormats.Text) ||
               dataView.Contains(StandardDataFormats.WebLink);
    }

    internal bool CanImportExternalDrop(DataPackageView dataView)
    {
        return DeskBoxDragData.TryGetQuickCaptureDragItems(dataView) is { Count: > 0 } ||
               DeskBoxDragData.HasDroppedFiles(dataView) ||
               dataView.Contains(DeskBoxDragData.TextFormat) ||
               dataView.Contains(StandardDataFormats.Text) ||
               dataView.Contains(StandardDataFormats.WebLink);
    }

    internal async Task<bool> ImportExternalDropAsync(DataPackageView dataView)
    {
        try
        {
            if (DeskBoxDragData.TryGetQuickCaptureDragItems(dataView) is { Count: > 0 } qcItems)
            {
                if (ViewModel is null)
                {
                    return false;
                }

                int importedCount = await ViewModel.ImportQuickCaptureItemsAsync(qcItems);
                if (importedCount > 0)
                {
                    if (!ViewModel.CanUndoLastAction)
                    {
                        ShowUndoToast(
                            App.Current.LocalizationService.T("Todo.Dropped"),
                            clearUndoOnHide: false);
                    }

                    return true;
                }
            }

            if (DeskBoxDragData.HasDroppedFiles(dataView))
            {
                using DroppedFileBatch batch = await DeskBoxDragData.TryGetDroppedFilesAsync(dataView);
            if (batch.SkippedCount != 0) return false;
                if (batch.Files.Count == 0 || ViewModel is null)
                {
                    string? fallbackText = await TryGetDroppedTodoTextAsync(dataView);
                    if (string.IsNullOrWhiteSpace(fallbackText) || ViewModel is null)
                    {
                        return false;
                    }

                    await ViewModel.AddItemAsync(fallbackText);
                    return true;
                }

            var attachableFiles = batch.Files;
            if (!CanAttachAll(attachableFiles))
                {
                    return false;
                }

                TodoItemViewModel? targetItem = ViewModel.IsDetailPageOpen
                    ? ViewModel.SelectedDetailItem
                    : await ViewModel.AddItemAsync(BuildDroppedTodoTitle(attachableFiles));
                if (targetItem is null)
                {
                    return false;
                }

                int addedCount = await ViewModel.AddDroppedAttachmentsAsync(targetItem.Id, attachableFiles);
                if (addedCount > 0)
                {
                    ShowUndoToast(
                        App.Current.LocalizationService.T("Todo.Dropped"),
                        clearUndoOnHide: false);
                }

                return addedCount > 0;
            }

            string? text = await TryGetDroppedTodoTextAsync(dataView);
            if (string.IsNullOrWhiteSpace(text) || ViewModel is null)
            {
                return false;
            }

            await ViewModel.AddItemAsync(text);
            ShowTodoDroppedToast();
            return true;
        }
        catch (Exception ex)
        {
            App.Log($"[Todo] Failed to import dropped content: {ex}");
            ShowUndoToast(
                App.Current.LocalizationService.T("Todo.DropFailed"),
                clearUndoOnHide: false);
            return false;
        }
        finally
        {
            ResetTodoReorderVisualState();
        }
    }

    private void ShowTodoDroppedToast()
    {
        ShowUndoToast(
            App.Current.LocalizationService.T("Todo.Dropped"),
            clearUndoOnHide: false);
    }

    internal async Task<bool> ImportNativeDroppedTextAsync(string text)
    {
        if (string.IsNullOrWhiteSpace(text) || ViewModel is null)
        {
            return false;
        }

        TodoItemViewModel? created = await ViewModel.AddItemAsync(text.Trim());
        if (created is null)
        {
            return false;
        }

        ShowTodoDroppedToast();
        return true;
    }

    internal async Task<bool> ImportNativeDroppedFilesAsync(
        IReadOnlyList<DroppedFilePath> files,
        TodoItemViewModel? targetItem)
    {
        if (files.Count == 0 || ViewModel is null)
        {
            return false;
        }

        try
        {
            var attachableFiles = files;
            if (!CanAttachAll(attachableFiles))
            {
                return false;
            }

            TodoItemViewModel? item = targetItem ??
                (ViewModel.IsDetailPageOpen
                    ? ViewModel.SelectedDetailItem
                    : await ViewModel.AddItemAsync(BuildDroppedTodoTitle(attachableFiles)));
            if (item is null)
            {
                return false;
            }

            int addedCount = await ViewModel.AddDroppedAttachmentsAsync(
                item.Id,
                attachableFiles);
            if (addedCount <= 0)
            {
                return false;
            }

            ShowUndoToast(
                App.Current.LocalizationService.T("Todo.Dropped"),
                clearUndoOnHide: false);
            return true;
        }
        catch (Exception ex)
        {
            App.Log($"[Todo] Failed to import native dropped files: {ex}");
            ShowUndoToast(
                App.Current.LocalizationService.T("Todo.DropFailed"),
                clearUndoOnHide: false);
            return false;
        }
    }

    internal static async Task<string?> TryGetDroppedTodoTextAsync(DataPackageView dataView)
    {
        if (dataView.Contains(StandardDataFormats.StorageItems))
        {
            return null;
        }

        string? text = await DeskBoxDragData.TryGetTextAsync(dataView);
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        const int maxDroppedTodoTextCharacters = 64 * 1024;
        text = text.Trim();
        return text.Length <= maxDroppedTodoTextCharacters
            ? text
            : text[..maxDroppedTodoTextCharacters].Trim();
    }

    internal static bool CanAttachAll(IReadOnlyList<DroppedFilePath> files) =>
        files.Count != 0 && files.All(static file =>
            !string.IsNullOrWhiteSpace(file.Path) && (file.OriginalSource is { } entry
                ? !entry.IsDirectory : File.Exists(file.Path)));

    internal static string BuildDroppedTodoTitle(IReadOnlyList<DroppedFilePath> files)
    {
        string title = files.Count == 1
            ? System.IO.Path.GetFileNameWithoutExtension(files[0].DisplayName)
            : string.Join(", ", files.Take(3).Select(file => file.DisplayName));
        if (files.Count > 3)
        {
            title = $"{title} +{files.Count - 3}";
        }

        return string.IsNullOrWhiteSpace(title) ? "Attachment" : title;
    }
}
