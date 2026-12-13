using System.Globalization;
using System.Text.Json;

namespace DeskBox.Models;

/// <summary>Per-manifest semantic choices. The host remains responsible for the window material, text scale and accessibility.</summary>
public sealed record CustomWidgetDesign(
    string Density = "standard",
    string Accent = "system",
    string Surface = "default",
    string Corners = "system",
    string Motion = "system",
    string Typography = "system",
    string Icons = "system",
    string Material = "system")
{
    public static CustomWidgetDesign Default { get; } = new();
    public double SpaceScale => Density switch { "compact" => 0.8, "comfortable" => 1.25, _ => 1 };
    internal double IconSize(double normal) => Icons switch
    {
        "prominent" => Math.Min(32,normal * 1.2), "compact" => Math.Max(10,normal * 0.9), _ => normal
    };
    internal int ChangeMilliseconds => Motion == "expressive" ? 220 : 150;
    internal double TextScale(string role) => (Typography,role.ToLowerInvariant()) switch
    {
        ("display","hero") => 1.38, ("display","title" or "subtitle") => 1.15,
        ("numeric","hero" or "metric") => 1.20,
        ("reading","body" or "bodystrong" or "default" or "") => 1.12,
        ("reading","caption") => 1.08, _ => 1
    };
    internal static readonly IReadOnlyDictionary<string,string[]> Choices = new Dictionary<string,string[]>(StringComparer.Ordinal)
    {
        ["density"]=["standard","compact","comfortable"],
        ["accent"]=["system","violet","emerald","cyan","coral","amber","indigo","rose","teal"],
        ["surface"]=["default","subtle","clear"],
        ["corners"]=["system","square","soft"],
        ["motion"]=["system","reduced","expressive"],
        ["typography"]=["system","display","numeric","reading"],
        ["icons"]=["system","compact","prominent"],
        ["material"]=["system","outline","tinted","solid"]
    };
    public bool ReducedMotion => Motion == "reduced";
    internal string ResolveAccent(string token) => Accent != "system" && token.Trim().Equals("accent", StringComparison.OrdinalIgnoreCase)
        ? Accent : token;
    internal double ScaleSpacing(double value) => Math.Round(value * SpaceScale * 2) / 2;
    internal (double Small, double Medium, double Large) Radius((double Small, double Medium, double Large) host)
    {
        if (host.Large == 0 || Corners == "square") return (0, 0, 0);
        return Corners == "soft" ? (host.Small + 1, host.Medium + 2, host.Large + 3) : host;
    }

    // Decode sRGB before comparing contrast. Do not use the renderer's legacy gamma-space brightness heuristic here.
    internal static double Luminance(double red, double green, double blue)
    {
        static double Linear(double channel)
        {
            double x = Math.Clamp(channel/255d, 0, 1);
            return x <= 0.04045 ? x / 12.92 : Math.Pow((x + 0.055) / 1.055, 2.4);
        }
        return 0.2126 * Linear(red) + 0.7152 * Linear(green) + 0.0722 * Linear(blue);
    }

    internal static bool UseDarkInk(double red, double green, double blue)
    {
        double light = Luminance(red, green, blue) + 0.05;
        return light / 0.05 >= 1.05 / light;
    }

    internal static bool IsDesignRequest(string? message) => !string.IsNullOrWhiteSpace(message) &&
        new[] { "美化", "设计风格", "视觉", "配色", "间距", "排版", "紧凑", "圆角", "动效", "主题色", "强调色", "直角", "宽松", "设计系统","材质","图标大小","字号层级","design system",
            "restyle", "palette", "typography", "visual style", "compact layout", "accent color", "density", "corners", "emerald", "violet", "design tokens" }
            .Any(word => message.Contains(word,StringComparison.OrdinalIgnoreCase));

    internal static bool IsDesignQuery(string? query) => IsDesignRequest(query) || query?.Trim().ToLowerInvariant() is
        "design" or "design-system" or "design system" or "theme" or "typography" or "设计" or "设计系统" or "排版" or "配色";

    internal const string Core =
        """Root MUST be a string ID: "root":"body","elements":{"body":{"type":"Stack","children":["value"]},"value":{"type":"Text","style":"hero","text":"${state.n}"}}. Keep requested IDs exact. One focal value, one primary Button variant accent. Query design for tokens.""";
    internal const string ShortGuide =
        """Use top-level design {density:"compact|standard|comfortable",accent:"system|violet|emerald|cyan|coral|amber|indigo|rose|teal",surface:"default|subtle|clear",corners:"system|soft|square",motion:"system|reduced|expressive",typography:"system|display|reading|numeric",icons:"system|compact|prominent",material:"system|outline|tinted|solid"}. spacing/padding/margin: none/xs/sm/md/lg/xl or DIP. One hero or title, body and caption, one main Button variant accent. Align related edges.""";
    internal const string Guide = ShortGuide + "\n" + """
        Build and test a copy using test_widget editor.operations (up to 24). add(type,id,parent,index,text), move(id,parent,index),
        copy(id,newId), remove(id), state(key,value), collection(key), formula(key,expression), bind(id,kind,key,prefix,suffix,field),
        action(id,kind,key,value or from,field). Each entry includes op. Parent is an existing Stack/Card/Grid/Wrap ID. Index is zero-based.
        Bind state, computed, collections, clock, calendar or deviceState. Local actions: state.set/increment/toggle, collection.append, event.emit.
        Example: [{"op":"state","key":"n","value":0},{"op":"action","id":"add","kind":"state.increment","key":"n","value":1}].
        WinUI 3. Keep the host's material, system font settings, high contrast and reduced motion.
        For dashboards choose numeric typography, compact icons and outline cards. Use display and tinted cards for a focal metric.
        For long text use reading typography, comfortable density and solid cards. Material affects default Card surfaces only.
        Use prominent icons on primary tools. Expressive motion applies to changing values only when system animations are allowed.
        Text.style: hero for a primary number, metric for secondary values, title for a headline, subtitle for sections,
        bodyStrong for labels, body for content, caption for help, mono for code. Use Text.color default/secondary/muted/accent;
        distinguish success, warning and danger by words as well as color. Prefer Card.tone subtle for groups.
        A named space equals none=0, xs=4, sm=8, md=12, lg=16, xl=24 DIP. Density adjusts default spacing and padding,
        not explicit lengths. Keep one clear primary action, avoid nested cards and do not shrink critical text.
        Grid: use columns="*,*" for two children on one row. collapseBelow is the container width in DIP. Declare children in narrow reading order.
        Edit only changed fields with patchRoot.design and upsertElements. Keep IDs, actions, values and dimensions.
        Root is a string ID. Example:
        {"schemaVersion":1,"id":"custom.example","name":"Progress","design":{"accent":"violet","density":"standard","surface":"subtle"},"state":{"n":0},"root":"body","elements":{"body":{"type":"Stack","spacing":"sm","children":["value","add"]},"value":{"type":"Text","style":"hero","text":"${state.n}"},"add":{"type":"Button","variant":"accent","text":"Add one","onClick":{"type":"state.increment","key":"n","value":1}}}}
        Inspect at compact and wide widths in light/dark themes. Look at visualReview separately from behavioral assertions.
        """;

    internal static double? Space(string? text) => text?.Trim().ToLowerInvariant() switch
    {
        "none" => 0, "xs" => 4, "sm" => 8, "md" => 12, "lg" => 16, "xl" => 24, _ => null
    };

    internal static string? Length(string? raw) =>
        Space(raw)?.ToString(CultureInfo.InvariantCulture) ?? raw;

    internal static CustomWidgetDesign Parse(JsonElement root, List<CustomWidgetValidationDiagnostic> diagnostics)
    {
        if (!root.TryGetProperty("design", out JsonElement design)) return Default;
        if (design.ValueKind != JsonValueKind.Object)
        {
            diagnostics.Add(new("$.design", "Expected an object with design properties.", false, "design.invalid"));
            return Default;
        }
        string Read(string name, params string[] choices)
        {
            if (!design.TryGetProperty(name,out JsonElement value)) return choices[0];
            string? token = value.ValueKind == JsonValueKind.String ? value.GetString()?.Trim().ToLowerInvariant() : null;
            if (token is not null && choices.Contains(token)) return token;
            diagnostics.Add(new("$.design." + name, "Choose " + string.Join(", ",choices) + ".", false, "design.invalid"));
            return choices[0];
        }
        foreach (var p in design.EnumerateObject())
            if (!Choices.ContainsKey(p.Name))
                diagnostics.Add(new("$.design." + p.Name,"Unknown design property. " + ShortGuide,false,"design.invalid"));
        string Choice(string key) => Read(key,Choices[key]);
        return new(Choice("density"),Choice("accent"),Choice("surface"),Choice("corners"),
            Choice("motion"),Choice("typography"),Choice("icons"),Choice("material"));
    }
}
