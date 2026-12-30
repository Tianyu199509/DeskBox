using DeskBox.Helpers;
using DeskBox.Services;

namespace DeskBox.Tests;

public sealed class RecycleDropReceiptTests : IDisposable
{
    private readonly string _root =
        Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "DeskBox-RecycleReceipt-" + Guid.NewGuid().ToString("N"))).FullName;

    [Theory]
    [InlineData(true, unchecked((int)0x800704C7))]
    [InlineData(false, unchecked((int)0x80070005))]
    [InlineData(false, 0)]
    public void DisappearanceWithoutShellReceiptNeverAuthorizesUndo(bool aborted, int hr)
    {
        var path = Path.Combine(_root, "old.txt");
        File.WriteAllText(path, "content");
        var sink = new FileService.ShellDeleteProgressSink(
            [path], true, true, new StaOperationWatchdog(TimeSpan.FromSeconds(20), () => 0L));
        File.Move(path, path + ".moved");
        var result = sink.BuildOutcome(aborted, hr);
        Assert.Empty(result.DeletedPaths);
        Assert.Empty(result.RecycledPaths);
        Assert.Empty(result.PermanentlyDeletedPaths);
        Assert.Empty(result.RecycleLocations);
        Assert.True(File.Exists(path + ".moved"));
    }

    [Fact]
    public void RecycleAndTransfersExcludeEachOtherEvenAcrossParentFolders()
    {
        var registry = new FileTransferSessionRegistry();
        string child = Path.Combine(_root, "child");
        string copy = Path.Combine(_root, "out");
        using (registry.Begin([new FileTransferRegistration(child, copy)], false))
        {
            Assert.Throws<IOException>(() => registry.BeginRecycle([_root]));
            Assert.Throws<IOException>(() => registry.BeginRecycle([child]));
            Assert.Throws<IOException>(() => registry.BeginRecycle([copy]));
            Assert.Equal(1, registry.ActiveSessionCount);
        }
        using (registry.BeginRecycle([_root]))
        {
            Assert.True(registry.GetState(child).IsSource);
            Assert.True(registry.GetState(child).BlocksOpen);
            Assert.Throws<IOException>(() =>
                registry.Begin([new FileTransferRegistration(child, copy)], false));
        }
        Assert.Equal(0, registry.ActiveSessionCount);
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
