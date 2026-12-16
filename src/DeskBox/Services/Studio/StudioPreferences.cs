namespace DeskBox.Services;

/// <summary>Present user-facing decisions only. Internal progress and questions stay in the session.</summary>
internal static class StudioPreferences
{
    internal readonly record struct Entry(string Value, bool Rejected = false)
    {
        internal string Label(Func<string,string> t)
        {
            if (Value.StartsWith("@lock ",StringComparison.Ordinal))
            {
                var scope=Value[6..].Trim();
                return scope switch
                {
                    "layout" => t("CustomWidget.Workshop.Lock.Layout"),
                    "style" => t("CustomWidget.Workshop.Lock.Style"),
                    "behavior" => t("CustomWidget.Workshop.Lock.Behavior"),
                    _ => t("CustomWidget.Workshop.Lock.Selection") + " " + scope
                };
            }
            return Rejected ? t("CustomWidget.Workshop.UX.Avoid")+" "+Value : Value;
        }
    }

    internal static IEnumerable<Entry> Visible(CustomWidgetDesignBrief brief) =>
        brief.PinnedConstraints.Concat(brief.ConfirmedRequirements).Concat(brief.StylePreferences)
            .Select(value=>new Entry(value))
            .Concat(brief.RejectedIdeas.Select(value=>new Entry(value,true)))
            .Where(e=>!string.IsNullOrWhiteSpace(e.Value)).Distinct();
}
