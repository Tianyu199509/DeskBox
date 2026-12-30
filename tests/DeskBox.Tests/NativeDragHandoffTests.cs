using DeskBox.Controls.WidgetContents;
using DeskBox.Models;
using DeskBox.Services;
using DeskBox.Services.DragDrop;
using Windows.ApplicationModel.DataTransfer.DragDrop;

namespace DeskBox.Tests;

public sealed class NativeDragHandoffTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("DeskBox-DropProof-").FullName;
    private string Make(string name) => Directory.CreateDirectory(Path.Combine(_root, name)).FullName;
    private string Item(string name, string data = "original")
    {
        string path = Path.Combine(_root, name);
        File.WriteAllText(path, data);
        return path;
    }

    private static void Replace(string path)
    {
        File.Move(path, path + ".original");
        File.WriteAllText(path, "replaced");
        File.SetLastWriteTimeUtc(path, File.GetLastWriteTimeUtc(path + ".original"));
    }

    private static DragDirectoryTarget Target(string path) =>
        Assert.IsType<DragDirectoryTarget>(DragDirectoryTarget.Capture(path));

    private static FileDragSelectionStamp Capture(params string[] paths) =>
        Assert.IsType<FileDragSelectionStamp>(FileDragSelectionStamp.Capture(paths));

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, false)]
    [InlineData(2, true)]
    [InlineData(3, false)]
    [InlineData(4, false)]
    [InlineData(0x80000002u, true)]
    public void RecycleRequiresExplicitMoveAtRelease(uint feedback, bool expected)
    {
        Assert.Equal(expected, NativeFileOleSession.AllowsRecycle(3, feedback, 0, DragDropModifiers.None));
        Assert.False(NativeFileOleSession.AllowsRecycle(1, feedback, 0, DragDropModifiers.None));
        Assert.False(NativeFileOleSession.AllowsRecycle(3, feedback, 8, DragDropModifiers.None));
        Assert.False(NativeFileOleSession.AllowsRecycle(3, feedback, 32, DragDropModifiers.None));
        Assert.False(NativeFileOleSession.AllowsRecycle(3, feedback, 0, DragDropModifiers.Control));
        Assert.False(NativeFileOleSession.AllowsRecycle(3, feedback, 0, DragDropModifiers.Alt));
    }

    [Fact]
    public void CtrlProtectsMoveAtBothEndsOfGesture()
    {
        Assert.True(NativeFileOleSession.MustCopy(1, 0));
        Assert.True(NativeFileOleSession.MustCopy(3, 8));
        Assert.False(NativeFileOleSession.MustCopy(3, 0));
        var session = new NativeFileOleSession("id", "source", [Item("one.txt")]);
        session.SetReleaseTarget(default, 8, 1);
        session.SetReleaseTarget(default, 0, 2);
        Assert.True(session.CopyOnly);
    }

    [Theory]
    [InlineData(FileOleSource.Cancel, 1, true, false, false)]
    [InlineData(FileOleSource.Drop, 0, false, false, false)]
    [InlineData(FileOleSource.Drop, 2, false, false, false)]
    [InlineData(FileOleSource.Drop, 3, false, false, false)]
    [InlineData(FileOleSource.Drop, 1, false, true, false)]
    [InlineData(FileOleSource.Drop, 1, true, false, false)]
    [InlineData(FileOleSource.Drop, 1, false, false, true)]
    [InlineData(-1, 1, false, false, false)]
    public async Task OnlyOneUnambiguousReceiptCanCommit(int hr, int effect, bool escape, bool cancel, bool expected)
    {
        int commits = 0;
        var slot = new NativeDropReservation();
        Task<bool> Work() { commits++; return Task.FromResult(true); }
        Assert.True(slot.TryReserve(Work));
        Assert.False(slot.TryReserve(Work));
        var receipt = new FileOleOutcome(hr, (uint)effect, 0, escape) { EnteredLoop = true };
        var run = slot.Take(receipt, 0, new CancellationToken(cancel));
        if (run != null) await run();
        Assert.Equal(expected ? 1 : 0, commits);
        Assert.Null(slot.Take(new FileOleOutcome(FileOleSource.Drop, 1, 0, false) { EnteredLoop = true }, 0, default));
        Assert.False(slot.TryReserve(Work));
    }

    [Fact]
    public void LateCtrlAndNeverStartedLoopCannotUsePendingReceipt()
    {
        foreach (bool entered in new[] { false, true })
        {
            var slot = new NativeDropReservation();
            Assert.True(slot.TryReserve(() => Task.FromResult(true)));
            var feedback = new FileOleOutcome(FileOleSource.Drop, 1, 0, false) { EnteredLoop = entered };
            Assert.Null(slot.Take(feedback, entered ? 8u : 0u, default));
        }
    }

    [Theory]
    [InlineData(0, 4)]
    [InlineData(8, 0)]
    [InlineData(32, 0)]
    [InlineData(1, 1)]
    [InlineData(2, 2)]
    [InlineData(16, 16)]
    public void ReleaseCannotChangeOrStillHavePressedButtons(int initial, int final)
    {
        var slot = new NativeDropReservation();
        Assert.True(slot.TryReserve(() => Task.FromResult(true)));
        var feedback = new FileOleOutcome(FileOleSource.Drop, 1, (uint)final, false) { EnteredLoop = true };
        Assert.Null(slot.Take(feedback, (uint)initial, default));
        Assert.False(slot.TryReserve(() => Task.FromResult(true)));
    }

    [Fact]
    public void ParallelTargetCallbacksReserveOnlyOneOperation()
    {
        var gate = new NativeDropReservation();
        int claims = 0, starts = 0;
        Parallel.For(0, 48, _ => { if (gate.TryReserve(() => Task.FromResult(true))) Interlocked.Increment(ref claims); });
        var accepted = new FileOleOutcome(FileOleSource.Drop, 1, 0, false) { EnteredLoop = true };
        Parallel.For(0, 48, _ => { if (gate.Take(accepted, 0, default) != null) Interlocked.Increment(ref starts); });
        Assert.Equal(1, claims);
        Assert.Equal(1, starts);
    }

    [Fact]
    public async Task ReplacementAfterWarmProbeCannotEnterDeferredAction()
    {
        string a = Item("a.txt"), b = Item("b.txt");
        var entries = new[] { FileDragSelectionStamp.ReadLocal(a), FileDragSelectionStamp.ReadLocal(b) };
        Replace(b);
        var frozen = FileDragSelectionStamp.Capture([a,b], i => entries[i])!;
        Assert.NotNull(frozen);
        int rejected = 0;
        Assert.False(await NativeFileOleSession.CommitBoundAsync([a,b], frozen, null, () => true,
            _ => throw new InvalidOperationException("Unexpected work"), default, () => rejected++));
        Assert.Equal(1, rejected);
        Assert.False(FileDragSelectionStamp.IsSame([b,a], frozen));
        Assert.Null(FileDragSelectionStamp.Capture([a,b], i => entries[1-i]));
        Assert.Equal("original", File.ReadAllText(a));
        Assert.Equal("replaced", File.ReadAllText(b));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ReplacementBetweenAcknowledgementAndImportFailsTheWholeBatch(bool move)
    {
        string[] paths = [Item("原图 01.jpg"), Item("第二份.txt")];
        var original = Capture(paths);
        string destination = Make("out");
        await Assert.ThrowsAnyAsync<IOException>(async () =>
            await NativeFileOleSession.CommitBoundAsync(paths, original, Target(destination), () => true, async batch =>
            {
                var host = new HostFileDrop(batch, () => true);
                await Task.Yield();
                Replace(paths[1]);
                using var borrowed = host.Borrow(paths, batch.Files.Select(f => f.OriginKind).ToArray());
                var captured = FileTransferSources.FromDrop(borrowed.Files);
                Assert.NotNull(captured);
                await new FileService().TransferItemsWithResultAsync(paths, destination, move, capturedSources: captured);
                return true;
            }, default));
        Assert.Empty(Directory.EnumerateFileSystemEntries(destination));
        Assert.Equal("original", File.ReadAllText(paths[0]));
        Assert.Equal("original", File.ReadAllText(paths[1] + ".original"));
        Assert.Equal("replaced", File.ReadAllText(paths[1]));
    }

    [Fact]
    public void RecycleCannotRebindAfterConfirmationOrUsePartialBatch()
    {
        string a = Item("a"), b = Item("b");
        var original = Capture(a, b);
        var entries = new Dictionary<string, FileService.FileTransferSourceIdentity>
        {
            [a] = FileTransferSources.Entry.Read(a).Identity, [b] = FileTransferSources.Entry.Read(b).Identity
        };
        Assert.True(original.MatchesRecycle(new RecycleDropSnapshot([a,b], entries)));
        Assert.False(original.MatchesRecycle(new RecycleDropSnapshot([a], entries)));
        Replace(b);
        entries[b] = FileTransferSources.Entry.Read(b).Identity;
        Assert.False(original.MatchesRecycle(new RecycleDropSnapshot([a,b], entries)));
        Assert.True(File.Exists(b));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ReplacedOrRemovedTargetNeverRecreatedOrWritten(bool recreate)
    {
        string file = Item("one.txt"), dest = Make("destination");
        var target = Target(dest);
        Directory.Move(dest, dest + ".old");
        if (recreate) Directory.CreateDirectory(dest);
        await Assert.ThrowsAnyAsync<IOException>(() => NativeFileOleSession.CommitBoundAsync(
            [file], Capture(file), target, () => true, _ => throw new InvalidOperationException(), default));
        Assert.True(File.Exists(file));
        Assert.Equal(recreate, Directory.Exists(dest));
        Assert.Empty(Directory.EnumerateFileSystemEntries(dest + ".old"));
        if (recreate) Assert.Empty(Directory.EnumerateFileSystemEntries(dest));
    }

    [Fact]
    public void JunctionCannotRedirectAnAcceptedDirectory()
    {
        string folder = Make("original"), other = Make("other");
        var target = Target(folder);
        Directory.Move(folder, folder + ".saved");
        Assert.True(TestJunction.TryCreate(folder, other));
        try
        {
            Assert.Null(DragDirectoryTarget.Capture(folder));
            Assert.ThrowsAny<IOException>(() => new DragDirectoryLease(target));
            Assert.Empty(Directory.EnumerateFileSystemEntries(other));
        }
        finally { Directory.Delete(folder); }
    }

    [Fact]
    public void OneBatchCannotMixDestinationsOrDiscardOnlyOneLease()
    {
        string a = Item("first.txt"), b = Item("second.txt");
        var selection = Capture(a, b);
        using var first = new DragDirectoryLease(Target(Make("first")));
        using var second = new DragDirectoryLease(Target(Make("second")));
        using var left = selection.Borrow(first);
        using var right = selection.Borrow(second);
        using var unbound = selection.Borrow();
        Assert.Throws<FileTransferSources.ChangedException>(() =>
            FileTransferSources.FromDrop([left.Files[0], right.Files[1]]));
        Assert.Throws<FileTransferSources.ChangedException>(() =>
            FileTransferSources.FromDrop([unbound.Files[0], left.Files[1]]));
        Assert.Throws<FileTransferSources.ChangedException>(() =>
            FileTransferSources.FromDrop([left.Files[0], unbound.Files[1]]));
        Assert.NotNull(FileTransferSources.FromDrop(left.Files));
    }

    [Fact]
    public void ShellWorkerRetainsDirectoryUntilItActuallyExits()
    {
        string parent = Make("parent"), dir = Make("parent\\child");
        var registry = new FileTransferSessionRegistry();
        var job = registry.Begin([new FileTransferRegistration(Item("src"), Path.Combine(dir, "src"))], true);
        using (var lease = new DragDirectoryLease(Target(dir)))
        {
            job.RetainDestination(lease);
            lease.Verify(dir);
            Assert.ThrowsAny<IOException>(() => lease.Verify(parent));
        }
        try
        {
            Assert.False(TryRename(dir));
            Assert.False(TryRename(parent));
        }
        finally { job.Dispose(); job.Dispose(); }
        Assert.True(TryRename(dir));

        static bool TryRename(string path)
        {
            try { Directory.Move(path, path + ".new"); return true; }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException) { return false; }
        }
    }

    [Fact]
    public async Task ChangedViewOrCanceledGestureDoesNotCommit()
    {
        var a = Item("a.txt");
        var source = Capture(a);
        int queries = 0;
        Assert.False(await NativeFileOleSession.CommitBoundAsync([a], source, Target(Make("b")),
            () => ++queries < 2, _ => throw new InvalidOperationException(), default));
        Assert.False(await NativeFileOleSession.CommitBoundAsync([a], source, null, () => true,
            _ => throw new InvalidOperationException(), new CancellationToken(true)));
        using var selection = source.Borrow();
        var target = new WidgetItem { Path = "first" };
        var host = new HostFileDrop(selection, () => true, target);
        Assert.True(host.Accepts(target));
        Assert.False(host.Accepts(null));
        Assert.False(host.Accepts(new WidgetItem { Path = target.Path }));
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(false, false)]
    public async Task OriginalOrdinaryFileReachesOnlyTheChosenDestination(bool move, bool progress)
    {
        string file = Item("report.txt"), dest = Make("folder"), other = Make("other");
        var selection = Capture(file);
        Assert.True(await NativeFileOleSession.CommitBoundAsync([file], selection, Target(dest), () => true, async batch =>
        {
            var sources = await FileTransferSources.ForImportAsync(batch.Files);
            var service = new FileService();
            await Assert.ThrowsAnyAsync<IOException>(() =>
                service.TransferItemsWithResultAsync([file], other, move, capturedSources: sources));
            var done = await service.TransferItemsWithResultAsync([file], dest, move,
                capturedSources: sources, progress: progress ? new Progress<FileService.FileTransferProgress>() : null);
            return done.Count == 1;
        }, default));
        Assert.Equal(!move, File.Exists(file));
        Assert.Equal("original", File.ReadAllText(Path.Combine(dest, "report.txt")));
        Assert.Empty(Directory.EnumerateFileSystemEntries(other));
    }

    [Theory]
    [InlineData("renamed")]
    [InlineData("collision")]
    [InlineData("cancel")]
    public void LastMomentReplacementCollisionOrCancelLeavesFilesIntact(string fault)
    {
        string source = Item("a.txt"), dest = Make("out");
        var selection = Capture(source);
        using var lease = new DragDirectoryLease(Target(dest));
        using var batch = selection.Borrow(lease);
        var entry = batch.Files.Single().OriginalSource!.Value;
        string path = Path.Combine(dest, "a.txt");
        if (fault == "renamed") Replace(source);
        if (fault == "collision") File.WriteAllText(path, "do not overwrite");
        void Move() => FileService.MoveVerifiedFile(entry, path, new CancellationToken(fault == "cancel"));
        if (fault == "cancel") Assert.ThrowsAny<OperationCanceledException>(Move);
        else Assert.ThrowsAny<IOException>(Move);
        Assert.Equal(fault == "renamed" ? "replaced" : "original", File.ReadAllText(source));
        if (fault == "collision") Assert.Equal("do not overwrite", File.ReadAllText(path));
        else Assert.False(File.Exists(path));
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
