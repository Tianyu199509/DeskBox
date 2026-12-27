using DeskBox.Helpers;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.System;

namespace DeskBox.Controls.WidgetContents;

/// <summary>
/// A widget may be barely taller than a calendar. Attaching a flyout to its
/// entire ListView can leave the flyout with only the header's height. Reserve
/// the command row first, then allocate the remaining space to scrollable choices.
/// </summary>
internal sealed class ContentChoicePanel
{
    private readonly Grid _host;
    private readonly Grid _surface;
    private readonly Button _cancel;
    private readonly FrameworkElement _content;
    private readonly string _title;
    private bool _busy;

    internal ContentChoicePanel(Grid host, FrameworkElement content, string title, string cancelText)
    {
        _title = title;
        _host = host;
        _content = content;
        _surface = new Grid
        {
            Background = NeutralInteractionBrush.ResolveThemedResource("WidgetOverlaySurfaceBrush", host),
            CornerRadius = new CornerRadius(8),
            BorderBrush = NeutralInteractionBrush.ResolveThemedResource("WidgetOverlayStrokeBrush", host),
            BorderThickness = new Thickness(1), Padding = new Thickness(10,6,10,8), RowSpacing = 5,
            TabFocusNavigation = KeyboardNavigationMode.Cycle,
            Tag = this
        };
        Grid.SetColumnSpan(_surface, Math.Max(1,host.ColumnDefinitions.Count));
        Grid.SetRowSpan(_surface, Math.Max(1,host.RowDefinitions.Count));
        Canvas.SetZIndex(_surface,30);
        _cancel = new Button
        {
            Content = cancelText, Style = (Style)Application.Current.Resources["SubtleButtonStyle"],
            Padding = new Thickness(7,2,7,2), MinHeight = 28, MinWidth = 0
        };
        _cancel.Click += (_,_) => Hide();
        _surface.PreviewKeyDown += (_,e) =>
        {
            if (!_busy && e.Key == VirtualKey.Escape && !ImeCompositionGuard.IsImeCompositionKeyEvent(e))
            {
                e.Handled = true;
                Hide();
            }
        };
    }

    public void Present(Button? commit = null)
    {
        if (!_host.IsLoaded) return;
        foreach (var child in _host.Children)
            if (child is Grid { Tag: ContentChoicePanel }) return;
        _surface.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _surface.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        _surface.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var header = new Grid { ColumnSpacing = 6 };
        header.ColumnDefinitions.Add(new ColumnDefinition());
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.Children.Add(new TextBlock
        {
            Text = _title, TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center, FontSize = 14,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold
        });
        Grid.SetColumn(_cancel,1);
        header.Children.Add(_cancel);
        _surface.Children.Add(header);
        _content.Width = double.NaN;
        var scroller = new ScrollViewer
        {
            HorizontalScrollMode = ScrollMode.Disabled, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Content = _content
        };
        Grid.SetRow(scroller,1);
        _surface.Children.Add(scroller);
        if (commit is not null)
        {
            Grid.SetRow(commit,2);
            commit.HorizontalAlignment = HorizontalAlignment.Stretch;
            commit.Style = (Style)Application.Current.Resources["AccentButtonStyle"];
            _surface.Children.Add(commit);
        }
        _host.Children.Add(_surface);
        _cancel.Focus(FocusState.Programmatic);
    }

    internal bool Busy
    {
        get => _busy;
        set
        {
            _busy = value;
            _cancel.IsEnabled = !value;
            if (_content is Control control) control.IsEnabled = !value;
            else _content.IsHitTestVisible = !value;
        }
    }

    internal void Hide() => _host.Children.Remove(_surface);
}
