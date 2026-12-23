using DeskBox.Helpers;
using DeskBox.Services;
using Microsoft.UI;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;
using Windows.UI.Text;

namespace DeskBox.Views;

/// <summary>Renders the same safe Markdown subset in the history window and inline update details.</summary>
internal sealed class ReleaseNotesRenderer(Panel host, ThemeService themeService, bool compact = false)
{
    internal void Render(string markdown)
    {
        host.Children.Clear();
        IReadOnlyList<SimpleMarkdownBlock> blocks = SimpleMarkdownRenderer.Parse(markdown);
        foreach (SimpleMarkdownBlock block in blocks)
        {
            FrameworkElement element = block.Kind switch
            {
                SimpleMarkdownBlockKind.Heading => CreateHeading(block),
                SimpleMarkdownBlockKind.ListItem => CreateListItem(block),
                SimpleMarkdownBlockKind.Quote => CreateQuote(block),
                SimpleMarkdownBlockKind.CodeBlock => CreateCodeBlock(block),
                SimpleMarkdownBlockKind.Separator => CreateSeparator(),
                _ => CreateTextBlock(block.Inlines, 15, FontWeights.Normal)
            };
            host.Children.Add(element);
        }
    }

    private FrameworkElement CreateHeading(SimpleMarkdownBlock block)
    {
        double fontSize = block.Level switch
        {
            1 => 24,
            2 => 20,
            3 => 17,
            _ => 15
        };
        return CreateTextBlock(block.Inlines, fontSize, FontWeights.SemiBold, new Thickness(0, 10, 0, 0));
    }

    private FrameworkElement CreateListItem(SimpleMarkdownBlock block)
    {
        // The feed starts each change with a bold category. Place it above its
        // description on narrow surfaces, without adding a second list marker.
        if (compact && !block.IsOrdered && block.Inlines is [{ Kind: SimpleMarkdownInlineKind.Bold } title, ..] &&
            block.Inlines.Count > 1)
        {
            var detail = block.Inlines.Skip(1).ToArray();
            detail[0] = detail[0] with { Text = detail[0].Text.TrimStart(' ', '—', '–', ':', '：') };
            var group = new StackPanel { Spacing = 2 };
            group.Children.Add(CreateTextBlock([title], 15, FontWeights.SemiBold));
            group.Children.Add(CreateTextBlock(detail, 14, FontWeights.Normal));
            return group;
        }

        string prefix = block.IsOrdered
            ? $"{block.ListIndex}. "
            : "• ";
        var textBlock = CreateTextBlock(block.Inlines, 15, FontWeights.Normal);
        textBlock.Inlines.Insert(0, new Run { Text = prefix, FontWeight = FontWeights.SemiBold });
        textBlock.Margin = new Thickness(8, 0, 0, 0);
        return textBlock;
    }

    private FrameworkElement CreateQuote(SimpleMarkdownBlock block)
    {
        var container = new Grid { Margin = new Thickness(0, 4, 0, 4) };
        container.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(3) });
        container.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        container.Children.Add(new Border
        {
            Background = GetAccentBrush(),
            CornerRadius = new CornerRadius(2)
        });
        var textBlock = CreateTextBlock(block.Inlines, 15, FontWeights.Normal, new Thickness(14, 2, 0, 2));
        Grid.SetColumn(textBlock, 1);
        container.Children.Add(textBlock);
        return container;
    }

    private FrameworkElement CreateSeparator()
    {
        return new Border
        {
            Height = 1,
            Margin = new Thickness(0, 8, 0, 8),
            Background = GetThemeBrush("CardStrokeColorDefaultBrush")
        };
    }

    private FrameworkElement CreateCodeBlock(SimpleMarkdownBlock block)
    {
        string text = block.Inlines.FirstOrDefault()?.Text ?? string.Empty;
        return new Border
        {
            Background = GetThemeBrush("ControlFillColorSecondaryBrush"),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(12, 10, 12, 10),
            Margin = new Thickness(0, 4, 0, 4),
            Child = new TextBlock
            {
                Text = text,
                FontFamily = new FontFamily("Consolas"),
                FontSize = 13,
                TextWrapping = TextWrapping.Wrap
            }
        };
    }

    private TextBlock CreateTextBlock(
        IReadOnlyList<SimpleMarkdownInline> inlines,
        double fontSize,
        FontWeight fontWeight,
        Thickness? margin = null)
    {
        var textBlock = new TextBlock
        {
            FontSize = compact ? Math.Min(fontSize - 1, 16) : fontSize,
            FontWeight = fontWeight,
            TextWrapping = TextWrapping.Wrap,
            Margin = margin ?? new Thickness(0, 0, 0, 2)
        };

        foreach (SimpleMarkdownInline inline in inlines)
        {
            var run = new Run { Text = inline.Text };
            switch (inline.Kind)
            {
                case SimpleMarkdownInlineKind.Bold:
                    run.FontWeight = FontWeights.SemiBold;
                    break;
                case SimpleMarkdownInlineKind.Italic:
                    run.FontStyle = Windows.UI.Text.FontStyle.Italic;
                    break;
                case SimpleMarkdownInlineKind.Code:
                    run.FontFamily = new FontFamily("Consolas");
                    run.Foreground = GetAccentBrush();
                    break;
                case SimpleMarkdownInlineKind.Link:
                    run.FontWeight = FontWeights.SemiBold;
                    run.Foreground = GetAccentBrush();
                    run.TextDecorations = Windows.UI.Text.TextDecorations.Underline;
                    break;
            }

            textBlock.Inlines.Add(run);
        }

        return textBlock;
    }

    private Brush GetThemeBrush(string key)
    {
        return NeutralInteractionBrush.ResolveThemedResource(key, host) ??
               new SolidColorBrush(Colors.Transparent);
    }

    private Brush GetAccentBrush() =>
        new SolidColorBrush(themeService.GetEffectiveAccentColor());

}
