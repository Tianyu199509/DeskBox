using DeskBox.Helpers;
using DeskBox.Services;
using Windows.ApplicationModel.DataTransfer;
using Windows.ApplicationModel.DataTransfer.DragDrop;

namespace DeskBox.Tests;

public sealed class RecycleDropPolicyTests
{
    [Theory]
    [InlineData(0u, false)]
    [InlineData(1u, false)]
    [InlineData(2u, true)]
    [InlineData(3u, true)]
    [InlineData(4u, false)]
    [InlineData(5u, false)]
    [InlineData(7u, true)]
    public void RecycleRequiresAnExplicitMoveGrantOnBothChannels(uint mask, bool allowed)
    {
        Assert.Equal(allowed, RecycleDropPolicy.AllowsEffect(mask));
        Assert.Equal(allowed, RecycleDropPolicy.AllowsXaml((DataPackageOperation)mask, 0));
        Assert.False(RecycleDropPolicy.AllowsEffect(null));
        Assert.False(RecycleDropPolicy.AllowsEffect(mask, FileDropIntent.Copy));
        Assert.False(RecycleDropPolicy.AllowsEffect(mask, FileDropIntent.Shortcut));
        Assert.False(RecycleDropPolicy.AllowsXaml((DataPackageOperation)mask, DragDropModifiers.Control));
        Assert.False(RecycleDropPolicy.AllowsXaml((DataPackageOperation)mask, DragDropModifiers.Alt));
        var request = new TransferIntentRequest(TransferDomain.ExternalInbound, TransferTargetKind.RecycleBinTile,
            true, false, false, false, false, false, false, false, mask, mask == 0,
            false, true, false, SourceOrigin: new(InboundSourceProtectionKind.ExternalRemovableOrNetwork,
                false, false, false, false));
        Assert.Equal(allowed, TransferIntentEngine.Evaluate(request).SourceCanMove);
        Assert.False(TransferIntentEngine.Evaluate(request with { ControlDown = true }).SourceCanMove);
        Assert.False(TransferIntentEngine.Evaluate(request with { HasVirtualFileData = true }).SourceCanMove);
        Assert.False(TransferIntentEngine.Evaluate(request with
        {
            SourceOrigin = request.SourceOrigin with { HasMoveProtectedRoot = true }
        }).SourceCanMove);
    }

    [Fact]
    public void NativeRecycleMustKeepTheExactReleaseTargetThroughMenuAndTabSwitches()
    {
        var host = new object();
        var card = new object();
        var released = new RecycleDropTarget(host, card, 17);
        Assert.True(released.Matches(new(host, card, 17)));
        Assert.False(released.Matches(new(host, card, 18)));
        Assert.False(released.Matches(new(new object(), card, 17)));
        Assert.False(released.Matches(new(host, new object(), 17)));
        Assert.False(released.Matches(default));
        Assert.False(default(RecycleDropTarget).Matches(released));
        Assert.True(default(RecycleDropTarget).Matches(default));
    }

    [Fact]
    public void RejectEntireBatchForSelfDropVirtualMissingOrCollapsedSources()
    {
        string bin = @"C:\DeskBox-test\Bin.lnk", ordinary = @"C:\DeskBox-test\abc.txt";
        Assert.False(RecycleDropPolicy.AllowsBatch([ordinary, @"C:\DeskBox-test\.\BIN.LNK"], bin));
        Assert.False(RecycleDropPolicy.AllowsBatch([ordinary], bin, skipped: 1));
        Assert.False(RecycleDropPolicy.AllowsBatch([ordinary], bin, temporary: true));
        Assert.False(RecycleDropPolicy.AllowsBatch([ordinary], bin, stackKey: "stack"));
        Assert.False(RecycleDropPolicy.AllowsBatch([ordinary], bin, origins: [DroppedItemOriginKind.MaterializedVirtualStream]));
        Assert.False(RecycleDropPolicy.AllowsBatch([ordinary, ordinary], bin, origins: [DroppedItemOriginKind.RealFileSystemPath]));
        Assert.False(RecycleDropPolicy.AllowsBatch([@"C:\"], bin));
        Assert.False(RecycleDropPolicy.AllowsBatch(["relative.txt"], bin));
        Assert.Null(RecycleDropPolicy.Capture([Path.Combine(Environment.SystemDirectory,"kernel32.dll")], bin));
    }

    [Theory]
    [InlineData(0, 0, "")]
    [InlineData(2, 0, "已移入回收站 2 项")]
    [InlineData(2, 2, "已永久删除 2 项")]
    [InlineData(3, 1, "已永久删除 1 项 · 已移入回收站 2 项")]
    public void MixedReceiptsOnlyDescribeActuallyRecycledItemsAsRecoverable(
        int deleted, int permanent, string message)
    {
        Assert.Equal(message, FileDeleteFeedback.Completed("zh-CN", deleted, permanent));
    }

    [Fact]
    public void PendingChoiceDoesNotAuthorizeAReplacementAtTheSamePath()
    {
        var dir = Directory.CreateTempSubdirectory("DeskBox-783-snapshot-");
        try
        {
            string path = Path.Combine(dir.FullName, "original.txt");
            File.WriteAllText(path, "one");
            var snapshot = RecycleDropPolicy.Capture([path], null);
            Assert.NotNull(snapshot);
            Assert.True(snapshot.Matches(path));
            Assert.Null(RecycleDropPolicy.Capture([path, path + ".missing"], null));
            File.Move(path, path + ".other");
            File.WriteAllText(path, "two");
            Assert.False(snapshot.Matches(path));
            Assert.False(snapshot.Matches(path + ".other"));
        }
        finally { dir.Delete(true); }
    }
}
