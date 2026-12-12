namespace DeskBox.Models;

/// <summary>Only identities and display preferences are persisted. Never persist a Shell command ID.</summary>
public sealed record FileMenuEntrySetting
{
    public string Id { get; init; } = "";
    public string Placement { get; init; } = "";
}

public sealed record FileMenuPreferences(string Layout, IReadOnlyList<FileMenuEntrySetting> Entries)
{
    public const string Labels = "Labels", Icons = "Icons", List = "List";
    public const string Main = "Main", More = "More", Apps = "Apps", Hidden = "Hidden";
    public const string ExtensionPrefix = "shell:";
    public static readonly string[] Toolbar = ["Common.Cut", "Common.Copy", "Common.Paste",
        "Common.Rename", "Widget.Menu.Share", "Widget.MoveToRecycleBin"];

    public static readonly string[] Commands = [
        "Widget.OpenWith", "Widget.ShowInExplorer", "Widget.RunAsAdministrator",
        "Widget.ExtractAll", "Widget.EmptyRecycleBin", "Widget.CompressTo",
        "Widget.CopyPath", "Widget.CreateShortcut", "Widget.Stack.Start",
        "Widget.Stack.RemoveItem", "Widget.MoveBackToDesktop", "Common.Properties"
    ];

    public static bool IsExtension(string id) => id.StartsWith(ExtensionPrefix, StringComparison.Ordinal);

    public static string DefaultPlacement(string id) => id switch
    {
        "Widget.ShowInExplorer" or "Widget.CopyPath" or "Widget.CreateShortcut" => More,
        _ => IsExtension(id) ? Apps : Main
    };

    public static FileMenuPreferences Read(FileWidgetSettingsSlice fileWidget) =>
        Normalize(fileWidget.FileMenuToolbarLayout, fileWidget.FileMenuEntries);

    public static FileMenuPreferences Normalize(string? layout, IEnumerable<FileMenuEntrySetting>? entries)
    {
        var result = new List<FileMenuEntrySetting>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        int extensions = 0;
        foreach (var entry in entries ?? [])
        {
            if (entry?.Id is not { Length: > 0 and <= 200 } id || !seen.Add(id)) continue;
            bool isApp = IsExtension(id);
            if (isApp ? id.Length == ExtensionPrefix.Length || ++extensions > 128 : !Commands.Contains(id)) continue;
            bool valid = entry.Placement is Main or Hidden || entry.Placement == (isApp ? Apps : More);
            result.Add(valid ? entry : entry with { Placement = DefaultPlacement(id) });
        }

        foreach (string id in Commands)
        {
            if (seen.Add(id)) result.Add(new() { Id = id, Placement = DefaultPlacement(id) });
        }
        return new(layout is Icons or List ? layout : Labels, result);
    }

    public string PlacementOf(string id) =>
        Entries.FirstOrDefault(entry => entry.Id == id)?.Placement ?? DefaultPlacement(id);

    public IEnumerable<T> Ordered<T>(IEnumerable<T> items, Func<T, string> id, string placement)
    {
        var order = Entries.Select((entry, index) => (entry.Id, index)).ToDictionary(x => x.Id, x => x.index);
        return items.Where(item => PlacementOf(id(item)) == placement)
            .OrderBy(item => order.GetValueOrDefault(id(item), int.MaxValue));
    }
}
