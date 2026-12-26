using System.ComponentModel;
using System.Diagnostics;
using DeskBox.Controls;
using DeskBox.Contracts;
using DeskBox.Helpers;
using DeskBox.Models;
using DeskBox.Platform;
using DeskBox.Services;
using DeskBox.ViewModels;
using Microsoft.UI;
using Microsoft.UI.Composition;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.ApplicationModel.DataTransfer;
using Windows.System;

namespace DeskBox.Controls.WidgetContents;

public sealed partial class FileSurfaceContent
{
    private readonly HashSet<Border> _itemSurfaces = [];
    private readonly HashSet<Border> _stackSurfaceDataContextSubscriptions = [];
    private readonly Dictionary<Border, (WidgetStackItem Stack, PropertyChangedEventHandler Handler)>
        _stackSurfacePropertyChangedHandlers = [];
    private WeakReference<FrameworkElement>? _lastStackInputAnchor;
    private readonly FileItemSurfaceStyleCache _itemSurfaceStyleCache = new();
    private bool _folderDropVisualActive;
    private SolidColorBrush? _stackTransparentBrush;
    private bool _stackMemberDropVisualActive;
    private string? _stackDropItemsTargetKey;
    private DataPackageView? _stackDropItemsDataView;
    private int _stackDropItemsTargetMemberCount = -1;
    private WidgetItem[] _stackDropItemsCache = [];

    // Set by ItemSurface_PointerPressed for the same gesture's ItemClick, so
    // the slow-click rename entry can require the press to land on the label.
    private bool _lastItemPressOnLabel;
    private long _lastItemPointerPressTick64;
    private DispatcherTimer? _nameExpansionTimer;
    private WidgetItem? _pendingNameExpansionItem;
    private bool _pendingNameExpansionIsPopover;
    private WidgetItem? _activeNameExpansionItem;

    internal bool IsSurfaceWindowKeyboardFocused()
    {
        if (_hostWindowHandle == IntPtr.Zero)
        {
            return true;
        }

        IntPtr foreground = Win32Helper.GetForegroundWindow();
        if (foreground == IntPtr.Zero)
        {
            return _hasSurfaceActivationFocus;
        }

        if (foreground == _hostWindowHandle)
        {
            return true;
        }

        if (_stackPopoverHostWindow is { WindowHandle: var popoverHandle } &&
            popoverHandle != IntPtr.Zero &&
            foreground == popoverHandle)
        {
            return true;
        }

        return Win32Helper.GetAncestor(foreground, Win32Helper.GA_ROOTOWNER) == _hostWindowHandle;
    }

    private bool IsSurfaceDragActive() =>
        _isSurfaceReorderDragActive || _stackPopoverDragActive;

    /// <summary>
    /// Whether this item's icon label may grow downward right now: sole
    /// selection, double-click-to-open mode, no marquee or drag in flight,
    /// and this view owns interaction (the popover view while a popover is
    /// open). The surface adds its own trimmed check before expanding.
    /// </summary>
    private bool ShouldExpandItemName(ListViewBase view, WidgetItem item)
    {
        bool isOpenOrRecentDoubleTap =
            _openRequestGate.IsActive(item.Path) ||
            IsOpenSelectionSuppressed(item) ||
            SelectedNameExpansionPolicy.IsWithinRecentDoubleTapSuppressionWindow(
                Environment.TickCount64,
                _lastDoubleTapTick,
                Win32Helper.GetDoubleClickTime(),
                (int)SlowClickRenameGraceMs);
        if (item is WidgetStackItem ||
            (IsStackPopoverInteractionActive &&
             !ReferenceEquals(view, _stackPopoverItemsView)) ||
            !SelectedNameExpansionPolicy.ShouldExpandSelectedItemName(
                _settingsService.Settings.FileWidget.DoubleClickToOpen,
                view.SelectedItems.Count,
                _isBoxSelecting,
                IsSurfaceDragActive(),
                isWindowFocused: IsSurfaceWindowKeyboardFocused(),
                isOpenInFlightOrSuppressed: isOpenOrRecentDoubleTap))
        {
            return false;
        }

        return view.SelectedItems.Count == 1 &&
            ReferenceEquals(view.SelectedItems[0], item);
    }

    // ── selected-name expansion overlay ──────────────────────────────────
    // The trimmed label cannot grow inside its fixed cell: ItemsWrapGrid
    // clips the content to the uniform slot, so extra lines never render.
    // Instead the host draws an expanded selection footprint as an overlay
    // above the items view (the same layer family as the rename editor),
    // growing from the tile's top down to, at most, the surface bottom.

    private TextBlock? _nameExpansionNameText;
    private Border? _nameExpansionSuppressedTile;
    private Border? _stackPopoverNameExpansionOverlay;
    private TextBlock? _stackPopoverNameExpansionText;

    private void UpdateNameExpansionOverlay(ListViewBase activeView)
    {
        bool isPopoverView = ReferenceEquals(activeView, _stackPopoverItemsView);
        WidgetItem? soleItem = activeView.SelectedItems.Count == 1
            ? activeView.SelectedItems[0] as WidgetItem
            : null;
        if (soleItem is not null &&
            ShouldExpandItemName(activeView, soleItem) &&
            activeView.ContainerFromItem(soleItem) is SelectorItem container &&
            FindDescendantByTag(container, "InteractiveSurface") is Border border &&
            FileItemSurface.FindOwner(border) is { Mode: FileItemSurfaceMode.Icon } surface &&
            surface.ItemNameText is { IsTextTrimmed: true } nameText)
        {
            Border? currentOverlay = isPopoverView
                ? _stackPopoverNameExpansionOverlay
                : NameExpansionOverlay;
            bool alreadyExpandedForSameItem =
                ReferenceEquals(_activeNameExpansionItem, soleItem) &&
                currentOverlay is { Visibility: Visibility.Visible };
            long sincePointerPress = Environment.TickCount64 - _lastItemPointerPressTick64;
            bool isFreshPointerSelection =
                !alreadyExpandedForSameItem &&
                _lastItemPointerPressTick64 > 0 &&
                sincePointerPress >= 0 &&
                sincePointerPress <= 400;
            if (isFreshPointerSelection)
            {
                if (!ReferenceEquals(_pendingNameExpansionItem, soleItem) ||
                    _pendingNameExpansionIsPopover != isPopoverView)
                {
                    HideNameExpansion(isPopoverView);
                    ArmDeferredNameExpansion(isPopoverView, soleItem);
                }
                return;
            }

            CancelPendingNameExpansion();
            ShowNameExpansion(isPopoverView, soleItem, surface, nameText);
        }
        else
        {
            HideNameExpansion(isPopoverView);
        }
    }

    private void ArmDeferredNameExpansion(bool isPopoverView, WidgetItem item)
    {
        CancelPendingNameExpansion();
        _pendingNameExpansionItem = item;
        _pendingNameExpansionIsPopover = isPopoverView;
        _nameExpansionTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(
                SelectedNameExpansionPolicy.ComputePointerNameExpansionDelayMs(
                    Win32Helper.GetDoubleClickTime()))
        };
        _nameExpansionTimer.Tick += OnNameExpansionTimerTick;
        _nameExpansionTimer.Start();
    }

    private void CancelPendingNameExpansion()
    {
        if (_nameExpansionTimer is not null)
        {
            _nameExpansionTimer.Stop();
            _nameExpansionTimer.Tick -= OnNameExpansionTimerTick;
            _nameExpansionTimer = null;
        }

        _pendingNameExpansionItem = null;
    }

    private void OnNameExpansionTimerTick(object? sender, object e)
    {
        WidgetItem? pendingItem = _pendingNameExpansionItem;
        bool isPopoverView = _pendingNameExpansionIsPopover;
        CancelPendingNameExpansion();
        if (pendingItem is null || _isDisposed)
        {
            return;
        }

        ListViewBase? activeView = isPopoverView ? _stackPopoverItemsView : GetActiveItemsView();
        if (activeView is null ||
            !ShouldExpandItemName(activeView, pendingItem) ||
            activeView.ContainerFromItem(pendingItem) is not SelectorItem container ||
            FindDescendantByTag(container, "InteractiveSurface") is not Border border ||
            FileItemSurface.FindOwner(border) is not { Mode: FileItemSurfaceMode.Icon } surface ||
            surface.ItemNameText is not { IsTextTrimmed: true } nameText)
        {
            return;
        }

        ShowNameExpansion(isPopoverView, pendingItem, surface, nameText);
    }

    private void ShowNameExpansion(
        bool isPopoverView,
        WidgetItem item,
        FileItemSurface surface,
        TextBlock nameText)
    {
        Border? overlay = isPopoverView
            ? EnsureStackPopoverNameExpansionOverlay()
            : NameExpansionOverlay;
        TextBlock? overlayText = isPopoverView
            ? _stackPopoverNameExpansionText
            : NameExpansionText;
        FrameworkElement? overlayHost = isPopoverView
            ? _stackPopoverSelectionHost
            : SelectionOverlay.Parent as FrameworkElement;
        if (overlay is null || overlayText is null || overlayHost is null)
        {
            return;
        }

        Border tile = surface.InteractiveBorder;
        Windows.Foundation.Point tileTopLeft = tile
            .TransformToVisual(overlayHost)
            .TransformPoint(new Windows.Foundation.Point(0, 0));
        Windows.Foundation.Point nameTopLeft = nameText
            .TransformToVisual(overlayHost)
            .TransformPoint(new Windows.Foundation.Point(0, 0));
        // Margins position inside the host's padding box, transforms report
        // against the element box; same correction the rename editor makes.
        if (overlayHost is Grid hostGrid)
        {
            tileTopLeft.X -= hostGrid.Padding.Left;
            tileTopLeft.Y -= hostGrid.Padding.Top;
            nameTopLeft.X -= hostGrid.Padding.Left;
            nameTopLeft.Y -= hostGrid.Padding.Top;
        }

        double hostBottom = overlayHost.ActualHeight -
            (overlayHost is Grid paddingHost ? paddingHost.Padding.Bottom : 0);
        double nameWidth = nameText.ActualWidth;
        double fullTextHeight = MeasureRenameTextHeight(
            item.Name,
            nameText.FontSize,
            double.IsFinite(nameText.MaxWidth)
                ? Math.Max(nameText.MaxWidth, nameWidth)
                : nameWidth);
        // The expanded selection footprint grows from the tile's top down to
        // the full label, clamped at the surface bottom.
        double expandBottom = Math.Min(
            nameTopLeft.Y + fullTextHeight + 3,
            hostBottom - 2);
        double overlayHeight = Math.Max(
            tile.ActualHeight,
            expandBottom - tileTopLeft.Y + 2);

        overlay.Margin = new Thickness(tileTopLeft.X, tileTopLeft.Y, 0, 0);
        overlay.Width = tile.ActualWidth;
        overlay.Height = overlayHeight;
        overlayText.FontSize = nameText.FontSize;
        overlayText.Text = item.Name;
        overlayText.MaxWidth = double.IsFinite(nameText.MaxWidth)
            ? Math.Max(40, nameText.MaxWidth)
            : Math.Max(40, nameWidth);
        overlayText.Margin = new Thickness(
            0,
            Math.Max(0, nameTopLeft.Y - tileTopLeft.Y),
            0,
            0);

        bool dark = Root.ActualTheme == ElementTheme.Dark;
        overlay.Background = new SolidColorBrush(
            FileItemSurfaceStyleCache.GetNeutralStateLayer(
                dark,
                FileItemSurfaceVisualState.Normal,
                isSelected: true));
        // Mirrors the selection ring tokens in FileItemSurfaceStyleCache.
        overlay.BorderBrush = new SolidColorBrush(
            dark
                ? Windows.UI.Color.FromArgb(0x8B, 0xFF, 0xFF, 0xFF)
                : Windows.UI.Color.FromArgb(0x72, 0x00, 0x00, 0x00));

        overlay.Visibility = Visibility.Visible;
        PlayNameExpansionFadeIn(overlay);

        // The overlay now owns this tile's selected look: blank the tile's
        // own selection (background, ring) and hide its truncated label so
        // nothing doubles under the overlay. The hidden label keeps hit
        // testing, so a click on the expanded label still reaches the slow-
        // click rename entry.
        RestoreNameExpansionSuppression();
        _activeNameExpansionItem = item;
        _nameExpansionSuppressedTile = tile;
        _nameExpansionNameText = nameText;
        tile.Background = null;
        tile.BorderBrush = null;
        nameText.Opacity = 0;
    }

    private void HideNameExpansion(bool isPopoverView)
    {
        if (_pendingNameExpansionItem is not null &&
            _pendingNameExpansionIsPopover == isPopoverView)
        {
            CancelPendingNameExpansion();
        }

        Border? overlay = isPopoverView
            ? _stackPopoverNameExpansionOverlay
            : NameExpansionOverlay;
        if (overlay is null && _nameExpansionSuppressedTile is null)
        {
            return;
        }

        StopNameExpansionFadeIn(overlay);
        if (overlay is not null)
        {
            overlay.Visibility = Visibility.Collapsed;
        }

        _activeNameExpansionItem = null;
        RestoreNameExpansionSuppression();
    }

    private void RestoreNameExpansionSuppression()
    {
        if (_nameExpansionNameText is { } nameText)
        {
            nameText.Opacity = 1;
        }

        if (_nameExpansionSuppressedTile is { } tile)
        {
            _nameExpansionSuppressedTile = null;
            _nameExpansionNameText = null;
            // Bring the tile's own selected look back immediately instead of
            // waiting for the next selection-driven refresh.
            ApplyItemSurfaceVisual(
                tile,
                FileItemSurface.FindOwner(tile)?.VisualState ??
                    FileItemSurfaceVisualState.Normal);
        }
    }

    private void HideAllNameExpansions()
    {
        CancelPendingNameExpansion();
        HideNameExpansion(isPopoverView: false);
        HideNameExpansion(isPopoverView: true);
    }

    private Border? EnsureStackPopoverNameExpansionOverlay()
    {
        if (_stackPopoverNameExpansionOverlay is { } existing)
        {
            return existing;
        }

        if (_stackPopoverSelectionHost is not { } itemsHost)
        {
            return null;
        }

        var text = new TextBlock
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            TextAlignment = TextAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            TextWrapping = TextWrapping.Wrap
        };
        var overlay = new Border
        {
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            Background = new SolidColorBrush(Colors.Transparent),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(2),
            IsHitTestVisible = false,
            Visibility = Visibility.Collapsed,
            Child = text
        };
        Canvas.SetZIndex(overlay, 35);
        itemsHost.Children.Add(overlay);
        _stackPopoverNameExpansionOverlay = overlay;
        _stackPopoverNameExpansionText = text;
        return overlay;
    }

    private void ReleaseStackPopoverNameExpansionOverlay()
    {
        if (_stackPopoverNameExpansionOverlay is { } overlay)
        {
            overlay.Child = null;
            _stackPopoverSelectionHost?.Children.Remove(overlay);
        }

        _stackPopoverNameExpansionOverlay = null;
        _stackPopoverNameExpansionText = null;
    }

    private static void PlayNameExpansionFadeIn(Border overlay)
    {
        Visual visual = ElementCompositionPreview.GetElementVisual(overlay);
        Compositor compositor = visual.Compositor;
        ScalarKeyFrameAnimation animation = compositor.CreateScalarKeyFrameAnimation();
        // A short lift, not a blink. Composition keeps this NativeAOT-safe;
        // XAML storyboards carry trimming metadata risk here.
        animation.InsertKeyFrame(0.0f, 0.55f);
        animation.InsertKeyFrame(
            1.0f,
            1.0f,
            compositor.CreateCubicBezierEasingFunction(
                new System.Numerics.Vector2(0.4f, 0.0f),
                new System.Numerics.Vector2(0.2f, 1.0f)));
        animation.Duration = TimeSpan.FromMilliseconds(90);
        visual.StartAnimation("Opacity", animation);
    }

    private static void StopNameExpansionFadeIn(Border? overlay)
    {
        if (overlay is null)
        {
            // HideNameExpansion also runs for the suppression-only case,
            // where the overlay is gone but the tile still needs restoring.
            return;
        }

        ElementCompositionPreview.GetElementVisual(overlay)
            .StopAnimation("Opacity");
    }

    private void ApplySelectionRectangleAppearance()
    {
        ApplySelectionRectangleAppearance(SelectionRectangle);
        if (_stackPopoverSelectionRectangle is { } popoverRectangle)
        {
            ApplySelectionRectangleAppearance(popoverRectangle);
        }
    }

    private void ApplySelectionRectangleAppearance(Border rectangle)
    {
        // Marquee selection reports what the pointer is sweeping over, so it
        // draws the neutral interaction palette rather than the accent.
        rectangle.Background = SharedBrushCache.GetOrCreate(
            NeutralInteractionBrush.Fill(rectangle));
        rectangle.BorderBrush = SharedBrushCache.GetOrCreate(
            NeutralInteractionBrush.Line(rectangle));
        rectangle.BorderThickness = new Thickness(1);
        rectangle.CornerRadius = new CornerRadius(0);
        rectangle.Opacity = 1;
    }

    private void ItemSurface_Loaded(
        object sender,
        RoutedEventArgs e)
    {
        if (sender is FileItemSurface surface)
        {
            // Popover templates are created lazily and avoid runtime bindings
            // to the parent ItemsControl so they add no Native AOT trim paths.
            // Main-surface templates already supply this value through XAML;
            // assigning the same context here is a safe fallback for both.
            surface.LayoutContext ??= ViewModel;
            // State and data-context callbacks are wired once by the template.
            // They must already work during first realization and remain
            // connected when WinUI recycles an item without another Loaded.
            ApplyOpeningStateToSurface(surface);
        }

        if (FileItemSurface.TryGetInteractiveBorder(sender) is { } border)
        {
            RestoreStackAnimationElement(border);
            _itemSurfaces.Add(border);
            ApplyItemSurfaceVisual(
                border,
                (sender as FileItemSurface)?.VisualState ?? FileItemSurfaceVisualState.Normal,
                sender as FileItemSurface);
        }
    }

    private void ItemSurface_Unloaded(
        object sender,
        RoutedEventArgs e)
    {
        if (FileItemSurface.TryGetInteractiveBorder(sender) is { } border)
        {
            RestoreStackAnimationElement(border);
            if (ReferenceEquals(border, _folderDropTarget))
            {
                _folderDropTarget = null;
                _folderDropVisualActive = false;
            }

            _itemSurfaces.Remove(border);
        }
    }

    private void ItemSurface_VisualStateChanged(
        object? sender,
        FileItemSurfaceVisualStateChangedEventArgs e)
    {
        if (_isDisposed)
        {
            return;
        }

        if (FileItemSurface.TryGetInteractiveBorder(sender) is { } border)
        {
            ApplyItemSurfaceVisual(border, e.State, sender as FileItemSurface);
        }
    }

    private void ItemSurface_PointerPressed(
        object sender,
        PointerRoutedEventArgs e)
    {
        if (FileItemSurface.TryGetInteractiveBorder(sender) is not { } border ||
            border.DataContext is not WidgetItem item)
        {
            return;
        }

        var pointerPoint = e.GetCurrentPoint(border);
        bool isPrimaryContact =
            pointerPoint.Properties.IsLeftButtonPressed ||
            pointerPoint.PointerDeviceType is
                PointerDeviceType.Touch or PointerDeviceType.Pen &&
            pointerPoint.IsInContact;
        bool isSecondaryMouseContact =
            !isPrimaryContact &&
            pointerPoint.PointerDeviceType is
                PointerDeviceType.Mouse or PointerDeviceType.Touchpad &&
            pointerPoint.Properties.IsRightButtonPressed;
        if (!isPrimaryContact && !isSecondaryMouseContact)
        {
            return;
        }

        if (isSecondaryMouseContact)
        {
            TryArmElevatedItemPointerDrag(sender, item, e);
            return;
        }

        _lastItemPointerPressTick64 = Environment.TickCount64;
        if (!IsHostedInStackPopover(sender) &&
            border.XamlRoot is not null &&
            XamlRoot is not null &&
            ReferenceEquals(border.XamlRoot, XamlRoot))
        {
            DeskBox.Views.WidgetWindowBase.TryActivateOwnerForKeyboardInput(
                this,
                "file-item-select",
                expectTextInput: false);
        }
        if (ReferenceEquals(item, _pendingNameExpansionItem))
        {
            // Second primary stroke on the item before the deferred expansion
            // fired (double-click in progress): disarm immediately so the
            // label never flashes between press and DoubleTapped.
            CancelPendingNameExpansion();
        }

        // Slow-click rename reads this flag in ItemClick: a click only enters
        // rename when its press landed on the name label, never on the icon
        // (where a press usually stages a drag). List mode keeps whole-row
        // hit semantics, matching Explorer detail view.
        _lastItemPressOnLabel =
            FileItemSurface.FindOwner(border) is not { } pressedSurface ||
            IsPointerWithinNameLabel(pressedSurface, e);

        ListViewBase listView = GetActiveItemsView();
        _pendingPointerDragItems = ResolvePendingPointerDragItemsOnPress(
            item,
            listView.SelectedItems.OfType<WidgetItem>().ToArray(),
            Win32Helper.IsKeyPressed(Windows.System.VirtualKey.Shift),
            Win32Helper.IsKeyPressed(Windows.System.VirtualKey.Control));
        WidgetItem[] candidates = item is WidgetStackItem stack ? ExpandStackDragMembers(stack)
            : _pendingPointerDragItems.Length == 0 ? [item] : _pendingPointerDragItems;
        StartPressedDragAvailabilityCheck(candidates);
        TryArmElevatedItemPointerDrag(sender, item, e);
        // Keep pointer-down selection read-only. The native selector commits
        // its final state after ItemClick; changing SelectedItems here makes
        // the same click toggle twice and can leave a stale custom highlight.
        // The snapshot above only preserves an existing multi-selection for a
        // drag that starts on one of its selected anchors.
    }

    private static bool IsPointerWithinNameLabel(
        FileItemSurface surface,
        PointerRoutedEventArgs e)
    {
        if (surface.Mode != FileItemSurfaceMode.Icon)
        {
            return true;
        }

        TextBlock nameText = surface.ItemNameText;
        Windows.Foundation.Point point = e.GetCurrentPoint(nameText).Position;
        return point.X >= 0 &&
            point.Y >= 0 &&
            point.X <= nameText.ActualWidth &&
            point.Y <= nameText.ActualHeight;
    }

    private void ItemSurface_PointerGestureEnded(
        object sender,
        PointerRoutedEventArgs e)
    {
        DisarmElevatedPointerDragCandidate(e.Pointer.PointerId);
        // The press that staged the drag snapshot ended without a drag. The
        // snapshot must not outlive its gesture: an item-container release or
        // capture loss never reaches the view-level PointerReleased, and the
        // stale snapshot then keeps the deactivation selection clear guarded
        // (it reads as an active drag) after an opened file's app takes the
        // foreground.
        _pendingPointerDragItems = [];
        if (!IsHostedInStackPopover(sender))
        {
            SchedulePostPointerActivationFocusHealIfPending();
        }
    }

    private void ItemSurface_DragOver(
        object sender,
        DragEventArgs e)
    {
        bool hostedInPopover = IsHostedInStackPopover(sender);
        DragPayloadSnapshot payload = GetDragPayload(e.DataView);
        if (!payload.HasSurfacePathData)
        {
            return;
        }

        if (!TryGetFolderDropTarget(sender, out Border border, out WidgetItem targetFolder))
        {
            if (TryGetRecycleBinDropTarget(sender, out Border binBorder, out WidgetItem binTile))
            {
                if ((hostedInPopover || payload.IsInternalReorder || payload.IsStackPopoverMemberDrag) &&
                    !IsPointerOverLaunchIcon(sender, e))
                {
                    if (ReferenceEquals(binBorder, _folderDropTarget))
                    {
                        ClearFolderDropTarget();
                    }
                    return;
                }

                HandleRecycleBinDragOver(e, binBorder, binTile);
                return;
            }

            TryHandleLaunchTargetDragOver(sender, e);
            return;
        }

        if ((hostedInPopover || payload.IsInternalReorder || payload.IsStackPopoverMemberDrag) &&
            !IsPointerOverLaunchIcon(sender, e))
        {
            if (ReferenceEquals(border, _folderDropTarget))
            {
                ClearFolderDropTarget();
            }
            return;
        }

        string targetFolderPath = ItemDropBehaviorPolicy.TryGetFolderDropDestinationPath(
            targetFolder,
            out string resolvedFolderPath)
            ? resolvedFolderPath
            : targetFolder.Path;

        e.Handled = true;
        // A folder item is an explicit filesystem destination. Cancel any
        // insertion preview that the root produced before the pointer entered
        // the folder so DragItemsCompleted cannot commit a stale reorder.
        if (_isSurfaceReorderDragActive ||
            _surfaceReorderInsertionIndex >= 0)
        {
            PersistSurfaceReorder();
        }
        ClearExternalDropPreviewPlacement();

        if (!payload.IsDeskBoxFileDrag && payload.HasSurfacePathData)
        {
            SuppressExternalDragOperationBadge(e, ShellDragWindowActiveFor(hostedInPopover));
        }

        IReadOnlyList<string> hoverPaths = GetEffectiveHoverPaths(payload);
        if (_isImportBusy ||
            !payload.HasSurfacePathData ||
            HasTransferConflict(hoverPaths, targetFolderPath))
        {
            e.AcceptedOperation = DataPackageOperation.None;
            ClearFolderDropTarget();
            return;
        }

        if (IsUnsafeFolderDrop(hoverPaths, targetFolderPath))
        {
            e.AcceptedOperation = DataPackageOperation.None;
            if (payload.IsDeskBoxFileDrag)
            {
                ApplyDeskBoxFileDragFeedback(
                    e,
                    DataPackageOperation.None,
                    T("Widget.CannotMoveToFolder"));
            }
            ClearFolderDropTarget();
            return;
        }

        if (AreAllSourcesAlreadyInDestinationLexically(
                hoverPaths,
                targetFolderPath))
        {
            e.AcceptedOperation = DataPackageOperation.None;
            if (payload.IsDeskBoxFileDrag)
            {
                ApplyDeskBoxFileDragFeedback(
                    e,
                    DataPackageOperation.None,
                    T("Widget.DragCaption.CurrentWidget"));
            }
            ClearFolderDropTarget();
            return;
        }

        FileDropIntent resolvedIntent = ResolveSurfaceDropIntent(
            payload.DataView,
            e.AllowedOperations,
            destinationFolderPath: targetFolderPath);
        DataPackageOperation operation =
            ToDataPackageOperation(resolvedIntent);
        e.AcceptedOperation = operation;
        if (operation == DataPackageOperation.None)
        {
            ClearFolderDropTarget();
            return;
        }

        SetFolderDropTarget(border);
        if (payload.IsDeskBoxFileDrag)
        {
            ApplyDeskBoxFileDragFeedback(
                e,
                operation,
                FormatDropCaption(resolvedIntent, targetFolder.Name));
        }
    }

    private void ItemSurface_DragLeave(
        object sender,
        DragEventArgs e)
    {
        if (!TryGetFolderDropTarget(sender, out Border border, out _))
        {
            // A recycle-bin tile rides the folder drop-target visual, and the
            // root feedback path only clears the recorded folder target: the
            // bin must drop its highlight when the pointer really leaves.
            if (TryGetRecycleBinDropTarget(sender, out Border binBorder, out _) &&
                !IsPointerInsideDropElement(binBorder, e))
            {
                ClearFolderDropTarget();
            }

            // A shortcut tile stays the recorded release target while the
            // pointer is still over it: refreshing a ListView container during
            // the real-time reorder preview can raise DragLeave even though the
            // pointer never moved, which would otherwise discard the record.
            if (TryGetLaunchDropTarget(sender, out Border launchBorder, out _) &&
                !IsPointerInsideDropElement(launchBorder, e))
            {
                ClearInternalLaunchHover();
                // The tile really lost the pointer. Later root DragOver calls
                // only clear the folder and stack targets, so the launch hover
                // would otherwise stay painted until the gesture ends.
                ClearLaunchDropTarget();
            }

            return;
        }

        e.Handled = true;
        if (IsPointerInsideDropElement(border, e))
        {
            return;
        }

        if (ReferenceEquals(border, _folderDropTarget))
        {
            ClearFolderDropTarget();
        }
    }

    private async void ItemSurface_Drop(
        object sender,
        DragEventArgs e)
    {
        bool hostedInPopover = IsHostedInStackPopover(sender);
        DragPayloadSnapshot payload = GetDragPayload(e.DataView);
        if (!payload.HasSurfacePathData)
        {
            return;
        }

        if (!TryGetFolderDropTarget(sender, out Border folderBorder, out WidgetItem targetFolder))
        {
            if (TryGetRecycleBinDropTarget(sender, out Border binBorder, out WidgetItem binTile))
            {
                if ((hostedInPopover || payload.IsInternalReorder || payload.IsStackPopoverMemberDrag) &&
                    !IsPointerOverLaunchIcon(sender, e))
                {
                    if (ReferenceEquals(binBorder, _folderDropTarget))
                    {
                        ClearFolderDropTarget();
                    }
                    return;
                }

                if (hostedInPopover)
                {
                    MarkStackPopoverXamlDropClaimed(e.DataView);
                }
                await HandleRecycleBinDropAsync(e, binTile);
                return;
            }

            await TryHandleLaunchTargetDropAsync(sender, e);
            return;
        }

        if ((hostedInPopover || payload.IsInternalReorder || payload.IsStackPopoverMemberDrag) &&
            !IsPointerOverLaunchIcon(sender, e))
        {
            if (ReferenceEquals(folderBorder, _folderDropTarget))
            {
                ClearFolderDropTarget();
            }
            return;
        }

        string targetFolderPath = ItemDropBehaviorPolicy.TryGetFolderDropDestinationPath(
            targetFolder,
            out string resolvedFolderPath)
            ? resolvedFolderPath
            : targetFolder.Path;

        e.Handled = true;
        if (hostedInPopover)
        {
            MarkStackPopoverXamlDropClaimed(e.DataView);
        }
        // DragOver may have advertised Move. Do not complete the drag with that
        // result until the destination transfer has actually succeeded.
        e.AcceptedOperation = DataPackageOperation.None;
        ClearFolderDropTarget();
        PersistSurfaceReorder();
        RestoreDropContentOpacity();

        TraceTargetDropEntered("folder", payload, e);
        if (_isImportBusy ||
            !payload.HasSurfacePathData ||
            HasTransferConflict(payload.Paths, targetFolderPath))
        {
            e.AcceptedOperation = DataPackageOperation.None;
            if (HasTransferConflict(payload.Paths, targetFolderPath))
            {
                FileTransferPathState targetState =
                    GetTransferState(targetFolder);
                ShowTransferBlockedFeedback(
                    targetState.IsActive
                        ? targetState
                        : _fileService.TransferSessions.GetState(
                            payload.Paths.FirstOrDefault()));
            }
            ResetDragPayloadCache();
            return;
        }

        var drop = CaptureSurfaceDrop(e, targetFolderPath);
        var deferral = e.GetDeferral();
        bool move = false;
        string? sourceWidgetId = null;
        string[] sourcePaths = [];
        bool containsTempFiles = false;
        bool hadDropModifier = drop.HasModifier;
        bool autoProtectedExternalCopy = false;
        FileDropIntent resolvedIntent = FileDropIntent.None;
        var preExistingMergeSnapshots =
            new Dictionary<string, HashSet<string>?>(StringComparer.OrdinalIgnoreCase);
        _lastImportSkippedUndisplayableCount = 0;
        _lastImportShowedDedicatedWarning = false;
        _lastImportCompletedItemCount = 0;
        _lastImportUndoHistoryId = null;
        // Surface-level and folder-target drops share the same acquisition
        // phase. Show preparation feedback before resolving StorageItems so a
        // large external payload never leaves the widget looking frozen.
        BeginTrackedImport();
        try
        {
            using DroppedFileBatch batch = await GetSurfaceDropFilesAsync(e.DataView);
            var droppedFiles = batch.Files.DistinctBy(file => file.Path, StringComparer.OrdinalIgnoreCase).ToArray();
            sourcePaths = droppedFiles.Select(file => file.Path).ToArray();
            bool transferConflict = HasTransferConflict(
                sourcePaths,
                targetFolderPath);
            bool unsafeFolderDrop = IsUnsafeFolderDrop(
                sourcePaths,
                targetFolderPath);
            bool sameDirectoryDrop = sourcePaths.Length > 0 &&
                await AreAllSourcesAlreadyInDestinationResolvedAsync(
                    sourcePaths,
                    targetFolderPath);
            if (sourcePaths.Length == 0 ||
                transferConflict ||
                unsafeFolderDrop ||
                sameDirectoryDrop)
            {
                e.AcceptedOperation = DataPackageOperation.None;
                if (transferConflict)
                {
                    FileTransferPathState targetState =
                        GetTransferState(targetFolder);
                    ShowTransferBlockedFeedback(
                        targetState.IsActive
                            ? targetState
                            : _fileService.TransferSessions.GetState(
                                sourcePaths.FirstOrDefault()));
                }
                if (sameDirectoryDrop)
                {
                    ShowSameDirectoryDropFeedback();
                }
                else if (sourcePaths.Length > 0 && !transferConflict)
                {
                    ShowFeedback(new(
                        T("Widget.CannotMoveToFolder"),
                        WidgetFeedbackSeverity.Warning,
                        "folder-drop-unsafe"));
                }
                return;
            }

            containsTempFiles = droppedFiles.Any(static file => file.ForceManagedCopy);
            resolvedIntent = ResolveSurfaceDropIntent(
                e.DataView, drop.Allowed,
                forceCopy: containsTempFiles,
                destinationFolderPath: targetFolderPath,
                sourcePathsOverride: sourcePaths,
                probeBudget: PathOriginClassifier.DefaultDropProbeBudget,
                drop: drop);
            DataPackageOperation operation =
                ToDataPackageOperation(resolvedIntent);
            if (operation == DataPackageOperation.None)
            {
                return;
            }

            move = operation == DataPackageOperation.Move;
            bool createShortcuts = resolvedIntent == FileDropIntent.Shortcut;
            // Snapshot the protection classification at drop time (modifier
            // keys are still held here); recomputing after the awaited
            // transfer would misclassify once the user releases the keys.
            autoProtectedExternalCopy = IsAutoProtectedExternalCopyDrop(
                sourcePaths,
                payload.IsDeskBoxFileDrag,
                resolvedIntent,
                targetFolderPath, hadDropModifier);
            sourceWidgetId = TryGetString(
                e.DataView.Properties,
                DeskBoxDragData.SourceWidgetIdProperty);

            EnsureTrackedImportStarted();
            IProgress<FileService.FileTransferProgress> progress =
                new CallbackProgress<FileService.FileTransferProgress>(
                    ReportImportProgress);
            try
            {
                var results = new List<FileService.FileTransferResult>();
                int userSkippedCount = 0;
                string[] regularPaths = droppedFiles
                    .Where(file => !file.ForceManagedCopy)
                    .Select(file => file.Path)
                    .ToArray();
                if (!createShortcuts)
                {
                    regularPaths = await RemoveUndisplayableFolderDropPathsAsync(
                        regularPaths);
                }

                if (regularPaths.Length > 0)
                {
                    if (createShortcuts)
                    {
                        IReadOnlyList<string> created =
                            await CreateShortcutFilesAsync(
                                droppedFiles.Where(file => !file.ForceManagedCopy)
                                    .ToArray(),
                                targetFolderPath,
                                T("Widget.CreateShortcut"),
                                ActiveImportCancellationToken);
                        results.AddRange(created.Select(path =>
                            new FileService.FileTransferResult(path, path)));
                    }
                    else
                    {
                        if (move)
                        {
                            preExistingMergeSnapshots = await Task.Run(
                                () => OrganizerService.SnapshotPreExistingMergeDestinations(
                                    regularPaths,
                                    targetFolderPath),
                                ActiveImportCancellationToken);
                        }

                        userSkippedCount += AppendTransferResults(results, await _fileService.TransferItemsWithResultAsync(
                            regularPaths,
                            targetFolderPath,
                            move,
                            progress,
                            ActiveImportCancellationToken,
                            useShellProgress: true,
                            ownerWindowHandle: _hostWindowHandle));
                    }
                }

                string[] forcedCopyPaths = droppedFiles
                    .Where(file => file.ForceManagedCopy)
                    .Select(file => file.Path)
                    .ToArray();
                forcedCopyPaths = await RemoveUndisplayableFolderDropPathsAsync(
                    forcedCopyPaths);
                if (forcedCopyPaths.Length > 0)
                {
                    userSkippedCount += AppendTransferResults(results, await _fileService.TransferItemsWithResultAsync(
                        forcedCopyPaths,
                        targetFolderPath,
                        move: false,
                        progress: progress,
                        cancellationToken: ActiveImportCancellationToken, useShellProgress: true, ownerWindowHandle: _hostWindowHandle));
                }

                if (!string.IsNullOrWhiteSpace(ViewModel.MappedFolderPath))
                {
                    await ViewModel.RefreshFromConfigAsync(clearIconCacheBeforeHydration: false);
                }

                string[] movedSourcePaths = move
                    ? results
                        .Where(result => regularPaths.Contains(
                            result.SourcePath,
                            StringComparer.OrdinalIgnoreCase))
                        .Select(result => result.SourcePath)
                        .ToArray()
                    : [];
                if (!move && !createShortcuts) await ViewModel.RememberCopiesAsync(results);
                string? routedUndoHistoryId = null;
                if (move && results.Count > 0)
                {
                    routedUndoHistoryId = ResolveUndoEntryId(
                        await ViewModel.RecordSubfolderMoveUndoAsync(
                            results,
                            preExistingMergeSnapshots,
                            sourceWidgetId));
                }

                await NotifyFolderDropMovedOutAsync(
                    movedSourcePaths,
                    sourceWidgetId,
                    payload.IsStackPopoverMemberDrag);

                e.AcceptedOperation = ResolveSafeDropCompletionOperation(
                    operation,
                    payload.IsDeskBoxFileDrag,
                    regularPaths.Length,
                    movedSourcePaths.Length,
                    e.AllowedOperations.HasFlag(DataPackageOperation.Copy));
                e.AcceptedOperation = DeskBoxDragData.ResolveFileDropCompletionFeedbackOperation(
                    e.DataView, e.AcceptedOperation, e.AllowedOperations);

                if (move)
                {
                    _cutClipboardPaths = [];
                    ApplyCutState();
                }

                bool routedShowedSkipWarning = ShowSkippedTransferFeedback(userSkippedCount);
                if (batch.SkippedCount > 0)
                {
                    ShowMaterializationSkippedWarning(batch.SkippedCount);
                    routedShowedSkipWarning = true;
                }
                if (!routedShowedSkipWarning && results.Count > 0 && createShortcuts)
                {
                    // Shortcut wording stays in-widget (exact); move/copy
                    // success flows through the HUD receipt chain below.
                    ShowFeedback(new(
                        _localizationService.Format(
                            "Widget.ShortcutsCreatedInFolder",
                            targetFolder.Name,
                            results.Count),
                        WidgetFeedbackSeverity.Success,
                        "folder-drop-shortcut"));
                }

                if (!routedShowedSkipWarning &&
                    results.Count > 0 &&
                    !createShortcuts &&
                    resolvedIntent is FileDropIntent.Move or FileDropIntent.Copy)
                {
                    TryShowSubfolderDropHudReceipt(
                        resolvedIntent,
                        sourcePaths,
                        payload.IsDeskBoxFileDrag,
                        moved: move,
                        results.Count,
                        routedUndoHistoryId,
                        sourceWidgetId,
                        targetFolderPath,
                        containsTempFiles,
                        hadDropModifier,
                        autoProtectedExternalCopy,
                        fallbackMessage: !move
                            ? _localizationService.Format(
                                "Widget.CopiedToFolder",
                                targetFolder.Name,
                                results.Count)
                            : null);
                }

                await CompleteTrackedImportAsync(
                    ImportCompletionState.Completed);
            }
            catch (OperationCanceledException)
            {
                await CompleteTrackedImportAsync(
                    ImportCompletionState.Canceled);
                throw;
            }
            catch
            {
                await CompleteTrackedImportAsync(
                    ImportCompletionState.Failed);
                throw;
            }
        }
        catch (OperationCanceledException canceledEx)
        {
            e.AcceptedOperation = DataPackageOperation.None;
            App.Log($"[WidgetSurface] Folder drop canceled id={WidgetId}");
            int cancelCompletedCount = 0;
            string? cancelUndoHistoryId = null;
            if (move &&
                canceledEx is FileService.IFileTransferWithCompletedResults partialCancel &&
                partialCancel.CompletedResults.Count > 0)
            {
                cancelCompletedCount = partialCancel.CompletedResults.Count;
                cancelUndoHistoryId = await HandlePartialSubfolderMoveCompletionAsync(
                    partialCancel.CompletedResults,
                    preExistingMergeSnapshots,
                    sourceWidgetId,
                    payload.IsStackPopoverMemberDrag);
            }
            await RefreshAfterInterruptedFolderImportAsync();
            if (_activeImportCancellation is not null)
            {
                await CompleteTrackedImportAsync(
                    ImportCompletionState.Canceled);
            }
            if (cancelCompletedCount > 0 &&
                resolvedIntent is FileDropIntent.Move or FileDropIntent.Copy)
            {
                TryShowSubfolderDropHudReceipt(
                    resolvedIntent,
                    sourcePaths,
                    payload.IsDeskBoxFileDrag,
                    moved: move,
                    cancelCompletedCount,
                    cancelUndoHistoryId,
                    sourceWidgetId,
                    targetFolderPath,
                    containsTempFiles,
                    hadDropModifier,
                    autoProtectedExternalCopy,
                    fallbackMessage: !move
                        ? _localizationService.Format(
                            "Widget.CopiedToFolder",
                            targetFolder.Name,
                            cancelCompletedCount)
                        : null);
            }
        }
        catch (Exception ex)
        {
            e.AcceptedOperation = DataPackageOperation.None;
            App.Log($"[WidgetSurface] Folder drop failed id={WidgetId}: {ex}");
            if (move && ex is FileService.IFileTransferWithCompletedResults partialFailure)
            {
                await HandlePartialSubfolderMoveCompletionAsync(
                    partialFailure.CompletedResults,
                    preExistingMergeSnapshots,
                    sourceWidgetId,
                    payload.IsStackPopoverMemberDrag);
            }
            await RefreshAfterInterruptedFolderImportAsync();
            ShowFeedback(new(
                $"{T("Widget.MoveToFolderFailed")}: {ex.Message}",
                WidgetFeedbackSeverity.Error,
                "folder-drop-error"));
            if (_activeImportCancellation is not null)
            {
                await CompleteTrackedImportAsync(
                    ImportCompletionState.Failed);
            }
        }
        finally
        {
            if (_activeImportCancellation is not null)
            {
                CancelAndResetTrackedImport();
            }
            ResetExternalDropPreview();
            ResetDragPayloadCache();
            deferral.Complete();
        }
    }

    private async Task NotifyFolderDropMovedOutAsync(
        string[] movedSourcePaths,
        string? sourceWidgetId,
        bool isStackPopoverMemberDrag)
    {
        if (movedSourcePaths.Length == 0)
        {
            return;
        }

        if (string.Equals(sourceWidgetId, WidgetId, StringComparison.OrdinalIgnoreCase))
        {
            await ViewModel.HandleItemsMovedOutAsync(movedSourcePaths);
            if (isStackPopoverMemberDrag)
            {
                QueueStackPopoverReconciliation();
            }
        }
        else if (sourceWidgetId is { Length: > 0 } &&
                 App.Current?.WidgetManager is { } manager)
        {
            await manager.NotifyItemsMovedOutAsync(
                sourceWidgetId,
                movedSourcePaths);
        }
    }

    /// <summary>
    /// Removes entries the widget item list can never display from a
    /// folder-tile drop. Folder-tile transfers bypass the ViewModel import
    /// gate, so the filter is applied here; refused entries stay at their
    /// source instead of landing invisible inside the folder.
    /// </summary>
    private async Task<string[]> RemoveUndisplayableFolderDropPathsAsync(
        IReadOnlyList<string> paths)
    {
        string[] materialized = paths.ToArray();
        if (materialized.Length == 0)
        {
            return materialized;
        }

        string[] displayable = await Task.Run(() => materialized
            .Where(path => !FileService.IsFilteredFromWidgetDisplay(path))
            .ToArray());
        int skippedCount = materialized.Length - displayable.Length;
        if (skippedCount > 0)
        {
            App.Log(
                $"[Import] Refused undisplayable folder drop widget={WidgetId} " +
                $"skipped={skippedCount} requested={materialized.Length}");
            ShowFeedback(new(
                _localizationService.Format(
                    "Widget.ImportSkippedUndisplayable",
                    skippedCount),
                WidgetFeedbackSeverity.Warning,
                "file-import-skipped-undisplayable"));
        }

        return displayable;
    }

    /// <summary>
    /// Outcome of a subfolder import, shared by all four subfolder drop entry
    /// points: <see cref="Imported"/> keeps the legacy bool semantics, while
    /// the remaining fields let the callers build exact HUD receipts —
    /// including partial batches, which record undo history but used to
    /// return a bare false and lose the receipt entirely.
    /// </summary>
    internal readonly record struct FolderImportOutcome(
        bool Imported,
        int CompletedCount,
        bool ShowedDedicatedWarning,
        string? UndoHistoryId);

    private static string? ResolveUndoEntryId(OrganizationHistoryEntry? entry) =>
        entry is { CanUndo: true, IsUndone: false } undoable ? undoable.Id : null;

    private async Task<FolderImportOutcome> ImportNativeDroppedFilesIntoFolderAsync(
        IReadOnlyList<DroppedFilePath> droppedFiles,
        WidgetItem targetFolder,
        bool move,
        FileDropIntent? intentOverride = null,
        string? sourceWidgetIdOverride = null)
    {
        // Reset the shared import bookkeeping: subfolder imports do not flow
        // through ImportDroppedFilesAsync, so stale counters or a stale undo
        // id from a previous (main-surface) import must not gate or bind this
        // batch's receipt.
        _lastImportSkippedUndisplayableCount = 0;
        _lastImportShowedDedicatedWarning = false;
        _lastImportCompletedItemCount = 0;
        _lastImportUndoHistoryId = null;

        if (targetFolder is FolderNavigationDrop navigation && !await ValidatePathDropAsync(navigation))
        {
            return new FolderImportOutcome(false, 0, false, null);
        }

        string targetFolderPath = ItemDropBehaviorPolicy.TryGetFolderDropDestinationPath(
            targetFolder,
            out string resolvedFolderPath)
            ? resolvedFolderPath
            : targetFolder.Path;
        string[] sourcePaths = droppedFiles
            .Select(file => file.Path)
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        string? matchedSourceWidgetId = sourceWidgetIdOverride;
        if (string.IsNullOrWhiteSpace(matchedSourceWidgetId) &&
            ActiveDeskBoxDragRegistry.TryMatch(
                sourcePaths,
                out _,
                out string registryWidgetId,
                out _))
        {
            matchedSourceWidgetId = registryWidgetId;
        }
        if (HasTransferConflict(sourcePaths, targetFolderPath))
        {
            FileTransferPathState targetState = GetTransferState(targetFolder);
            ShowTransferBlockedFeedback(
                targetState.IsActive
                    ? targetState
                    : _fileService.TransferSessions.GetState(
                        sourcePaths.FirstOrDefault()));
            return new FolderImportOutcome(false, 0, false, null);
        }

        if (sourcePaths.Length == 0 ||
            IsUnsafeFolderDrop(sourcePaths, targetFolderPath))
        {
            if (sourcePaths.Length > 0)
            {
                ShowFeedback(new(
                    T("Widget.CannotMoveToFolder"),
                    WidgetFeedbackSeverity.Warning,
                    "native-folder-drop-unsafe"));
            }

            return new FolderImportOutcome(false, 0, false, null);
        }

        var preExistingMergeSnapshots =
            new Dictionary<string, HashSet<string>?>(StringComparer.OrdinalIgnoreCase);
        BeginTrackedImport();
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        App.Log(
            $"[Import] Native folder import start widget={WidgetId} " +
            $"target='{targetFolderPath}' count={sourcePaths.Length} " +
            $"move={move}");
        try
        {
            EnsureTrackedImportStarted();
            IProgress<FileService.FileTransferProgress> progress =
                new CallbackProgress<FileService.FileTransferProgress>(
                    ReportImportProgress);
            var results = new List<FileService.FileTransferResult>();
            int userSkippedCount = 0;
            bool createShortcuts = intentOverride == FileDropIntent.Shortcut;
            string[] regularPaths = droppedFiles
                .Where(file => !file.ForceManagedCopy)
                .Select(file => file.Path)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            if (!createShortcuts)
            {
                regularPaths = await RemoveUndisplayableFolderDropPathsAsync(
                    regularPaths);
            }

            if (regularPaths.Length > 0)
            {
                if (createShortcuts)
                {
                    IReadOnlyList<string> created =
                        await CreateShortcutFilesAsync(
                            droppedFiles.Where(file => !file.ForceManagedCopy)
                                .ToArray(),
                            targetFolderPath,
                            T("Widget.CreateShortcut"),
                            ActiveImportCancellationToken);
                    results.AddRange(created.Select(path =>
                        new FileService.FileTransferResult(path, path)));
                }
                else
                {
                    if (move)
                    {
                        preExistingMergeSnapshots = await Task.Run(
                            () => OrganizerService.SnapshotPreExistingMergeDestinations(
                                regularPaths,
                                targetFolderPath),
                            ActiveImportCancellationToken);
                    }

                    userSkippedCount += AppendTransferResults(results, await _fileService.TransferItemsWithResultAsync(
                        regularPaths,
                        targetFolderPath,
                        move,
                        progress,
                        ActiveImportCancellationToken,
                        useShellProgress: true,
                        ownerWindowHandle: _hostWindowHandle));
                }
            }

            string[] forcedCopyPaths = droppedFiles
                .Where(file => file.ForceManagedCopy)
                .Select(file => file.Path)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            forcedCopyPaths = await RemoveUndisplayableFolderDropPathsAsync(
                forcedCopyPaths);
            if (forcedCopyPaths.Length > 0)
            {
                userSkippedCount += AppendTransferResults(results, await _fileService.TransferItemsWithResultAsync(
                    forcedCopyPaths,
                    targetFolderPath,
                    move: false,
                    progress: progress,
                    cancellationToken: ActiveImportCancellationToken, useShellProgress: true, ownerWindowHandle: _hostWindowHandle));
            }

            if (!string.IsNullOrWhiteSpace(ViewModel.MappedFolderPath))
            {
                await ViewModel.RefreshFromConfigAsync(clearIconCacheBeforeHydration: false);
            }

            string? undoHistoryId = null;
            if (move)
            {
                if (results.Count > 0)
                {
                    undoHistoryId = ResolveUndoEntryId(
                        await ViewModel.RecordSubfolderMoveUndoAsync(
                            results,
                            preExistingMergeSnapshots,
                            matchedSourceWidgetId));
                }

                _cutClipboardPaths = [];
                ApplyCutState();
                await NotifyNativeSubfolderMovedOutAsync(results, matchedSourceWidgetId);
            }

            if (!move && !createShortcuts) await ViewModel.RememberCopiesAsync(results);
            bool showedSkipWarning = ShowSkippedTransferFeedback(userSkippedCount);
            if (!showedSkipWarning && results.Count > 0 && createShortcuts)
            {
                // Shortcut drops keep the in-widget feedback (its wording is
                // exact); move/copy success now goes through the HUD receipt
                // chain at the caller, matching main-surface behavior of a
                // single success channel.
                ShowFeedback(new(
                    _localizationService.Format(
                        "Widget.ShortcutsCreatedInFolder",
                        targetFolder.Name,
                        results.Count),
                    WidgetFeedbackSeverity.Success,
                    "native-folder-drop-shortcut"));
            }

            await CompleteTrackedImportAsync(
                ImportCompletionState.Completed);
            App.Log(
                $"[Import] Native folder import completed widget={WidgetId} " +
                $"target='{targetFolder.Path}' count={results.Count} " +
                $"elapsedMs={stopwatch.ElapsedMilliseconds}");
            return new FolderImportOutcome(
                results.Count > 0,
                results.Count,
                showedSkipWarning,
                undoHistoryId);
        }
        catch (OperationCanceledException canceledEx)
        {
            int cancelCompletedCount = 0;
            string? cancelUndoId = null;
            if (move && canceledEx is FileService.IFileTransferWithCompletedResults partialCancel &&
                partialCancel.CompletedResults.Count > 0)
            {
                cancelCompletedCount = partialCancel.CompletedResults.Count;
                cancelUndoId = ResolveUndoEntryId(
                    await ViewModel.RecordSubfolderMoveUndoAsync(
                        partialCancel.CompletedResults,
                        preExistingMergeSnapshots,
                        matchedSourceWidgetId));
                _cutClipboardPaths = [];
                ApplyCutState();
                await NotifyNativeSubfolderMovedOutAsync(
                    partialCancel.CompletedResults,
                    matchedSourceWidgetId);
            }

            await RefreshAfterInterruptedFolderImportAsync();
            if (_activeImportCancellation is not null)
            {
                await CompleteTrackedImportAsync(
                    ImportCompletionState.Canceled);
            }

            App.Log(
                $"[Import] Native folder import canceled widget={WidgetId} " +
                $"target='{targetFolder.Path}' " +
                $"completed={cancelCompletedCount} " +
                $"elapsedMs={stopwatch.ElapsedMilliseconds}");
            // A cancelled move already applied its completed set and recorded
            // undo history — the caller shows the (partial) receipt for it.
            return new FolderImportOutcome(false, cancelCompletedCount, false, cancelUndoId);
        }
        catch (Exception ex)
        {
            int failureCompletedCount = 0;
            string? failureUndoId = null;
            if (move && ex is FileService.IFileTransferWithCompletedResults partialFailure &&
                partialFailure.CompletedResults.Count > 0)
            {
                failureCompletedCount = partialFailure.CompletedResults.Count;
                failureUndoId = ResolveUndoEntryId(
                    await ViewModel.RecordSubfolderMoveUndoAsync(
                        partialFailure.CompletedResults,
                        preExistingMergeSnapshots,
                        matchedSourceWidgetId));
                _cutClipboardPaths = [];
                ApplyCutState();
                await NotifyNativeSubfolderMovedOutAsync(
                    partialFailure.CompletedResults,
                    matchedSourceWidgetId);
            }

            await RefreshAfterInterruptedFolderImportAsync();
            if (_activeImportCancellation is not null)
            {
                await CompleteTrackedImportAsync(
                    ImportCompletionState.Failed);
            }

            App.Log(
                $"[WidgetSurface] Native folder drop failed id={WidgetId} " +
                $"target='{targetFolder.Path}': {ex}");
            ShowFeedback(new(
                $"{T("Widget.MoveToFolderFailed")}: {ex.Message}",
                WidgetFeedbackSeverity.Error,
                "native-folder-drop-error"));
            // The error toast owns this outcome; no success receipt on top.
            return new FolderImportOutcome(false, failureCompletedCount, true, failureUndoId);
        }
        finally
        {
            if (_activeImportCancellation is not null)
            {
                CancelAndResetTrackedImport();
            }
        }
    }

    private async Task<string?> HandlePartialSubfolderMoveCompletionAsync(
        IReadOnlyList<FileService.FileTransferResult> completedResults,
        IReadOnlyDictionary<string, HashSet<string>?> preExistingMergeSnapshots,
        string? sourceWidgetId,
        bool isStackPopoverMemberDrag)
    {
        if (completedResults.Count == 0)
        {
            return null;
        }

        string? undoHistoryId = ResolveUndoEntryId(
            await ViewModel.RecordSubfolderMoveUndoAsync(
                completedResults,
                preExistingMergeSnapshots,
                sourceWidgetId));
        _cutClipboardPaths = [];
        ApplyCutState();
        string[] completedPaths = completedResults
            .Where(static r =>
                !string.IsNullOrWhiteSpace(r.SourcePath) &&
                !File.Exists(r.SourcePath) &&
                !Directory.Exists(r.SourcePath))
            .Select(static r => r.SourcePath)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        await NotifyFolderDropMovedOutAsync(
            completedPaths,
            sourceWidgetId,
            isStackPopoverMemberDrag);
        return undoHistoryId;
    }

    private async Task NotifyNativeSubfolderMovedOutAsync(
        IReadOnlyList<FileService.FileTransferResult> results,
        string? sourceWidgetIdOverride = null)
    {
        string[] movedSourcePaths = results
            .Where(static r =>
                !string.IsNullOrWhiteSpace(r.SourcePath) &&
                !File.Exists(r.SourcePath) &&
                !Directory.Exists(r.SourcePath))
            .Select(static r => r.SourcePath)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (movedSourcePaths.Length == 0)
        {
            return;
        }

        await ViewModel.HandleItemsMovedOutAsync(movedSourcePaths);
        if (_stackPopoverHostWindow is not null)
        {
            QueueStackPopoverReconciliation();
        }

        string? sourceWidgetId = sourceWidgetIdOverride;
        if (string.IsNullOrWhiteSpace(sourceWidgetId) &&
            ActiveDeskBoxDragRegistry.TryMatch(
                movedSourcePaths,
                out _,
                out string registryWidgetId,
                out _))
        {
            sourceWidgetId = registryWidgetId;
        }

        if (!string.IsNullOrWhiteSpace(sourceWidgetId) &&
            !string.Equals(sourceWidgetId, WidgetId, StringComparison.OrdinalIgnoreCase) &&
            App.Current?.WidgetManager is { } manager)
        {
            await manager.NotifyItemsMovedOutAsync(
                sourceWidgetId,
                movedSourcePaths);
        }
    }

    private async Task RefreshAfterInterruptedFolderImportAsync()
    {
        if (string.IsNullOrWhiteSpace(ViewModel.MappedFolderPath))
        {
            return;
        }

        try
        {
            await ViewModel.RefreshFromConfigAsync(clearIconCacheBeforeHydration: false);
        }
        catch (Exception ex)
        {
            App.Log(
                $"[WidgetSurface] Refresh after interrupted folder import " +
                $"failed id={WidgetId}: {ex}");
        }
    }

    private async Task<bool> ImportNativeDroppedFilesIntoStackAsync(
        IReadOnlyList<DroppedFilePath> droppedFiles,
        WidgetStackItem stack,
        bool? moveWhenMapped,
        FileDropIntent? intentOverride = null,
        int? preferredStackMemberIndex = null,
        string? sourceWidgetIdOverride = null)
    {
        // Reset the shared import bookkeeping at entry: a metadata-only stack
        // add (items already in this folder) performs no transfer, and stale
        // counters/undo ids from a previous import must not leak into receipt
        // gating — a stale undo id would bind the undo button to the wrong
        // batch.
        _lastImportSkippedUndisplayableCount = 0;
        _lastImportShowedDedicatedWarning = false;
        _lastImportCompletedItemCount = 0;
        _lastImportUndoHistoryId = null;

        string[] sourcePaths = droppedFiles
            .Select(file => file.Path)
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        string? matchedSourceWidgetId = sourceWidgetIdOverride;
        if (string.IsNullOrWhiteSpace(matchedSourceWidgetId) &&
            ActiveDeskBoxDragRegistry.TryMatch(
                sourcePaths,
                out _,
                out string registryWidgetId,
                out _))
        {
            matchedSourceWidgetId = registryWidgetId;
        }
        if (HasTransferConflict(sourcePaths, ViewModel.CurrentFolderPath))
        {
            ShowTransferBlockedFeedback(
                _fileService.TransferSessions.GetState(
                    sourcePaths.FirstOrDefault()) is { IsActive: true } sourceState
                    ? sourceState
                    : _fileService.TransferSessions.GetState(
                        ViewModel.CurrentFolderPath));
            return false;
        }

        string targetStackKey = stack.StackKey;
        string[] targetStackMemberAnchors = stack.Members
            .Select(member => member.Path)
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .ToArray();
        string currentFolder = ViewModel.CurrentFolderPath ??
            ViewModel.MappedFolderPath ??
            string.Empty;
        if (!string.IsNullOrWhiteSpace(currentFolder) &&
            await AreAllSourcesAlreadyInDestinationResolvedAsync(
                sourcePaths,
                currentFolder))
        {
            Dictionary<string, WidgetItem> itemsByPath = ViewModel.Items
                .GroupBy(item => Path.GetFullPath(item.Path), StringComparer.OrdinalIgnoreCase)
                .ToDictionary(group => group.Key, group => group.First(), StringComparer.OrdinalIgnoreCase);
            WidgetItem[] existingItems = sourcePaths
                .Select(Path.GetFullPath)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Where(itemsByPath.ContainsKey)
                .Select(path => itemsByPath[path])
                .ToArray();
            PersistSurfaceReorder();
            ViewModel.BeginInteractiveLayoutUndoBatch();
            string resolvedExistingStackKey = targetStackKey;
            bool addedExisting = existingItems.Length > 0 &&
                ViewModel.AddItemsToStack(
                    targetStackKey,
                    existingItems,
                    out resolvedExistingStackKey);
            if (addedExisting)
            {
                targetStackKey = SynchronizeResolvedStackKeyAndInsertMembers(
                    resolvedExistingStackKey,
                    existingItems,
                    preferredStackMemberIndex,
                    fallbackStack: stack);
                ViewModel.CommitInteractiveLayoutUndoBatch();
                ClearSelection();
                QueueStackPopoverReconciliation(
                    targetStackKey,
                    targetStackMemberAnchors);
            }
            else
            {
                ViewModel.RevertAndClearInteractiveLayoutUndoBatch();
            }
            return addedExisting;
        }

        HashSet<string> existingPaths = ViewModel.Items
            .Select(item => Path.GetFullPath(item.Path))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        BeginTrackedImport();
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        App.Log(
            $"[Import] Native stack import start widget={WidgetId} " +
            $"stack='{targetStackKey}' count={droppedFiles.Count} " +
            $"move={moveWhenMapped == true}");
        try
        {
            bool added;
            using (ViewModel.SuppressLayoutUndoScope())
            {
                IReadOnlyList<string> movedSourcePaths = await ImportDroppedFilesAsync(
                    droppedFiles,
                    moveWhenMapped,
                    intentOverride);
                if (movedSourcePaths.Count > 0 &&
                    !string.IsNullOrWhiteSpace(matchedSourceWidgetId) &&
                    !string.Equals(matchedSourceWidgetId, WidgetId, StringComparison.OrdinalIgnoreCase) &&
                    App.Current?.WidgetManager is { } manager)
                {
                    await manager.NotifyItemsMovedOutAsync(
                        matchedSourceWidgetId,
                        movedSourcePaths);
                }
            }

            WidgetItem[] importedItems = SelectImportedStackItems(existingPaths);
            ViewModel.BeginInteractiveLayoutUndoBatch();
            added = importedItems.Length > 0 &&
                ViewModel.AddItemsToStack(targetStackKey, importedItems);
            if (added)
            {
                targetStackKey = SynchronizeResolvedStackKeyAndInsertMembers(
                    targetStackKey,
                    importedItems,
                    preferredStackMemberIndex);
                ViewModel.CommitInteractiveLayoutUndoBatch();
                ClearSelection();
                QueueStackPopoverReconciliation(
                    targetStackKey,
                    targetStackMemberAnchors);
            }
            else
            {
                ViewModel.RevertAndClearInteractiveLayoutUndoBatch();
            }

            App.Log(
                $"[Import] Native stack import completed widget={WidgetId} " +
                $"stack='{targetStackKey}' added={added} " +
                $"elapsedMs={stopwatch.ElapsedMilliseconds}");
            return added;
        }
        catch (OperationCanceledException)
        {
            App.Log(
                $"[Import] Native stack import canceled widget={WidgetId} " +
                $"stack='{targetStackKey}' " +
                $"elapsedMs={stopwatch.ElapsedMilliseconds}");
            return false;
        }
        catch (Exception ex)
        {
            App.Log(
                $"[WidgetSurface] Native stack drop failed id={WidgetId} " +
                $"stack='{targetStackKey}': {ex}");
            ShowFeedback(new(
                DescribeImportFailure(ex, requestedCount: 0),
                WidgetFeedbackSeverity.Error,
                "native-stack-drop-error"));
            return false;
        }
        finally
        {
            if (_activeImportCancellation is not null)
            {
                CancelAndResetTrackedImport();
            }
        }
    }

    private void ApplyImportedStackMemberInsertion(
        WidgetStackItem originalStack,
        IReadOnlyList<WidgetItem> importedItems,
        int memberInsertionIndex)
    {
        if (importedItems.Count == 0)
        {
            return;
        }

        // Importing a new member can convert an automatic group into a
        // manual stack and rebuild the projection under a new stack key. Make
        // that projection current before resolving the stack that owns the
        // imported objects, then reuse the same member reorder primitive as
        // the in-popover drag path.
        ViewModel.StabilizeStackDisplay();
        WidgetStackItem? currentStack = ViewModel.VisibleItems
            .OfType<WidgetStackItem>()
            .FirstOrDefault(candidate => importedItems.Any(imported =>
                candidate.Members.Any(member =>
                    string.Equals(
                        member.Path,
                        imported.Path,
                        StringComparison.OrdinalIgnoreCase))));
        currentStack ??= ViewModel.FindStackByKey(originalStack.StackKey);
        if (currentStack is null)
        {
            return;
        }

        ViewModel.MoveStackMembersForReorder(
            currentStack.StackKey,
            importedItems,
            memberInsertionIndex);
    }

    private bool IsHostedInStackPopover(object? sender)
    {
        if (_stackPopoverItemsView is not { } popoverView ||
            sender is not DependencyObject current)
        {
            return false;
        }

        for (int depth = 0; depth < 12 && current is not null; depth++)
        {
            if (ReferenceEquals(current, popoverView))
            {
                return true;
            }

            current = VisualTreeHelper.GetParent(current);
        }

        return false;
    }

    private static bool TryGetFolderDropTarget(
        object sender,
        out Border border,
        out WidgetItem folder)
    {
        if (sender is FileItemSurface surface &&
            surface.DataContext is WidgetItem item &&
            ItemDropBehaviorPolicy.Resolve(item) == ItemDropBehavior.FolderImport)
        {
            border = surface.InteractiveBorder;
            folder = item;
            return true;
        }

        border = null!;
        folder = null!;
        return false;
    }

    private static bool TryGetLaunchDropTarget(
        object sender,
        out Border border,
        out WidgetItem launchTarget)
    {
        if (sender is FileItemSurface surface &&
            surface.DataContext is WidgetItem item &&
            ItemDropBehaviorPolicy.Resolve(item) == ItemDropBehavior.Launch)
        {
            border = surface.InteractiveBorder;
            launchTarget = item;
            return true;
        }

        border = null!;
        launchTarget = null!;
        return false;
    }

    private static bool TryGetRecycleBinDropTarget(
        object sender,
        out Border border,
        out WidgetItem binTile)
    {
        if (sender is FileItemSurface surface &&
            surface.DataContext is WidgetItem item &&
            ItemDropBehaviorPolicy.Resolve(item) ==
                ItemDropBehavior.RecycleBinDelete)
        {
            border = surface.InteractiveBorder;
            binTile = item;
            return true;
        }

        border = null!;
        binTile = null!;
        return false;
    }

    /// <summary>
    /// DragOver on the Recycle Bin namespace tile: the bin's own desktop
    /// verb inside the grid. The tile claims the gesture (cancelling any
    /// root insertion preview like the folder target) and advertises a move
    /// so the release recycles the dragged files.
    /// </summary>
    private void HandleRecycleBinDragOver(
        DragEventArgs e,
        Border binBorder,
        WidgetItem binTile)
    {
        DragPayloadSnapshot payload = GetDragPayload(e.DataView);

        e.Handled = true;
        // An explicit destination cancels any insertion preview the root
        // produced, so DragItemsCompleted cannot commit a stale reorder.
        if (_isSurfaceReorderDragActive ||
            _surfaceReorderInsertionIndex >= 0)
        {
            PersistSurfaceReorder();
        }
        ClearExternalDropPreviewPlacement();

        if (_isImportBusy ||
            !payload.HasSurfacePathData ||
            !string.IsNullOrWhiteSpace(payload.StackReorderKey) ||
            GetEffectiveHoverPaths(payload).Contains(
                binTile.Path,
                StringComparer.OrdinalIgnoreCase))
        {
            // Dropping the bin on itself, a collapsed stack tile (D6 bulk-delete
            // guard), or nothing usable to recycle.
            e.AcceptedOperation = DataPackageOperation.None;
            ClearFolderDropTarget();
            return;
        }

        e.AcceptedOperation =
            e.AllowedOperations.HasFlag(DataPackageOperation.Move)
                ? DataPackageOperation.Move
                : e.AllowedOperations.HasFlag(DataPackageOperation.Copy)
                    ? DataPackageOperation.Copy
                    : DataPackageOperation.None;
        if (e.AcceptedOperation == DataPackageOperation.None)
        {
            ClearFolderDropTarget();
            return;
        }

        SetFolderDropTarget(binBorder);
        if (payload.IsDeskBoxFileDrag)
        {
            ApplyDeskBoxFileDragFeedback(
                e,
                e.AcceptedOperation,
                T("Widget.DropOnRecycleBinHint"));
        }
    }

    private async Task HandleRecycleBinDropAsync(
        DragEventArgs e,
        WidgetItem binTile)
    {
        e.Handled = true;
        // The destination deletes; never complete the drag with a transfer
        // result. Source-side cleanup is watcher-driven, the same contract
        // folder imports keep after their own transfer.
        e.AcceptedOperation = DataPackageOperation.None;
        ClearFolderDropTarget();
        PersistSurfaceReorder();
        RestoreDropContentOpacity();

        DragPayloadSnapshot payload = GetDragPayload(e.DataView);
        TraceTargetDropEntered("recycle-bin", payload, e);
        if (_isImportBusy ||
            !payload.HasSurfacePathData ||
            !string.IsNullOrWhiteSpace(payload.StackReorderKey))
        {
            if (!string.IsNullOrWhiteSpace(payload.StackReorderKey))
            {
                ShowCollapsedStackRecycleBinBlockedFeedback();
            }

            ResetExternalDropPreview();
            ResetDragPayloadCache();
            return;
        }

        string? sourceWidgetId = TryGetString(
            e.DataView.Properties,
            DeskBoxDragData.SourceWidgetIdProperty);
        var deferral = e.GetDeferral();
        try
        {
            var deletedPaths = await DeleteDroppedFilesForBinAsync(payload.Paths, binTile.Path);
            if (deletedPaths.Length == 0) return;
            if (payload.IsStackPopoverMemberDrag)
            {
                QueueStackPopoverReconciliation();
            }

            if (sourceWidgetId is { Length: > 0 } &&
                !string.Equals(sourceWidgetId, WidgetId, StringComparison.OrdinalIgnoreCase))
            {
                await NotifyFolderDropMovedOutAsync(
                    deletedPaths,
                    sourceWidgetId,
                    payload.IsStackPopoverMemberDrag);
            }
        }
        finally
        {
            ResetExternalDropPreview();
            ResetDragPayloadCache();
            deferral.Complete();
        }
    }

    /// <summary>
    /// DragOver on an application-shortcut tile: highlight the tile and
    /// advertise a link-style accept so the drop lands here instead of the
    /// root import. DeskBox-sourced drags arm the launch only over the tile's
    /// icon; the label and padding around it keep their reorder and import
    /// semantics, so sorting toward a position a shortcut happens to occupy
    /// never opens it. The "open with" wording itself is carried by the Shell
    /// drop description, so Explorer's compact drag image stays.
    /// </summary>
    private void TryHandleLaunchTargetDragOver(
        object sender,
        DragEventArgs e)
    {
        if (!TryGetLaunchDropTarget(sender, out Border launchBorder, out WidgetItem launchTile))
        {
            return;
        }

        DragPayloadSnapshot payload = GetDragPayload(e.DataView);
        if (!string.IsNullOrWhiteSpace(payload.StackReorderKey))
        {
            DisarmLaunchHover(launchTile);
            return;
        }
        bool hostedInPopover = IsHostedInStackPopover(sender);
        bool internalLaunch =
            ShortcutLaunchPolicy.EvaluateInternalDrag(
                payload.IsDeskBoxFileDrag,
                payload.IsStackPopoverMemberDrag,
                payload.Paths,
                launchTile.Path,
                targetHostedInStackPopover: hostedInPopover) == ShortcutLaunchDecision.Launch &&
            IsPointerOverLaunchIcon(sender, e);
        if (hostedInPopover &&
            (payload.IsStackPopoverMemberDrag || !IsPointerOverLaunchIcon(sender, e)))
        {
            DisarmLaunchHover(launchTile);
            return;
        }

        if (!internalLaunch && payload.IsDeskBoxFileDrag)
        {
            // A DeskBox-sourced drag outside the icon keeps its own semantics:
            // a same-widget drag hands the gesture back to the surface reorder,
            // a cross-widget drop falls through to the import, and dragging a
            // shortcut onto itself lands here too - putting a tile back where
            // it was never opens it. Leaving the icon after arming must also
            // drop the launch hover: the root feedback path only clears the
            // folder and stack targets, nothing else clears it.
            DisarmLaunchHover(launchTile);
            return;
        }

        App.LogVerbose(
            "[DragProtocol] launch-target dragover " +
            $"widget={WidgetId} target='{launchTile.Path}' internalLaunch={internalLaunch} " +
            $"deskBoxDrag={payload.IsDeskBoxFileDrag} " +
            $"internalReorder={payload.IsInternalReorder} paths={payload.Paths.Length}");

        e.Handled = true;
        // Same child-target contract as folder tiles: an explicit destination
        // cancels any root insertion preview so a stale reorder cannot commit.
        if (_isSurfaceReorderDragActive ||
            _surfaceReorderInsertionIndex >= 0)
        {
            PersistSurfaceReorder();
        }

        ClearExternalDropPreviewPlacement();
        SuppressExternalDragOperationBadge(e, ShellDragWindowActiveFor(IsHostedInStackPopover(sender)));
        // A launch is not a file transfer, so an external drag advertises a
        // link when supported. A current internal file source allows Copy;
        // the pointer being over the icon is what
        // claims the gesture: the arming DragOver above already discarded the
        // reorder state, and the completion resolves the release as a launch,
        // so no reorder ever commits.
        e.AcceptedOperation = internalLaunch
            ? e.AllowedOperations.HasFlag(DataPackageOperation.Move)
                ? DataPackageOperation.Move
                : e.AllowedOperations.HasFlag(DataPackageOperation.Copy)
                    ? DataPackageOperation.Copy
                    : e.AllowedOperations.HasFlag(DataPackageOperation.Link)
                        ? DataPackageOperation.Link
                        : DataPackageOperation.None
            : e.AllowedOperations.HasFlag(DataPackageOperation.Link)
                ? DataPackageOperation.Link
                : e.AllowedOperations.HasFlag(DataPackageOperation.Copy)
                    ? DataPackageOperation.Copy
                    : DataPackageOperation.None;
        if (e.AcceptedOperation == DataPackageOperation.None)
        {
            ClearFolderDropTarget();
            ClearLaunchDropTarget();
            return;
        }

        SetLaunchDropTarget(launchBorder);
        if (internalLaunch)
        {
            // An internal drag carries no Shell drop description, so the
            // "open with" hint is the XAML caption instead - the same hint the
            // external path gets from the Shell.
            ApplyDeskBoxFileDragFeedback(
                e,
                e.AcceptedOperation,
                _localizationService.Format(
                    "Widget.DropOnShortcutOpenWith",
                    launchTile.Name));
            // WinUI will not deliver this gesture's Drop to the tile, so the
            // release is resolved from DragItemsCompleted: remember what this
            // DragOver accepted and which container it armed, so the release
            // can re-read the live icon geometry.
            _internalLaunchHoverItem = launchTile;
            _internalLaunchHoverBorder = launchBorder;
        }
    }

    // Launch hit-testing slack around the icon glyph host: enough to absorb
    // pointer jitter between DragOver samples, far smaller than the tile, so
    // aiming a reorder at the label or padding beside a shortcut never opens.
    private const double LaunchIconSlackPixels = 6;

    private void ClearInternalLaunchHover()
    {
        _internalLaunchHoverItem = null;
        _internalLaunchHoverBorder = null;
    }

    /// <summary>
    /// Drops a launch hover armed for this tile: the pointer left the icon, so
    /// the gesture is back to reorder/import semantics and neither the hover
    /// record nor its visual may claim the release.
    /// </summary>
    private void DisarmLaunchHover(WidgetItem launchTile)
    {
        if (!ReferenceEquals(_internalLaunchHoverItem, launchTile))
        {
            return;
        }

        ClearInternalLaunchHover();
        ClearLaunchDropTarget();
    }

    /// <summary>
    /// The routed drag pointer is over the tile's icon glyph host (with the
    /// launch slack). The icon is the only launch territory for
    /// DeskBox-sourced drags; the label and padding around it keep their
    /// reorder and import semantics.
    /// </summary>
    private static bool IsPointerOverLaunchIcon(
        object sender,
        DragEventArgs e)
    {
        if (sender is not FileItemSurface surface ||
            surface.IconHitTestElement is not { } iconHost)
        {
            return false;
        }

        try
        {
            Windows.Foundation.Point point = e.GetPosition(iconHost);
            return ShortcutLaunchPolicy.IsPointInsideRectWithSlack(
                0,
                0,
                iconHost.ActualWidth,
                iconHost.ActualHeight,
                LaunchIconSlackPixels,
                point.X,
                point.Y);
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    /// <summary>
    /// True when this release was accepted by a shortcut tile's icon and the
    /// surface never took the gesture. Popover member drags keep their
    /// membership semantics, and an accepted internal drop reports its own
    /// operation rather than None. The pointer is checked against the live
    /// icon geometry, so a release that slid off the icon first does not open
    /// the files.
    /// </summary>
    private bool ShouldLaunchFromCompletedInternalDrag(
        DataPackageOperation dropResult,
        bool fromStackPopover)
    {
        bool hovered = _internalLaunchHoverItem is not null;
        bool atPoint = IsCursorInsideLaunchIcon();
        if (hovered && !atPoint)
        {
            // The corner to watch: armed by DragOver but the release geometry
            // failed (container recycled, pointer slid off between samples).
            App.LogVerbose(
                "[ShortcutLaunch] completion geometry rejected the release " +
                $"widget={WidgetId} target='{_internalLaunchHoverItem?.Path}'");
        }

        _ = fromStackPopover;
        return !WasLaunchConsumedRecently() &&
            ShortcutLaunchPolicy.ShouldLaunchFromCompletedInternalDrag(
                dropResult,
                hovered,
                atPoint);
    }

    /// <summary>
    /// The physical pointer is still inside the icon of the shortcut tile the
    /// last DragOver armed. The completion is the only release signal an
    /// internal drag gets, so the decision reads the live geometry instead of
    /// a point recorded during DragOver: the real-time reorder preview can
    /// recycle containers and move tiles under a stationary pointer.
    /// </summary>
    private bool IsCursorInsideLaunchIcon()
    {
        if (_internalLaunchHoverItem is not { } hoverItem ||
            !Win32Helper.GetCursorPos(out Win32Helper.POINT cursor))
        {
            return false;
        }

        if (FindLaunchHoverIconHost(hoverItem) is not { } iconHost)
        {
            return false;
        }

        IntPtr targetWindowHandle = IsHostedInStackPopover(iconHost)
            ? ActiveStackPopoverWindowHandle
            : _hostWindowHandle;
        if (!TryGetScreenPointInElement(
                iconHost,
                targetWindowHandle,
                cursor.X,
                cursor.Y,
                out Windows.Foundation.Point local))
        {
            return false;
        }

        return ShortcutLaunchPolicy.IsPointInsideRectWithSlack(
            0,
            0,
            iconHost.ActualWidth,
            iconHost.ActualHeight,
            LaunchIconSlackPixels,
            local.X,
            local.Y);
    }

    /// <summary>
    /// The icon host of the armed shortcut tile, or null when the recorded
    /// container no longer shows that item - a recycled or rebuilt container
    /// makes the live geometry unknowable, and an unknowable release must not
    /// launch.
    /// </summary>
    private FrameworkElement? FindLaunchHoverIconHost(WidgetItem hoverItem)
    {
        Border? border = _internalLaunchHoverBorder;
        if (border?.XamlRoot is null ||
            border.DataContext is not WidgetItem current ||
            !string.Equals(
                current.Path,
                hoverItem.Path,
                StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return FileItemSurface.FindOwner(border)?.IconHitTestElement;
    }

    /// <summary>
    /// Opens the dragged tiles with the application the shortcut points at,
    /// which is what the release meant. The gesture belongs to the launch, so
    /// the pending reorder preview is discarded rather than committed.
    /// </summary>
    private bool TryLaunchInternalDragOnShortcut(string[] movedPaths)
    {
        WidgetItem? launchTarget = _internalLaunchHoverItem;
        IntPtr launchOwnerHwnd = _internalLaunchHoverBorder is { } hoverBorder &&
            IsHostedInStackPopover(hoverBorder)
                ? ActiveStackPopoverWindowHandle
                : _hostWindowHandle;
        ClearInternalLaunchHover();
        if (launchTarget is not { Path.Length: > 0 } shortcut ||
            movedPaths.Length == 0)
        {
            return false;
        }

        PersistSurfaceReorder();
        ResetExternalDropPreview();
        RestoreDropContentOpacity();
        ClearFolderDropTarget();
        // The completion does not raise the tile's DragLeave, so the launch
        // hover would otherwise stay painted on the shortcut tile.
        ClearLaunchDropTarget();
        MarkNativeLaunchConsumed();
        if (!ShortcutFileLauncher.CanLaunchWithFiles(shortcut.Path, movedPaths))
        {
            ShowShortcutLaunchRefusedFeedback(shortcut.Name);
            return true;
        }

        string shortcutPath = shortcut.Path;
        string shortcutName = shortcut.Name;
        UiDispatch.PostAfterCallback(async () =>
        {
            if (_isDisposed)
            {
                return;
            }

            ShellLaunchOutcome launchOutcome = await ShortcutFileLauncher.LaunchWithFilesAsync(
                shortcutPath,
                movedPaths,
                launchOwnerHwnd,
                _lifetimeCancellation.Token);
            if (launchOutcome == ShellLaunchOutcome.Failed && !_isDisposed)
            {
                ShowShortcutLaunchRefusedFeedback(shortcutName);
            }

            App.Log(
                $"[ShortcutLaunch] Internal drag resolved on completion " +
                $"widget={WidgetId} target='{shortcutPath}' " +
                $"paths={movedPaths.Length} outcome={launchOutcome}");
        });
        return true;
    }

    /// <summary>
    /// Drop on an application-shortcut tile: rebuild a CF_HDROP data object
    /// from the (possibly virtual, materialized) paths and delegate the drop
    /// to the shortcut's Shell drop target. The method stays unhandled on any
    /// refusal, so the routed root import takes over with today's behavior and
    /// feedback - no transfer session is ever created for the launch attempt.
    /// </summary>
    private async Task TryHandleLaunchTargetDropAsync(
        object sender,
        DragEventArgs e)
    {
        if (!TryGetLaunchDropTarget(sender, out _, out WidgetItem launchItem))
        {
            return;
        }

        DragPayloadSnapshot payload = GetDragPayload(e.DataView);
        if (!string.IsNullOrWhiteSpace(payload.StackReorderKey))
        {
            DisarmLaunchHover(launchItem);
            return;
        }
        bool hostedInPopover = IsHostedInStackPopover(sender);
        bool internalLaunch =
            ShortcutLaunchPolicy.EvaluateInternalDrag(
                payload.IsDeskBoxFileDrag,
                payload.IsStackPopoverMemberDrag,
                payload.Paths,
                launchItem.Path,
                targetHostedInStackPopover: hostedInPopover) == ShortcutLaunchDecision.Launch &&
            IsPointerOverLaunchIcon(sender, e);
        if (hostedInPopover &&
            (payload.IsStackPopoverMemberDrag || !IsPointerOverLaunchIcon(sender, e)))
        {
            DisarmLaunchHover(launchItem);
            return;
        }

        if (!internalLaunch && payload.IsDeskBoxFileDrag)
        {
            // Outside the icon a DeskBox-sourced drop keeps its own semantics:
            // a same-widget drag is resolved by the surface reorder, a
            // cross-widget drop falls through to the import, and the launch
            // hover armed over the icon must not survive the release.
            DisarmLaunchHover(launchItem);
            return;
        }

        if (WasLaunchConsumedByNativeDrop())
        {
            // The native OLE path delegated this same physical drop while the
            // real IDataObject was alive; delegating again would launch the
            // target application a second time.
            App.LogVerbose(
                "[DragProtocol] launch double-consumption suppressed " +
                $"widget={WidgetId} path='{launchItem.Path}'");
            e.Handled = true;
            return;
        }

        ClearFolderDropTarget();
        ClearInternalLaunchHover();
        // A consumed drop does not raise the tile's DragLeave, so the launch
        // hover must be cleared here instead of waiting for it.
        ClearLaunchDropTarget();
        RestoreDropContentOpacity();
        // Reading StorageItems yields past the synchronous handler body; the
        // deferral keeps the drag transaction (and the DataView) alive.
        var deferral = e.GetDeferral();
        try
        {
            string[] paths;
            if (internalLaunch)
            {
                // An internal drag carries its already-resolved source paths, so
                // the opened files are exactly the tiles that were dragged.
                paths = payload.Paths
                    .Where(path => !string.IsNullOrWhiteSpace(path))
                    .GroupBy(path => path, StringComparer.OrdinalIgnoreCase)
                    .Select(group => group.First())
                    .ToArray();
            }
            else
            {
                using DroppedFileBatch batch =
                    await GetSurfaceDropFilesAsync(e.DataView);
                paths = batch.Files
                    .Where(file => !string.IsNullOrWhiteSpace(file.Path))
                    .GroupBy(file => file.Path, StringComparer.OrdinalIgnoreCase)
                    .Select(group => group.First().Path)
                    .ToArray();
            }

            if (paths.Length == 0)
            {
                return;
            }

            // The application may accept the launch asynchronously; the routed
            // root import must not run for this gesture either way, because the
            // user asked to open the files with this shortcut's application.
            MarkNativeLaunchConsumed();
            e.Handled = true;
            if (hostedInPopover)
            {
                MarkStackPopoverXamlDropClaimed(e.DataView);
            }
            IntPtr dropOwnerHwnd = hostedInPopover
                ? ActiveStackPopoverWindowHandle
                : _hostWindowHandle;
            ShellLaunchOutcome launchOutcome = await ShortcutFileLauncher.LaunchWithFilesAsync(
                launchItem.Path,
                paths,
                dropOwnerHwnd,
                _lifetimeCancellation.Token);
            if (launchOutcome.MayHaveLaunched())
            {
                e.AcceptedOperation = DataPackageOperation.Link;
            }
            else
            {
                e.AcceptedOperation = DataPackageOperation.None;
                if (launchOutcome == ShellLaunchOutcome.Failed && !_isDisposed)
                {
                    ShowShortcutLaunchRefusedFeedback(launchItem.Name);
                }
            }
        }
        finally
        {
            ResetExternalDropPreview();
            ResetDragPayloadCache();
            deferral.Complete();
        }
    }

    private bool WasLaunchConsumedByNativeDrop() => WasLaunchConsumedRecently();

    /// <summary>
    /// True while another drop path already resolved this physical gesture as an
    /// application-shortcut launch (opened, refused, or failed). The routed XAML
    /// Drop and the legacy WM_DROPFILES message must then stand down instead of
    /// delegating a second time or importing the files.
    /// </summary>
    internal bool WasLaunchConsumedRecently()
    {
        long consumedTicks = Interlocked.Read(ref _lastLaunchConsumedTicks);
        return consumedTicks != 0 &&
            Stopwatch.GetTimestamp() - consumedTicks < LaunchConsumptionWindowTicks;
    }

    /// <summary>
    /// Claims this physical drop for the launch path. Callable from the OLE
    /// thread (before the UI thread would process a legacy duplicate) as well as
    /// from the UI thread, so the OLE refusal is visible to WM_DROPFILES even
    /// when the queued visual work has not run yet.
    /// </summary>
    internal void MarkNativeLaunchConsumed()
    {
        Interlocked.Exchange(ref _lastLaunchConsumedTicks, Stopwatch.GetTimestamp());
    }

    private Border? FindItemSurfaceBorder(WidgetItem item)
    {
        foreach (Border border in _itemSurfaces)
        {
            WidgetItem? candidate =
                FileItemSurface.FindOwner(border)?.DataContext as WidgetItem ??
                border.DataContext as WidgetItem;
            if (ReferenceEquals(candidate, item))
            {
                return border;
            }
        }

        return null;
    }

    private void ApplyNativeFolderDropTarget(WidgetItem folder)
    {
        if (FindItemSurfaceBorder(folder) is { } border)
        {
            SetFolderDropTarget(border);
        }
    }

    private void ApplyNativeStackDropTarget(WidgetStackItem stack)
    {
        if (FindStackSurface(stack.StackKey) is { } border)
        {
            SetStackMemberDropTarget(border);
        }
    }

    private DataPackageOperation ResolveFolderDropOperation(
        DataPackageView dataView,
        DataPackageOperation allowedOperations,
        bool forceCopy = false,
        string? destinationFolderPath = null) =>
        ToDataPackageOperation(
            ResolveSurfaceDropIntent(
                dataView,
                allowedOperations,
                forceCopy,
                destinationFolderPath));

    private void SetFolderDropTarget(Border border)
    {
        ClearStackMemberDropTarget();
        ClearLaunchDropTarget();
        if (ReferenceEquals(_folderDropTarget, border) &&
            _folderDropVisualActive)
        {
            return;
        }

        if (!ReferenceEquals(_folderDropTarget, border))
        {
            ClearFolderDropTarget();
            _folderDropTarget = border;
        }

        ApplyItemSurfaceVisual(border, FileItemSurfaceVisualState.DropTarget);
        _folderDropVisualActive = true;
    }

    private void ClearFolderDropTarget()
    {
        Border? previous = _folderDropTarget;
        _folderDropTarget = null;
        _folderDropVisualActive = false;
        if (previous?.XamlRoot is not null)
        {
            ApplyItemSurfaceVisual(previous, FileItemSurfaceVisualState.Normal);
        }
    }

    /// <summary>
    /// Highlights a shortcut tile that the pointer is hovering with files to
    /// open. Like every other drop target - a folder to import into, a stack to
    /// add to - the launch hover is the neutral hover surface with no border,
    /// so the shared style cache draws all three the same way.
    /// </summary>
    private void SetLaunchDropTarget(Border border)
    {
        ClearStackMemberDropTarget();
        if (ReferenceEquals(_launchDropTarget, border) &&
            _launchDropVisualActive)
        {
            return;
        }

        if (!ReferenceEquals(_launchDropTarget, border))
        {
            ClearLaunchDropTarget();
            _launchDropTarget = border;
        }

        ApplyItemSurfaceVisual(border, FileItemSurfaceVisualState.Hover);
        _launchDropVisualActive = true;
    }

    private void ClearLaunchDropTarget()
    {
        Border? previous = _launchDropTarget;
        _launchDropTarget = null;
        _launchDropVisualActive = false;
        if (previous?.XamlRoot is not null)
        {
            ApplyItemSurfaceVisual(previous, FileItemSurfaceVisualState.Normal);
        }
    }

    private static bool IsPointerInsideDropElement(
        FrameworkElement element,
        DragEventArgs e)
    {
        if (element.ActualWidth <= 0 || element.ActualHeight <= 0)
        {
            return false;
        }

        try
        {
            Windows.Foundation.Point point = e.GetPosition(element);
            return point.X >= 0 &&
                   point.Y >= 0 &&
                   point.X <= element.ActualWidth &&
                   point.Y <= element.ActualHeight;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    private void StackIcon_ImageFailed(object sender, ExceptionRoutedEventArgs args)
    {
        if (sender is not Image { DataContext: WidgetStackItem stack, Source: { } failed } image) return;

        // A recycled preview must not invalidate the member that replaced it.
        DispatcherQueue.TryEnqueue(() =>
        {
            if (!ReferenceEquals(image.DataContext, stack) || !ReferenceEquals(image.Source, failed)) return;
            foreach (var item in stack.Members.Take(4))
                if (ReferenceEquals(item.Icon, failed)) ViewModel.OnFileIconFailed(item);
        });
    }

    private void StackSurface_Loaded(
        object sender,
        RoutedEventArgs e)
    {
        if (sender is Border border)
        {
            RestoreStackAnimationElement(border);
            if (_stackSurfaceDataContextSubscriptions.Add(border))
            {
                border.DataContextChanged += StackSurface_DataContextChanged;
            }
            SubscribeStackSurfacePropertyChanges(border);
            ApplyStackFolderPreviewMode(border);
            ApplyStackSurfaceVisual(border, hovered: false);
        }
    }

    private void StackSurface_Unloaded(
        object sender,
        RoutedEventArgs e)
    {
        if (sender is Border border)
        {
            RestoreStackAnimationElement(border);
            if (_stackSurfaceDataContextSubscriptions.Remove(border))
                border.DataContextChanged -= StackSurface_DataContextChanged;
            UnsubscribeStackSurfacePropertyChanges(border);
            if (ReferenceEquals(border, _stackMemberDropTarget))
            {
                _stackMemberDropTarget = null;
                _stackMemberDropVisualActive = false;
            }
        }
    }

    private void StackSurface_DataContextChanged(
        FrameworkElement sender,
        DataContextChangedEventArgs args)
    {
        if (sender is not Border border)
        {
            return;
        }

        SubscribeStackSurfacePropertyChanges(border);
        ApplyStackFolderPreviewMode(border);
        if (border.XamlRoot is not null)
        {
            ApplyStackSurfaceVisual(border, hovered: false);
        }
    }

    private void SubscribeStackSurfacePropertyChanges(Border border)
    {
        UnsubscribeStackSurfacePropertyChanges(border);
        if (border.DataContext is not WidgetStackItem stack)
        {
            return;
        }

        PropertyChangedEventHandler handler = (_, e) =>
        {
            // The folder-style preview sets the fourth miniature's Visibility
            // directly so it can switch between the inline and popover
            // compositions. That local value does not get replaced by a
            // binding notification when a stack grows. Reapply the preview
            // layout as soon as the stack publishes its new member list.
            if (e.PropertyName != nameof(WidgetStackItem.Members) ||
                border.XamlRoot is null)
            {
                return;
            }

            ApplyStackFolderPreviewMode(border);
        };

        stack.PropertyChanged += handler;
        _stackSurfacePropertyChangedHandlers[border] = (stack, handler);
    }

    private void UnsubscribeStackSurfacePropertyChanges(Border border)
    {
        if (_stackSurfacePropertyChangedHandlers.Remove(
                border,
                out (WidgetStackItem Stack, PropertyChangedEventHandler Handler) subscription))
        {
            subscription.Stack.PropertyChanged -= subscription.Handler;
        }
    }

    private void DisposeStackSurfacePropertyChanges()
    {
        foreach (Border border in _stackSurfaceDataContextSubscriptions)
        {
            border.DataContextChanged -= StackSurface_DataContextChanged;
        }
        _stackSurfaceDataContextSubscriptions.Clear();

        foreach (Border border in _stackSurfacePropertyChangedHandlers.Keys.ToArray())
        {
            UnsubscribeStackSurfacePropertyChanges(border);
        }
    }

    private void StackSurface_PointerEntered(
        object sender,
        PointerRoutedEventArgs e)
    {
        if (sender is Border border)
        {
            ApplyStackSurfaceVisual(border, hovered: true);
        }
    }

    private void StackSurface_PointerExited(
        object sender,
        PointerRoutedEventArgs e)
    {
        if (sender is Border border)
        {
            ApplyStackSurfaceVisual(border, hovered: false);
        }
    }
    private void StackSurface_PointerPressed(
        object sender,
        PointerRoutedEventArgs e)
    {
        if (sender is not Border border ||
            border.DataContext is not WidgetStackItem { IsExpanded: false } stack)
        {
            _pressedStack = null;
            _stackInputActivation.CancelPointer();
            return;
        }

        var stackPoint = e.GetCurrentPoint(border);
        bool isPrimaryStackContact =
            stackPoint.Properties.IsLeftButtonPressed ||
            (stackPoint.PointerDeviceType is
                PointerDeviceType.Touch or PointerDeviceType.Pen &&
             stackPoint.IsInContact);
        bool isSecondaryStackContact =
            !isPrimaryStackContact &&
            stackPoint.PointerDeviceType is
                PointerDeviceType.Mouse or PointerDeviceType.Touchpad &&
            stackPoint.Properties.IsRightButtonPressed;
        if (!isPrimaryStackContact && !isSecondaryStackContact)
        {
            _pressedStack = null;
            _stackInputActivation.CancelPointer();
            return;
        }

        if (isSecondaryStackContact)
        {
            TryArmElevatedStackPointerDrag(border, stack, e);
            return;
        }

        _pressedStack = stack;
        _stackPointerDragStarted = false;
        _stackInputActivation.BeginPointer(stack.StackKey);
        App.LogVerbose(
            $"[FileStack] Pointer pressed widget={WidgetId} " +
            $"stack={stack.StackKey}");
        border.Background =
            ResolveBrush("SubtleFillColorTertiaryBrush");
        TryArmElevatedStackPointerDrag(border, stack, e);
    }

    private void StackSurface_PointerReleased(
        object sender,
        PointerRoutedEventArgs e)
    {
        DisarmElevatedPointerDragCandidate(e.Pointer.PointerId);
        if (sender is not Border border)
        {
            _pressedStack = null;
            _stackPointerDragStarted = false;
            _stackInputActivation.CancelPointer();
            return;
        }

        Windows.Foundation.Point point =
            e.GetCurrentPoint(border).Position;
        bool inside =
            point.X >= 0 &&
            point.Y >= 0 &&
            point.X <= border.ActualWidth &&
            point.Y <= border.ActualHeight;
        WidgetStackItem? releasedStack =
            border.DataContext as WidgetStackItem;
        bool isValidRelease =
            inside &&
            !_stackPointerDragStarted &&
            releasedStack is { IsExpanded: false } &&
            ReferenceEquals(_pressedStack, releasedStack);
        bool shouldToggle =
            releasedStack is not null &&
            _stackInputActivation.ShouldActivateFromPointerRelease(
                releasedStack.StackKey,
                isValidRelease);
        _pressedStack = null;
        _stackPointerDragStarted = false;
        _stackInputActivation.EndPointer();
        ApplyStackSurfaceVisual(
            border,
            hovered: inside);

        if (shouldToggle && releasedStack is not null)
        {
            e.Handled = true;
            _lastStackInputAnchor = new WeakReference<FrameworkElement>(border);
            ToggleStackFromInput(releasedStack);
        }
    }

    private void StackSurface_DragOver(
        object sender,
        DragEventArgs e)
    {
        e.Handled = true;
        ClearExternalDropPreviewPlacement();
        if (sender is not Border
            {
                DataContext: WidgetStackItem stack
            } border)
        {
            e.AcceptedOperation = DataPackageOperation.None;
            ClearStackMemberDropTarget();
            return;
        }

        DragPayloadSnapshot payload = GetDragPayload(e.DataView);
        if (ReferenceEquals(border, _stackPopoverSurface))
        {
            ObserveStackPopoverXamlDragSession(payload.DragSessionId);
        }
        else if (payload.IsInternalReorder &&
            !string.IsNullOrWhiteSpace(payload.StackReorderKey))
        {
            // D6: Same-widget collapsed-stack drags carry member paths for
            // outbound/cross-widget drops, so hovering another stack tile or
            // itself must bubble to Root_DragOver for surface reorder instead
            // of absorbing the dragged stack or reporting "already in widget".
            ClearStackMemberDropTarget();
            e.Handled = false;
            return;
        }
        if (!payload.IsDeskBoxFileDrag && payload.HasSurfacePathData)
        {
            SuppressExternalDragOperationBadge(e, ShellDragWindowActiveFor(ReferenceEquals(border, _stackPopoverSurface)));
        }

        if (payload.IsStackPopoverMemberDrag &&
            string.Equals(
                payload.SourceStackKey,
                stack.StackKey,
                StringComparison.Ordinal))
        {
            PersistSurfaceReorder();
            e.AcceptedOperation = DataPackageOperation.None;
            e.DragUIOverride.IsGlyphVisible = false;
            e.DragUIOverride.IsCaptionVisible = true;
            e.DragUIOverride.Caption = T("Widget.DragCaption.CurrentWidget");
            ClearStackMemberDropTarget();
            return;
        }

        if (TryGetStackDropItems(
                payload,
                stack,
                out _))
        {
            SetStackMemberDropTarget(border);
            if (!ReferenceEquals(border, _stackPopoverSurface))
            {
                ObserveStackTileSpringLoad(
                    stack,
                    isStackHeader: !string.IsNullOrWhiteSpace(payload.StackReorderKey),
                    sourceStackKey: payload.SourceStackKey);
            }
            DataPackageOperation internalOperation = ResolveInternalArrangementFeedbackOperation(
                e.AllowedOperations,
                !string.IsNullOrWhiteSpace(payload.StackReorderKey) ? e.DataView.RequestedOperation : DataPackageOperation.None);
            e.AcceptedOperation = internalOperation;
            TraceInternalDragDecision("stack-membership", payload, e);
            if (payload.IsDeskBoxFileDrag)
            {
                ApplyDeskBoxFileDragFeedback(
                    e,
                    internalOperation,
                    _localizationService.Format(
                        "Widget.Stack.DragCaption.Add",
                        stack.Name));
            }
            return;
        }

        IReadOnlyList<string> hoverPaths = GetEffectiveHoverPaths(payload);
        if (!payload.HasSurfacePathData ||
            _isImportBusy ||
            HasTransferConflict(hoverPaths, ViewModel.CurrentFolderPath))
        {
            e.AcceptedOperation = DataPackageOperation.None;
            ClearStackMemberDropTarget();
            return;
        }

        if (IsUnsafeFolderDrop(
                hoverPaths,
                ViewModel.CurrentFolderPath))
        {
            e.AcceptedOperation = DataPackageOperation.None;
            if (payload.IsDeskBoxFileDrag)
            {
                ApplyDeskBoxFileDragFeedback(
                    e,
                    DataPackageOperation.None,
                    T("Widget.Error.UnsafeFolderTransfer"));
            }
            ClearStackMemberDropTarget();
            return;
        }

        if (AreAllSourcesAlreadyInDestinationLexically(
                hoverPaths,
                ViewModel.CurrentFolderPath))
        {
            e.AcceptedOperation = DataPackageOperation.None;
            if (payload.IsDeskBoxFileDrag)
            {
                ApplyDeskBoxFileDragFeedback(
                    e,
                    DataPackageOperation.None,
                    T("Widget.DragCaption.CurrentWidget"));
            }
            ClearStackMemberDropTarget();
            return;
        }

        SetStackMemberDropTarget(border);
        if (!ReferenceEquals(border, _stackPopoverSurface))
        {
            ObserveStackTileSpringLoad(
                stack,
                isStackHeader: !string.IsNullOrWhiteSpace(payload.StackReorderKey),
                sourceStackKey: payload.SourceStackKey);
        }
        FileDropIntent resolvedIntent = ResolveSurfaceDropIntent(
            payload.DataView,
            e.AllowedOperations,
            destinationFolderPath: ViewModel.CurrentFolderPath);
        e.AcceptedOperation = ToDataPackageOperation(resolvedIntent);
        string stackDropCaption = resolvedIntent == FileDropIntent.Shortcut
            ? FormatDropCaption(resolvedIntent, stack.Name)
            : _localizationService.Format(
                "Widget.Stack.DragCaption.Add",
                stack.Name);
        if (payload.IsDeskBoxFileDrag)
        {
            ApplyDeskBoxFileDragFeedback(
                e,
                e.AcceptedOperation,
                stackDropCaption);
        }
        else if (ReferenceEquals(border, _stackPopoverSurface)
            ? !HasActivePopoverShellDragWindow()
            : !HasActiveHostShellDragWindow())
        {
            ApplyExternalDragOperationVisuals(
                e,
                e.AcceptedOperation,
                stackDropCaption);
        }
    }

    private void StackSurface_DragLeave(
        object sender,
        DragEventArgs e)
    {
        e.Handled = true;
        if (sender is Border border &&
            IsPointerInsideDropElement(border, e))
        {
            return;
        }

        if (ReferenceEquals(
                sender,
                _stackMemberDropTarget))
        {
            CancelStackSpringLoadTimer();
            ClearStackMemberDropTarget();
        }
    }

    private async void StackSurface_Drop(
        object sender,
        DragEventArgs e)
    {
        e.Handled = true;
        e.AcceptedOperation = DataPackageOperation.None;
        CancelStackSpringLoadTimer();
        if (ReferenceEquals(sender, _stackPopoverSurface))
        {
            MarkStackPopoverXamlDropClaimed(e.DataView);
        }
        int capturedPopoverInsertionIndex = _stackPopoverReorderInsertionIndex;
        int? preferredStackMemberIndex = null;
        if (ReferenceEquals(sender, _stackPopoverSurface) &&
            _stackPopoverItemsView is { } popoverView &&
            capturedPopoverInsertionIndex >= 0 &&
            capturedPopoverInsertionIndex < popoverView.Items.Count)
        {
            preferredStackMemberIndex =
                ResolveStackPopoverMemberInsertionIndex(
                    popoverView,
                    e.GetPosition(popoverView));
        }
        HideStackPopoverReorderIndicator();
        if (sender is not Border
            {
                DataContext: WidgetStackItem stack
            })
        {
            e.AcceptedOperation = DataPackageOperation.None;
            ClearStackMemberDropTarget();
            ResetDragPayloadCache();
            return;
        }

        string targetStackKey = stack.StackKey;
        string[] targetStackMemberAnchors = stack.Members
            .Select(member => member.Path)
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .ToArray();

        DragPayloadSnapshot payload = GetDragPayload(e.DataView);
        if (!ReferenceEquals(sender, _stackPopoverSurface) &&
            payload.IsInternalReorder &&
            !string.IsNullOrWhiteSpace(payload.StackReorderKey))
        {
            ClearStackMemberDropTarget();
            e.Handled = false;
            return;
        }
        TraceTargetDropEntered("stack-membership", payload, e);

        if (HasTransferConflict(payload.Paths, ViewModel.CurrentFolderPath))
        {
            e.AcceptedOperation = DataPackageOperation.None;
            ShowTransferBlockedFeedback(
                _fileService.TransferSessions.GetState(
                    payload.Paths.FirstOrDefault()) is { IsActive: true } sourceState
                    ? sourceState
                    : _fileService.TransferSessions.GetState(
                        ViewModel.CurrentFolderPath));
            ClearStackMemberDropTarget();
            ResetDragPayloadCache();
            return;
        }

        if (payload.IsStackPopoverMemberDrag &&
            string.Equals(
                payload.SourceStackKey,
                stack.StackKey,
                StringComparison.Ordinal))
        {
            _activeDragHandledAsStackMembership = true;
            if (ReferenceEquals(sender, _stackPopoverSurface) &&
                capturedPopoverInsertionIndex >= 0 &&
                _stackPopoverItemsView is { } sameStackView &&
                TryGetStackPopoverDragItems(
                    payload,
                    out WidgetStackItem sameStack,
                    out WidgetItem[] reorderItems))
            {
                int reorderTargetIndex = preferredStackMemberIndex ??
                    ResolveStackPopoverMemberInsertionIndex(
                        sameStackView,
                        capturedPopoverInsertionIndex);
                bool reordered = CommitSameStackReorderTransaction(() =>
                    ReorderStackPopoverMembers(sameStack, reorderItems, reorderTargetIndex));
                e.AcceptedOperation = ResolveInternalArrangementCompletionOperation(
                    e.AllowedOperations,
                    !string.IsNullOrWhiteSpace(payload.StackReorderKey) ? e.DataView.RequestedOperation : DataPackageOperation.None);
                if (!reordered)
                {
                    QueueStackPopoverReconciliation();
                }
            }
            else
            {
                e.AcceptedOperation = DataPackageOperation.None;
            }

            ClearStackMemberDropTarget();
            PersistSurfaceReorder();
            ResetExternalDropPreview();
            ResetDragPayloadCache();
            if (ReferenceEquals(sender, _stackPopoverSurface))
            {
                NotifyHostWidgetShellDropCompleted();
            }
            return;
        }

        if (!TryGetStackDropItems(
                payload,
                stack,
                out WidgetItem[] items))
        {
            if (!payload.HasSurfacePathData || _isImportBusy)
            {
                e.AcceptedOperation = DataPackageOperation.None;
                ClearStackMemberDropTarget();
                ResetDragPayloadCache();
                return;
            }

            ClearStackMemberDropTarget();
            bool closeAfterAsyncSpringDrop = ReferenceEquals(sender, _stackPopoverSurface) &&
                ConsumeSpringLoadedPopoverDrop();
            var drop = CaptureSurfaceDrop(e);
            var deferral = e.GetDeferral();
            HashSet<string> existingPaths = ViewModel.Items
                .Select(item => Path.GetFullPath(item.Path))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            BeginTrackedImport();
            try
            {
                using DroppedFileBatch batch =
                    await GetSurfaceDropFilesAsync(e.DataView);
                if (batch.Files.Count == 0)
                {
                    e.AcceptedOperation = DataPackageOperation.None;
                    CancelAndResetTrackedImport();
                    return;
                }
                if (await AreAllSourcesAlreadyInDestinationResolvedAsync(
                        batch.Files.Select(file => file.Path),
                        ViewModel.CurrentFolderPath))
                {
                    e.AcceptedOperation = DataPackageOperation.None;
                    ShowSameDirectoryDropFeedback();
                    CancelAndResetTrackedImport();
                    return;
                }
                bool containsTempFiles = batch.Files.Any(static file => file.ForceManagedCopy);
                string[] stackDropSourcePaths = batch.Files
                    .Select(static file => file.Path)
                    .Where(static path => !string.IsNullOrWhiteSpace(path))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToArray();
                FileDropIntent resolvedIntent = ResolveSurfaceDropIntent(
                    payload.DataView, drop.Allowed,
                    forceCopy: containsTempFiles,
                    sourcePathsOverride: stackDropSourcePaths,
                    probeBudget: PathOriginClassifier.DefaultDropProbeBudget,
                    drop: drop);
                DataPackageOperation accepted =
                    ToDataPackageOperation(resolvedIntent);
                if (accepted == DataPackageOperation.None)
                {
                    e.AcceptedOperation = DataPackageOperation.None;
                    CancelAndResetTrackedImport();
                    return;
                }

                bool mapped = !string.IsNullOrWhiteSpace(
                    ViewModel.MappedFolderPath);
                bool? moveWhenMapped = ResolveMoveWhenMapped(
                    mapped,
                    resolvedIntent);
                string? sourceWidgetId = TryGetString(
                    e.DataView.Properties,
                    "DeskBoxSourceWidgetId");
                bool autoProtectedExternalCopy = IsAutoProtectedExternalCopyDrop(
                    batch.Files.Select(static file => file.Path),
                    payload.IsDeskBoxFileDrag,
                    resolvedIntent,
                    drop.Destination, drop.HasModifier);
                IReadOnlyList<string> completedSourcePaths;
                WidgetItem[] importedItems;
                bool importedIntoStack;
                if (ViewModel.HasActiveInteractiveLayoutUndoBatch)
                {
                    ViewModel.RevertAndClearInteractiveLayoutUndoBatch();
                }
                using (ViewModel.SuppressLayoutUndoScope())
                {
                    completedSourcePaths =
                        await ImportDroppedFilesAsync(
                            batch.Files,
                            moveWhenMapped,
                            intentOverride: ResolveShortcutIntentOverride(
                                resolvedIntent));
                    importedItems = SelectImportedStackItems(existingPaths);
                    importedIntoStack = importedItems.Length > 0 &&
                        ViewModel.AddItemsToStack(
                            stack.StackKey,
                            importedItems);
                    if (importedIntoStack)
                    {
                        targetStackKey = SynchronizeResolvedStackKeyAndInsertMembers(
                            targetStackKey,
                            importedItems,
                            preferredStackMemberIndex,
                            fallbackStack: stack);
                    }
                }
                if (moveWhenMapped == true &&
                    sourceWidgetId is { Length: > 0 } &&
                    App.Current?.WidgetManager is { } manager)
                {
                    await manager.NotifyItemsMovedOutAsync(
                        sourceWidgetId,
                        completedSourcePaths);
                }

                int requestedMoveCount = batch.Files.Count(file =>
                    !file.ForceManagedCopy);
                e.AcceptedOperation = importedIntoStack
                    ? ResolveSafeDropCompletionOperation(
                        accepted,
                        payload.IsDeskBoxFileDrag,
                        requestedMoveCount,
                        completedSourcePaths.Count,
                        e.AllowedOperations.HasFlag(DataPackageOperation.Copy))
                    : DataPackageOperation.None;
                e.AcceptedOperation = DeskBoxDragData.ResolveFileDropCompletionFeedbackOperation(
                    e.DataView, e.AcceptedOperation, e.AllowedOperations);
                if (importedIntoStack)
                {
                    ClearSelection();
                    QueueStackPopoverReconciliation(
                        targetStackKey,
                        targetStackMemberAnchors);
                    if (batch.SkippedCount > 0)
                        ShowMaterializationSkippedWarning(batch.SkippedCount);
                    else if (_lastImportSkippedUndisplayableCount == 0 &&
                        !_lastImportShowedDedicatedWarning)
                    {
                        TryShowInboundDropHudReceipt(
                            stackDropSourcePaths,
                            payload.IsDeskBoxFileDrag,
                            moveWhenMapped,
                            resolvedIntent,
                            importedItems.Length,
                            autoProtectedExternalCopy,
                            destinationFolderPath: ViewModel.CurrentFolderPath ?? ViewModel.MappedFolderPath,
                            containsTemporaryFiles: containsTempFiles,
                            hadExplicitModifierOrChoice: drop.HasModifier,
                            undoHistoryId: _lastImportUndoHistoryId,
                            sourceWidgetId: sourceWidgetId);
                    }

                    if (closeAfterAsyncSpringDrop && _stackPopoverPopupOpen)
                    {
                        HideStackPopoverForReuse(restoreOwnerForeground: false);
                    }
                }
                if (ReferenceEquals(sender, _stackPopoverSurface))
                {
                    NotifyHostWidgetShellDropCompleted();
                }
            }
            catch (OperationCanceledException)
            {
                e.AcceptedOperation = DataPackageOperation.None;
                if (_activeImportCancellation is not null)
                {
                    await CompleteTrackedImportAsync(
                        ImportCompletionState.Canceled);
                }
            }
            catch (Exception ex)
            {
                e.AcceptedOperation = DataPackageOperation.None;
                if (_activeImportCancellation is not null)
                {
                    await CompleteTrackedImportAsync(
                        ImportCompletionState.Failed);
                }
                ShowFeedback(new(
                    DescribeImportFailure(ex, requestedCount: 0),
                    WidgetFeedbackSeverity.Error,
                    "stack-file-drop-error"));
            }
            finally
            {
                ResetExternalDropPreview();
                ResetDragPayloadCache();
                deferral.Complete();
            }
            return;
        }

        bool fromPopoverSurface = ReferenceEquals(sender, _stackPopoverSurface);
        ClearStackMemberDropTarget();
        bool closeAfterSyncSpringDrop = fromPopoverSurface && ConsumeSpringLoadedPopoverDrop();
        try
        {
            _activeDragHandledAsStackMembership = true;
            bool added = CommitStackMembershipDropTransaction(
                stack,
                items,
                payload.IsStackPopoverMemberDrag,
                ref targetStackKey,
                preferredStackMemberIndex);
            e.AcceptedOperation = added
                ? ResolveInternalArrangementCompletionOperation(
                    e.AllowedOperations,
                    !string.IsNullOrWhiteSpace(payload.StackReorderKey) ? e.DataView.RequestedOperation : DataPackageOperation.None)
                : DataPackageOperation.None;
            // This is a stack-membership drop, not an ordering drop. Clear the
            // complete reorder session, including the cached insertion position.
            PersistSurfaceReorder();
            LogStackMembershipDropCompleted(targetStackKey, added, items.Length, e.AcceptedOperation, fromPopoverSurface);
            if (added)
            {
                ClearSelection();
                QueueStackPopoverReconciliation(targetStackKey, targetStackMemberAnchors);
                if (payload.IsStackPopoverMemberDrag)
                {
                    CloseStackPopover();
                }
                else if (closeAfterSyncSpringDrop && _stackPopoverPopupOpen)
                {
                    HideStackPopoverForReuse(restoreOwnerForeground: false);
                }
            }
        }
        finally
        {
            ResetExternalDropPreview();
            ResetDragPayloadCache();
            if (fromPopoverSurface)
            {
                NotifyHostWidgetShellDropCompleted();
            }
        }
    }

    private bool TryGetStackDropItems(
        DragPayloadSnapshot payload,
        WidgetStackItem targetStack,
        out WidgetItem[] items)
    {
        items = [];
        if (!payload.IsInternalReorder ||
            !string.IsNullOrWhiteSpace(payload.StackReorderKey))
        {
            return false;
        }

        if (ReferenceEquals(_stackDropItemsDataView, payload.DataView) &&
            string.Equals(
                _stackDropItemsTargetKey,
                targetStack.StackKey,
                StringComparison.Ordinal) &&
            _stackDropItemsTargetMemberCount == targetStack.Members.Count)
        {
            items = _stackDropItemsCache;
            return items.Length > 0;
        }

        HashSet<string> targetPaths = targetStack.Members
            .Select(item => Path.GetFullPath(item.Path))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        HashSet<string> sourcePaths = payload.Paths
            .Select(Path.GetFullPath)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        items = ViewModel.Items
            .Where(item =>
                sourcePaths.Contains(
                    Path.GetFullPath(item.Path)) &&
                !targetPaths.Contains(
                    Path.GetFullPath(item.Path)))
            .ToArray();
        _stackDropItemsDataView = payload.DataView;
        _stackDropItemsTargetKey = targetStack.StackKey;
        _stackDropItemsTargetMemberCount = targetStack.Members.Count;
        _stackDropItemsCache = items;
        return items.Length > 0;
    }

    private void SetStackMemberDropTarget(
        Border border)
    {
        ClearFolderDropTarget();
        ClearLaunchDropTarget();
        if (!ReferenceEquals(
                _stackMemberDropTarget,
                border))
        {
            ClearStackMemberDropTarget();
            _stackMemberDropTarget = border;
        }

        if (_stackMemberDropVisualActive &&
            ReferenceEquals(_stackMemberDropTarget, border))
        {
            return;
        }

        ApplyStackSurfaceDropVisual(border);
        _stackMemberDropVisualActive = true;
    }

    private void ClearStackMemberDropTarget()
    {
        Border? previous = _stackMemberDropTarget;
        _stackMemberDropTarget = null;
        _stackMemberDropVisualActive = false;
        if (previous?.XamlRoot is not null)
        {
            if (ReferenceEquals(previous, _stackPopoverSurface))
            {
                UpdateStackPopoverAppearance(force: true);
            }
            else
            {
                ApplyStackSurfaceVisual(
                    previous,
                    hovered: false);
            }
        }
    }

    private void ApplyStackSurfaceDropVisual(
        Border border)
    {
        // A stack the pointer is hovering with files to add reads as the same
        // neutral hover surface as every other drop target. The accent color no
        // longer enters the drop visual, so there is no per-accent brush state
        // to track here either.
        border.Background = ResolveBrush("SubtleFillColorSecondaryBrush");
        border.BorderBrush = GetStackTransparentBrush();
        border.BorderThickness = new Thickness(0);
    }


    private void StackCollapseButton_Click(
        object sender,
        RoutedEventArgs e)
    {
        if (sender is FrameworkElement
            {
                DataContext: WidgetStackItem stack
            })
        {
            RequestStackState(stack, expanded: false);
        }
    }

    private void ResetStackInteractionVisuals()
    {
        _stackTransitionGeneration++;
        CancelStackTransition(
            Interlocked.Exchange(
                ref _stackTransitionCancellation,
                null));
        _pendingStackTransitionKey = null;
        _pendingStackExpanded = null;
        StopAndRestoreStackAnimations();
        _pressedStack = null;
        _stackPointerDragStarted = false;
        _stackInputActivation.CancelPointer();
        ClearStackMemberDropTarget();
        foreach (Border surface in EnumerateRealizedStackSurfaces())
        {
            ApplyStackSurfaceVisual(surface, hovered: false);
        }
    }

    private void StackToggleButton_Click(
        object sender,
        RoutedEventArgs e)
    {
        if (sender is FrameworkElement
            {
                DataContext: WidgetStackItem stack
            } trigger)
        {
            _lastStackInputAnchor = new WeakReference<FrameworkElement>(trigger);
            ToggleStackFromInput(stack);
        }
    }

    private void RefreshItemSelectionVisuals() =>
        UpdateItemSurfaceVisuals();

    private void ClearOtherWidgetSelections()
    {
        App.Current.WidgetManager?.ClearSelectionsExcept(WidgetId);
    }

    private void UpdateItemSurfaceVisuals()
    {
        UpdateItemSurfaceVisualsForView(GetActiveItemsView());
    }

    private void CollapseMainSurfaceNameExpansion()
    {
        // UpdateItemSurfaceVisuals targets the active view, which is the
        // popover while it is open; collapse the main views explicitly.
        UpdateItemSurfaceVisualsForView(ItemsGrid);
        UpdateItemSurfaceVisualsForView(ItemsList);
    }

    private void UpdateItemSurfaceVisualsForView(ListViewBase activeView)
    {
        if (activeView.ItemsPanelRoot is Panel panel)
        {
            foreach (UIElement child in panel.Children)
            {
                if (child is not SelectorItem container ||
                    activeView.ItemFromContainer(container) is not WidgetItem item ||
                    item is WidgetStackItem ||
                    FindDescendantByTag(container, "InteractiveSurface") is not Border border)
                {
                    continue;
                }

                _itemSurfaces.Add(border);
                FileItemSurfaceVisualState state =
                    FileItemSurface.FindOwner(border)?.VisualState ??
                        FileItemSurfaceVisualState.Normal;
                ApplyItemSurfaceVisual(border, state);
            }
        }
        else
        {
            foreach (WidgetItem item in activeView.Items
                         .OfType<WidgetItem>()
                         .Where(item => item is not WidgetStackItem))
            {
                if (activeView.ContainerFromItem(item) is not SelectorItem container ||
                    FindDescendantByTag(container, "InteractiveSurface") is not Border border)
                {
                    continue;
                }

                // Collection projection can realize an expanded stack member
                // without delivering the template Loaded event to this host. Find
                // every realized surface from the native item containers so a
                // later SelectionChanged always refreshes previously selected
                // stack children as well.
                _itemSurfaces.Add(border);
                FileItemSurfaceVisualState state =
                    FileItemSurface.FindOwner(border)?.VisualState ??
                        FileItemSurfaceVisualState.Normal;
                ApplyItemSurfaceVisual(border, state);
            }
        }

        foreach (Border border in _itemSurfaces.ToArray())
        {
            if (border.XamlRoot is null)
            {
                _itemSurfaces.Remove(border);
            }
        }

        UpdateNameExpansionOverlay(activeView);
    }

    private void ApplyItemSurfaceVisual(
        Border border,
        FileItemSurfaceVisualState state,
        FileItemSurface? surface = null)
    {
        surface ??= FileItemSurface.FindOwner(border);
        // While the expansion overlay owns this tile's selected look, the
        // tile itself stays blank: overlaying the two selected backgrounds,
        // rings, and labels reads as doubled strokes. Any state refresh that
        // lands here during the expansion must keep the tile blank.
        if (ReferenceEquals(border, _nameExpansionSuppressedTile))
        {
            border.Background = null;
            border.BorderBrush = null;
            border.Opacity = 1;
            WidgetItem? suppressedItem = border.DataContext as WidgetItem;
            FileTransferPathState suppressedTransfer =
                GetTransferState(suppressedItem);
            surface?.SetTransferState(
                suppressedTransfer,
                GetTransferStatusText(suppressedTransfer));
            return;
        }

        bool isDropTarget = ReferenceEquals(border, _folderDropTarget) ||
            ReferenceEquals(border, _launchDropTarget);
        if (isDropTarget && state != FileItemSurfaceVisualState.DropTarget)
        {
            // Keep the state describing the drop while the shared cache renders
            // every drop target with the neutral hover surface.
            state = FileItemSurfaceVisualState.DropTarget;
        }

        WidgetItem? item = surface?.DataContext as WidgetItem ?? border.DataContext as WidgetItem;
        FileTransferPathState transferState = GetTransferState(item);
        surface?.SetTransferState(
            transferState,
            GetTransferStatusText(transferState));
        ListViewBase activeView = GetActiveItemsView();
        bool isSelected = item is not null &&
                          item is not WidgetStackItem &&
                          activeView.SelectedItems.Contains(item);
        _itemSurfaceStyleCache.Apply(
            border,
            state,
            Root.ActualTheme,
            isSelected,
            item?.IsCut == true,
            isDropTarget: state == FileItemSurfaceVisualState.DropTarget,
            isWindowFocused: IsSurfaceWindowKeyboardFocused());
    }

    private void ApplyStackSurfaceVisual(
        Border border,
        bool hovered)
    {
        if (_stackMemberDropVisualActive &&
            ReferenceEquals(border, _stackMemberDropTarget))
        {
            return;
        }

        border.Background = hovered
            ? ResolveBrush("SubtleFillColorSecondaryBrush")
            : GetStackTransparentBrush();
        border.BorderBrush = GetStackTransparentBrush();
        border.BorderThickness = new Thickness(0);
    }

    private SolidColorBrush GetStackTransparentBrush() =>
        _stackTransparentBrush ??= new SolidColorBrush(Colors.Transparent);

    private static Windows.UI.Color WithAlpha(
        Windows.UI.Color color,
        byte alpha)
    {
        return ColorHelper.FromArgb(
            alpha,
            color.R,
            color.G,
            color.B);
    }
}
