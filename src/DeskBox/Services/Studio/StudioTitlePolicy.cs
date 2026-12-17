using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using DeskBox.Models;

namespace DeskBox.Services;

internal enum InnerTitlePreference { Default, Allow, Remove }

/// <summary>Authoring only. Loading or rendering an existing widget never rewrites it.</summary>
internal static class StudioTitlePolicy
{
    internal const string Repair = "Use only the host title. Remove the decorative heading, keeping functional data, buttons, bindings and dimensions. Do not relocate it.";
    private static bool Match(string value, string pattern) => Regex.IsMatch(value, pattern,
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(100));

    internal static InnerTitlePreference Preference(string? request)
    {
        if (string.IsNullOrWhiteSpace(request)) return InnerTitlePreference.Default;
        if (StudioContextCompactor.IsSyntheticRepairOrSystemPrompt(request))
            return request.Contains("[layout.duplicate_header]", StringComparison.Ordinal)
                ? InnerTitlePreference.Remove : InnerTitlePreference.Default;
        foreach (string clause in request.Split(['。','\n','!','！',';','；'], StringSplitOptions.RemoveEmptyEntries).Reverse())
        {
            if (!Match(clause, @"标题|標題|题头|\b(?:title|heading|headline)\b|見出し|タイトル|제목|t[ií]tulo|titre|Überschrift|Titel|заголов|عنوان")) continue;
            if (Match(clause, @"不要|不加|禁止|去掉|移除|删掉|別加|别加|不显示|取消|隱藏|隐藏|remove|without|hide|no (?:inner )?title|don.t|do not"))
                return InnerTitlePreference.Remove;
            if (!Match(clause, @"内容区|內容區|正文|内部|內部|里面|裡面|顶部|頂部|第一行|页首|内嵌|inside|inline|inner|within|in the (?:content|body)|at the top|本文|上部|내부|interior|intern[oa]|intérieur|innen|внутри|داخل")) continue;
            if (Match(clause, @"显示|展示|加|添加|写|放|保留|留着|要有|需要|顯示|寫|keep|add|include|show|put|display|want|表示|追加|표시|추가|añad|agrega|mostr|ajout|affich|einfügen|anzeigen|добав|покаж|أضف"))
                return InnerTitlePreference.Allow;
        }
        return InnerTitlePreference.Default;
    }

    internal static bool ApprovedInConversation(IReadOnlyList<StudioChatMessage> messages)
    {
        for (int i=messages.Count-2; i>=0; i--)
        {
            if (messages[i] is not { Role:"user", Kind:"prompt", IsSuperseded:false } user ||
                messages[i+1] is not { Role:"assistant", Kind:"edit", IsSuperseded:false }) continue;
            var choice = Preference(user.Text);
            if (choice != InnerTitlePreference.Default) return choice == InnerTitlePreference.Allow;
        }
        return false;
    }

    internal static InnerTitlePreference ForTurn(string message, IReadOnlyList<StudioChatMessage>? history,
        string? original)
    {
        var preference = Preference(message);
        if (preference != InnerTitlePreference.Default || string.IsNullOrEmpty(original) || history is null)
            return preference;
        if (!ApprovedInConversation(history)) return InnerTitlePreference.Default;
        // Do not revive an old exception when a new draft replaced the approved one.
        var without = Normalize(original, null, null, InnerTitlePreference.Remove, out var blocked);
        return blocked || without != original ? InnerTitlePreference.Allow : InnerTitlePreference.Default;
    }

    internal static string Guidance(InnerTitlePreference preference) => preference == InnerTitlePreference.Allow
        ? "The user specifically requested a title in the body. Keep only the requested heading."
        : "Put the widget name in manifest.name only. No body title, renamed or translated headline, decorative subtitle, introductory banner or simulated title bar. Start with actual content, data or actions. Keep functional labels and user content.";

    private static string Text(JsonNode? value) =>
        value is JsonValue v && v.TryGetValue<string>(out var text) ? text : "";
    private static string Comparable(string text) =>
        string.Concat(text.EnumerateRunes().Where(Rune.IsLetterOrDigit)).ToUpperInvariant();
    private static string Resolve(string value, IReadOnlyDictionary<string,string>? locale)
    {
        const string token = "${$i18n.";
        if (value.StartsWith(token, StringComparison.Ordinal) && value.EndsWith('}') &&
            locale?.TryGetValue(value[token.Length..^1], out var translated) == true) return translated;
        return value;
    }

    internal static string Normalize(string json, string? previous, CustomWidgetLocaleCatalog? locales,
        InnerTitlePreference preference, out bool blocked)
    {
        blocked = false;
        if (preference == InnerTitlePreference.Allow || string.IsNullOrWhiteSpace(json)) return json;
        JsonObject? doc, old;
        try
        {
            doc = JsonNode.Parse(json) as JsonObject;
            old = string.IsNullOrWhiteSpace(previous) ? null : JsonNode.Parse(previous) as JsonObject;
        }
        catch (JsonException) { return json; } // The regular compiler owns structural errors.
        if (doc?["elements"] is not JsonObject nodes || nodes.Count < 2 ||
            nodes[Text(doc["root"])] is not JsonObject root) return json;
        string name = Text(doc["name"]);
        var oldNodes = old?["elements"] as JsonObject;
        var parents = new Dictionary<string,int>(StringComparer.Ordinal);
        foreach (var pair in nodes)
            if (pair.Value is JsonObject owner && owner["children"] is JsonArray refs)
                foreach (var id in refs.Select(Text)) parents[id] = parents.GetValueOrDefault(id) + 1;
        bool Duplicate(string value, IReadOnlyDictionary<string,string>? locale)
        {
            string a = Resolve(name,locale), b = Resolve(value,locale);
            string label = Comparable(b);
            if (label.Length == 0) return false;
            string first = Comparable(a.Split(['|','·','—','｜','–'],2)[0]);
            return label == Comparable(a) || first.Length >= 3 && first == label;
        }
        bool Unsafe(JsonObject node, string id) =>
            parents.GetValueOrDefault(id) != 1 || node.Any(p => p.Key.StartsWith("on",StringComparison.OrdinalIgnoreCase) ||
                p.Key is "bind" or "visibleWhen" or "items" or "action") ||
            doc["popovers"] is JsonObject panels && panels.Any(p => p.Value is JsonObject panel && Text(panel["root"]) == id);

        void RemoveSlot(JsonObject owner, JsonArray children, int i)
        {
            if (Text(owner["type"]) == "Grid")
            {
                foreach (var key in new[] { "columns", "rows" })
                {
                    string[] tracks = Text(owner[key]).Split(',');
                    if (tracks.Length == children.Count && tracks.Length > 1)
                    {
                        string axis = key == "columns" ? "column" : "row";
                        if (children.Any(child => nodes[Text(child)] is JsonObject spec &&
                            (spec.ContainsKey(axis) || spec.ContainsKey(axis+"Span")))) break;
                        owner[key] = string.Join(",", tracks.Where((_,pos)=>pos!=i));
                        break;
                    }
                }
            }
            children.RemoveAt(i);
        }

        // Inspect the leading visual region, never arbitrary list items or popovers.
        var seen = new HashSet<string>(StringComparer.Ordinal);
        bool unsafeTitle = false;
        bool Visit(JsonObject owner, int depth)
        {
            if (depth > 20 || owner["children"] is not JsonArray children ||
                Text(owner["type"]) is not ("Grid" or "Stack" or "Card" or "Scroll" or "Wrap" or "ScrollViewer")) return false;
            bool changed = false;
            for (int i = 0; i < children.Count && i < 12; i++)
            {
                string id = Text(children[i]);
                if (!seen.Add(id) || nodes[id] is not JsonObject node) continue;
                string type = Text(node["type"]);
                if (type is "Icon" or "Spacer" or "IconButton" or "Button" or "Badge" or "Divider" or "Image") continue;
                if (type is "Text" or "RichText")
                {
                    string value = Text(node["text"]);
                    if (type == "RichText" && node["spans"] is JsonArray spans)
                        value = string.Concat(spans.OfType<JsonObject>().Select(span=>Text(span["text"])));
                    if (value.Length == 0) value = Text(node["title"]);
                    if (value.Length > 512) break;
                    bool dynamic = value.Replace("${$i18n.", "", StringComparison.Ordinal).Contains("${", StringComparison.Ordinal);
                    bool same = Duplicate(value,null) || locales?.Locales.Values.Any(l => Duplicate(value,l)) == true;
                    // A title may be a binding to a static name. Do not drop general data readouts.
                    if (dynamic && value.StartsWith("${state.",StringComparison.Ordinal) && value.EndsWith('}') &&
                        doc["state"] is JsonObject initial && Match(id,@"title|header|caption") &&
                        Duplicate(Text(initial[value[8..^1]]),null))
                    {
                        dynamic=false;
                        same=true;
                    }
                    bool decorative = Text(node["style"]) is "title" or "subtitle" or "display" &&
                        (Match(id, @"(?:^|[._-])(?:title|subtitle|headline|heading|header|caption|tagline|hero)(?:$|[._-])") ||
                         changed || depth == 0) && value.Length <= 100 && value.Any(char.IsLetter) && !value.Any(char.IsDigit);
                    if (dynamic || !(same || decorative)) break;
                    if (preference == InnerTitlePreference.Default && oldNodes?[id] is JsonObject prior &&
                        (Text(prior["text"]) == value || JsonNode.DeepEquals(prior,node))) break;
                    if (owner == root && children.Count == 1 && !same) break;
                    if (Unsafe(node,id)) { unsafeTitle = true; break; }
                    RemoveSlot(owner,children,i--);
                    nodes.Remove(id);
                    changed = true;
                    continue;
                }
                if (!Visit(node,depth+1))
                {
                    // An actions-only toolbar can precede the heading.
                    if (node["children"] is JsonArray buttons && buttons.Count>0 &&
                        buttons.All(child => nodes[Text(child)] is JsonObject target &&
                            Text(target["type"]) is "Button" or "Icon" or "IconButton" or "Spacer" or "Badge")) continue;
                    break;
                }
                changed = true;
                if (node["children"] is JsonArray remaining && remaining.Count == 0)
                {
                    if (Unsafe(node,id)) { unsafeTitle = true; break; }
                    RemoveSlot(owner, children,i--);
                    nodes.Remove(id);
                    continue;
                }
                break;
            }
            return changed;
        }
        bool removed = Visit(root,0);
        blocked = unsafeTitle || removed && root["children"] is JsonArray { Count: 0 };
        return !removed || blocked ? json : doc.ToJsonString();
    }
}
