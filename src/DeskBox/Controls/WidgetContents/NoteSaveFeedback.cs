using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace DeskBox.Controls.WidgetContents;

/// <summary>A local error affordance, allocated only for a save failure or edit conflict.</summary>
internal sealed class NoteSaveFeedback
{
    private readonly Grid _host;
    private readonly TextBlock _message;
    private readonly Button _action;
    private Action? _execute;

    internal NoteSaveFeedback(Grid host, string close)
    {
        _host = host;
        host.ColumnSpacing = 4;
        host.ColumnDefinitions.Add(new ColumnDefinition());
        host.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        host.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _message = new TextBlock
        {
            FontSize = 12, VerticalAlignment = VerticalAlignment.Center,
            TextWrapping = TextWrapping.Wrap, MaxLines = 3, TextTrimming = TextTrimming.CharacterEllipsis
        };
        AutomationProperties.SetLiveSetting(_message, Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Polite);
        host.Children.Add(_message);
        _action = new Button { Padding = new Thickness(6, 3, 6, 3), MinWidth = 0, MaxWidth = 120, FontSize = 12 };
        _action.Click += (_, _) => { var run = _execute; Hide(); run?.Invoke(); };
        Grid.SetColumn(_action, 1);
        host.Children.Add(_action);
        var dismiss = new Button
        {
            Style = (Style)Application.Current.Resources["SubtleButtonStyle"],
            MinWidth = 28, MinHeight = 28, Padding = new Thickness(2),
            Content = new FontIcon { Glyph = "\uE711", FontSize = 11 }
        };
        AutomationProperties.SetName(dismiss, close);
        ToolTipService.SetToolTip(dismiss, close);
        dismiss.Click += (_, _) => Hide();
        Grid.SetColumn(dismiss, 2);
        host.Children.Add(dismiss);
    }

    internal void Show(string text, string? label = null, Action? run = null)
    {
        _execute = run;
        _message.Text = text;
        ToolTipService.SetToolTip(_message, text);
        _action.Content = label;
        _action.Visibility = run is null ? Visibility.Collapsed : Visibility.Visible;
        _host.Visibility = Visibility.Visible;
    }

    internal void Hide()
    {
        _execute = null;
        _host.Visibility = Visibility.Collapsed;
    }
}
