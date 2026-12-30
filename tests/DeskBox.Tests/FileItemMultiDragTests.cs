using System.Collections.ObjectModel;
using DeskBox.Controls;
using DeskBox.Controls.WidgetContents;
using DeskBox.Models;
using DeskBox.Services;
using DeskBox.ViewModels;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;

namespace DeskBox.Tests;

public sealed class FileItemMultiDragTests
{
    [Fact]
    public void SourceDragOperations_AdvertiseCopyAndMoveWithoutPreference()
    {
        Assert.Equal(
            DataPackageOperation.Copy | DataPackageOperation.Move,
            FileItemDragPackage.SupportedOperations);
    }

    [Theory]
    [InlineData(SettingsService.ManagedDragOutActionFollowWindows, DataPackageOperation.None)]
    [InlineData(SettingsService.ManagedDragOutActionMove, DataPackageOperation.Move)]
    [InlineData(SettingsService.ManagedDragOutActionCopy, DataPackageOperation.Copy)]
    [InlineData("Nonsense", DataPackageOperation.None)]
    [InlineData(null, DataPackageOperation.None)]
    public void ResolveDragOutPreferredOperation_MapsSettingToPreferredEffect(
        string? action,
        DataPackageOperation expected)
    {
        Assert.Equal(
            expected,
            FileItemDragPackage.ResolveDragOutPreferredOperation(action, isWindows11OrLater: true));
    }

    [Theory]
    // Win11 FollowWindows advertises Copy|Move (0x3 != 0x7) with RequestedOperation=None
    // so WinUI 3 C++ CUIElement::OnDragStarting never hits the 0x7 unset-sentinel trap,
    // while Win10 FollowWindows (Decision A1) collapses to single-bit silent Copy
    // to avoid a multi-effect menu or a rejected zero-effect handoff.
    [InlineData(SettingsService.ManagedDragOutActionFollowWindows, true,
        DataPackageOperation.Copy | DataPackageOperation.Move)]
    [InlineData("Nonsense", true,
        DataPackageOperation.Copy | DataPackageOperation.Move)]
    [InlineData(null, true,
        DataPackageOperation.Copy | DataPackageOperation.Move)]
    [InlineData(SettingsService.ManagedDragOutActionFollowWindows, false,
        DataPackageOperation.Copy)]
    [InlineData("Nonsense", false,
        DataPackageOperation.Copy)]
    [InlineData(null, false,
        DataPackageOperation.Copy)]
    // Decision 1B: Explicit Copy mode advertises Copy|Move (+ Preferred Copy) on
    // Win11 so Explorer defaults to Copy while holding Shift temporarily overrides
    // to Move; Win10 collapses to single-bit Copy to avoid Explorer's #32768 menu.
    [InlineData(SettingsService.ManagedDragOutActionCopy, true,
        DataPackageOperation.Copy | DataPackageOperation.Move)]
    [InlineData(SettingsService.ManagedDragOutActionCopy, false,
        DataPackageOperation.Copy)]
    // Explicit Move mode advertises Copy|Move (+ Preferred Move) on Win11 for
    // copy-only receiver compatibility, and single-bit Move on Win10 to bypass
    // Explorer's multi-effect menu when opted in.
    [InlineData(SettingsService.ManagedDragOutActionMove, true,
        DataPackageOperation.Copy | DataPackageOperation.Move)]
    [InlineData(SettingsService.ManagedDragOutActionMove, false,
        DataPackageOperation.Move)]
    public void ResolveDragOutAllowedOperations_MatchesUnifiedWin10Win11Matrix(
        string? action,
        bool isWindows11OrLater,
        DataPackageOperation expected)
    {
        Assert.Equal(
            expected,
            FileItemDragPackage.ResolveDragOutAllowedOperations(
                action,
                isWindows11OrLater));
    }

    [Fact]
    public void ResolveDragOutAllowedOperations_Win11FullNegotiationAndWin10SilentDefaultCopy()
    {
        foreach (string? action in new[]
                 {
                     SettingsService.ManagedDragOutActionFollowWindows,
                     "Nonsense",
                     null,
                 })
        {
            Assert.Equal(
                FileItemDragPackage.FullFollowWindowsOperations,
                FileItemDragPackage.ResolveDragOutAllowedOperations(
                    action,
                    isWindows11OrLater: true));
            Assert.Equal(
                DataPackageOperation.Copy,
                FileItemDragPackage.ResolveDragOutAllowedOperations(
                    action,
                    isWindows11OrLater: false));
            Assert.Equal(
                DataPackageOperation.None,
                FileItemDragPackage.ResolveDragOutPreferredOperation(action, isWindows11OrLater: true));
            Assert.Equal(
                DataPackageOperation.Copy,
                FileItemDragPackage.ResolveDragOutPreferredOperation(action, isWindows11OrLater: false));
        }

        DataPackageOperation win11CopyDefault =
            FileItemDragPackage.ResolveDragOutAllowedOperations(
                SettingsService.ManagedDragOutActionCopy,
                isWindows11OrLater: true);
        Assert.Equal(FileItemDragPackage.SupportedOperations, win11CopyDefault);
        Assert.Equal(
            DataPackageOperation.Copy,
            FileItemDragPackage.ResolveDragOutPreferredOperation(SettingsService.ManagedDragOutActionCopy));

        DataPackageOperation win10CopyOnly =
            FileItemDragPackage.ResolveDragOutAllowedOperations(
                SettingsService.ManagedDragOutActionCopy,
                isWindows11OrLater: false);
        Assert.Equal(DataPackageOperation.Copy, win10CopyOnly);
        Assert.False(win10CopyOnly.HasFlag(DataPackageOperation.Move));
    }

    [Fact]
    public void Win10DefaultDropOutCopyResolutionNeverEntersFullRemovalWatch()
    {
        // The defense chain for feedback 500 on Win10: the default tier
        // advertises Copy-only, a compliant receiver resolves Copy, and a
        // Copy completion only ever runs the brief existence probe — never
        // the full removal watch — so originals stay and no row is pruned.
        DataPackageOperation allowed =
            FileItemDragPackage.ResolveDragOutAllowedOperations(
                SettingsService.ManagedDragOutActionFollowWindows,
                isWindows11OrLater: false);
        DataPackageOperation resolved = allowed & DataPackageOperation.Copy;

        Assert.Equal(
            FileSurfaceContent.ExternalDragObservation.Brief,
            FileSurfaceContent.ResolveExternalDragObservation(
                resolved,
                hasStorageItems: true,
                handledAsStackMembership: false,
                fromStackPopover: false));
    }

    [Fact]
    public void ExternalDragOutReconcilePath_DeletesNothingItself()
    {
        // DeskBox never deletes a drag-out source: the completion path may
        // only reconcile rows for files the RECEIVER already moved
        // (feedback 500's deletion was performed by WeChat, which is why
        // the file landed in the Recycle Bin rather than vanishing). Pin
        // that the observation method reconciles solely through row
        // removal and contains no Shell/File delete calls of its own.
        string root = FindRepositoryRoot();
        string source = File.ReadAllText(Path.Combine(
            root,
            "src/DeskBox/Controls/WidgetContents/FileSurfaceContent.xaml.cs"));

        int methodStart = source.IndexOf(
            "private async Task ObserveExternalDragOutAsync(",
            StringComparison.Ordinal);
        Assert.True(methodStart >= 0, "ObserveExternalDragOutAsync not found.");
        int methodEnd = source.IndexOf(
            "private void SuppressDesktopDragOutArrivals(",
            StringComparison.Ordinal);
        Assert.True(
            methodEnd > methodStart,
            "Method boundary not found.");
        string method = source[methodStart..methodEnd];

        Assert.Contains("HandleItemsMovedOutAsync", method, StringComparison.Ordinal);
        Assert.DoesNotContain("DeleteEntriesWithShell", method, StringComparison.Ordinal);
        Assert.DoesNotContain("File.Delete", method, StringComparison.Ordinal);
        Assert.DoesNotContain("Directory.Delete", method, StringComparison.Ordinal);
        Assert.DoesNotContain("RecycleBin", method, StringComparison.Ordinal);
    }

    private static string FindRepositoryRoot()
    {
        DirectoryInfo? current = new(AppContext.BaseDirectory);
        while (current is not null)
        {
            if (File.Exists(Path.Combine(
                    current.FullName,
                    "src",
                    "DeskBox",
                    "DeskBox.csproj")))
            {
                return current.FullName;
            }

            current = current.Parent;
        }

        throw new InvalidOperationException("Repository root not found.");
    }
    [Theory]
    [InlineData(true, true, true, false, true)]
    [InlineData(false, true, true, false, false)]
    [InlineData(true, false, true, false, false)]
    [InlineData(true, true, false, false, false)]
    [InlineData(true, true, true, true, false)]
    public void ReleasedSurfaceReorder_OnlyCommitsConfirmedInternalTarget(
        bool reorderActive,
        bool hasLastPosition,
        bool pointerInsideRoot,
        bool hasActiveChildDropTarget,
        bool expected)
    {
        Assert.Equal(
            expected,
            FileSurfaceContent.ShouldCommitReleasedSurfaceReorder(
                reorderActive,
                hasLastPosition,
                pointerInsideRoot,
                hasActiveChildDropTarget));
    }

    [Theory]
    [InlineData(true, 0, true, 1, false, true)]
    [InlineData(true, 3, true, 2, false, true)]
    [InlineData(false, 0, true, 1, false, false)]
    [InlineData(true, -1, true, 1, false, false)]
    [InlineData(true, 0, false, 1, false, false)]
    [InlineData(true, 0, true, 0, false, false)]
    [InlineData(true, 0, true, 1, true, false)]
    public void ReleasedStackPopoverReorder_OnlyCommitsPendingInternalTarget(
        bool dragActive,
        int insertionIndex,
        bool pointerInsideItems,
        int sourcePathCount,
        bool handledAsStackMembership,
        bool expected)
    {
        Assert.Equal(
            expected,
            FileSurfaceContent.ShouldCommitReleasedStackPopoverReorder(
                dragActive,
                insertionIndex,
                pointerInsideItems,
                sourcePathCount,
                handledAsStackMembership));
    }

    [Theory]
    [InlineData(
        DataPackageOperation.Copy | DataPackageOperation.Move |
            DataPackageOperation.Link,
        DataPackageOperation.Move,
        DataPackageOperation.Copy)]
    [InlineData(
        DataPackageOperation.Link,
        DataPackageOperation.Move,
        DataPackageOperation.Link)]
    [InlineData(
        DataPackageOperation.Copy | DataPackageOperation.Move |
            DataPackageOperation.Link,
        DataPackageOperation.Link,
        DataPackageOperation.Link)]
    [InlineData(
        DataPackageOperation.Copy | DataPackageOperation.Move,
        DataPackageOperation.Move,
        DataPackageOperation.Copy)]
    [InlineData(
        DataPackageOperation.Copy | DataPackageOperation.Move,
        DataPackageOperation.None,
        DataPackageOperation.Copy)]
    [InlineData(
        DataPackageOperation.Move,
        DataPackageOperation.None,
        DataPackageOperation.Move)]
    [InlineData(
        DataPackageOperation.None,
        DataPackageOperation.Move,
        DataPackageOperation.Move)]
    [InlineData(
        DataPackageOperation.None,
        DataPackageOperation.None,
        DataPackageOperation.None)]
    public void InternalArrangementFeedback_PrefersLinkThenCopyThenMove(
        DataPackageOperation allowedOperations,
        DataPackageOperation requestedOperation,
        DataPackageOperation expected)
    {
        Assert.Equal(
            expected,
            FileSurfaceContent.ResolveInternalArrangementFeedbackOperation(
                allowedOperations,
                requestedOperation));
    }

    [Theory]
    [InlineData(
        DataPackageOperation.Copy | DataPackageOperation.Move,
        DataPackageOperation.Move)]
    [InlineData(DataPackageOperation.Move, DataPackageOperation.Move)]
    [InlineData(DataPackageOperation.Copy, DataPackageOperation.Copy)]
    [InlineData(DataPackageOperation.None, DataPackageOperation.None)]
    public void InternalMetadataOperation_AnswersOnlyAnOfferedEffect(
        DataPackageOperation allowedOperations,
        DataPackageOperation expected)
    {
        Assert.Equal(
            expected,
            DeskBoxDragData.ResolveInternalMetadataOperation(
                allowedOperations));
    }

    [Fact]
    public void FileAssociationOperation_FallsBackToMoveForSingleEffectInternalDrags()
    {
        var package = new DataPackage();
        package.Properties[DeskBoxDragData.InternalFileDragTokenProperty] =
            DeskBoxDragData.InternalFileDragToken;
        package.Properties[DeskBoxDragData.SourcePathsProperty] =
            new[] { @"E:\DeskBox\one.txt" };
        DataPackageView view = package.GetView();

        // Windows 10 advertises a single Move: todo/quick-capture attach
        // targets must still route the drop.
        Assert.Equal(
            DataPackageOperation.Move,
            DeskBoxDragData.GetFileAssociationOperation(
                view,
                DataPackageOperation.Move));
        Assert.Equal(
            DataPackageOperation.Copy,
            DeskBoxDragData.GetFileAssociationOperation(
                view,
                DataPackageOperation.Copy | DataPackageOperation.Move));
        Assert.Equal(
            DataPackageOperation.Copy,
            DeskBoxDragData.GetFileAssociationOperation(view));
        // External sources keep their negotiated answer.
        Assert.Equal(
            DataPackageOperation.Copy,
            DeskBoxDragData.GetFileAssociationOperation(
                new DataPackage().GetView(),
                DataPackageOperation.Move));
    }

    [Theory]
    [InlineData(DataPackageOperation.Move, DataPackageOperation.Copy, false)]
    [InlineData(DataPackageOperation.Move, DataPackageOperation.Move, true)]
    [InlineData(DataPackageOperation.Move, DataPackageOperation.Copy | DataPackageOperation.Move, false)]
    [InlineData(DataPackageOperation.Copy, DataPackageOperation.Move, false)]
    [InlineData(DataPackageOperation.Copy, DataPackageOperation.Copy, true)]
    [InlineData(DataPackageOperation.Copy, DataPackageOperation.Copy | DataPackageOperation.Move, true)]
    [InlineData(DataPackageOperation.Link, DataPackageOperation.Copy, false)]
    [InlineData(DataPackageOperation.Link, DataPackageOperation.Move, false)]
    [InlineData(DataPackageOperation.Link, DataPackageOperation.Link, true)]
    [InlineData(DataPackageOperation.None, DataPackageOperation.Copy, false)]
    public void InternalFileHover_GlyphMustAgreeWithTheIntendedAction(
        DataPackageOperation intended,
        DataPackageOperation offered,
        bool visible)
    {
        var package = new DataPackage();
        package.Properties[DeskBoxDragData.InternalFileDragTokenProperty] =
            DeskBoxDragData.InternalFileDragToken;
        package.Properties[DeskBoxDragData.SourcePathsProperty] =
            new[] { @"E:\DeskBox\one.txt" };
        DataPackageView view = package.GetView();
        DataPackageOperation transport =
            DeskBoxDragData.ResolveFileDragFeedbackOperation(view, intended, offered);

        Assert.Equal(visible, DeskBoxDragData.ShouldShowFileDragGlyph(intended, transport));
        Assert.True(transport == DataPackageOperation.None || offered.HasFlag(transport));
        if (intended != DataPackageOperation.None && offered.HasFlag(DataPackageOperation.Copy))
        {
            Assert.Equal(DataPackageOperation.Copy, transport);
        }
    }

    [Theory]
    [InlineData(DataPackageOperation.Move)]
    [InlineData(DataPackageOperation.Copy)]
    [InlineData(DataPackageOperation.Link)]
    public void OpeningOrOrganizing_DoesNotSuggestAFileTransfer(DataPackageOperation offered)
    {
        Assert.False(DeskBoxDragData.ShouldShowFileDragGlyph(offered, offered, fileTransfer: false));
        Assert.False(DeskBoxDragData.ShouldShowFileDragGlyph(offered, DataPackageOperation.None));
    }

    [Fact]
    public void FileDragFeedbackOperation_FallsBackToMoveWhenCopyIsNotAdvertised()
    {
        var package = new DataPackage();
        package.Properties[DeskBoxDragData.InternalFileDragTokenProperty] =
            DeskBoxDragData.InternalFileDragToken;
        package.Properties[DeskBoxDragData.SourcePathsProperty] =
            new[] { @"E:\DeskBox\one.txt" };
        DataPackageView view = package.GetView();

        // Internal drag, single-Move advertisement (Windows 10): feedback
        // must answer with the one offered effect or the drop never routes.
        Assert.Equal(
            DataPackageOperation.Move,
            DeskBoxDragData.ResolveFileDragFeedbackOperation(
                view,
                DataPackageOperation.Move,
                DataPackageOperation.Move));
        // The full advertisement and the default argument keep answering
        // Copy so completion never authorizes shell source cleanup.
        Assert.Equal(
            DataPackageOperation.Copy,
            DeskBoxDragData.ResolveFileDragFeedbackOperation(
                view,
                DataPackageOperation.Move));
        Assert.Equal(
            DataPackageOperation.Move,
            DeskBoxDragData.ResolveFileDragFeedbackOperation(
                view,
                DataPackageOperation.Copy,
                DataPackageOperation.Move));
        // Non-internal drags pass their negotiated operation through.
        Assert.Equal(
            DataPackageOperation.Move,
            DeskBoxDragData.ResolveFileDragFeedbackOperation(
                new DataPackage().GetView(),
                DataPackageOperation.Move,
                DataPackageOperation.Move));
    }

    [Theory]
    [InlineData(
        DataPackageOperation.Copy | DataPackageOperation.Move |
            DataPackageOperation.Link,
        DataPackageOperation.Move,
        DataPackageOperation.Copy)]
    [InlineData(
        DataPackageOperation.Link,
        DataPackageOperation.Move,
        DataPackageOperation.Link)]
    [InlineData(
        DataPackageOperation.None,
        DataPackageOperation.Move,
        DataPackageOperation.None)]
    [InlineData(
        DataPackageOperation.Move,
        DataPackageOperation.Move,
        DataPackageOperation.None)]
    [InlineData(
        DataPackageOperation.Copy | DataPackageOperation.Move,
        DataPackageOperation.Move,
        DataPackageOperation.Copy)]
    [InlineData(
        DataPackageOperation.None,
        DataPackageOperation.None,
        DataPackageOperation.None)]
    public void InternalArrangementCompletion_NeverAuthorizesSourceMove(
        DataPackageOperation allowedOperations,
        DataPackageOperation requestedOperation,
        DataPackageOperation expected)
    {
        Assert.Equal(
            expected,
            FileSurfaceContent.ResolveInternalArrangementCompletionOperation(
                allowedOperations,
                requestedOperation));
    }

    [Theory]
    [InlineData(true, "old", "new", false, true)]
    [InlineData(false, "same", "same", false, true)]
    [InlineData(false, "old", "new", true, false)]
    [InlineData(false, "old", null, true, false)]
    [InlineData(false, null, "old", true, false)]
    [InlineData(false, null, null, true, true)]
    [InlineData(false, null, null, false, false)]
    public void DragPayloadCache_IsScopedToDeskBoxDragSession(
        bool sameDataView,
        string? incomingSessionId,
        string? cachedSessionId,
        bool sameLegacyPayload,
        bool expected)
    {
        Assert.Equal(
            expected,
            FileSurfaceContent.CanReuseDragPayloadSnapshot(
                sameDataView,
                incomingSessionId,
                cachedSessionId,
                sameLegacyPayload));
    }

    [Theory]
    [InlineData(DataPackageOperation.Move, true, false, true,
        FileSurfaceContent.ExternalDragObservation.Full)]
    [InlineData(DataPackageOperation.Move, true, false, false,
        FileSurfaceContent.ExternalDragObservation.Full)]
    [InlineData(DataPackageOperation.None, true, false, true,
        FileSurfaceContent.ExternalDragObservation.Full)]
    [InlineData(DataPackageOperation.None, true, false, false,
        FileSurfaceContent.ExternalDragObservation.Full)]
    [InlineData(DataPackageOperation.Copy, true, false, true,
        FileSurfaceContent.ExternalDragObservation.Brief)]
    [InlineData(DataPackageOperation.Copy, true, false, false,
        FileSurfaceContent.ExternalDragObservation.Brief)]
    [InlineData(DataPackageOperation.None, false, false, false,
        FileSurfaceContent.ExternalDragObservation.None)]
    [InlineData(DataPackageOperation.Move, false, false, false,
        FileSurfaceContent.ExternalDragObservation.None)]
    [InlineData(DataPackageOperation.Link, true, false, false,
        FileSurfaceContent.ExternalDragObservation.None)]
    [InlineData(DataPackageOperation.Move, true, true, false,
        FileSurfaceContent.ExternalDragObservation.None)]
    public void ResolveExternalDragObservation_DistinguishesPopoverCancellation(
        DataPackageOperation dropResult,
        bool hasStorageItems,
        bool handledAsStackMembership,
        bool fromStackPopover,
        FileSurfaceContent.ExternalDragObservation expected)
    {
        Assert.Equal(
            expected,
            FileSurfaceContent.ResolveExternalDragObservation(
                dropResult,
                hasStorageItems,
                handledAsStackMembership,
                fromStackPopover));
    }

    [Theory]
    [InlineData(
        DataPackageOperation.Copy,
        DataPackageOperation.Copy | DataPackageOperation.Move,
        "Widget.DragOutTip.AfterCopy")]
    [InlineData(
        DataPackageOperation.Move,
        DataPackageOperation.Copy | DataPackageOperation.Move,
        "Widget.DragOutTip.AfterMove")]
    // Windows 10 collapses the advertisement to a single effect: nothing
    // can be flipped, so the receipt stays a plain statement.
    [InlineData(
        DataPackageOperation.Copy,
        DataPackageOperation.Copy,
        "Widget.DragOutTip.AfterCopy.NoModifiers")]
    [InlineData(
        DataPackageOperation.Copy,
        DataPackageOperation.Move,
        "Widget.DragOutTip.AfterCopy.NoModifiers")]
    [InlineData(
        DataPackageOperation.Move,
        DataPackageOperation.Copy,
        "Widget.DragOutTip.AfterMove.NoModifiers")]
    [InlineData(
        DataPackageOperation.Move,
        DataPackageOperation.Move,
        "Widget.DragOutTip.AfterMove.NoModifiers")]
    // None is an optimized move or a cancel; Link is not a drag-out outcome.
    [InlineData(
        DataPackageOperation.Link,
        DataPackageOperation.Copy | DataPackageOperation.Move,
        null)]
    [InlineData(
        DataPackageOperation.None,
        DataPackageOperation.Copy | DataPackageOperation.Move,
        null)]
    [InlineData(DataPackageOperation.Link, DataPackageOperation.Copy, null)]
    [InlineData(DataPackageOperation.None, DataPackageOperation.Move, null)]
    // An extra advertised bit (Link) does not loosen the Copy+Move rule.
    [InlineData(
        DataPackageOperation.Copy,
        DataPackageOperation.Copy | DataPackageOperation.Move |
            DataPackageOperation.Link,
        "Widget.DragOutTip.AfterCopy")]
    public void GetDragOutResultHintKey_TeachesModifiersOnlyWhenCopyAndMoveAdvertised(
        DataPackageOperation dropResult,
        DataPackageOperation allowedOperations,
        string? expected)
    {
        Assert.Equal(
            expected,
            FileSurfaceContent.GetDragOutResultHintKey(
                dropResult,
                allowedOperations));
    }

    [Theory]
    [InlineData(SettingsService.ManagedDragOutActionMove, false, false)]
    [InlineData(SettingsService.ManagedDragOutActionCopy, false, false)]
    [InlineData(SettingsService.ManagedDragOutActionCopy, true, true)]
    public void GetDragOutResultHintKey_SingleOrProtectedMovelessAdvertisementNeverTeachesMoveModifier(
        string action,
        bool isWindows11OrLater,
        bool isProtectedCopyOnly)
    {
        // Win10 single-effect modes and protected sources (Copy | Link without Move)
        // never advertise Move, so the receipt must never claim Shift/Ctrl could
        // flip between Copy and Move.
        DataPackageOperation allowed =
            FileItemDragPackage.ResolveDragOutAllowedOperations(
                action,
                isWindows11OrLater,
                isProtectedCopyOnly: isProtectedCopyOnly);

        string? copyKey = FileSurfaceContent.GetDragOutResultHintKey(
            DataPackageOperation.Copy,
            allowed);
        string? moveKey = FileSurfaceContent.GetDragOutResultHintKey(
            DataPackageOperation.Move,
            allowed);

        Assert.True(copyKey is null ||
            copyKey.EndsWith(".NoModifiers", StringComparison.Ordinal));
        Assert.True(moveKey is null ||
            moveKey.EndsWith(".NoModifiers", StringComparison.Ordinal));
    }

    [Fact]
    public void GetDragOutResultHintKey_Win11CopyModeAdvertisesCopyAndMoveAndTeachesModifiers()
    {
        DataPackageOperation allowed =
            FileItemDragPackage.ResolveDragOutAllowedOperations(
                SettingsService.ManagedDragOutActionCopy,
                isWindows11OrLater: true,
                isProtectedCopyOnly: false);

        Assert.Equal(FileItemDragPackage.SupportedOperations, allowed);
        Assert.Equal(
            "Widget.DragOutTip.AfterCopy",
            FileSurfaceContent.GetDragOutResultHintKey(DataPackageOperation.Copy, allowed));
        Assert.Equal(
            "Widget.DragOutTip.AfterMove",
            FileSurfaceContent.GetDragOutResultHintKey(DataPackageOperation.Move, allowed));
    }

    [Theory]
    [InlineData(DataPackageOperation.Move, true, 1, 1, DataPackageOperation.None)]
    [InlineData(DataPackageOperation.Move, false, 1, 1, DataPackageOperation.Copy)]
    [InlineData(DataPackageOperation.Move, false, 1, 0, DataPackageOperation.None)]
    [InlineData(DataPackageOperation.Move, false, 2, 1, DataPackageOperation.None)]
    [InlineData(DataPackageOperation.Copy, true, 1, 0, DataPackageOperation.Copy)]
    [InlineData(DataPackageOperation.Link, true, 1, 0, DataPackageOperation.Link)]
    public void ResolveSafeDropCompletionOperation_PreventsSourceCleanupBeforeMove(
        DataPackageOperation requestedOperation,
        bool isDeskBoxFileDrag,
        int requestedMoveCount,
        int completedMoveCount,
        DataPackageOperation expected)
    {
        Assert.Equal(
            expected,
            FileSurfaceContent.ResolveSafeDropCompletionOperation(
                requestedOperation,
                isDeskBoxFileDrag,
                requestedMoveCount,
                completedMoveCount));
    }

    [Fact]
    public void TryMoveStackMemberOverride_ReordersPersistedManualMembers()
    {
        List<string> paths =
        [
            @"E:\DeskBox\my\first.lnk",
            @"E:\DeskBox\my\second.lnk",
            @"E:\DeskBox\my\third.lnk"
        ];

        bool moved = WidgetViewModel.TryMoveStackMemberOverride(
            paths,
            @"E:\DeskBox\my\first.lnk",
            @"E:\DeskBox\my\third.lnk");

        Assert.True(moved);
        Assert.Equal(
        [
            @"E:\DeskBox\my\second.lnk",
            @"E:\DeskBox\my\third.lnk",
            @"E:\DeskBox\my\first.lnk"
        ], paths);
    }

    [Fact]
    public void TryMoveStackMemberOverrides_MovesSelectionAsOneStableBlock()
    {
        List<string> paths =
        [
            @"E:\DeskBox\first.lnk",
            @"E:\DeskBox\second.lnk",
            @"E:\DeskBox\third.lnk",
            @"E:\DeskBox\fourth.lnk"
        ];

        bool moved = WidgetViewModel.TryMoveStackMemberOverrides(
            paths,
            [
                @"E:\DeskBox\first.lnk",
                @"E:\DeskBox\third.lnk"
            ],
            insertionIndex: 4);

        Assert.True(moved);
        Assert.Equal(
        [
            @"E:\DeskBox\second.lnk",
            @"E:\DeskBox\fourth.lnk",
            @"E:\DeskBox\first.lnk",
            @"E:\DeskBox\third.lnk"
        ], paths);
    }

    [Fact]
    public void TryMoveStackMemberOverrides_DoesNotMutateEquivalentDrop()
    {
        List<string> paths =
        [
            @"E:\DeskBox\first.lnk",
            @"E:\DeskBox\second.lnk",
            @"E:\DeskBox\third.lnk"
        ];

        bool moved = WidgetViewModel.TryMoveStackMemberOverrides(
            paths,
            [@"E:\DeskBox\second.lnk"],
            insertionIndex: 2);

        Assert.False(moved);
        Assert.Equal(
        [
            @"E:\DeskBox\first.lnk",
            @"E:\DeskBox\second.lnk",
            @"E:\DeskBox\third.lnk"
        ], paths);
    }

    [Fact]
    public void ResolveDraggedItems_UsesFullSelectionWhenEventOnlyContainsAnchor()
    {
        WidgetItem first = CreateItem("first.txt");
        WidgetItem second = CreateItem("second.txt");
        WidgetItem third = CreateItem("third.txt");

        IReadOnlyList<WidgetItem> resolved = FileItemDragPackage.ResolveDraggedItems(
            [second],
            [first, second, third]);

        Assert.Equal([first, second, third], resolved);
    }

    [Fact]
    public void ResolveDraggedItems_DoesNotBorrowUnrelatedSelection()
    {
        WidgetItem dragged = CreateItem("dragged.txt");
        WidgetItem selectedFirst = CreateItem("selected-first.txt");
        WidgetItem selectedSecond = CreateItem("selected-second.txt");

        IReadOnlyList<WidgetItem> resolved = FileItemDragPackage.ResolveDraggedItems(
            [dragged],
            [selectedFirst, selectedSecond]);

        Assert.Equal([dragged], resolved);
    }

    [Fact]
    public void TryPrepare_WritesEveryResolvedPathToInternalDragPayload()
    {
        string tempDirectory = Path.Combine(
            Path.GetTempPath(),
            "DeskBox.Tests",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDirectory);
        string firstPath = Path.Combine(tempDirectory, "first.txt");
        string secondPath = Path.Combine(tempDirectory, "second.txt");
        File.WriteAllText(firstPath, "first");
        File.WriteAllText(secondPath, "second");

        try
        {
            WidgetItem first = CreateItem(firstPath);
            WidgetItem second = CreateItem(secondPath);
            var dataPackage = new DataPackage();

            bool prepared = FileItemDragPackage.TryPrepare(
                dataPackage,
                [first, second],
                "source-widget",
                _ => Array.Empty<IStorageItem>(),
                paths => paths.Count.ToString(),
                out FileItemDragPackageResult result);

            Assert.True(prepared);
            Assert.Equal([firstPath, secondPath], result.SourcePaths);
            Assert.True(result.UsesNativeShellDataObject);
            Assert.Equal(DataPackageOperation.None, dataPackage.GetView().RequestedOperation);
            // Chromium maps CF_UNICODETEXT to text/plain + text/uri-list and
            // Electron drop zones then stop treating the drag as files.
            Assert.False(dataPackage.GetView().Contains(StandardDataFormats.Text));
            Assert.True(dataPackage.Properties.TryGetValue(
                DeskBoxDragData.SourcePathsProperty,
                out object? payload));
            Assert.Equal([firstPath, secondPath], Assert.IsType<string[]>(payload));
        }
        finally
        {
            Directory.Delete(tempDirectory, recursive: true);
        }
    }

    [Fact]
    public void TryPrepare_ShortcutDragRequestsNoPreferredOperation()
    {
        string tempDirectory = Path.Combine(
            Path.GetTempPath(),
            "DeskBox.Tests",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDirectory);
        string shortcutPath = Path.Combine(tempDirectory, "Managed app.lnk");
        File.WriteAllBytes(shortcutPath, [0x4C, 0x00, 0x00, 0x00]);

        try
        {
            var dataPackage = new DataPackage();

            bool prepared = FileItemDragPackage.TryPrepare(
                dataPackage,
                [CreateItem(shortcutPath)],
                "source-widget",
                _ => Array.Empty<IStorageItem>(),
                paths => paths.Count.ToString(),
                out _);

            Assert.True(prepared);
            Assert.Equal(
                DataPackageOperation.None,
                dataPackage.GetView().RequestedOperation);
        }
        finally
        {
            Directory.Delete(tempDirectory, recursive: true);
        }
    }

    [Theory]
    [InlineData(true, 0, false)]
    [InlineData(false, 0, true)]
    [InlineData(false, 1, false)]
    public void EmptyState_TracksSourceItemsWithoutWaitingForStackProjection(
        bool isLoading,
        int sourceItemCount,
        bool expected)
    {
        Assert.Equal(
            expected,
            FileSurfaceContent.ShouldShowEmptyState(
                isLoading,
                sourceItemCount));
    }

    [Fact]
    public void EmptyStateTitle_UsesExplorerFolderEmptyNormallyAndElevatedWarningWhenAboveShell()
    {
        LocalizationService zhCn = TestServices.CreateLocalizationService(SettingsService.LanguageChinese);
        Assert.Equal("此文件夹为空。", WidgetViewModel.ResolveEmptyStateTitle(zhCn, isElevatedAboveShell: false));
        Assert.Equal("无法访问此文件夹。", WidgetViewModel.ResolveEmptyStateTitle(zhCn, false, folderUnavailable: true));
        Assert.Equal("无法访问此文件夹。", WidgetViewModel.ResolveEmptyStateTitle(zhCn, true, folderUnavailable: true));
        Assert.Equal(
            zhCn.T("Widget.Empty.ElevatedWarning"),
            WidgetViewModel.ResolveEmptyStateTitle(zhCn, isElevatedAboveShell: true));

        LocalizationService enUs = TestServices.CreateLocalizationService(SettingsService.LanguageEnglish);
        Assert.Equal("This folder is empty.", WidgetViewModel.ResolveEmptyStateTitle(enUs, isElevatedAboveShell: false));
        Assert.Equal(
            enUs.T("Widget.Empty.ElevatedWarning"),
            WidgetViewModel.ResolveEmptyStateTitle(enUs, isElevatedAboveShell: true));
    }

    [Fact]
    public void TryMoveDisplayUnitOverrides_MovesSelectionAsOneStableBlock()
    {
        List<string> order =
        [
            "Item:E:\\DESKBOX\\FIRST.TXT",
            "Item:E:\\DESKBOX\\SECOND.TXT",
            "Item:E:\\DESKBOX\\THIRD.TXT",
            "Item:E:\\DESKBOX\\FOURTH.TXT"
        ];

        bool moved = WidgetViewModel.TryMoveDisplayUnitOverrides(
            order,
            [
                "Item:E:\\DESKBOX\\FIRST.TXT",
                "Item:E:\\DESKBOX\\THIRD.TXT"
            ],
            targetPosition: 2);

        Assert.True(moved);
        Assert.Equal(
        [
            "Item:E:\\DESKBOX\\SECOND.TXT",
            "Item:E:\\DESKBOX\\FOURTH.TXT",
            "Item:E:\\DESKBOX\\FIRST.TXT",
            "Item:E:\\DESKBOX\\THIRD.TXT"
        ], order);
    }

    [Fact]
    public void TryMoveDisplayUnitOverrides_DoesNotMutateEquivalentDrop()
    {
        List<string> order =
        [
            "Item:E:\\DESKBOX\\FIRST.TXT",
            "Item:E:\\DESKBOX\\SECOND.TXT",
            "Item:E:\\DESKBOX\\THIRD.TXT"
        ];

        // second+third already sit behind exactly one non-moving unit.
        bool moved = WidgetViewModel.TryMoveDisplayUnitOverrides(
            order,
            [
                "Item:E:\\DESKBOX\\SECOND.TXT",
                "Item:E:\\DESKBOX\\THIRD.TXT"
            ],
            targetPosition: 1);

        Assert.False(moved);
        Assert.Equal(
        [
            "Item:E:\\DESKBOX\\FIRST.TXT",
            "Item:E:\\DESKBOX\\SECOND.TXT",
            "Item:E:\\DESKBOX\\THIRD.TXT"
        ], order);
    }

    [Fact]
    public void TryMoveDisplayUnitOverrides_IgnoresKeysMissingFromOrder()
    {
        List<string> order =
        [
            "Item:E:\\DESKBOX\\FIRST.TXT",
            "Item:E:\\DESKBOX\\SECOND.TXT"
        ];

        bool moved = WidgetViewModel.TryMoveDisplayUnitOverrides(
            order,
            ["Item:E:\\DESKBOX\\ABSENT.TXT"],
            targetPosition: 0);

        Assert.False(moved);
        Assert.Equal(
        [
            "Item:E:\\DESKBOX\\FIRST.TXT",
            "Item:E:\\DESKBOX\\SECOND.TXT"
        ], order);
    }

    [Fact]
    public void TryComputeItemBlockReorder_CompensatesMovingItemsBeforeTarget()
    {
        WidgetItem first = CreateItem("first.txt");
        WidgetItem second = CreateItem("second.txt");
        WidgetItem third = CreateItem("third.txt");
        WidgetItem fourth = CreateItem("fourth.txt");
        WidgetItem fifth = CreateItem("fifth.txt");
        List<WidgetItem> items = [first, second, third, fourth, fifth];

        // Dragging first+third onto the slot before fifth: two moving items
        // sit ahead of the drop target, so the block lands at index 2.
        bool moved = WidgetViewModel.TryComputeItemBlockReorder(
            items,
            [first, third],
            targetIndex: 4,
            out int insertionIndex);

        Assert.True(moved);
        Assert.Equal(2, insertionIndex);
    }

    [Fact]
    public void TryComputeItemBlockReorder_ClampsToTrailingRange()
    {
        WidgetItem first = CreateItem("first.txt");
        WidgetItem second = CreateItem("second.txt");
        WidgetItem third = CreateItem("third.txt");
        WidgetItem fourth = CreateItem("fourth.txt");
        List<WidgetItem> items = [first, second, third, fourth];

        bool moved = WidgetViewModel.TryComputeItemBlockReorder(
            items,
            [first, fourth],
            targetIndex: 4,
            out int insertionIndex);

        Assert.True(moved);
        Assert.Equal(2, insertionIndex);
    }

    [Fact]
    public void TryComputeItemBlockReorder_ReturnsFalseForEquivalentDrop()
    {
        WidgetItem first = CreateItem("first.txt");
        WidgetItem second = CreateItem("second.txt");
        WidgetItem third = CreateItem("third.txt");
        List<WidgetItem> items = [first, second, third];

        bool moved = WidgetViewModel.TryComputeItemBlockReorder(
            items,
            [first, second],
            targetIndex: 2,
            out int insertionIndex);

        Assert.False(moved);
        Assert.Equal(0, insertionIndex);
    }

    // The compute→apply pipeline MoveItemsForReorder runs, pinned on the
    // FINAL order (the index-only tests above could not see the application
    // loop: between 1.5.8 and 1.5.9 every downward drop landed wrong —
    // single items one slot past the insertion line, multi-selections
    // scattered — while these tests' predecessors stayed green).
    private static List<string> ApplyFlatBlockReorder(
        ObservableCollection<WidgetItem> items,
        WidgetItem[] draggedItems,
        int targetIndex)
    {
        bool moved = WidgetViewModel.TryComputeItemBlockReorder(
            items,
            draggedItems,
            targetIndex,
            out int insertionIndex);
        if (moved)
        {
            WidgetViewModel.ApplyItemBlockReorder(
                items,
                draggedItems,
                insertionIndex);
        }

        Assert.True(moved);
        return items.Select(item => item.Path).ToList();
    }

    [Fact]
    public void FlatBlockReorder_SingleItemLandsOnInsertionLine_Downward()
    {
        WidgetItem first = CreateItem("first.txt");
        WidgetItem second = CreateItem("second.txt");
        WidgetItem third = CreateItem("third.txt");
        WidgetItem fourth = CreateItem("fourth.txt");
        ObservableCollection<WidgetItem> items = [first, second, third, fourth];

        // Insertion line before fourth: first must land between third and
        // fourth, not appended after fourth.
        List<string> order = ApplyFlatBlockReorder(items, [first], targetIndex: 3);

        Assert.Equal(
        [
            "second.txt",
            "third.txt",
            "first.txt",
            "fourth.txt"
        ], order);
    }

    [Fact]
    public void FlatBlockReorder_SingleItemLandsOnInsertionLine_Upward()
    {
        WidgetItem first = CreateItem("first.txt");
        WidgetItem second = CreateItem("second.txt");
        WidgetItem third = CreateItem("third.txt");
        ObservableCollection<WidgetItem> items = [first, second, third];

        List<string> order = ApplyFlatBlockReorder(items, [third], targetIndex: 0);

        Assert.Equal(
        [
            "third.txt",
            "first.txt",
            "second.txt"
        ], order);
    }

    [Fact]
    public void FlatBlockReorder_SingleItemAppendsPastLastRealizedItem()
    {
        WidgetItem first = CreateItem("first.txt");
        WidgetItem second = CreateItem("second.txt");
        WidgetItem third = CreateItem("third.txt");
        ObservableCollection<WidgetItem> items = [first, second, third];

        List<string> order = ApplyFlatBlockReorder(items, [first], targetIndex: 3);

        Assert.Equal(
        [
            "second.txt",
            "third.txt",
            "first.txt"
        ], order);
    }

    [Fact]
    public void FlatBlockReorder_BlockLandsContiguousBeforeTarget()
    {
        WidgetItem first = CreateItem("first.txt");
        WidgetItem second = CreateItem("second.txt");
        WidgetItem third = CreateItem("third.txt");
        WidgetItem fourth = CreateItem("fourth.txt");
        WidgetItem fifth = CreateItem("fifth.txt");
        ObservableCollection<WidgetItem> items = [first, second, third, fourth, fifth];

        // Same shape as TryComputeItemBlockReorder_CompensatesMovingItemsBeforeTarget:
        // dragging first+third onto the slot before fifth must land the block
        // at index 2 — contiguous, in display order, before fifth.
        List<string> order = ApplyFlatBlockReorder(
            items,
            [first, third],
            targetIndex: 4);

        Assert.Equal(
        [
            "second.txt",
            "fourth.txt",
            "first.txt",
            "third.txt",
            "fifth.txt"
        ], order);
    }

    [Fact]
    public void FlatBlockReorder_BlockMovesUpwardContiguous()
    {
        WidgetItem first = CreateItem("first.txt");
        WidgetItem second = CreateItem("second.txt");
        WidgetItem third = CreateItem("third.txt");
        WidgetItem fourth = CreateItem("fourth.txt");
        ObservableCollection<WidgetItem> items = [first, second, third, fourth];

        List<string> order = ApplyFlatBlockReorder(
            items,
            [third, fourth],
            targetIndex: 0);

        Assert.Equal(
        [
            "third.txt",
            "fourth.txt",
            "first.txt",
            "second.txt"
        ], order);
    }

    [Fact]
    public void FlatBlockReorder_StraddledDropKeepsRelativeBlockOrder()
    {
        WidgetItem first = CreateItem("first.txt");
        WidgetItem second = CreateItem("second.txt");
        WidgetItem third = CreateItem("third.txt");
        ObservableCollection<WidgetItem> items = [first, second, third];

        // Insertion line before third while first is also dragged: the block
        // keeps its relative order (first stays ahead of third).
        List<string> order = ApplyFlatBlockReorder(
            items,
            [first, third],
            targetIndex: 2);

        Assert.Equal(
        [
            "second.txt",
            "first.txt",
            "third.txt"
        ], order);
    }

    private static WidgetItem CreateItem(string path) => new()
    {
        Name = path,
        Path = path
    };

    [Fact]
    public void TryPreparePaths_LeavesThePackageUnstampedForExternalHosts()
    {
        // Search drag-out shares this payload core but must not stamp DeskBox
        // origin markers: a stamped package makes in-app drop targets treat
        // the drag as a widget-internal association instead of an external
        // file transfer (see DeskBoxDragData.IsInternalFileDrag).
        string tempDirectory = Path.Combine(
            Path.GetTempPath(),
            "DeskBox.Tests",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDirectory);
        string filePath = Path.Combine(tempDirectory, "search-result.txt");
        File.WriteAllText(filePath, "payload");

        try
        {
            var dataPackage = new DataPackage();

            bool prepared = FileItemDragPackage.TryPreparePaths(
                dataPackage,
                [filePath],
                _ => Array.Empty<IStorageItem>(),
                paths => paths.Count.ToString(),
                "search",
                out FileItemDragPackageResult result);

            Assert.True(prepared);
            Assert.True(result.UsesNativeShellDataObject);
            Assert.Equal([filePath], result.SourcePaths);
            Assert.False(dataPackage.Properties.ContainsKey(
                DeskBoxDragData.SourceWidgetIdProperty));
            Assert.False(dataPackage.Properties.ContainsKey(
                DeskBoxDragData.SourcePathsProperty));
            Assert.False(dataPackage.Properties.ContainsKey(
                DeskBoxDragData.InternalFileDragTokenProperty));
            Assert.Equal(
                DataPackageOperation.None,
                dataPackage.GetView().RequestedOperation);
            Assert.False(dataPackage.GetView().Contains(StandardDataFormats.Text));
        }
        finally
        {
            Directory.Delete(tempDirectory, recursive: true);
        }
    }

    [Fact]
    public void TryPreparePaths_RejectsEmptyAndBlankPathLists()
    {
        Assert.False(FileItemDragPackage.TryPreparePaths(
            new DataPackage(),
            Array.Empty<string>(),
            _ => Array.Empty<IStorageItem>(),
            _ => "title",
            "search",
            out _));

        Assert.False(FileItemDragPackage.TryPreparePaths(
            new DataPackage(),
            ["", " ", null!],
            _ => Array.Empty<IStorageItem>(),
            _ => "title",
            "search",
            out _));
    }

    [Fact]
    public void TryPreparePaths_NormalizesAndDeDuplicatesCaseInsensitively()
    {
        string tempDirectory = Path.Combine(
            Path.GetTempPath(),
            "DeskBox.Tests",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDirectory);
        string firstPath = Path.Combine(tempDirectory, "first.txt");
        string secondPath = Path.Combine(tempDirectory, "second.txt");
        File.WriteAllText(firstPath, "first");
        File.WriteAllText(secondPath, "second");

        try
        {
            bool prepared = FileItemDragPackage.TryPreparePaths(
                new DataPackage(),
                // Same file three ways: exact, upper-cased, and duplicated.
                [firstPath, firstPath.ToUpperInvariant(), firstPath],
                _ => Array.Empty<IStorageItem>(),
                paths => paths.Count.ToString(),
                "search",
                out FileItemDragPackageResult result);

            Assert.True(prepared);
            Assert.Equal([firstPath], result.SourcePaths);
        }
        finally
        {
            Directory.Delete(tempDirectory, recursive: true);
        }
    }

    [Fact]
    public void ResolveElevatedOutboundDropIntent_Win11CopyDefaultAllowsShiftOverrideToMove_UnlessProtected()
    {
        Assert.Equal(
            DeskBox.Helpers.FileDropIntent.Copy,
            FileSurfaceContent.ResolveElevatedOutboundDropIntent(
                SettingsService.ManagedDragOutActionCopy,
                sameVolume: true,
                controlDown: false,
                shiftDown: false,
                altDown: false));
        Assert.Equal(
            DeskBox.Helpers.FileDropIntent.Move,
            FileSurfaceContent.ResolveElevatedOutboundDropIntent(
                SettingsService.ManagedDragOutActionCopy,
                sameVolume: true,
                controlDown: false,
                shiftDown: true,
                altDown: false));
        Assert.Equal(
            DeskBox.Helpers.FileDropIntent.Shortcut,
            FileSurfaceContent.ResolveElevatedOutboundDropIntent(
                SettingsService.ManagedDragOutActionCopy,
                sameVolume: true,
                controlDown: false,
                shiftDown: false,
                altDown: true));

        string internalCacheFile = Path.Combine(
            DeskBox.Services.DeskBoxDataPathService.Current.DataDirectory,
            "attachments",
            "note.png");
        Assert.True(DeskBox.Platform.DriveMediaInterop.IsProtectedDragOutSource([internalCacheFile]));
        Assert.Equal(
            DeskBox.Helpers.FileDropIntent.Copy,
            FileSurfaceContent.ResolveElevatedOutboundDropIntent(
                SettingsService.ManagedDragOutActionMove,
                sameVolume: true,
                controlDown: false,
                shiftDown: false,
                altDown: false,
                sourcePaths: [internalCacheFile]));
        Assert.Equal(
            DeskBox.Helpers.FileDropIntent.None,
            FileSurfaceContent.ResolveElevatedOutboundDropIntent(
                SettingsService.ManagedDragOutActionCopy,
                sameVolume: true,
                controlDown: false,
                shiftDown: true,
                altDown: false,
                sourcePaths: [internalCacheFile]));
    }
}
