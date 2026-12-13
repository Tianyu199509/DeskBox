using System.Text.Json.Nodes;
using DeskBox.Models;
using DeskBox.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using Windows.UI;

namespace DeskBox.Controls.Studio;

/// <summary>Measured properties only. No XAML references, screenshots or user text leave the preview.</summary>
internal sealed record WidgetVisualSample(string Id, string Type, string? Parent, Rect Bounds, string Style,
    double FontSize, int Weight, double? Contrast, string ContrastSource, bool Primary, bool Interactive, bool InScroll)
{
    internal JsonObject ToJson() => new()
    {
        ["id"] = Id, ["style"] = Style, ["fontSize"] = Math.Round(FontSize,1), ["fontWeight"] = Weight,
        ["contrast"] = Contrast.HasValue ? Math.Round(Contrast.Value,2) : null, ["contrastSource"] = ContrastSource
    };
}

internal sealed record WidgetVisualFinding(string Code, string Id, string Hint, string Evidence, bool Estimated = false)
{
    internal JsonObject ToJson() => new()
    {
        ["code"] = "visual." + Code, ["id"] = Id, ["hint"] = Hint, ["evidence"] = Evidence,
        ["confidence"] = Estimated ? "estimate" : "measured", ["blocking"] = false
    };
}

internal sealed class WidgetVisualReview
{
    internal List<WidgetVisualSample> Samples { get; } = [];
    internal List<WidgetVisualFinding> Findings { get; } = [];

    internal void Observe(PreviewNode node, CustomWidgetNodeSpec spec, TextBlock? label, FrameworkElement root)
    {
        if (!node.Visible || !node.Enabled || node.CoveredBy is not null || Samples.Count >= 128) return;
        bool interactive = spec.Type is "Button" or "IconButton" or "Toggle" or "CheckBox" or "Input" or "Select";
        if (spec.Type is not ("Text" or "RichText" or "StatCard" or "Badge") && !interactive) return;
        bool primary = (spec.Type is "Button" or "IconButton") && spec.Variant.Equals("accent",StringComparison.OrdinalIgnoreCase);
        var contrast = label is not null ? InspectContrast(label,root) : (null,"unavailable");
        Samples.Add(new(node.Id, spec.Type, node.ParentId, node.Bounds, spec.Style,
            label?.FontSize ?? 0, label?.FontWeight.Weight ?? 0, contrast.Item1, contrast.Item2, primary, interactive, node.InScroll));
    }

    private static (double? Ratio, string Source) InspectContrast(TextBlock label, FrameworkElement root)
    {
        if (label.Foreground is not SolidColorBrush ink || WindowsCompatibilityService.IsHighContrast)
            return (null,"unavailable");
        // Compose the foreground pixel and an adjacent empty pixel through identical ancestry.
        // Stop at the widget root. A translucent host cannot certify the user's actual wallpaper.
        var fg = Pixel.Of(ink);
        var bg = default(Pixel);
        for (DependencyObject? item = label; item is UIElement ui; item = VisualTreeHelper.GetParent(item))
        {
            Brush? brush = ui switch
            {
                Border b => b.Background,
                Panel p => p.Background,
                ContentPresenter c => c.Background,
                Control c => c.Background,
                _ => null
            };
            if (brush is SolidColorBrush solid)
            {
                var layer = Pixel.Of(solid);
                fg = fg.Over(layer);
                bg = bg.Over(layer);
            }
            else if (brush is not null && bg.A < 1) return (null,"unavailable");
            fg = fg with { A = fg.A * ui.Opacity };
            bg = bg with { A = bg.A * ui.Opacity };
            if (ui == root) break;
        }
        bool estimated = bg.A < 0.999;
        var surface = root.ActualTheme == ElementTheme.Dark ? new Pixel(32,32,32,1) : new Pixel(250,250,250,1);
        return (Ratio(fg.Over(surface).Luminance, bg.Over(surface).Luminance), estimated ? "theme-estimate" : "solid-brush");
    }

    internal readonly record struct Pixel(double R,double G,double B,double A)
    {
        internal static Pixel Of(SolidColorBrush brush)
        {
            Color color = brush.Color;
            return new(color.R,color.G,color.B,color.A / 255d * brush.Opacity);
        }

        internal Pixel Over(Pixel back)
        {
            double w = (1 - A) * back.A;
            double alpha = A + w;
            return alpha <= 0 ? default : new((R*A + back.R*w)/alpha, (G*A + back.G*w)/alpha,
                (B*A + back.B*w)/alpha, alpha);
        }

        internal double Luminance => CustomWidgetDesign.Luminance(R,G,B);
    }

    internal static double Ratio(double a,double b) => (Math.Max(a,b)+0.05)/(Math.Min(a,b)+0.05);

    internal void Evaluate(IReadOnlyDictionary<string,CustomWidgetNodeSpec> specs, double height)
    {
        void Flag(string code, WidgetVisualSample sample, string hint, string evidence, bool estimate = false)
        {
            if (Findings.Count < 32 && !Findings.Any(f => f.Code == code && f.Id == sample.Id))
                Findings.Add(new(code,sample.Id,hint,evidence,estimate));
        }
        foreach (var sample in Samples)
        {
            double target = sample.FontSize >= 24 || (sample.Weight >= 600 && sample.FontSize >= 18.5) ? 3 : 4.5;
            if (sample.Contrast is { } ratio && ratio < target)
                Flag("contrast",sample,"Use primary text or a more opaque surface.",
                    FormattableString.Invariant($"{ratio:0.00}:1 < {target:0.#}:1"),sample.ContrastSource != "solid-brush");
            if (sample.FontSize is > 0 and < 10.5 && sample.Type == "Text")
                Flag("small_text",sample,"Use caption or body and keep the host text scale.",
                    FormattableString.Invariant($"{sample.FontSize:0.#} DIP"));
            if (sample.Interactive && Math.Min(sample.Bounds.Width,sample.Bounds.Height) < 24)
                Flag("target",sample,"Make the interactive area at least 24 DIP on each axis.",
                    FormattableString.Invariant($"{sample.Bounds.Width:0.#}×{sample.Bounds.Height:0.#} DIP"));
        }
        foreach (var group in Samples.Where(s => s.Parent is not null).GroupBy(s => s.Parent!))
        {
            var accent = group.Where(x => x.Primary).ToArray();
            if (accent.Length > 1)
                Flag("primary_actions",accent[1],"Keep one primary button in this group. Use standard for peers.",
                    $"{accent.Length} × accent",true);
            if (!specs.TryGetValue(group.Key, out var parent) || parent.Type is not ("Stack" or "Card") ||
                parent.Orientation == "horizontal") continue;
            var text = group.Where(x => x.Type == "Text" && x.FontSize > 0).OrderBy(x => x.Bounds.Y).ToArray();
            if (text.Length >= 4 && text.All(x => x.FontSize == text[0].FontSize && x.Weight == text[0].Weight))
                Flag("hierarchy",text[0],"Consider a subtitle for the leading label or a metric for the key value.",
                    FormattableString.Invariant($"{text.Length} × {text[0].FontSize:0.#} DIP"),true);
            for (int i = 1; i < text.Length; i++)
            {
                var left = text[i-1]; var right = text[i];
                double delta = Math.Abs(right.Bounds.Left-left.Bounds.Left);
                if (delta is > 2 and < 10 && left.Style == right.Style)
                    Flag("alignment",right,"Check the leading edge against the previous label.",
                        FormattableString.Invariant($"Δ {delta:0.#} DIP"),true);
            }
            var controls = group.Where(x => x.Interactive).OrderBy(x=>x.Bounds.Y).ToArray();
            for (int i = 1; i < controls.Length; i++)
            {
                double gap = controls[i].Bounds.Top-controls[i-1].Bounds.Bottom;
                if (gap is >= 0 and < 3)
                    Flag("spacing",controls[i],"Separate adjacent actions with at least xs spacing.",
                        FormattableString.Invariant($"Δ {gap:0.#} DIP"),true);
            }
        }
        if (height >= 220 && Samples.Count >= 3 && Samples.All(x => !x.InScroll) &&
            specs.Values.All(n => n.Type is "Text" or "Button" or "IconButton" or "Stack" or "Input" or "Card" or "Grid" or "Badge" or "Toggle"))
        {
            double used = Samples.Max(x=>x.Bounds.Bottom);
            // A short group entirely in the upper half can leave more empty space than content.
            // Exclude short cards and keep this a suggestion, never an automatic resize.
            if (used > 0 && height - used >= 120 && used < height / 2)
                Flag("unused_space",Samples[^1],"Check the empty area below the last control. Respect any locked size.",
                    FormattableString.Invariant($"{height-used:0} DIP"),true);
        }
    }

    internal IReadOnlyList<CustomWidgetHealthIssue> ForStudio(string? culture)
    {
        return Findings.Take(6).Select(f =>
        {
            string message = LocalizationService.TranslateForCulture(culture ?? "en-US","CustomWidget.Visual." + f.Code);
            string evidence = f.Estimated ? "≈ " + f.Evidence : f.Evidence;
            return new CustomWidgetHealthIssue("visual." + f.Code,
                $"#{f.Id} · {message} ({evidence})", f.Hint, true, "$.elements." + f.Id);
        }).ToArray();
    }

    internal JsonObject Json(bool samples, string? focus = null)
    {
        var issues = new JsonArray();
        foreach (var f in Findings.Take(16)) issues.Add((JsonNode)f.ToJson());
        var result = new JsonObject
        {
            ["status"] = Samples.Count == 0 ? "unmeasured" : Findings.Count > 0 ? "review" : "checked",
            ["sampleCount"] = Samples.Count, ["issueCount"] = Findings.Count, ["issues"] = issues,
            ["solidContrastCount"] = Samples.Count(s=>s.ContrastSource == "solid-brush"),
            ["estimatedContrastCount"] = Samples.Count(s=>s.ContrastSource == "theme-estimate")
        };
        if (samples)
        {
            var list = new JsonArray();
            foreach (var sample in Samples.Where(s => focus is null || s.Id == focus).Take(48))
                list.Add((JsonNode)sample.ToJson());
            result["samples"] = list;
        }
        return result;
    }
}
