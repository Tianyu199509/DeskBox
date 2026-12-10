using System.Runtime.InteropServices;
using DeskBox.Controls.WidgetContents;
using DeskBox.Views;

namespace DeskBox.Tests;

public sealed class NativeDropVisualContractTests
{
    [Theory]
    [InlineData("复制到“{0}”", "复制到%1")]
    [InlineData("Move to \"{0}\"", "Move to %1")]
    [InlineData("Nach „{0}“ verschieben", "Nach %1 verschieben")]
    [InlineData("「{0}」に移動", "%1に移動")]
    public void LocalizedFolderCaption_BecomesAShellInsertTemplate(
        string localized,
        string expected)
    {
        Assert.Equal(
            expected,
            ContentWidgetWindow.ToShellDropDescriptionMessage(localized));
    }

    [Fact]
    public void ExternalFileDrag_UsesTheShellImageAndDropDescriptionPath()
    {
        string surface = ReadRepositoryFile(
            "src/DeskBox/Controls/WidgetContents/FileSurfaceContent.xaml.cs");
        string window = ReadRepositoryFile(
            "src/DeskBox/Views/ContentWidgetWindow.NativeDragDrop.cs");
        string target = ReadRepositoryFile(
            "src/DeskBox/Helpers/NativeDropTarget.cs");
        string imageManager = ReadRepositoryFile(
            "src/DeskBox/Helpers/NativeDropImageManager.cs");
        string description = ReadRepositoryFile(
            "src/DeskBox/Platform/NativeDropDescriptionWriter.cs");

        // XAML content is hidden only while the native Shell drag image is
        // actually drawing; otherwise XAML is the sole visual owner.
        Assert.Contains(
            "e.DragUIOverride.IsContentVisible = !hasShellVisual;",
            surface,
            StringComparison.Ordinal);
        Assert.Contains(
            "CreateNativeFileDropDescription",
            window,
            StringComparison.Ordinal);
        Assert.Contains(
            "Microsoft.UI.Content.DesktopChildSiteBridge",
            window,
            StringComparison.Ordinal);
        Assert.Contains(
            "Win32Helper.EnumChildWindows(",
            window,
            StringComparison.Ordinal);
        Assert.Contains(
            "target.Register();",
            window,
            StringComparison.Ordinal);
        Assert.Contains(
            "_nativeFileDropTargets[targetWindow] = target;",
            window,
            StringComparison.Ordinal);
        Assert.Contains(
            "SuppressesNativeShellDragVisual: false",
            window,
            StringComparison.Ordinal);
        Assert.Contains(
            "NativeDropEffectPolicy.Copy => \"Widget.CopyToFolder\"",
            window,
            StringComparison.Ordinal);
        Assert.Contains(
            "NativeDropEffectPolicy.Move => \"Widget.MoveToFolder\"",
            window,
            StringComparison.Ordinal);
        Assert.Contains(
            "return new NativeDropDescriptionText(message, targetName);",
            window,
            StringComparison.Ordinal);

        Assert.Contains(
            "NativeDropImageManager.Show(this, visible: true);",
            target,
            StringComparison.Ordinal);
        Assert.Contains(
            "NativeDropImageManager.TryDragEnter(",
            target,
            StringComparison.Ordinal);
        Assert.Contains(
            "NativeDropImageManager.DragOver(this, point, effect);",
            target,
            StringComparison.Ordinal);
        Assert.Contains(
            "NativeDropImageManager.DragLeave(this);",
            target,
            StringComparison.Ordinal);
        Assert.Contains(
            "NativeDropImageManager.Drop(",
            target,
            StringComparison.Ordinal);
        Assert.Contains(
            "NativeDropDescriptionWriter.TryApply(",
            target,
            StringComparison.Ordinal);
        Assert.Contains(
            "NativeDropDescriptionWriter.TryClear(dataObject)",
            target,
            StringComparison.Ordinal);
        Assert.Contains(
            "UpdateShellVisual(point, effect);",
            target,
            StringComparison.Ordinal);
        Assert.Contains(
            "DispatchNativeFileDropGesture(",
            window,
            StringComparison.Ordinal);

        Assert.Contains(
            "4657278A-411B-11D2-839A-00C04FD918D0",
            imageManager,
            StringComparison.Ordinal);
        Assert.Contains(
            "4657278B-411B-11D2-839A-00C04FD918D0",
            imageManager,
            StringComparison.Ordinal);
        Assert.Contains(
            "CoCreateInstance(",
            imageManager,
            StringComparison.Ordinal);
        Assert.Contains(
            "delegate* unmanaged[Stdcall]",
            imageManager,
            StringComparison.Ordinal);
        Assert.Contains(
            "GetVtableEntry(ShowVtableSlot)",
            imageManager,
            StringComparison.Ordinal);

        Assert.Contains(
            "RegisterClipboardFormatW(\"DropDescription\")",
            description,
            StringComparison.Ordinal);
        Assert.Contains(
            "RegisterClipboardFormatW(\"DragWindow\")",
            description,
            StringComparison.Ordinal);
        Assert.Contains(
            "DdwmUpdateWindow = WmUser + 3",
            description,
            StringComparison.Ordinal);
        Assert.Contains(
            "release: true",
            description,
            StringComparison.Ordinal);
    }

    [Fact]
    public void ContentFileAssociations_UseTheNativeVisualAndFallbackImport()
    {
        string window = ReadRepositoryFile(
            "src/DeskBox/Views/ContentWidgetWindow.NativeDragDrop.cs");
        string interaction = ReadRepositoryFile(
            "src/DeskBox/Views/ContentWidgetWindow.WindowInteraction.cs");
        string quickCapture = ReadRepositoryFile(
            "src/DeskBox/Controls/WidgetContents/QuickCaptureSurfaceContent.xaml.cs");
        string todo = ReadRepositoryFile(
            "src/DeskBox/Controls/WidgetContents/TodoWidgetContent.DragDrop.cs");
        string todoAdapter = ReadRepositoryFile(
            "src/DeskBox/Controls/WidgetContents/TodoWidgetContentAdapter.cs");

        Assert.Contains(
            "QuickCaptureWidgetContentAdapter => true",
            window,
            StringComparison.Ordinal);
        Assert.Contains(
            "TodoWidgetContentAdapter => true",
            window,
            StringComparison.Ordinal);
        Assert.Contains(
            "Widget.Compact.QuickCaptureDropHint",
            window,
            StringComparison.Ordinal);
        Assert.Contains(
            "Widget.Compact.TodoDropHint",
            window,
            StringComparison.Ordinal);
        Assert.Contains(
            "FindNativeDropDataContext<QuickCaptureItemViewModel>",
            window,
            StringComparison.Ordinal);
        Assert.Contains(
            "FindNativeDropDataContext<TodoItemViewModel>",
            window,
            StringComparison.Ordinal);
        Assert.Contains(
            "case QuickCaptureWidgetContentAdapter quickCapture:",
            window,
            StringComparison.Ordinal);
        Assert.Contains(
            "case TodoWidgetContentAdapter todo:",
            window,
            StringComparison.Ordinal);

        foreach (string source in new[] { quickCapture, todo })
        {
            Assert.Contains(
                "e.DragUIOverride.IsContentVisible = false;",
                source,
                StringComparison.Ordinal);
            Assert.Contains(
                "e.DragUIOverride.IsGlyphVisible = false;",
                source,
                StringComparison.Ordinal);
            Assert.Contains(
                "e.DragUIOverride.IsCaptionVisible = false;",
                source,
                StringComparison.Ordinal);
        }

        Assert.Contains(
            "!HasActiveNativeShellDragWindow;",
            interaction,
            StringComparison.Ordinal);
        Assert.Contains(
            "e.DragUIOverride.IsContentVisible = showXamlOverride;",
            interaction,
            StringComparison.Ordinal);
        Assert.Contains(
            "e.DragUIOverride.IsGlyphVisible = showXamlOverride;",
            interaction,
            StringComparison.Ordinal);
        Assert.Contains(
            "e.DragUIOverride.IsCaptionVisible = showXamlOverride;",
            interaction,
            StringComparison.Ordinal);

        Assert.Contains(
            "ImportNativeDroppedFilesAsync(",
            quickCapture,
            StringComparison.Ordinal);
        Assert.Contains(
            "ImportNativeDroppedFilesAsync(",
            todo,
            StringComparison.Ordinal);
        Assert.Contains(
            "todoContent.ImportNativeDroppedFilesAsync(files, targetItem)",
            todoAdapter,
            StringComparison.Ordinal);
    }

    [Fact]
    public void ExplorerFiles_CanTargetFoldersAndStacksThroughTheNativeBridge()
    {
        string window = ReadRepositoryFile(
            "src/DeskBox/Views/ContentWidgetWindow.NativeDragDrop.cs");
        string surface = ReadRepositoryFile(
            "src/DeskBox/Controls/WidgetContents/FileSurfaceContent.xaml.cs");
        string visuals = ReadRepositoryFile(
            "src/DeskBox/Controls/WidgetContents/FileSurfaceContent.ItemVisuals.cs");

        Assert.Contains(
            "FindNativeDropDataContext<WidgetItem>",
            window,
            StringComparison.Ordinal);
        Assert.Contains(
            "NormalizeNativeFileDropItemTarget(",
            window,
            StringComparison.Ordinal);
        Assert.Contains(
            "Widget.Stack.DragCaption.Import",
            window,
            StringComparison.Ordinal);
        Assert.Contains(
            "_nativeFileDropItemTarget is WidgetStackItem stack",
            window,
            StringComparison.Ordinal);
        Assert.Contains(
            "Name.Length: > 0",
            window,
            StringComparison.Ordinal);

        Assert.Contains(
            "WidgetItem? targetItem = null",
            surface,
            StringComparison.Ordinal);
        Assert.Contains(
            "targetItem is WidgetStackItem stack",
            surface,
            StringComparison.Ordinal);
        Assert.Contains(
            "targetItem is { IsFolder: true, Path.Length: > 0 } folder",
            surface,
            StringComparison.Ordinal);
        Assert.Contains(
            "ImportNativeDroppedFilesIntoFolderAsync(",
            visuals,
            StringComparison.Ordinal);
        Assert.Contains(
            "ImportNativeDroppedFilesIntoStackAsync(",
            visuals,
            StringComparison.Ordinal);
        Assert.Contains(
            "TransferItemsWithResultAsync(",
            visuals,
            StringComparison.Ordinal);
        Assert.Contains(
            "ViewModel.AddItemsToStack(targetStackKey, importedItems)",
            visuals,
            StringComparison.Ordinal);
    }

    [Fact]
    public void NativeShellVisual_DoesNotIntroduceBuiltInComRcws()
    {
        string combined = string.Join(
            Environment.NewLine,
            ReadRepositoryFile("src/DeskBox/Helpers/NativeDropImageManager.cs"),
            ReadRepositoryFile("src/DeskBox/Platform/NativeDropDescriptionWriter.cs"),
            ReadRepositoryFile("src/DeskBox/Helpers/NativeDropComDataReader.cs"));

        Assert.DoesNotContain(
            "Marshal.GetObjectForIUnknown",
            combined,
            StringComparison.Ordinal);
        Assert.DoesNotContain(
            "Marshal.ReleaseComObject",
            combined,
            StringComparison.Ordinal);
        Assert.DoesNotContain(
            "[ComImport",
            combined,
            StringComparison.Ordinal);
    }

    [Fact]
    public void NativeDropBridge_TracksSurfaceCleanupWithoutWindowHighlight()
    {
        string source = ReadRepositoryFile(
            "src/DeskBox/Views/ContentWidgetWindow.NativeDragDrop.cs");

        Assert.Contains("DragEnterEvent +=", source, StringComparison.Ordinal);
        Assert.Contains("DragOverEvent +=", source, StringComparison.Ordinal);
        Assert.Contains("DragLeaveEvent +=", source, StringComparison.Ordinal);
        Assert.Contains("ObserveNativeDragPointer", source, StringComparison.Ordinal);
        Assert.Contains("ClearDragSessionVisualState", source, StringComparison.Ordinal);
        Assert.DoesNotContain("ClearNativeFileDropHighlight", source, StringComparison.Ordinal);
        Assert.DoesNotContain("SetExclusiveWindowDropTarget", source, StringComparison.Ordinal);
        Assert.Contains("UIElement.DragLeaveEvent", source, StringComparison.Ordinal);
        Assert.Contains("GroupFileDrop_DragLeave", source, StringComparison.Ordinal);
        Assert.Contains("IsPointerOverContentWindow()", source, StringComparison.Ordinal);
        Assert.Contains("Group drag leave cleared tracking", source, StringComparison.Ordinal);
    }

    [Fact]
    public void FileAndStackDrag_GenerateThePackageVisualOnlyAfterTheSynchronousPayload()
    {
        string surface = ReadRepositoryFile("src/DeskBox/Controls/WidgetContents/FileSurfaceContent.xaml.cs");
        string stack = ReadRepositoryFile("src/DeskBox/Controls/WidgetContents/FileSurfaceContent.Win10ShellDrag.cs");
        string handler = MethodBody(surface, "private async void Items_DragStarting(");

        // Common path: the whole payload is built before the handler yields.
        int syncGate = handler.IndexOf("if (TryConfirmDragSourcesWithoutWaiting(paths))", StringComparison.Ordinal);
        int firstAwait = handler.IndexOf("await ", StringComparison.Ordinal);
        Assert.InRange(syncGate, 0, firstAwait - 1);
        string syncBranch = handler[syncGate..firstAwait];
        Assert.Contains("setPreviewFromPackage: true", syncBranch, StringComparison.Ordinal);
        Assert.Contains("return;", syncBranch, StringComparison.Ordinal);

        // SetContentFromDataPackage renders the package at the call, so it must
        // follow TryPrepare inside both payload builders (1.6.2 ordering).
        foreach ((string source, string declaration) in new[]
                 {
                     (surface, "private void PrepareSelectedFileDrag("),
                     (stack, "private void PrepareCollapsedStackXamlDrag("),
                 })
        {
            string body = MethodBody(source, declaration);
            int prepare = body.IndexOf("FileItemDragPackage.TryPrepare(", StringComparison.Ordinal);
            int preview = body.IndexOf("e.DragUI.SetContentFromDataPackage()", StringComparison.Ordinal);
            Assert.True(prepare >= 0, declaration);
            Assert.True(preview > prepare, declaration);
            Assert.Contains("if (setPreviewFromPackage)", body[prepare..preview], StringComparison.Ordinal);
        }

        // Slow path: DragUI is frozen after the first await, so only the
        // already-displayed icon may be chosen, and only before awaiting.
        Assert.DoesNotContain("SetContentFromDataPackage", handler, StringComparison.Ordinal);
        int iconPreview = handler.IndexOf("e.DragUI.SetContentFromBitmapImage(icon)", StringComparison.Ordinal);
        Assert.InRange(iconPreview, syncGate, firstAwait - 1);
        Assert.DoesNotContain(".DragUI.", handler[firstAwait..], StringComparison.Ordinal);
        Assert.Contains("setPreviewFromPackage: false", handler[firstAwait..], StringComparison.Ordinal);
        int unavailable = handler.IndexOf("CancelDrag(\"network-selection-unavailable\")", firstAwait, StringComparison.Ordinal);
        int deferredPrepare = handler.IndexOf("PrepareDragPayload(", firstAwait, StringComparison.Ordinal);
        Assert.InRange(unavailable, firstAwait, deferredPrepare - 1);
    }

    [Fact]
    public void XamlFileDrag_DoesNotInstallASecondShellDragImageSource()
    {
        // WinUI's DragUI owns the outbound visual on the XAML path. A second
        // IDragSourceHelper image on the inner Shell data object outlived the
        // session (stale icon on the next inbound drag) and was upscaled.
        string provider = ReadRepositoryFile("src/DeskBox/Controls/NativeShellFileDragProvider.cs");
        string package = ReadRepositoryFile("src/DeskBox/Controls/FileItemDragPackage.cs");
        Assert.DoesNotContain("Win10DragImageHelper", provider, StringComparison.Ordinal);
        Assert.DoesNotContain("dragImageWindow", provider, StringComparison.Ordinal);
        Assert.DoesNotContain("dragImageWindow", package, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(new[] { @"C:\a.txt", @"C:\b.txt" }, new[] { @"c:\B.TXT", @"C:\a.txt" }, true)]
    [InlineData(new[] { @"C:\a.txt" }, new[] { @"C:\a.txt", @"C:\b.txt" }, false)]
    [InlineData(new string[0], new[] { @"C:\a.txt" }, false)]
    public void PressedDragPathSet_IgnoresOrderAndCase(string[] pressed, string[] dragged, bool expected)
    {
        Assert.Equal(expected, FileSurfaceContent.IsSameDragPathSet(pressed, dragged));
    }

    [Fact]
    public void LocalSourceFallback_ConfirmsOnlyExistingLocalPaths()
    {
        string directory = Path.Combine(Path.GetTempPath(), "DeskBoxDragProbe-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            string file = Path.Combine(directory, "item.txt");
            File.WriteAllText(file, "x");

            Assert.True(FileSurfaceContent.AreConfirmedLocalSourcesPresent([file, directory]));
            Assert.False(FileSurfaceContent.AreConfirmedLocalSourcesPresent([file, Path.Combine(directory, "missing.txt")]));
            Assert.False(FileSurfaceContent.AreConfirmedLocalSourcesPresent([@"\\server\share\item.txt"]));
            Assert.False(FileSurfaceContent.AreConfirmedLocalSourcesPresent([]));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FileDragPreview_ContinuesWhenWinUIRejectsTheVisual(bool rejectPreview)
    {
        int calls = 0;
        FileSurfaceContent.TrySetFileDragPreview(() =>
        {
            calls++;
            if (rejectPreview)
                throw new COMException("Drag already started", unchecked((int)0x800710DD));
        });

        Assert.Equal(1, calls);
    }

    private static string MethodBody(string source, string declaration)
    {
        int start = source.IndexOf(declaration, StringComparison.Ordinal);
        Assert.True(start >= 0, declaration);
        int end = source.IndexOf("\n    }", start, StringComparison.Ordinal);
        Assert.True(end > start, declaration);
        return source[start..end];
    }

    private static string ReadRepositoryFile(string relativePath)
    {
        return File.ReadAllText(TestPaths.FromRepository(relativePath));
    }
}
