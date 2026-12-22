using DeskBox.Controls.WidgetContents;
using DeskBox.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Windowing;
using Windows.Graphics;

namespace DeskBox.Views;

public sealed partial class ContentWidgetWindow
{
    private bool CanEditGrid => !IsClosing && !IsSizeLocked && !IsResizing && !IsDragging &&
        !IsWidgetCollapsed && !IsCompactTransitionActive &&
        CurrentContent is FileWidgetContentAdapter { ViewModel.IsIconMode: true };

    private bool TryGetGridRange(out RectInt32 window, out RectInt32 area,
        out FileGridResize.Axis columns, out FileGridResize.Axis rows)
    {
        window = area = default;
        columns = rows = default;
        if (!CanEditGrid) return false;
        window = GetActualWindowBounds();
        if (CaptureFileGrid(window) is not { } grid) return false;
        area = DisplayArea.GetFromRect(window, DisplayAreaFallback.Nearest).WorkArea;
        var min = ApplyExpandedCapsuleFloor(GetPhysicalMinimumWindowSize(
            window.X, window.Y, window.Width, window.Height));
        int maxWidth = IsPositionLocked ? area.X + area.Width - window.X : area.Width;
        int maxHeight = IsPositionLocked ? area.Y + area.Height - window.Y : area.Height;
        (columns, rows) = grid.Limits(min.Width, min.Height,
            Math.Min(area.Width, maxWidth), Math.Min(area.Height, maxHeight));
        return columns.First <= columns.Last && rows.First <= rows.Last;
    }

    private bool ShowGridSizeEditor(LocalizationService? localization = null)
    {
        if (!TryGetGridRange(out var bounds, out _, out var x, out var y)) return false;
        string T(string key) => localization?.T(key) ?? Localized.T(key);
        NumberBox Field(string key, FileGridResize.Axis axis, int pixels)
        {
            var number = new NumberBox
            {
                Header = T(key), Minimum = axis.First, Maximum = axis.Last,
                Value = Math.Clamp(axis.Nearest(pixels), axis.First, axis.Last),
                SmallChange = 1, LargeChange = 5, SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Inline
            };
            AutomationProperties.SetName(number, T(key));
            return number;
        }
        var columns = Field("Widget.Grid.Columns", x, bounds.Width);
        var rows = Field("Widget.Grid.Rows", y, bounds.Height);
        var panel = new StackPanel { Spacing = 12, Width = 244 };
        var flyout = new Flyout { Content = panel, ShouldConstrainToRootBounds = false };
        var apply = new Button { Content = T("Widget.Grid.Apply"), HorizontalAlignment = HorizontalAlignment.Stretch };
        void Validate() => apply.IsEnabled = double.IsFinite(columns.Value) &&
            double.IsFinite(rows.Value) && Math.Truncate(columns.Value) == columns.Value &&
            Math.Truncate(rows.Value) == rows.Value;
        columns.ValueChanged += (_, _) => Validate();
        rows.ValueChanged += (_, _) => Validate();
        apply.Click += (_, _) =>
        {
            if (!TryGetGridRange(out var current, out var area, out var col, out var row))
            {
                flyout.Hide();
                return;
            }
            // The work area and content viewport may have changed while this flyout was open.
            int width = col.Pixels(Math.Clamp((int)columns.Value, col.First, col.Last));
            int height = row.Pixels(Math.Clamp((int)rows.Value, row.First, row.Last));
            int left = IsPositionLocked ? current.X : Math.Clamp(current.X, area.X, area.X + area.Width - width);
            int top = IsPositionLocked ? current.Y : Math.Clamp(current.Y, area.Y, area.Y + area.Height - height);
            ApplyWindowBounds(left, top, width, height, persist: false, updateConfig: false);
            PersistCompletedWidgetResize(GetActualWindowBounds(), current.Height, vertical: height != current.Height);
            flyout.Hide();
        };
        panel.Children.Add(columns);
        panel.Children.Add(rows);
        var snap = new ToggleSwitch
        {
            Header = T("Settings.GridSnap.Title"),
            IsOn = SettingsService.Settings.WidgetShell.FileGridSnapEnabled
        };
        AutomationProperties.SetName(snap, T("Settings.GridSnap.Title"));
        snap.Toggled += (_, _) => InteractionSettingsCoordinator.SetFileGridSnap(SettingsService, snap.IsOn);
        panel.Children.Add(snap);
        panel.Children.Add(apply);
        flyout.Opened += (_, _) => columns.Focus(FocusState.Keyboard);
        ShowFlyoutWithInteraction(flyout, ContentWidgetShell);
        return true;
    }
}
