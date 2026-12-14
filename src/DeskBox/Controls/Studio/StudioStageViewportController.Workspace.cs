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
    private sealed record EditorSurface(FrameworkElement Header, FrameworkElement Navigation, FrameworkElement Body);
    private Action<EditorSurface?>? _showEditor;
    private Func<bool, bool>? _acceptEditor;
    private Func<bool>? _hasManualChanges;
    private Action? _cancelEditor;
    private Action<int>? _travelEditor;
    private Button? _manualButton;
    private Button? _planButton;

    private string UX(string key) => _loc.T("CustomWidget.Workshop.UX." + key);

    internal bool IsManualEditing => _acceptEditor is not null;
    internal bool HasManualChanges => _hasManualChanges?.Invoke() == true;
    internal bool SaveManualDraftBeforeLeaving() => _acceptEditor?.Invoke(false) ?? true;
    internal void StepManualEdit(int step) => _travelEditor?.Invoke(step);

    internal void RefreshWorkspaceCommands()
    {
        if (_manualButton is not null)
            _manualButton.IsEnabled = !_session.IsAnyStudioJobRunning && !string.IsNullOrWhiteSpace(_session.CurrentManifestJson);
        if (_planButton is not null) _planButton.IsEnabled = !_session.IsAnyStudioJobRunning;
    }

    private void ResetWorkspace()
    {
        _cancelEditor?.Invoke();
        _layoutWorkspace = null;
        _showEditor = null;
        _manualButton = null;
        _planButton = null;
    }

    private void MountWorkspace(Grid body, FrameworkElement header, Border manualHeader, FrameworkElement banners,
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
        bar.ColumnDefinitions.Add(new ColumnDefinition());
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var chatLabel = new TextBlock
        {
            Text = UX("Chat"),
            Style = StudioUiPrimitives.TextStyle("BodyStrongTextBlockStyle"),
            VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0)
        };
        bar.Children.Add(chatLabel);
        var navigation = new Border { Visibility = Visibility.Collapsed };
        bar.Children.Add(navigation);
        var tools = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Spacing = 4 };
        var zoom = new ToggleButton { Content = "1:1", MinWidth = 44, Height = 32 };
        ToolTipService.SetToolTip(zoom, UX("Actual"));
        AutomationProperties.SetName(zoom, UX("Actual"));
        var toggle = StudioUiPrimitives.CreateIconButton("\uE7F4", UX("Preview"));
        toggle.Width = toggle.Height = 32;
        tools.Children.Add(zoom);
        tools.Children.Add(toggle);
        Grid.SetColumn(tools, 1);
        bar.Children.Add(tools);

        FrameworkElement refine = _shell.ChatPanel.BuildRefinePanel();
        Grid.SetRow(refine, 1);
        side.Children.Add(refine);
        var editor = new Border { Visibility = Visibility.Collapsed };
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

        // Never infer an edit decision from control selection. Template application may
        // change a selection during Measure, where replacing the page is illegal.
        Visibility previousInspector = Visibility.Collapsed;
        _showEditor = panel =>
        {
            bool manual = panel is not null;
            refine.Visibility = header.Visibility = banners.Visibility = chatLabel.Visibility =
                stageTop.Visibility = stageBottom.Visibility = manual ? Visibility.Collapsed : Visibility.Visible;
            if (_shell.StageInspector.StageInspectorBarBorder is { } inspector)
            {
                if (manual) previousInspector = inspector.Visibility;
                inspector.Visibility = manual ? Visibility.Collapsed : previousInspector;
            }
            manualHeader.Child = panel?.Header;
            navigation.Child = panel?.Navigation;
            editor.Child = panel?.Body;
            manualHeader.Visibility = navigation.Visibility = editor.Visibility = manual ? Visibility.Visible : Visibility.Collapsed;
            if (manual && hidden) { hidden = false; Layout(); }
            RefreshWorkspaceCommands();
        };
        RefreshWorkspaceCommands();
    }
}
