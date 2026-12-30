using System.IO.Compression;
using System.Security.Cryptography;
using DeskBox.Platform;
using DeskBox.Services;
using DeskBox.Services.Backup;
using DeskBox.Services.Distribution;

namespace DeskBox.Tests;

public sealed class CheckpointWriteStreamTests
{
    [Theory]
    [InlineData(1)]
    [InlineData(17)]
    [InlineData(1024)]
    [InlineData(4095)]
    public void EverySeekAndOverlappingWriteMatchesTheStandardStream(int capacity)
    {
        var random = new Random(1226);
        using var output = new MemoryStream();
        using var reference = new MemoryStream();
        var stream = new CheckpointWriteStream(output, capacity);
        using (stream)
        {
            for (int i = 0; i < 90; i++)
            {
                int distance = random.Next((int)reference.Length + 1);
                var origin = (SeekOrigin)(i % 3);
                long offset = origin == SeekOrigin.End ? -distance :
                    origin == SeekOrigin.Current ? distance - reference.Position : distance;
                Assert.Equal(reference.Seek(offset, origin), stream.Seek(offset, origin));
                byte[] bytes = new byte[random.Next(1, Math.Min(capacity + 40, 2048))];
                random.NextBytes(bytes);
                reference.Write(bytes);
                stream.Write(bytes, 0, bytes.Length);
                Assert.Equal(reference.Length, stream.Length);
                Assert.Equal(reference.Position, stream.Position);
                if (i % 3 == 1) stream.EndEntry();
                if (i % 8 != 0) continue;
                stream.Flush();
                Assert.Equal(reference.ToArray(), output.ToArray());
            }
            Assert.Throws<IOException>(() => stream.Seek(-1, SeekOrigin.Begin));
            Assert.Throws<IOException>(() => stream.Seek(1, SeekOrigin.End));
        }
        Assert.Equal(reference.ToArray(), output.ToArray());
        Assert.True(output.CanWrite);
        Assert.Throws<ObjectDisposedException>(() => stream.WriteByte(1));
    }

    [Theory]
    [InlineData(31)]
    [InlineData(4096)]
    [InlineData(65536)]
    public void HeaderBackpatchesAndCentralDirectoryStayByteCompatible(int capacity)
    {
        byte[] payload = new byte[128 * 1024 + 23];
        new Random(3112).NextBytes(payload);
        void MakeZip(Stream stream)
        {
            using var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true);
            for (int i = 0; i < 19; i++)
            {
                var entry = zip.CreateEntry("data/图片/" + i, i % 2 == 0
                    ? CompressionLevel.Fastest : CompressionLevel.NoCompression);
                entry.LastWriteTime = new DateTimeOffset(2026, 12, 26, 12, 0, 0, TimeSpan.Zero);
                using (var sink = entry.Open())
                    sink.Write(payload, 0, i == 7 ? payload.Length : i * 13);
                (stream as CheckpointWriteStream)?.EndEntry();
            }
        }
        using var reference = new MemoryStream();
        using var actual = new MemoryStream();
        MakeZip(reference);
        using (var blocks = new CheckpointWriteStream(actual, capacity)) MakeZip(blocks);
        Assert.Equal(reference.ToArray(), actual.ToArray());
    }

    private sealed class FailingTarget(int failAt) : MemoryStream
    {
        private int _attempts;
        public override void Write(byte[] bytes, int offset, int count)
        {
            if (Interlocked.Increment(ref _attempts) == failAt)
                throw new IOException("Simulated disk full.", unchecked((int)0x80070070));
            base.Write(bytes, offset, count);
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void AnErrorOnAnyBlockIncludingTheLastIsReportedBeforeReturning(int failAt)
    {
        using var output = new FailingTarget(failAt);
        var error = Assert.Throws<IOException>(() =>
        {
            using var stream = new CheckpointWriteStream(output, 100);
            stream.Write(new byte[250]);
        });
        Assert.Equal(112, error.HResult & 0xffff);
        Assert.Equal((failAt - 1) * 100, output.Length);
    }

    [Fact]
    public async Task ParallelInventoryAndLargeStreamStopBeforePublicationAndRestoreOnRetry()
    {
        var root = Directory.CreateTempSubdirectory("DeskBox-Upgrade-Blocks-").FullName;
        try
        {
            var service = new DeskBoxDataBackupService(root, Path.Combine(root, "recovery"));
            string dir = Directory.CreateDirectory(Path.Combine(root, "data", "quick-capture", "attachments")).FullName;
            File.WriteAllText(Path.Combine(root, "data", "settings.json"), """{"schemaVersion":23}""");
            for (int i = 0; i < 156; i++) File.WriteAllText(Path.Combine(dir, i + ".tmp"), "test");
            string input = Path.Combine(dir, "payload.zip");
            var bytes = new byte[4 * CheckpointWriteStream.BlockSize + 1];
            new Random(2312).NextBytes(bytes);
            File.WriteAllBytes(input, bytes);
            var cache = new UpgradeFileDigests();
            using (var held = File.Open(input, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                await Assert.ThrowsAnyAsync<IOException>(() => service.CreateUpgradeCheckpointAsync(cache));
            Assert.False(Directory.Exists(service.PreRestoreBackupDirectory));
            using (var stop = new CancellationTokenSource())
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                    service.CreateUpgradeCheckpointAsync(cache, stop.Token,
                        phase => { if (phase == "written") stop.Cancel(); }));
            Assert.Equal(0, cache.Count);
            Assert.Empty(Directory.GetFiles(service.PreRestoreBackupDirectory));

            string small = Path.Combine(dir, "78.tmp");
            await Assert.ThrowsAnyAsync<IOException>(() => service.CreateUpgradeCheckpointAsync(cache,
                progress: phase => { if (phase == "verified") File.WriteAllText(small, "edit"); }));
            Assert.Equal(0, cache.Count);
            Assert.Empty(Directory.GetFiles(service.PreRestoreBackupDirectory));
            Assert.Null(ProfileDocuments.Stamp(root));
            string? zip = await service.CreateUpgradeCheckpointAsync(cache);
            Assert.NotNull(zip);
            Assert.Equal(zip, Assert.Single(Directory.GetFiles(service.PreRestoreBackupDirectory)));
            File.WriteAllText(input, "replacement");
            File.WriteAllText(small, "replacement");
            Assert.True((await service.PrepareRestoreAsync(zip)).HasIntegrityManifest);
            Assert.True(await service.ConfirmPendingFullRestoreAsync());
            Assert.True((await service.ApplyPendingRestoreAsync()).Succeeded);
            using var restored = File.OpenRead(input);
            Assert.Equal(SHA256.HashData(bytes), SHA256.HashData(restored));
            Assert.Equal("edit", File.ReadAllText(small));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void WithoutJournalTheFinalCheckStillReadsContentAndLeavesNoReusableReceipt()
    {
        string path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, "first");
            var item = new UpgradeCheckpointSource.Item("attachments/test", path, 5);
            item.Capture(default, useJournal: false);
            using (var stream = UpgradeCheckpointFileOps.OpenSource(path))
                item.Seal(stream, SHA256.HashData(stream));
            item.Verify(default);
            var cache = new UpgradeFileDigests();
            item.Remember(cache);
            Assert.Equal(0, cache.Count);
            var utc = File.GetLastWriteTimeUtc(path);
            File.WriteAllText(path, "later");
            File.SetLastWriteTimeUtc(path, utc);
            Assert.ThrowsAny<IOException>(() => item.Verify(default));
        }
        finally { File.Delete(path); }
    }
}
