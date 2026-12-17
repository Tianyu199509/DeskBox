using DeskBox.Controls.WidgetContents;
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
    private bool _previewHidden;

    internal StudioWorkspaceStage WorkspaceStage => StudioWorkspaceLayout.ResolveStage(
        !string.IsNullOrWhiteSpace(_session.CurrentManifestJson), _session.IsGenerationRunning,
        _session.WaitingKind, _shell.ChatPanel.DirectTurnIntent);

    private Border? _guidance;
    private TextBlock? _guidanceTitle;
    private TextBlock? _guidanceHint;

    // Change only the contents of the preview. Routing, cancellation and follow-up
    // questions never move the divider or override an explicit hide by the user.
    internal void RefreshWorkspaceStage()
    {
        if (_stageViewbox is not { } view || _widgetFrame is not null) return;
        var mode = WorkspaceStage;
        if (mode == StudioWorkspaceStage.Preview) return;
        if (mode == StudioWorkspaceStage.Preparing)
        {
            if (view.Child is null || ReferenceEquals(view.Child,_guidance))
            {
                view.Child = _shell.PreviewTheme.BuildBlueprintStagePlaceholder();
                if (_nameText is not null) _nameText.Text = _loc.T("CustomWidget.Workshop.Stage.BlueprintPreparing");
            }
            return;
        }
        if (_guidance is null)
        {
            var content = new StackPanel { Spacing=10 };
            content.Children.Add(new FontIcon { Glyph="\uE8BD",FontSize=24, HorizontalAlignment=HorizontalAlignment.Center });
            _guidanceTitle = new TextBlock { FontSize=16, FontWeight=Microsoft.UI.Text.FontWeights.SemiBold,
                TextWrapping=TextWrapping.Wrap, TextAlignment=TextAlignment.Center };
            _guidanceHint = new TextBlock { FontSize=13, TextWrapping=TextWrapping.Wrap,
                TextAlignment=TextAlignment.Center, Foreground=StudioUiPrimitives.ThemeBrush(_shell,"TextFillColorSecondaryBrush") };
            content.Children.Add(_guidanceTitle);
            content.Children.Add(_guidanceHint);
            _guidance = new Border { Width=302, Padding=new Thickness(22,24,22,24), CornerRadius=new CornerRadius(8),
                Background=StudioUiPrimitives.ThemeBrush(_shell,"SolidBackgroundFillColorBaseBrush"),
                BorderBrush=StudioUiPrimitives.ThemeBrush(_shell,"CardStrokeColorDefaultBrush"), BorderThickness=new Thickness(1),
                Child=content };
        }
        if (!ReferenceEquals(view.Child,_guidance))
        {
            _shell.PreviewTheme.ResetPreviewFrameElements();
            view.Child=_guidance;
        }
        var last=_session.ChatMessages.LastOrDefault(m=>m.Role=="assistant" && !m.IsSuperseded);
        bool options=StudioDiscussionTurn.HasOptions(last);
        string title=_session.IsInPlaceGenerating
            ? _loc.T(_shell.ChatPanel.DirectTurnIntent==StudioTurnIntent.Propose
                ? "CustomWidget.Workshop.Stream.PreparingOptions" : "CustomWidget.Workshop.Stream.Answering")
            : _loc.T(options ? "CustomWidget.Workshop.CoCreate.KindProposal" : "CustomWidget.Workshop.Stage.IdleConsultTitle");
        _guidanceTitle!.Text=title;
        _guidanceHint!.Text=_loc.T(options ? "CustomWidget.Workshop.Stage.ChooseHint" : "CustomWidget.Workshop.Stage.IdleConsultHint");
        if (_nameText is not null) _nameText.Text = _loc.T("CustomWidget.Workshop.Stage.IdleConsultTitle");
    }

    private void EnsureStageVisible()
    {
        if (!_previewHidden) return;
        _previewHidden=false;
        _layoutWorkspace?.Invoke();
    }

    private void AttachZoomControls(CustomWidgetWrapPanel bottom, ScrollViewer scroll, Viewbox view)
    {
        var button = new DropDownButton { Height=32, Padding=new Thickness(9,0,9,0), FontSize=12 };
        var menu = new MenuFlyout { Placement=FlyoutPlacementMode.Top };
        button.Flyout = menu;
        ToolTipService.SetToolTip(button,UX("Actual"));
        AutomationProperties.SetName(button,UX("Actual"));
        int? requested=null;
        void Refresh()
        {
            button.IsEnabled = _widgetFrame is not null;
            var frame = _session.IsCapsulePreviewMode ? _shell.PreviewTheme.CapsulePreviewFrame : _widgetFrame;
            if (requested is int pct && frame is {ActualWidth:>0, ActualHeight:>0})
            {
                view.Width=frame.ActualWidth*pct/100;
                view.Height=frame.ActualHeight*pct/100;
            }
            var scale = frame is {ActualWidth:>0, ActualHeight:>0} && view.ActualWidth>0 && view.ActualHeight>0
                ? Math.Min(1, Math.Min(view.ActualWidth/frame.ActualWidth,view.ActualHeight/frame.ActualHeight)) : 1;
            int actual=requested ?? Math.Clamp((int)Math.Round(scale*100),1,100);
            _currentStageZoomPercent=actual==100?null:actual;
            button.Content=$"{actual}%";
        }
        void Zoom(int? percent)
        {
            requested=percent;
            view.Width=view.Height=double.NaN;
            view.StretchDirection=percent is null ? StretchDirection.DownOnly : StretchDirection.Both;
            scroll.HorizontalScrollMode=scroll.VerticalScrollMode=percent is null ? ScrollMode.Disabled : ScrollMode.Enabled;
            scroll.HorizontalScrollBarVisibility=scroll.VerticalScrollBarVisibility=
                percent is null ? ScrollBarVisibility.Disabled : ScrollBarVisibility.Auto;
            Refresh();
        }
        foreach (int? percent in new int?[] {null,50,75,100,125,150,200})
        {
            var item=new ToggleMenuFlyoutItem
            {
                Text=percent is null ? UX("Fit") : percent==100 ? "100%   (1:1)" : $"{percent}%"
            };
            menu.Opening+=(_,_)=>item.IsChecked=requested==percent;
            item.Click+=(_,_)=>Zoom(percent);
            menu.Items.Add(item);
        }
        bottom.Children.Add(button);
        bottom.Children.Add(_resetPreviewStateButton!);
        bottom.Children.Add(_stageAppearanceButton!);
        _refreshStageZoomBadgeAction=Refresh;
        view.SizeChanged+=(_,_)=>Refresh();
        if (_widgetFrame is not null) _widgetFrame.SizeChanged+=(_,_)=>Refresh();
        if (_shell.PreviewTheme.CapsulePreviewFrame is { } cap) cap.SizeChanged+=(_,_)=>Refresh();
        Refresh();
    }
    private string UX(string key) => _loc.T("CustomWidget.Workshop.UX." + key);

    private void MountWorkspace(Grid body, ToolkitControls.GridSplitter splitter, ScrollViewer scroll)
    {
        var column = _stageColumn!;
        var stage = _stageBorder!;
        var view = _stageViewbox!;
        Grid.SetColumn(splitter, 1);
        body.Children.Add(splitter);

        var side = new Grid { RowSpacing = 10, Padding = new Thickness(10,0,0,0) };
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
        var tools = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Spacing = 4 };
        var toggle = StudioUiPrimitives.CreateIconButton("\uE7F4", UX("Preview"));
        toggle.Width = toggle.Height = 32;
        tools.Children.Add(_shell.ChatPanel.CreateMemoryButton());
        tools.Children.Add(toggle);
        Grid.SetColumn(tools, 1);
        bar.Children.Add(tools);

        FrameworkElement refine = _shell.ChatPanel.BuildRefinePanel();
        Grid.SetRow(refine, 1);
        side.Children.Add(refine);
        _previewHidden = false;
        _guidance = null;
        _guidanceTitle = _guidanceHint = null;
        void Layout()
        {
            if (!ReferenceEquals(column, _stageColumn)) return;
            bool hidden = _previewHidden;
            stage.Visibility = splitter.Visibility = hidden ? Visibility.Collapsed : Visibility.Visible;
            toggle.Content = new FontIcon { Glyph = hidden ? "\uE7F3" : "\uE7F4", FontSize = 14 };
            double w = body.ActualWidth;
            if (w <= 0) return;
            column.MinWidth = hidden ? 0 : StudioWorkspaceLayout.MinStage;
            column.MaxWidth = hidden ? 0 : StudioWorkspaceLayout.Maximum(w);
            column.Width = new GridLength(hidden ? 0 : StudioWorkspaceLayout.StageWidth(w, _currentPreviewWidgetWidth, _prefs.StageRatio));
            // GridSplitter can convert a star column to a fixed width during a drag.
            body.ColumnDefinitions[2].Width = new GridLength(1, GridUnitType.Star);
        }
        _layoutWorkspace = Layout;
        RefreshWorkspaceStage();
        Layout();
        body.SizeChanged += (_, _) => Layout();
        toggle.Click += (_, _) => { _previewHidden = !_previewHidden; Layout(); };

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
                if (!_previewHidden && ReferenceEquals(column, _stageColumn) && body.ActualWidth > 0 && Math.Abs(column.ActualWidth - original) > 1)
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
    }
}
