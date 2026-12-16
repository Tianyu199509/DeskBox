namespace DeskBox.Services;

/// <summary>Only the host can attest to a check. Technical details remain available on demand.</summary>
internal static class StudioReplyPresentation
{
    internal static string RevisionTitle(string? change, string fallback)
    {
        if (string.IsNullOrWhiteSpace(change)) return fallback;
        int marker = change.IndexOf(" · #", StringComparison.Ordinal);
        string title = marker > 0 ? change[..marker] : change;
        return string.Join(" ", title.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
    }

    internal static bool HasInternalNames(string? value) => value is not null &&
        new[] { "state key", "setting key", "collection key", "script export", "logic.js", "manifest.json",
            "$.elements", "${", "script.run", "ctx.", "onInit(" }.Any(term=>value.Contains(term,StringComparison.OrdinalIgnoreCase));

    internal static string? Summary(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || HasInternalNames(value)) return null;
        var lines = value.Split(['\n','\r','。','！'],StringSplitOptions.TrimEntries|StringSplitOptions.RemoveEmptyEntries);
        var factual = lines.Where(line=>!new[]{"验证","测试","检查通过","验收","已通过","已确认","已測試","驗證",
            "verified","tested","checks passed","validated","preview passed"}.Any(t=>line.Contains(t,StringComparison.OrdinalIgnoreCase)));
        var summary = string.Join("。",factual.Take(2));
        return summary.Length is >0 and <=180 ? summary : null;
    }

    internal static string? Receipt(string? detail, Func<string,string> translate)
    {
        foreach (string label in new[]{"ActionChecked","LayoutChecked"})
        {
            string text=translate("CustomWidget.Workshop.UX."+label);
            if (detail==text || detail?.StartsWith(text+"\n",StringComparison.Ordinal)==true) return text;
        }
        return null;
    }
}
