namespace DeskBox.Tests;

public sealed class FileWidgetFolderNavigationContractTests
{
    [Fact]
    public void FileSurface_UsesUnifiedPinnedNavigationOutsideItemData()
    {
        string root = FindRepositoryRoot();
        string xaml = File.ReadAllText(Path.Combine(
            root,
            "src/DeskBox/Controls/WidgetContents/FileSurfaceContent.xaml"));

        Assert.Contains(
            "x:Name=\"FolderNavigationBar\"",
            xaml,
            StringComparison.Ordinal);
        string strip = File.ReadAllText(Path.Combine(root,
            "src/DeskBox/Controls/WidgetContents/FileSurfaceContent.FolderPath.cs"));
        string shell = File.ReadAllText(Path.Combine(root, "src/DeskBox/Controls/WidgetShell.xaml"));
        Assert.Contains("x:Name=\"TitleNavigationHost\"", shell, StringComparison.Ordinal);
        Assert.Contains("SetTitleNavigation(_folderStrip, true)", strip, StringComparison.Ordinal);
        Assert.Contains("FolderNavigationBar.Child = _folderStrip", strip, StringComparison.Ordinal);
        Assert.Contains("FolderPathLayout.Calculate", strip, StringComparison.Ordinal);
        Assert.Contains("button.Drop += FolderPath_Drop", strip, StringComparison.Ordinal);
        Assert.Contains("button.ContextFlyout", strip, StringComparison.Ordinal);
        Assert.DoesNotContain("FolderNavigationRootButton", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("IconFolderNavigationBar", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("ListFolderNavigationBar", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain(
            "ItemsSource=\"{Binding FolderNavigation",
            xaml,
            StringComparison.Ordinal);
        Assert.Contains(
            "x:Name=\"FolderNavigationLoadingOverlay\"",
            xaml,
            StringComparison.Ordinal);
    }

    [Fact]
    public void FolderCaption_DragIsSeparateFromTitleRename_AndCommandsStayInThePath()
    {
        string root = FindRepositoryRoot();
        string controls = Path.Combine(root, "src/DeskBox/Controls");
        string surface = Path.Combine(controls, "WidgetContents/FileSurfaceContent");
        string shell = File.ReadAllText(Path.Combine(controls, "WidgetShell.TitleNavigation.cs"));
        string path = File.ReadAllText(surface + ".FolderPath.cs");
        string keys = File.ReadAllText(surface + ".FolderKeys.cs");
        string main = File.ReadAllText(surface + ".xaml.cs");
        Assert.Contains("IsWithin(source, TitleIdentityHost)", shell, StringComparison.Ordinal);
        Assert.Contains("PressFolderCaption", path, StringComparison.Ordinal);
        Assert.DoesNotContain("DoubleTapFolderCaption", path, StringComparison.Ordinal);
        Assert.Contains("button.ContextFlyout = CreatePathMenu(node)", path, StringComparison.Ordinal);
        Assert.Contains("VirtualKey.Application", keys, StringComparison.Ordinal);
        Assert.Contains("VirtualKey.F10", keys, StringComparison.Ordinal);
        Assert.Contains("VirtualKey.Home", keys, StringComparison.Ordinal);
        Assert.Contains("VirtualKey.End", keys, StringComparison.Ordinal);
        Assert.Contains("VirtualKey.Left", keys, StringComparison.Ordinal);
        Assert.Contains("VirtualKey.Right", keys, StringComparison.Ordinal);
        int start = main.IndexOf("private async void Root_KeyDown(", StringComparison.Ordinal);
        int guard = main.IndexOf("IsPathInput(e.OriginalSource)", start, StringComparison.Ordinal);
        int commands = main.IndexOf("TryHandleClipboardShortcutAsync(e)", start, StringComparison.Ordinal);
        Assert.True(start >= 0 && guard > start && commands > guard);
    }

    [Fact]
    public void DropRouting_ExplicitPathIsCheckedBeforeTheSurfaceOrAnUnderlyingTile()
    {
        string root = FindRepositoryRoot();
        string surface = Path.Combine(root, "src/DeskBox/Controls/WidgetContents/FileSurfaceContent");
        string main = File.ReadAllText(surface + ".xaml.cs");
        string elevated = File.ReadAllText(surface + ".ElevatedPointerDrag.cs");
        string imports = File.ReadAllText(surface + ".ItemVisuals.cs");
        int start = elevated.IndexOf("private string EvaluateSameSurfaceHover(", StringComparison.Ordinal);
        int path = elevated.IndexOf("TryResolveFolderNavigationDropTarget(", start, StringComparison.Ordinal);
        int tile = elevated.IndexOf("TryEvaluateSameSurfaceIconTargetHover(", start, StringComparison.Ordinal);
        Assert.True(start >= 0 && path > start && tile > path);
        Assert.Contains("!AllowsNavigationDrop(targetItem)", main, StringComparison.Ordinal);
        Assert.Contains("!await ValidatePathDropAsync(navigation)", imports, StringComparison.Ordinal);
    }

    [Fact]
    public void Navigation_MovesOnlyThePathAndKeepsContentVisibleDuringReplacement()
    {
        string root = FindRepositoryRoot();
        string surface = File.ReadAllText(Path.Combine(
            root,
            "src/DeskBox/Controls/WidgetContents/FileSurfaceContent.Navigation.cs"));
        string hydration = File.ReadAllText(Path.Combine(
            root,
            "src/DeskBox/ViewModels/WidgetViewModel.ItemHydration.cs"));

        Assert.Contains("GetElementVisual(_folderStrip)", surface, StringComparison.Ordinal);
        Assert.Contains("WindowsCompatibilityService.AreAnimationsEnabled", surface, StringComparison.Ordinal);
        Assert.DoesNotContain("contentVisual.Opacity", surface, StringComparison.Ordinal);
        Assert.DoesNotContain("GetElementVisual(activeView)", surface, StringComparison.Ordinal);
        Assert.Contains("beforeItemsReplaced?.Invoke()", hydration, StringComparison.Ordinal);
        Assert.True(
            hydration.IndexOf("beforeItemsReplaced?.Invoke()", StringComparison.Ordinal) <
            hydration.IndexOf("SyncFolderItems(items)", StringComparison.Ordinal));
        Assert.Contains(
            "TimeSpan.FromSeconds(1)",
            surface,
            StringComparison.Ordinal);
        Assert.Contains(
            "ShowDelayedFolderNavigationLoadingAsync",
            surface,
            StringComparison.Ordinal);
        Assert.Contains(
            "allowFolderPathTransition: true",
            File.ReadAllText(Path.Combine(
                root,
                "src/DeskBox/ViewModels/WidgetViewModel.Navigation.cs")),
            StringComparison.Ordinal);
        string reader = File.ReadAllText(Path.Combine(
            root, "src/DeskBox/Services/Storage/FileService.DirectoryReader.cs"));
        Assert.Contains("Task.Run(() => ReadDirectory(", reader, StringComparison.Ordinal);
        Assert.Contains(".WaitAsync(cancellationToken)", hydration, StringComparison.Ordinal);
    }

    [Fact]
    public void Navigation_DefersShortcutResolutionUntilAfterFirstFrame()
    {
        string root = FindRepositoryRoot();
        string fileService = File.ReadAllText(Path.Combine(
            root,
            "src/DeskBox/Services/Storage/FileService.DirectoryReader.cs"));
        string shortcutHelper = File.ReadAllText(Path.Combine(
            root,
            "src/DeskBox/Helpers/ShortcutHelper.cs"));
        string hydration = File.ReadAllText(Path.Combine(
            root,
            "src/DeskBox/ViewModels/WidgetViewModel.ItemHydration.cs"));

        Assert.Contains("TargetPath = shortcut ? string.Empty : path", fileService, StringComparison.Ordinal);
        Assert.DoesNotContain("GetStoredShortcutTargetAsync", fileService, StringComparison.Ordinal);
        Assert.Contains(
            "HydrateShortcutTargetsAsync",
            hydration,
            StringComparison.Ordinal);
        Assert.Contains(
            "GetStoredShortcutTargetAsync",
            hydration,
            StringComparison.Ordinal);
        Assert.Contains(
            "CanApplyHydrationResult(item, expectedPath, generation)",
            hydration,
            StringComparison.Ordinal);

        int fastReadStart = shortcutHelper.IndexOf(
            "private static ShortcutInfo? ReadStoredMetadataUncached",
            StringComparison.Ordinal);
        int fastReadEnd = shortcutHelper.IndexOf(
            "internal static string? TryReadEffectiveTargetPath",
            fastReadStart,
            StringComparison.Ordinal);
        Assert.True(fastReadStart >= 0 && fastReadEnd > fastReadStart);
        string fastReadBody = shortcutHelper[fastReadStart..fastReadEnd];
        Assert.Contains("ShortcutNativeBackend.ReadStoredRaw(", fastReadBody, StringComparison.Ordinal);
        Assert.DoesNotContain("ResolveNoUi(", fastReadBody, StringComparison.Ordinal);
        Assert.DoesNotContain("link.Resolve(", fastReadBody, StringComparison.Ordinal);
    }

    [Fact]
    public void Navigation_SeparatesMappedRootFromCurrentFolderOperations()
    {
        string root = FindRepositoryRoot();
        string navigation = File.ReadAllText(Path.Combine(
            root,
            "src/DeskBox/ViewModels/WidgetViewModel.Navigation.cs"));
        string operations = File.ReadAllText(Path.Combine(
            root,
            "src/DeskBox/ViewModels/WidgetViewModel.Operations.cs"));
        string watchers = File.ReadAllText(Path.Combine(
            root,
            "src/DeskBox/ViewModels/WidgetViewModel.SortingAndWatchers.cs"));

        Assert.Contains("CurrentFolderPath", navigation, StringComparison.Ordinal);
        Assert.Contains("MappedFolderPath", navigation, StringComparison.Ordinal);
        Assert.Contains(
            "destinationFolderPath = CurrentFolderPath",
            operations,
            StringComparison.Ordinal);
        Assert.Contains(
            "IsCurrentWatcherBatch(changeBatch, CurrentFolderPath)",
            watchers,
            StringComparison.Ordinal);
        Assert.Contains("!IsAtMappedRoot", watchers, StringComparison.Ordinal);
        Assert.Contains(
            "IsFolderReturnPending => CanNavigateUp && !IsEmbeddedFolderNavigationEnabled",
            navigation,
            StringComparison.Ordinal);
    }

    [Fact]
    public void Navigation_KeepsFolderShortcutsAsFilesWhileRoutingActivation()
    {
        string root = FindRepositoryRoot();
        string navigation = File.ReadAllText(Path.Combine(
            root,
            "src/DeskBox/ViewModels/WidgetViewModel.Navigation.cs"));
        string surface = File.ReadAllText(Path.Combine(
            root,
            "src/DeskBox/Controls/WidgetContents/FileSurfaceContent.Navigation.cs"));
        string dragPackage = File.ReadAllText(Path.Combine(
            root,
            "src/DeskBox/Controls/FileItemDragPackage.cs"));

        Assert.Contains(
            "NavigateIntoFolderShortcutAsync",
            navigation,
            StringComparison.Ordinal);
        Assert.Contains(
            "FolderNavigationPathPolicy.TryNormalizeShortcutTargetPath",
            navigation,
            StringComparison.Ordinal);
        Assert.Contains(
            "FolderNavigationPathPolicy.TryResolve",
            navigation,
            StringComparison.Ordinal);
        Assert.Contains("await Task.Run(", navigation, StringComparison.Ordinal);
        Assert.Contains(
            "FolderNavigationPathPolicy.IsFolderShortcutCandidate(item)",
            surface,
            StringComparison.Ordinal);
        int noOpNavigationIndex = surface.IndexOf(
            "if (FolderNavigationPathPolicy.ArePathsEqual(",
            StringComparison.Ordinal);
        Assert.True(noOpNavigationIndex >= 0);
        Assert.True(
            surface.IndexOf(
                "await OpenFileItemAsync(item)",
                noOpNavigationIndex,
                StringComparison.Ordinal) > noOpNavigationIndex);
        Assert.Contains(
            ".Select(item => item.Path)",
            dragPackage,
            StringComparison.Ordinal);
        Assert.DoesNotContain(
            ".Select(item => item.TargetPath)",
            dragPackage,
            StringComparison.Ordinal);
    }

    [Fact]
    public void Navigation_ReturnKeepsFolderVisibleWithoutRestoringSelection()
    {
        string source = File.ReadAllText(Path.Combine(
            FindRepositoryRoot(),
            "src/DeskBox/Controls/WidgetContents/FileSurfaceContent.Navigation.cs"));
        int completeStart = source.IndexOf(
            "private void CompleteFolderNavigationVisuals(", StringComparison.Ordinal);
        int scrollStart = source.IndexOf(
            "private void ScrollExitedFolderIntoView(", StringComparison.Ordinal);
        int scrollEnd = source.IndexOf(
            "private void AnimateFolderNavigation(", StringComparison.Ordinal);

        Assert.True(completeStart >= 0 && scrollStart > completeStart && scrollEnd > scrollStart);
        Assert.Contains("ClearSelection()", source[completeStart..scrollStart], StringComparison.Ordinal);
        Assert.Contains("QueueFolderViewportRestore(exitedFolderPath, directoryChanged: true)", source[completeStart..scrollStart], StringComparison.Ordinal);
        string scroll = source[scrollStart..scrollEnd];
        Assert.Contains("_isDisposed || _isFolderNavigationOperationActive", scroll, StringComparison.Ordinal);
        Assert.Contains("activeView.Items.Contains(folder)", scroll, StringComparison.Ordinal);
        Assert.Contains("activeView.ScrollIntoView(folder)", scroll, StringComparison.Ordinal);
        Assert.DoesNotContain("SelectedItems", scroll, StringComparison.Ordinal);
        Assert.DoesNotContain("SelectedItem =", scroll, StringComparison.Ordinal);
        Assert.DoesNotContain("RestoreExitedFolderSelection", source, StringComparison.Ordinal);
    }

    private static string FindRepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null &&
               !File.Exists(Path.Combine(directory.FullName, "DeskBox.sln")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new DirectoryNotFoundException();
    }
}
