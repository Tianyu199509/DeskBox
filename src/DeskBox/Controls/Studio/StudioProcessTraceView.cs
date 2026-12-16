using DeskBox.Services;
using DeskBox.Views;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;

namespace DeskBox.Controls.Studio;

/// <summary>A stable status row for one generation. The full tool trace remains in
/// the session for diagnostics and retries, independent of the conversation UI.</summary>
internal sealed class StudioProcessTraceView
{
    private readonly ProgressRing _spinner = new() { Width=16, Height=16, IsActive=true };
    private readonly TextBlock _stage = new() { FontSize=14, VerticalAlignment=VerticalAlignment.Center,
        TextWrapping=TextWrapping.Wrap };
    private readonly TextBlock _elapsed = new() { FontSize=12, VerticalAlignment=VerticalAlignment.Center };
    internal Border Root { get; }

    internal StudioProcessTraceView(CustomWidgetStudioWindow shell,string title)
    {
        _stage.Text=title;
        _elapsed.Foreground=StudioUiPrimitives.ThemeBrush(shell,"TextFillColorSecondaryBrush");
        var row=new Grid { ColumnSpacing=10 };
        row.ColumnDefinitions.Add(new ColumnDefinition {Width=GridLength.Auto});
        row.ColumnDefinitions.Add(new ColumnDefinition());
        row.ColumnDefinitions.Add(new ColumnDefinition {Width=GridLength.Auto});
        row.Children.Add(_spinner);
        Grid.SetColumn(_stage,1);
        row.Children.Add(_stage);
        Grid.SetColumn(_elapsed,2);
        row.Children.Add(_elapsed);
        Root = new Border { Padding=new Thickness(6,8,8,8), Child=row };
    }

    internal void Stop() => _spinner.IsActive=false;
    internal void SetTitle(string title)
    {
        if (_stage.Text!=title) _stage.Text=title;
    }
    internal void SetElapsed(TimeSpan elapsed) =>
        _elapsed.Text = $"{(int)elapsed.TotalMinutes:D2}:{elapsed.Seconds:D2}";

    internal static ToggleButton? BuildDetails(CustomWidgetStudioWindow shell, StudioChatMessage message, StackPanel details)
    {
        string meta = CompactSummary(message.ExecutionSummary);
        if (meta.Length>0)
            details.Children.Insert(0, new TextBlock
            {
                Text=meta, TextWrapping=TextWrapping.Wrap, FontSize=12,
                Foreground=StudioUiPrimitives.ThemeBrush(shell,"TextFillColorSecondaryBrush")
            });
        if (details.Children.Count==0) return null;
        details.Visibility=Visibility.Collapsed;
        details.Margin=new Thickness(0,5,0,8);
        string label=shell.Localization.T("CustomWidget.Workshop.UX.Details");
        var button=new ToggleButton
        {
            Background=new SolidColorBrush(Microsoft.UI.Colors.Transparent), BorderThickness=new Thickness(0),
            Padding=new Thickness(6,2,6,2), Height=28, FontSize=12, Content=label,
            Foreground=StudioUiPrimitives.ThemeBrush(shell,"TextFillColorSecondaryBrush")
        };
        button.Click+=(_,_)=>details.Visibility=button.IsChecked==true?Visibility.Visible:Visibility.Collapsed;
        return button;
    }

    internal static string CompactSummary(string? summary)
    {
        if (string.IsNullOrWhiteSpace(summary) || summary.StartsWith('↑')) return "";
        int start=summary.IndexOf(" · ↑",StringComparison.Ordinal);
        return (start>=0 ? summary[..start] : summary).Trim();
    }
}
