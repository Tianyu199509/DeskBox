namespace DeskBox.Models;

// The editor and its preview share these example selections. The selection
// filters a single ordered command list, it does not create separate menus.
internal enum FileMenuExample
{
    File, Folder, Multiple, Application, Archive, StackMember, RecycleBin
}

internal static class FileMenuExamples
{
    public static string LabelKey(FileMenuExample example) => example switch
    {
        FileMenuExample.Folder => "FileInfo.Folder",
        FileMenuExample.Multiple => "Settings.FileMenu.Multiple",
        FileMenuExample.Application => "Search.Type.App",
        FileMenuExample.Archive => "Search.Type.Archive",
        FileMenuExample.StackMember => "Settings.FileMenu.StackMember",
        FileMenuExample.RecycleBin => "CustomWidget.RecycleBin.Title",
        _ => "FileInfo.File"
    };

    public static bool Includes(FileMenuExample example, string id, bool externalArchiveTool) => id switch
    {
        "Common.Rename" => example != FileMenuExample.Multiple,
        "Common.Paste" => example == FileMenuExample.Folder,
        "Widget.Menu.Share" => example is not (FileMenuExample.Folder or FileMenuExample.RecycleBin),
        "Widget.OpenWith" => example is FileMenuExample.File or FileMenuExample.Archive or FileMenuExample.StackMember,
        "Widget.ShowInExplorer" => example is not (FileMenuExample.Multiple or FileMenuExample.RecycleBin),
        "Widget.RunAsAdministrator" => example == FileMenuExample.Application,
        "Widget.ExtractAll" => example == FileMenuExample.Archive,
        "Widget.EmptyRecycleBin" => example == FileMenuExample.RecycleBin,
        "Widget.CompressTo" => example != FileMenuExample.RecycleBin &&
            (example != FileMenuExample.Archive || !externalArchiveTool),
        "Widget.CreateShortcut" or "Common.Properties" => example != FileMenuExample.Multiple,
        "Widget.Stack.Start" => example == FileMenuExample.Multiple,
        "Widget.Stack.RemoveItem" => example == FileMenuExample.StackMember,
        "Widget.MoveBackToDesktop" => example != FileMenuExample.RecycleBin,
        "Widget.CopyPath" or "Common.Cut" or "Common.Copy" or "Widget.MoveToRecycleBin" => true,
        _ => false
    };

    // Replace only slots occupied by the current rows. A reorder in Folder
    // must not move the file-only commands to the bottom of the shared list.
    public static FileMenuPreferences UpdateRows(this FileMenuPreferences menu,
        IReadOnlyList<string> order, string? changed = null, string? placement = null, bool reset = false)
    {
        var visible = new HashSet<string>(order, StringComparer.Ordinal);
        if (visible.Count != order.Count || order.Count == 0) return menu;
        var updated = menu.Entries.ToList();
        int next = 0;
        FileMenuEntrySetting Next()
        {
            string id = order[next++];
            var value = reset ? FileMenuPreferences.DefaultPlacement(id) :
                id == changed && placement is not null ? placement : menu.PlacementOf(id);
            return new FileMenuEntrySetting { Id = id, Placement = value };
        }
        for (int i = 0; i < updated.Count; i++)
            if (visible.Contains(updated[i].Id)) updated[i] = Next();
        while (next < order.Count) updated.Add(Next());
        return FileMenuPreferences.Normalize(menu.Layout, updated, menu.ArchiveTool);
    }
}
