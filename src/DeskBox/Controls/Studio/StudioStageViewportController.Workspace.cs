using DeskBox.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using ToolkitControls = CommunityToolkit.WinUI.Controls;

namespace DeskBox.Controls.Studio;

internal sealed partial class StudioStageViewportController
{
    private Action? _layoutWorkspace;
    private Action<FrameworkElement?>? _showEditor;
    private Func<bool>? _acceptEditor;
    private Action? _cancelEditor;
    private Action<int>? _travelEditor;
    private Button? _exportPackage;
    private ToolkitControls.SegmentedItem? _editTab;

    private string UX(string key) => _loc.T("CustomWidget.Workshop.UX." + key);

    internal bool IsManualEditing => _acceptEditor is not null;
    internal bool AcceptManualChanges() => _acceptEditor?.Invoke() ?? true;
    internal void StepManualEdit(int step) => _travelEditor?.Invoke(step);

    internal void RefreshWorkspaceCommands()
    {
        bool available = !_session.IsAnyStudioJobRunning && !string.IsNullOrWhiteSpace(_session.CurrentManifestJson);
        if (_editTab is not null) _editTab.IsEnabled = available || IsManualEditing;
        if (_exportPackage is not null) _exportPackage.IsEnabled = available;
    }

    private void ResetWorkspace()
    {
        _cancelEditor?.Invoke();
        _layoutWorkspace = null;
        _showEditor = null;
        _editTab = null;
        _exportPackage = null;
    }

    private void MountWorkspace(Grid body, FrameworkElement header, TextBlock manualHeader, FrameworkElement banners,
        ToolkitControls.GridSplitter splitter, Grid stageTop, StackPanel stageBottom, ScrollViewer scroll)
    {
        var column = _stageColumn!;
        var stage = _stageBorder!;
        var view = _stageViewbox!;
        Grid.SetColumn(splitter, 1);
        body.Children.Add(splitter);

        var side = new Grid { RowSpacing = 8 };
        side.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        side.RowDefinitions.Add(new RowDefinition());
        Grid.SetColumn(side, 2);
        body.Children.Add(side);
        var bar = new Grid();
        side.Children.Add(bar);
        var tabs = new ToolkitControls.Segmented
        {
            SelectionMode = ListViewSelectionMode.Single,
            HorizontalAlignment = HorizontalAlignment.Left,
            Height = 32
        };
        ToolkitControls.SegmentedItem Tab(string label, string glyph)
        {
            var item = new ToolkitControls.SegmentedItem { Content = label, Icon = new FontIcon { Glyph = glyph, FontSize = 13 } };
            AutomationProperties.SetName(item, label);
            tabs.Items.Add(item);
            return item;
        }
        var chat = Tab(UX("Chat"), "\uE8BD");
        var edit = _editTab = Tab(UX("Edit"), "\uE70F");
        tabs.SelectedItem = chat;
        WidgetSegmentedStyleHelper.ApplyNeutralPointerStates(tabs);
        tabs.ActualThemeChanged += (_, _) => WidgetSegmentedStyleHelper.ApplyNeutralPointerStates(tabs);
        bar.Children.Add(tabs);
        var tools = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Spacing = 4 };
        var zoom = new ToggleButton { Content = "1:1", MinWidth = 44, Height = 32 };
        ToolTipService.SetToolTip(zoom, UX("Actual"));
        AutomationProperties.SetName(zoom, UX("Actual"));
        var toggle = StudioUiPrimitives.CreateIconButton("\uE7F4", UX("Preview"));
        toggle.Width = toggle.Height = 32;
        tools.Children.Add(zoom);
        tools.Children.Add(toggle);
        bar.Children.Add(tools);

        FrameworkElement refine = _shell.ChatPanel.BuildRefinePanel();
        Grid.SetRow(refine, 1);
        side.Children.Add(refine);
        var editor = new Grid { Visibility = Visibility.Collapsed };
        Grid.SetRow(editor, 1);
        side.Children.Add(editor);

        bool hidden = false;
        void Layout()
        {
            if (body.ActualWidth <= 0 || !ReferenceEquals(column, _stageColumn)) return;
            double w = body.ActualWidth;
            column.MinWidth = hidden ? 0 : StudioWorkspaceLayout.MinStage;
            column.MaxWidth = hidden ? 0 : StudioWorkspaceLayout.Maximum(w);
            column.Width = new GridLength(hidden ? 0 : StudioWorkspaceLayout.StageWidth(w, _currentPreviewWidgetWidth, _prefs.StageRatio));
            // GridSplitter can convert a star column to a fixed width during a drag.
            body.ColumnDefinitions[2].Width = new GridLength(1, GridUnitType.Star);
            stage.Visibility = splitter.Visibility = zoom.Visibility = hidden ? Visibility.Collapsed : Visibility.Visible;
            toggle.Content = new FontIcon { Glyph = hidden ? "\uE7F3" : "\uE7F4", FontSize = 14 };
        }
        _layoutWorkspace = Layout;
        body.SizeChanged += (_, _) => Layout();
        toggle.Click += (_, _) => { hidden = !hidden; Layout(); };
        zoom.Click += (_, _) =>
        {
            bool actual = zoom.IsChecked == true;
            scroll.HorizontalScrollMode = scroll.VerticalScrollMode = actual ? ScrollMode.Enabled : ScrollMode.Disabled;
            scroll.HorizontalScrollBarVisibility = scroll.VerticalScrollBarVisibility = actual ? ScrollBarVisibility.Auto : ScrollBarVisibility.Disabled;
            view.Stretch = actual ? Stretch.None : Stretch.Uniform;
        };

        void Remember(double? ratio)
        {
            if (!_prefs.SetStageRatio(ratio))
                _shell.ShowPageMessage(InfoBarSeverity.Warning, UX("NotSaved"), "", null);
            Layout();
        }
        double? beforeDrag = null;
        void EndDrag()
        {
            if (beforeDrag is not double original) return;
            beforeDrag = null;
            _shell.DispatcherQueue.TryEnqueue(() =>
            {
                if (!hidden && ReferenceEquals(column, _stageColumn) && body.ActualWidth > 0 && Math.Abs(column.ActualWidth - original) > 1)
                    Remember(column.ActualWidth / body.ActualWidth);
            });
        }
        ToolTipService.SetToolTip(splitter, UX("SplitHint"));
        AutomationProperties.SetName(splitter, UX("SplitHint"));
        splitter.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler((_, _) => beforeDrag = column.ActualWidth), true);
        splitter.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler((_, _) => EndDrag()), true);
        splitter.AddHandler(UIElement.PointerCaptureLostEvent, new PointerEventHandler((_, _) => EndDrag()), true);
        splitter.AddHandler(UIElement.DoubleTappedEvent, new DoubleTappedEventHandler((_, e) =>
        {
            beforeDrag = null;
            Remember(null);
            e.Handled = true;
        }), true);
        splitter.KeyUp += (_, e) =>
        {
            if (e.Key is Windows.System.VirtualKey.Left or Windows.System.VirtualKey.Right && body.ActualWidth > 0)
                Remember(column.ActualWidth / body.ActualWidth);
        };

        bool syncing = false;
        _showEditor = panel =>
        {
            bool manual = panel is not null;
            syncing = true;
            tabs.SelectedItem = manual ? edit : chat;
            syncing = false;
            refine.Visibility = header.Visibility = banners.Visibility = stageTop.Visibility = stageBottom.Visibility =
                manual ? Visibility.Collapsed : Visibility.Visible;
            if (manual) manualHeader.Text = $"{UX("Edit")}   ·   {_nameText?.Text ?? _loc.T("Common.NewWidget")}";
            manualHeader.Visibility = manual ? Visibility.Visible : Visibility.Collapsed;
            editor.Children.Clear();
            if (panel is not null) editor.Children.Add(panel);
            editor.Visibility = manual ? Visibility.Visible : Visibility.Collapsed;
            if (manual && hidden) { hidden = false; Layout(); }
            RefreshWorkspaceCommands();
        };
        tabs.SelectionChanged += (_, _) =>
        {
            if (syncing || _showEditor is null) return;
            if (ReferenceEquals(tabs.SelectedItem, edit) && !IsManualEditing) OpenVisualEditor();
            else if (ReferenceEquals(tabs.SelectedItem, chat) && IsManualEditing) AcceptManualChanges();
            syncing = true;
            tabs.SelectedItem = IsManualEditing ? edit : chat;
            syncing = false;
        };
        RefreshWorkspaceCommands();
    }
}
