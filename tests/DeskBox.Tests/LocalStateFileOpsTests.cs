using DeskBox.Platform;

namespace DeskBox.Tests;

public sealed class LocalStateFileOpsTests
{
    [Fact]
    public async Task AtomicallyReplacesBytesAndPreservesThePreviousVersionOnCancellation()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            string file = Path.Combine(directory.FullName, "nested", "state.json");
            LocalStateFileOps.WriteBytesAtomically(file, "old"u8);
            using var canceled = new CancellationTokenSource();
            canceled.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                LocalStateFileOps.WriteBytesAtomicallyAsync(file, [1], canceled.Token));
            Assert.Equal("old", await File.ReadAllTextAsync(file));
            byte[] payload = [0, 1, 255];
            await LocalStateFileOps.WriteBytesAtomicallyAsync(file, payload, CancellationToken.None);
            Assert.Equal(payload, await File.ReadAllBytesAsync(file));
            Assert.Single(Directory.GetFiles(Path.GetDirectoryName(file)!));
            LocalStateFileOps.TryDelete(file);
            Assert.False(File.Exists(file));
        }
        finally { directory.Delete(recursive: true); }
    }
}
