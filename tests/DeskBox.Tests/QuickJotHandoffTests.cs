using DeskBox.Models;
using DeskBox.Platform;
using DeskBox.Services;

namespace DeskBox.Tests;

public sealed class QuickJotHandoffTests
{
    [Theory]
    [InlineData(10, 0, true, 100, 7, true)]
    [InlineData(30, 0, true, 100, 7, false)]
    [InlineData(0, 0, true, 100, 7, false)]
    [InlineData(10, 30, true, 100, 7, false)]
    [InlineData(10, 20, true, 100, 7, false)]
    [InlineData(10, 0, false, 100, 7, false)]
    [InlineData(10, 0, true, 200, 7, false)]
    [InlineData(10, 0, true, 100, 8, false)]
    public void ReturnFocusRequiresSuccessfulCloseAndBothSidesUnchanged(
        int before, int after, bool closed, int pid, int thread, bool expected)
    {
        var original = new QuickJotFocusReturn(20, 100, 7);
        Assert.Equal(expected, original.CanRestore(10, before, after, closed,
            new(20, (uint)pid, (uint)thread), true, false, false, true));
    }

    [Theory]
    [InlineData(false, false, false, true)]
    [InlineData(true, true, false, true)]
    [InlineData(true, false, true, true)]
    [InlineData(true, false, false, false)]
    public void IneligibleForegroundCannotBeRestored(bool visible, bool minimized, bool cloaked, bool current)
    {
        var original = new QuickJotFocusReturn(20, 100, 7);
        Assert.False(original.CanRestore(10, 10, 0, true, original, visible, minimized, cloaked, current));
    }

    [Fact]
    public async Task TerminalWriteFailurePreservesBodyAndCopiesOnlyOwnedPasteFiles()
    {
        var root = Directory.CreateTempSubdirectory("DeskBox-Jot-");
        var files = new List<DroppedFilePath>();
        try
        {
            string original = Path.Combine(root.FullName, "source.txt");
            await File.WriteAllTextAsync(original, "private");
            files.Add(new(original, "source", false));
            Assert.True(await QuickCapturePaste.AppendToDraftAsync(files, [], [1, 2, 3], () => true));
            string blocked = Path.Combine(root.FullName, "not-a-directory");
            File.WriteAllText(blocked, "keep");
            await Assert.ThrowsAnyAsync<IOException>(() => QuickJotRecovery.PreserveAsync(
                blocked, "caption", TextContentFormat.Markdown, files));
            Assert.True(File.Exists(files[1].Path));
            var kept = await QuickJotRecovery.PreserveAsync(root.FullName, "第一行\n\nSecond line",
                TextContentFormat.Markdown, files);
            Assert.Equal("第一行\n\nSecond line", await File.ReadAllTextAsync(Path.Combine(kept, "note.md")));
            Assert.Equal(original, await File.ReadAllTextAsync(Path.Combine(kept, "links.txt")));
            Assert.Equal("private", await File.ReadAllTextAsync(original));
            Assert.Equal(new byte[] { 1, 2, 3 }, await File.ReadAllBytesAsync(Assert.Single(Directory.GetFiles(kept, "*.png"))));
            Assert.False(File.Exists(files[1].Path));
            Assert.Empty(Directory.GetFiles(kept, "source.txt"));
        }
        finally
        {
            QuickCapturePaste.Release(files);
            root.Delete(true);
        }
    }

    [Theory]
    [InlineData("success")]
    [InlineData("exception")]
    [InlineData("declined")]
    public async Task HibernateJoinsFirstCreationOrRetriesFailureExactlyOnce(string outcome)
    {
        var session = new QuickCaptureDraftCommit();
        var pending = new TaskCompletionSource<QuickCaptureWriteResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        int attempts = 0;
        var saved = new QuickCaptureWriteResult(true, false, new QuickCaptureItem { Id = "one", Body = "draft" });
        Task<QuickCaptureWriteResult> Submit() => session.SaveAsync(session.Capture(), "draft",
            QuickCaptureAppearancePreset.Default, TextContentFormat.PlainText,
            () => ++attempts == 1 ? pending.Task : Task.FromResult(saved), _ => throw new InvalidOperationException());
        var editor = Submit();
        var hibernating = Submit();
        var restored = Submit();
        Assert.True(session.HasClaim);
        Assert.Equal(1, attempts);
        Assert.False(hibernating.IsCompleted);
        if (outcome == "exception")
        {
            pending.SetException(new IOException("locked"));
            await Assert.ThrowsAsync<IOException>(() => editor);
        }
        else
        {
            pending.SetResult(outcome == "success" ? saved : new(false, false, null));
            Assert.Equal(outcome == "success", (await editor).Saved);
        }
        Assert.Same(saved, await hibernating);
        Assert.Same(saved, await restored);
        Assert.Equal(outcome == "success" ? 1 : 2, attempts);
    }

    [Fact]
    public async Task ChangedDraftUsesSameRecordAndLateOlderSnapshotDoesNotRewindIt()
    {
        var owner = new QuickCaptureDraftCommit();
        var first = owner.Capture();
        var old = owner.Capture();
        Assert.True(old.IsCurrent);
        var latest = owner.Capture();
        Assert.False(old.IsCurrent);
        Assert.True(latest.IsCurrent);
        int creates = 0, edits = 0;
        Task<QuickCaptureWriteResult> Save(QuickCaptureDraftCommit.Request request, string text) =>
            owner.SaveAsync(request, text, QuickCaptureAppearancePreset.Default, TextContentFormat.PlainText,
                () => { creates++; return Task.FromResult(new QuickCaptureWriteResult(true, false, new() { Id = "original", Body = text })); },
                original =>
                {
                    edits++;
                    Assert.Equal("original", original.Id);
                    Assert.Equal("one", original.Body);
                    return Task.FromResult(new QuickCaptureWriteResult(true, false, new() { Id = original.Id, Body = text }));
                });
        Assert.True((await Save(first, "one")).Saved);
        Assert.Equal("three", (await Save(latest, "three")).Item!.Body);
        Assert.Equal("three", (await Save(old, "two")).Item!.Body);
        Assert.False(old.IsCurrent);
        Assert.Equal(1, creates);
        Assert.Equal(1, edits);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Save(new QuickCaptureDraftCommit().Capture(), "other"));
    }
}
