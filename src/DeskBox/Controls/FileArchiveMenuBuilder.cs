using DeskBox.Helpers;
using DeskBox.Models;
using Microsoft.UI.Xaml.Controls;
using static DeskBox.Helpers.ShellContextMenuProxy;

namespace DeskBox.Controls;

internal static class FileArchiveMenuBuilder
{
    internal static bool TryAdd(MenuFlyout menu, FileItemMenuActions actions, IReadOnlyList<WidgetItem> selection)
    {
        if (actions.RunArchiveCommandAsync is not { } run) return false;
        string preferred = actions.Preferences?.ArchiveTool ?? ArchiveToolIds.Auto;
        if (preferred == ArchiveToolIds.BuiltIn) return false;
        var tool = ArchiveToolCatalog.Resolve(preferred, ArchiveToolCatalog.Installed);
        var plan = ArchiveMenuPlan.Create(tool, selection);
        if (plan is null) return false;
        if (actions.Preferences?.PlacementOf(plan.Key) == FileMenuPreferences.Hidden) return true;

        var group = new MenuFlyoutSubItem
        {
            Tag = plan,
            Text = actions.Localize(plan.Extract ? "Widget.Archive.ExtractTo" : plan.Key),
            Icon = new FontIcon { Glyph = FileItemMenuBuilder.ArchiveGlyph }
        };
        void Add(ArchiveAction action, string text, string glyph, bool showProvider = false)
        {
            var row = new MenuFlyoutItem { Text = text, Icon = new FontIcon { Glyph = glyph } };
            if (showProvider) row.KeyboardAcceleratorTextOverride = plan.Tool.Id;
            row.Click += async (_, _) =>
            {
                try { await run(plan, action, selection); }
                catch (Exception ex)
                {
                    App.Log($"[Archive] {plan.Tool.Id} {action} failed: {ex.Message}");
                    actions.OnShellFailure?.Invoke();
                }
            };
            group.Items.Add(row);
        }

        if (plan.Extract)
        {
            Add(ArchiveAction.ExtractHere, actions.Localize("Widget.Archive.Here"), "\uE838");
            Add(ArchiveAction.ExtractNamed, plan.Paths.Length == 1
                ? string.Format(actions.Localize("Widget.Archive.Named"), plan.Name)
                : actions.Localize("Widget.Archive.NamedEach"), "\uE8B7");
            group.Items.Add(new MenuFlyoutSeparator());
            Add(ArchiveAction.ExtractTo, actions.Localize("Widget.Archive.Choose"), "\uE8DA", true);
        }
        else
        {
            Add(ArchiveAction.Zip, plan.Name + ".zip", FileItemMenuBuilder.ArchiveGlyph);
            Add(ArchiveAction.Alternate, $"{plan.Name}.{plan.Tool.AlternateFormat}", FileItemMenuBuilder.ArchiveGlyph);
            if (selection.Count > 1)
                Add(ArchiveAction.SeparateZip, actions.Localize("Widget.Archive.Separate"), "\uE8A9");
            if (plan.Tool.Id != ArchiveToolIds.WinRar)
            {
                group.Items.Add(new MenuFlyoutSeparator());
                Add(ArchiveAction.CreateDialog, actions.Localize("Widget.Archive.Create"), "\uE710", true);
            }
        }
        menu.Items.Add(group);

        // Use the installed app's own icon even when its Explorer extension is disabled.
        bool closed = false;
        menu.Closed += (_, _) => closed = true;
        menu.Opened += async (_, _) =>
        {
            try
            {
                var bytes = await Task.Run(() => IconHelper.GetIndexedIconPngBytes(plan.Tool.Executable, 0, 20));
                if (closed || bytes is null) return;
                var image = await IconHelper.CreateBitmapImageAsync(group.DispatcherQueue, bytes, 20);
                if (closed || image is null) return;
                group.Icon = new ImageIcon { Source = image };
                foreach (var row in group.Items.OfType<MenuFlyoutItem>())
                    if (row.KeyboardAcceleratorTextOverride == plan.Tool.Id) row.Icon = new ImageIcon { Source = image };
            }
            catch (Exception ex) { App.Log($"[Archive] Icon unavailable: {ex.Message}"); }
        };
        return true;
    }

    // Preserve distinct actions (open, test, smart extraction, etc.) in the
    // app group. Never infer an invocation token or execute a translated label.
    internal static void MergeExtension(MenuFlyoutSubItem menu, ArchiveMenuPlan plan, ExtensionCommand group,
        Func<ExtensionCommand, MenuFlyoutItemBase> build)
    {
        if (group.Children.Count == 0) return;
        if (!plan.Extract && plan.Tool.Id == ArchiveToolIds.WinRar)
        {
            // WinRAR does not use 7-Zip's -ad switch for the creation dialog.
            // Only promote an actual interactive command from this selection.
            var dialog = group.Children.FirstOrDefault(item => IsNewArchive(item.Label) &&
                (item.Label.EndsWith("...", StringComparison.Ordinal) || item.Label.EndsWith('…')));
            if (dialog is not null)
            {
                menu.Items.Add(new MenuFlyoutSeparator());
                menu.Items.Add(build(dialog with { Icon = dialog.Icon ?? group.Icon }));
                group.Children.Remove(dialog);
            }
        }
        group.Children.RemoveAll(child => IsCovered(plan, child.Label));
    }

    private static readonly string[] NewArchiveLabels =
    [
        "Add to archive", "New archive", "添加到压缩文件", "新建压缩包", "加入壓縮檔", "新增壓縮檔",
        "圧縮ファイルに追加", "新規圧縮", "압축 파일에 추가", "새 압축 파일", "Zum Archiv hinzufügen",
        "Neues Archiv", "Ajouter à l’archive", "Ajouter à l'archive", "Nouvelle archive", "Añadir al archivo",
        "Agregar al archivo", "Nuevo archivo", "Adicionar para o arquivo", "Novo arquivo", "Добавить в архив",
        "Создать архив", "Arşive ekle", "Yeni arşiv", "إضافة إلى الأرشيف", "आर्काइव में जोड़ें", "আর্কাইভে যোগ"
    ];

    private static readonly string[] ExtractLabels =
    [
        "解压", "解壓", "Extract ", "ここに展開", "展開先", "여기에 풀기", "압축 풀기", "Hier entpacken",
        "Entpacken nach", "Extraire ", "Extraer ", "Extrair ", "Извлечь ", "Распаковать ", "Buraya çıkart",
        "Ayıkla", "استخراج ", "यहाँ निकालें", "এখানে নিষ্কাশন"
    ];

    private static bool IsNewArchive(string label) => NewArchiveLabels.Any(prefix =>
        label.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));

    internal static bool IsCovered(ArchiveMenuPlan plan, string label)
    {
        if (plan.Extract)
        {
            if (label.Contains("智能", StringComparison.Ordinal) ||
                label.Contains("smart", StringComparison.OrdinalIgnoreCase)) return false;
            return ExtractLabels.Any(prefix => label.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) ||
                label.EndsWith('\\');
        }

        if (label.Contains("mail", StringComparison.OrdinalIgnoreCase) || label.Contains("邮件")) return false;
        return label.Contains(".zip", StringComparison.OrdinalIgnoreCase) ||
            label.Contains("." + plan.Tool.AlternateFormat, StringComparison.OrdinalIgnoreCase) ||
            IsNewArchive(label);
    }
}
