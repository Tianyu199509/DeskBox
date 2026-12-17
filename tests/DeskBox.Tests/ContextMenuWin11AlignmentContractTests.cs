namespace DeskBox.Tests;

/// <summary>
/// Pins the Windows 11-aligned context menu shape: naming keys, item
/// ordering, the split View / Sort by submenus, and the process-isolation
/// boundary (Open With and New go through association/registry data only;
/// the classic IContextMenu path stays with the out-of-process proxy).
/// </summary>
public sealed class ContextMenuWin11AlignmentContractTests
{
    [Fact]
    public void ItemMenu_UsesWin11NamingKeys()
    {
        string builder = ReadRepositoryFile(
            "src/DeskBox/Controls/FileItemMenuBuilder.cs");

        foreach (string key in new[]
                 {
                     "Widget.Open",
                     "Widget.RunAsAdministrator",
                     "Widget.ExtractAll",
                     "Widget.EmptyRecycleBin",
                     "Widget.CreateShortcut",
                     "Common.Cut",
                     "Common.Copy",
                     "Common.Rename",
                     "Widget.CompressTo",
                     "Widget.CompressTo.Zip",
                     "Widget.CompressTo.Tar",
                     "Widget.CopyPath",
                     "Widget.MoveToRecycleBin",
                     "Widget.ShowInExplorer",
                     "Common.Properties",
                     "Widget.Menu.Classic",
                     "Widget.Menu.Share",
                     "Common.Paste",
                 })
        {
            Assert.Contains(key, builder, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void ItemMenu_UsesOnePopupAndNativeSubmenusWithAClassicEscape()
    {
        string builder = ReadRepositoryFile("src/DeskBox/Controls/FileItemMenuBuilder.cs");
        string presentation = ReadRepositoryFile("src/DeskBox/Controls/FileMenuPresentation.cs");
        Assert.Contains("AddContextActions(flyout, actions, [item]", builder, StringComparison.Ordinal);
        Assert.Contains("AddContextActions(flyout, actions, actions.GetSelectedItems()", builder, StringComparison.Ordinal);
        Assert.Contains("FileMenuPresentation.Arrange(", builder, StringComparison.Ordinal);
        Assert.Contains("FileMenuToolbarStyle", presentation, StringComparison.Ordinal);
        Assert.Contains("Submenu(actions.Localize(\"Widget.MoreSystemOperations\")", presentation, StringComparison.Ordinal);
        Assert.Contains("Submenu(actions.Localize(\"Widget.Menu.Apps\")", presentation, StringComparison.Ordinal);
        Assert.Contains("more.Items.Add(classic)", presentation, StringComparison.Ordinal);
        Assert.DoesNotContain("Settings.FileMenu.", builder + presentation, StringComparison.Ordinal);
        Assert.DoesNotContain("CommandBarFlyout", presentation, StringComparison.Ordinal);

        // The retired CommandBarFlyout workarounds must not come back: the
        // AppBarElementContainer submenu wrapper, the chevron resource hack,
        // the manual hover debounce, and the AlwaysExpanded opener.
        Assert.DoesNotContain("AppBarElementContainer", builder, StringComparison.Ordinal);
        Assert.DoesNotContain("AppBarButtonHasFlyoutChevronVisibility", builder, StringComparison.Ordinal);
        Assert.DoesNotContain("FlyoutBase.ShowAttachedFlyout(row)", builder, StringComparison.Ordinal);
        Assert.DoesNotContain("AlwaysExpanded", builder, StringComparison.Ordinal);
        Assert.DoesNotContain("CommandBarFlyout", builder, StringComparison.Ordinal);
    }

    [Fact]
    public void ItemMenu_NamespaceShortcuts_FollowTargetDesktopMenu()
    {
        string builder = ReadRepositoryFile(
            "src/DeskBox/Controls/FileItemMenuBuilder.cs");

        // Baseline B: a PIDL-only namespace link (This PC / Recycle Bin /
        // Control Panel materialized as .lnk) inherits its target's desktop
        // verbs, while rows that need a filesystem target hide exactly the
        // way Explorer's menu hides them.
        Assert.Contains(
            "NamespaceShortcutHelper.ResolveKind(item)",
            builder,
            StringComparison.Ordinal);
        Assert.Contains(
            "namespaceKind == NamespaceShortcutKind.RecycleBin",
            builder,
            StringComparison.Ordinal);
        Assert.True(
            CountOccurrences(builder, "if (!isNamespaceShortcut)") == 2,
            "Open file location and Compress both hide for namespace links");

        // Empty-bin state must NEVER run SHQueryRecycleBinW on the UI STA
        // thread or mutate MenuFlyoutItem.IsEnabled after flyout.Opened (1.5.9
        // / 1.6.0 freeze + 0xC000027B popup crash): pre-ShowAt reads come from
        // the background RecycleBinEmptyStateCache, and EmptyRecycleBinAsync
        // runs on ShellLaunchService's modal STA pool.
        Assert.Contains(
            "RecycleBinEmptyStateCache.Shared.EnsureWarm(",
            builder,
            StringComparison.Ordinal);
        Assert.Contains(
            "RecycleBinEmptyStateCache.Shared.TryGetKnownEmptyState(out bool isEmpty)",
            builder,
            StringComparison.Ordinal);
        Assert.DoesNotContain(
            "ScheduleRecycleBinEmptyStateCheck",
            builder,
            StringComparison.Ordinal);
        Assert.DoesNotContain(
            "ShellRecycleBinInterop.TryQuery",
            builder,
            StringComparison.Ordinal);

        int emptyRowStart = builder.IndexOf(
            "private static void AddEmptyRecycleBinRow(",
            StringComparison.Ordinal);
        int openWithHelperStart = builder.IndexOf(
            "private static void AddOpenWithRow(",
            StringComparison.Ordinal);
        Assert.True(emptyRowStart >= 0 && openWithHelperStart > emptyRowStart);
        string emptyRowRegion = builder[emptyRowStart..openWithHelperStart];
        Assert.DoesNotContain(
            "flyout.Opened",
            emptyRowRegion,
            StringComparison.Ordinal);

        string selectionAndMenus = ReadRepositoryFile(
            "src/DeskBox/Controls/WidgetContents/FileSurfaceContent.SelectionAndMenus.cs");
        Assert.Contains(
            "ShellLaunchService.EmptyRecycleBinAsync(",
            selectionAndMenus,
            StringComparison.Ordinal);
        Assert.DoesNotContain(
            "ShellRecycleBinInterop.TryQueryTotalItemCount",
            selectionAndMenus,
            StringComparison.Ordinal);
        Assert.DoesNotContain(
            "ShellRecycleBinInterop.TryEmptyAllBins(",
            selectionAndMenus,
            StringComparison.Ordinal);

        // Host verbs: the surface supplies create-shortcut and empty-bin.
        Assert.Contains(
            "Func<WidgetItem, Task>? CreateItemShortcutAsync = null",
            builder,
            StringComparison.Ordinal);
        Assert.Contains(
            "Func<Task>? EmptyRecycleBinAsync = null",
            builder,
            StringComparison.Ordinal);
    }

    private static int CountOccurrences(string text, string value)
    {
        int count = 0;
        int index = 0;
        while ((index = text.IndexOf(value, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += value.Length;
        }

        return count;
    }

    [Fact]
    public void MultiSelectionMenu_AddsOpenAndCompress()
    {
        string builder = ReadRepositoryFile(
            "src/DeskBox/Controls/FileItemMenuBuilder.cs");

        string multiStart = builder.Substring(builder.IndexOf(
            "CreateMultiSelectionFlyout",
            StringComparison.Ordinal));
        Assert.Contains("Widget.Open", multiStart, StringComparison.Ordinal);
        Assert.Contains(
            "Widget.CompressTo",
            multiStart,
            StringComparison.Ordinal);
        Assert.Contains(
            "await actions.OpenItemAsync(item);",
            multiStart,
            StringComparison.Ordinal);
    }

    [Fact]
    public void MenuMaterial_DirectAcrylic()
    {
        // Direct acrylic: ThemedMenuAcrylicBackdrop on the implicit presenter
        // styles (MenuFlyoutPresenter and CommandBarFlyoutCommandBar) resolves
        // Light/Dark from the presenter / owning XamlRoot.Content instead of
        // WinUI's built-in DesktopAcrylicBackdrop, whose PopupRoot-scoped
        // GetDefaultSystemBackdropConfiguration stays pinned to the startup OS
        // theme (painting dark #2C2C2C acrylic behind black Light-mode text).
        string appXaml = ReadRepositoryFile("src/DeskBox/App.xaml");
        Assert.Contains(
            "<helpers:ThemedMenuAcrylicBackdrop />",
            appXaml,
            StringComparison.Ordinal);
        Assert.DoesNotContain(
            "<media:DesktopAcrylicBackdrop />",
            appXaml,
            StringComparison.Ordinal);
        Assert.DoesNotContain(
            "DeskBoxMenuFallbackBackgroundBrush",
            appXaml,
            StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(Microsoft.UI.Xaml.ElementTheme.Light, Microsoft.UI.Xaml.ElementTheme.Default, Microsoft.UI.Xaml.ElementTheme.Light, Microsoft.UI.Xaml.ElementTheme.Light, Microsoft.UI.Xaml.ElementTheme.Light, true, Microsoft.UI.Xaml.ElementTheme.Light, true, false)]
    [InlineData(Microsoft.UI.Xaml.ElementTheme.Default, Microsoft.UI.Xaml.ElementTheme.Default, Microsoft.UI.Xaml.ElementTheme.Light, Microsoft.UI.Xaml.ElementTheme.Light, Microsoft.UI.Xaml.ElementTheme.Dark, true, Microsoft.UI.Xaml.ElementTheme.Light, true, false)]
    [InlineData(Microsoft.UI.Xaml.ElementTheme.Dark, Microsoft.UI.Xaml.ElementTheme.Default, Microsoft.UI.Xaml.ElementTheme.Dark, Microsoft.UI.Xaml.ElementTheme.Dark, Microsoft.UI.Xaml.ElementTheme.Dark, true, Microsoft.UI.Xaml.ElementTheme.Dark, false, true)]
    [InlineData(Microsoft.UI.Xaml.ElementTheme.Dark, Microsoft.UI.Xaml.ElementTheme.Default, Microsoft.UI.Xaml.ElementTheme.Light, Microsoft.UI.Xaml.ElementTheme.Light, Microsoft.UI.Xaml.ElementTheme.Dark, true, Microsoft.UI.Xaml.ElementTheme.Light, false, true)]
    [InlineData(Microsoft.UI.Xaml.ElementTheme.Light, Microsoft.UI.Xaml.ElementTheme.Default, Microsoft.UI.Xaml.ElementTheme.Dark, Microsoft.UI.Xaml.ElementTheme.Dark, Microsoft.UI.Xaml.ElementTheme.Light, true, Microsoft.UI.Xaml.ElementTheme.Dark, true, false)]
    [InlineData(Microsoft.UI.Xaml.ElementTheme.Default, Microsoft.UI.Xaml.ElementTheme.Default, Microsoft.UI.Xaml.ElementTheme.Default, Microsoft.UI.Xaml.ElementTheme.Default, Microsoft.UI.Xaml.ElementTheme.Default, false, Microsoft.UI.Xaml.ElementTheme.Light, true, false)]
    [InlineData(Microsoft.UI.Xaml.ElementTheme.Default, Microsoft.UI.Xaml.ElementTheme.Default, Microsoft.UI.Xaml.ElementTheme.Default, Microsoft.UI.Xaml.ElementTheme.Default, Microsoft.UI.Xaml.ElementTheme.Default, false, Microsoft.UI.Xaml.ElementTheme.Default, true, true)]
    public void ThemedMenuAcrylicBackdrop_ResolvesThemeAcrossAppAndOsMismatch(
        Microsoft.UI.Xaml.ElementTheme presenterRequested,
        Microsoft.UI.Xaml.ElementTheme popupRequested,
        Microsoft.UI.Xaml.ElementTheme rootRequested,
        Microsoft.UI.Xaml.ElementTheme rootActual,
        Microsoft.UI.Xaml.ElementTheme presenterActual,
        bool presenterIsLoaded,
        Microsoft.UI.Xaml.ElementTheme appEffective,
        bool systemIsDark,
        bool expectedIsDark)
    {
        bool actual = DeskBox.Helpers.ThemedMenuAcrylicBackdrop.ResolveIsDarkTheme(
            presenterRequested,
            popupRequested,
            rootRequested,
            rootActual,
            presenterActual,
            presenterIsLoaded,
            appEffective,
            systemIsDark);

        Assert.Equal(expectedIsDark, actual);
    }

    [Fact]
    public void ContentAreaMenu_SplitsViewAndSort_AndAddsNewSubmenu()
    {
        string surface = ReadRepositoryFile(
            "src/DeskBox/Controls/WidgetContents/" +
            "FileSurfaceContent.SelectionAndMenus.cs");

        Assert.Contains("PopulateExplorerMenu(flyout,", surface, StringComparison.Ordinal);
        string explorer = ReadRepositoryFile(
            "src/DeskBox/Controls/WidgetContents/FileSurfaceContent.ExplorerMenu.cs");
        Assert.Contains("T(\"Widget.View\")", explorer, StringComparison.Ordinal);
        Assert.Contains("T(\"Widget.SortBy\")", explorer, StringComparison.Ordinal);
        Assert.Contains("T(\"ExplorerMenu.GroupBy\")", explorer, StringComparison.Ordinal);
        int view = explorer.IndexOf("menu.Items.Add(view);", StringComparison.Ordinal);
        int sort = explorer.IndexOf("menu.Items.Add(sort);", StringComparison.Ordinal);
        int group = explorer.IndexOf("menu.Items.Add(groups);", StringComparison.Ordinal);
        int create = explorer.IndexOf("menu.Items.Add(CreateNewSubMenu(", StringComparison.Ordinal);
        Assert.True(view >= 0 && view < sort && sort < group && group < create);
        Assert.DoesNotContain("T(\"Widget.ViewAndSort\")", explorer, StringComparison.Ordinal);
        Assert.Contains(
            "private MenuFlyoutSubItem CreateNewSubMenu",
            surface,
            StringComparison.Ordinal);
        Assert.Contains(
            "ShellNewMenuHelper.GetEntries()",
            surface,
            StringComparison.Ordinal);
        Assert.DoesNotContain(
            "T(\"Widget.ViewAndSort\")",
            surface,
            StringComparison.Ordinal);
    }

    [Fact]
    public void OpenWithAndNew_Paths_NeverHostClassicContextMenu()
    {
        string openWithInterop = ReadRepositoryFile(
            "src/DeskBox/Platform/ShellOpenWithInterop.cs");
        string openWithHelper = ReadRepositoryFile(
            "src/DeskBox/Helpers/ShellOpenWithHelper.cs");
        string shellNew = ReadRepositoryFile(
            "src/DeskBox/Helpers/ShellNewMenuHelper.cs");

        foreach (string source in new[] { openWithInterop, openWithHelper })
        {
            Assert.DoesNotContain(
                "IContextMenu",
                source,
                StringComparison.Ordinal);
            Assert.DoesNotContain(
                "QueryContextMenu",
                source,
                StringComparison.Ordinal);
            Assert.DoesNotContain(
                "TrackPopupMenuEx",
                source,
                StringComparison.Ordinal);
        }

        // The association API entry points stay pinned so the interop can
        // never silently drift onto the classic menu path.
        Assert.Contains(
            "SHAssocEnumHandlers",
            openWithInterop,
            StringComparison.Ordinal);
        Assert.Contains(
            "AssocFilterRecommended",
            openWithInterop,
            StringComparison.Ordinal);
        Assert.Contains(
            "Registry.ClassesRoot",
            shellNew,
            StringComparison.Ordinal);

        // 2026-10-16 crash pins: interface-method arrays default to
        // SAFEARRAY marshaling and the SafeArray marshaler hard-crashes the
        // CLR on IntPtr[]; Invoke requires a real IDataObject obtained via
        // BindToHandler(BHID_DataObject). The 2026-10-20 AOT migration
        // replaced the ComImport declaration with raw vtable delegates
        // (classic RCW marshaling does not exist on NativeAOT — the retail
        // Open With submenu shipped empty), so the array guard now pins the
        // delegate shape: a plain IntPtr[] parameter never engages the
        // SAFEARRAY marshaler.
        Assert.Contains(
            "IntPtr self, uint celt, IntPtr[] rgelt, out uint pceltFetched",
            openWithInterop,
            StringComparison.Ordinal);
        Assert.Contains(
            "b8c0bd9f-ed24-455c-83e6-d5390c4fe8c4",
            openWithInterop,
            StringComparison.Ordinal);
        Assert.Contains(
            "BindToHandler",
            openWithInterop,
            StringComparison.Ordinal);

        string surface = ReadRepositoryFile(
            "src/DeskBox/Controls/WidgetContents/" +
            "FileSurfaceContent.SelectionAndMenus.cs");
        // The row label is built via Localize in the builder; the host
        // supplies the submenu entries including the choose-app tail.
        Assert.Contains(
            "\"Widget.OpenWith\"",
            ReadRepositoryFile("src/DeskBox/Controls/FileItemMenuBuilder.cs"),
            StringComparison.Ordinal);
        Assert.Contains(
            "T(\"Widget.OpenWith.ChooseApp\")",
            surface,
            StringComparison.Ordinal);
    }

    [Fact]
    public void SearchResultsMenu_KeepsRunAsAdministratorEntry()
    {
        string results = ReadRepositoryFile("src/DeskBox/Views/SearchPopupWindow.ResultsAndPreview.cs");
        string actions = ReadRepositoryFile("src/DeskBox/Views/SearchPopupWindow.FileMenu.cs");
        string builder = ReadRepositoryFile("src/DeskBox/Controls/FileItemMenuBuilder.cs");

        Assert.Contains("FileItemMenuBuilder.CreateItemFlyout(", results, StringComparison.Ordinal);
        Assert.Contains("await SearchFileMenuSelection.CanElevateAsync(items[0])", results, StringComparison.Ordinal);
        Assert.Contains("CanRunAsAdministrator: _ => canElevate", actions, StringComparison.Ordinal);
        Assert.DoesNotContain("ElevatedFileLauncher.CanRunAsAdministrator(", actions, StringComparison.Ordinal);
        Assert.Contains("QueueRunItemAsAdministrator(item, hideOnLaunch: true)", actions, StringComparison.Ordinal);
        Assert.Contains("Widget.RunAsAdministrator", builder, StringComparison.Ordinal);
    }

    [Fact]
    public void Localization_NewKeysPresent_RetiredKeyGone_AllLanguages()
    {
        string stringsDir = TestPaths.FromRepository("src/DeskBox/Strings");
        string[] files = Directory.GetFiles(stringsDir, "*.json");
        Assert.True(files.Length >= 12, "expected the full language set");

        string[] newKeys =
        [
            "Widget.OpenWith",
            "Widget.OpenWith.ChooseApp",
            "Widget.ExtractAll",
            "Widget.EmptyRecycleBin",
            "Widget.DropOnRecycleBinHint",
            "Widget.CompressTo",
            "Widget.CompressTo.Zip",
            "Widget.CompressTo.Tar",
            "Widget.New",
            "Widget.View",
            "Widget.SortBy",
            "Widget.NewFileName",
            "Widget.Zip.CompressFailed",
            "Widget.Zip.ExtractFailed",
        ];

        foreach (string file in files)
        {
            string text = File.ReadAllText(file);
            foreach (string key in newKeys)
            {
                Assert.Contains($"\"{key}\":", text, StringComparison.Ordinal);
            }

            Assert.DoesNotContain(
                "\"Widget.ViewAndSort\":",
                text,
                StringComparison.Ordinal);
        }
    }

    private static string ReadRepositoryFile(string relativePath) =>
        File.ReadAllText(TestPaths.FromRepository(relativePath));
}
