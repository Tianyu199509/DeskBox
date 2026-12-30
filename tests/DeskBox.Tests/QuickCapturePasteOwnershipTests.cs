using DeskBox.Controls;
using DeskBox.Helpers;
using DeskBox.Models;
using DeskBox.Services;
using Windows.System;

namespace DeskBox.Tests;

public sealed class QuickCapturePasteOwnershipTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("DeskBox-PasteRegression-");
    private readonly List<DroppedFilePath> _draft = [];
    private QuickCaptureService Service() => new(new QuickCaptureStore(Path.Combine(_root.FullName, "notes")));

    public void Dispose()
    {
        QuickCapturePaste.Release(_draft);
        _root.Delete(true);
    }

    [Fact]
    public async Task DelayedVirtualClipboardFileSurvivesBatchDisposalAndCommitsWithBody()
    {
        var batchRoot = _root.CreateSubdirectory("batch").FullName;
        string path = Path.Combine(batchRoot, $"capture-{Guid.NewGuid():N}.png");
        byte[] bytes = [1, 2, 3, 4];
        await File.WriteAllBytesAsync(path, bytes);
        using (var batch = new DroppedFileBatch(
                   [new(path, "image.png", true, DroppedItemOriginKind.MaterializedVirtualStream)], batchRoot, 0))
            Assert.True(await QuickCapturePaste.AppendToDraftAsync(_draft, batch.Files, null, () => true));

        var pending = Assert.Single(_draft);
        Assert.False(File.Exists(path));
        Assert.NotEqual(path, pending.Path);
        Assert.Equal(bytes, await File.ReadAllBytesAsync(pending.Path));
        var result = await Service().AddComposedItemAsync(null, "caption", QuickCaptureAppearancePreset.Default,
            TextContentFormat.Markdown, false, _draft, false);
        Assert.True(result.Saved);
        QuickCapturePaste.Release(_draft);
        Assert.False(File.Exists(pending.Path));
        var saved = Assert.Single((await Service().GetDataAsync()).Items);
        Assert.Equal("caption", saved.Body);
        Assert.Equal(bytes, await File.ReadAllBytesAsync(Assert.Single(saved.Attachments).FilePath));
    }

    [Fact]
    public async Task SwitchingDraftDuringStagingLeavesBothDraftAndProviderUntouched()
    {
        string original = Path.Combine(_root.FullName, Guid.NewGuid().ToString("N") + ".png");
        await File.WriteAllTextAsync(original, "original");
        string staged = Path.Combine(DeskBox.Platform.QuickCapturePasteFile.DirectoryPath, Path.GetFileName(original));
        int checks = 0;
        Assert.False(await QuickCapturePaste.AppendToDraftAsync(_draft,
            [new(original, "attachment", true, DroppedItemOriginKind.MaterializedVirtualStream)],
            null, () => ++checks <= 2));
        Assert.True(checks >= 3);
        Assert.Empty(_draft);
        Assert.Equal("original", await File.ReadAllTextAsync(original));
        Assert.False(File.Exists(staged));
    }

    [Fact]
    public async Task OneFailedAttachmentRollsBackOnlyCopiesOfThatPaste()
    {
        string original = Path.Combine(_root.FullName, Guid.NewGuid().ToString("N") + ".txt");
        await File.WriteAllTextAsync(original, "keep");
        _draft.Add(new(original, "original", false));
        await Assert.ThrowsAnyAsync<IOException>(() => QuickCapturePaste.AppendToDraftAsync(
            _draft, [new(original, "copy", true), new(original + ".missing", "missing", true)], null, () => true));
        Assert.Equal(original, Assert.Single(_draft).Path);
        Assert.False(File.Exists(Path.Combine(DeskBox.Platform.QuickCapturePasteFile.DirectoryPath, Path.GetFileName(original))));
        QuickCapturePaste.Release(_draft);
        Assert.Equal("keep", await File.ReadAllTextAsync(original));
    }

    [Fact]
    public async Task SameNameConcurrentPastesCannotOverwriteOneAnother()
    {
        string name = Guid.NewGuid().ToString("N") + ".png";
        var files = await Task.WhenAll(Enumerable.Range(0, 5).Select(async i =>
        {
            string source = Path.Combine(_root.CreateSubdirectory(i.ToString()).FullName, name);
            await File.WriteAllTextAsync(source, i.ToString());
            return await QuickCapturePaste.StageFileAsync(new(source, name, true));
        }));
        _draft.AddRange(files);
        Assert.Equal(5, files.Select(item => item.Path).Distinct(StringComparer.OrdinalIgnoreCase).Count());
        for (int i = 0; i < files.Length; i++)
            Assert.Equal(i.ToString(), await File.ReadAllTextAsync(files[i].Path));
    }

    [Fact]
    public async Task ReusedPastePathCannotBeImportedOrDeleted()
    {
        Assert.True(await QuickCapturePaste.AppendToDraftAsync(_draft, [], [5, 6, 7], () => true));
        var file = Assert.Single(_draft);
        File.Move(file.Path, Path.Combine(_root.FullName, "prior.png"));
        await File.WriteAllTextAsync(file.Path, "replacement");
        try
        {
            await Assert.ThrowsAnyAsync<IOException>(() => Service().AddComposedItemAsync(null, "body",
                QuickCaptureAppearancePreset.Default, TextContentFormat.PlainText, false, _draft, false));
            Assert.Empty((await Service().GetDataAsync()).Items);
            QuickCapturePaste.Release(_draft);
            Assert.Equal("replacement", await File.ReadAllTextAsync(file.Path));
        }
        finally { File.Delete(file.Path); }
    }

    [Fact]
    public async Task ForcedCopyFlagNeverAuthorizesDeletionInsidePasteDirectory()
    {
        string root = Directory.CreateDirectory(DeskBox.Platform.QuickCapturePasteFile.DirectoryPath).FullName;
        string original = Path.Combine(root, Guid.NewGuid().ToString("N") + ".png");
        await File.WriteAllTextAsync(original, "user");
        try
        {
            _draft.Add(new(original, "user file", true));
            Assert.True(await QuickCapturePaste.AppendToDraftAsync(_draft, [], [9, 8, 7], () => true));
            string created = _draft[1].Path;
            Assert.Equal(1, QuickCapturePaste.Remove(_draft, created));
            Assert.False(File.Exists(created));
            QuickCapturePaste.Release(_draft);
            Assert.Equal("user", await File.ReadAllTextAsync(original));
        }
        finally { File.Delete(original); }
    }

    [Fact]
    public void StaleSelectionCannotApplyToAnotherNoteOrLaterEdit()
    {
        var before = new EditorPasteSelection(1, 15, 0, 3, "abc");
        Assert.NotEqual(before, before with { Session = 2 });
        Assert.NotEqual(before, before with { Revision = 16 });
        Assert.NotEqual(before, before with { Start = 1 });
        Assert.NotEqual(before, before with { SelectedText = "xyz" });
    }

    [Fact]
    public void OtherEditorDoesNotDisableQuickAddButLocalCommitKeyIsProtected()
    {
        var input = new EditorCompositionSession();
        ImeCompositionGuard.ResetForTest();
        try
        {
            ImeCompositionGuard.NotifyCompositionStarted();
            Assert.False(input.Ignores(VirtualKey.Enter, VirtualKey.Enter, 500));
            input.Begin();
            Assert.True(input.Ignores(VirtualKey.Enter, VirtualKey.Enter, 500));
            Assert.True(input.Finish(true, 510));
            Assert.True(input.Ignores(VirtualKey.Enter, VirtualKey.Enter, 520));
            Assert.False(input.Ignores(VirtualKey.Enter, VirtualKey.Enter, 610));
            Assert.True(input.Ignores(VirtualKey.Enter, (VirtualKey)229, 620));
            input.Begin();
            Assert.True(input.Finish(false, 630));
            Assert.False(input.Ignores(VirtualKey.Enter, VirtualKey.Enter, 631));
            Assert.False(input.Finish(true, 632));
            Assert.False(input.Active);
            Assert.True(ImeCompositionGuard.IsActivelyComposing());
        }
        finally { ImeCompositionGuard.ResetForTest(); }
    }
}
