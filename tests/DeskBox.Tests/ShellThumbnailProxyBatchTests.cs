using DeskBox.Helpers;
using DeskBox.Platform;

namespace DeskBox.Tests;

public sealed class ShellThumbnailProxyBatchTests
{
    [Fact]
    public async Task OnlineOnlyPreviewNeverEntersTheProviderOrPersistsAMissingThumbnail()
    {
        var dir = Directory.CreateTempSubdirectory("DeskBox-offline-preview-");
        string path = Path.Combine(dir.FullName, "drawing.clip");
        try
        {
            await File.WriteAllTextAsync(path, "placeholder");
            var attributes = File.GetAttributes(path);
            File.SetAttributes(path, attributes | FileAttributes.Offline);
            var offline = FileArtworkVersion.TryRead(path)!.Value;
            Assert.True(offline.IsCloudUnhydrated);
            var result = await ShellThumbnailProxy.LoadThumbnailForDisplayAsync(path, 96);
            Assert.True(result.Restricted && result.Deferred);
            Assert.False(result.ConfirmedNoThumbnail);
            Assert.Null(result.Bytes);
            Assert.Equal(0, ShellThumbnailProxy.ThumbnailRetryAt(path, 96));
            File.SetAttributes(path, attributes);
            var resident = FileArtworkVersion.TryRead(path)!.Value;
            Assert.False(resident.IsCloudUnhydrated);
            Assert.NotEqual(offline, resident);
            Assert.False(ShellNoThumbnailLedger.Current.HasKnownNoThumbnail(path));
        }
        finally { dir.Delete(recursive: true); }
    }

    [Fact]
    public async Task SameNameSizeAndTimeReplacementCannotJoinAnEarlierThumbnailRequest()
    {
        var dir = Directory.CreateTempSubdirectory("DeskBox-thumbnail-receipt-");
        var path = Path.Combine(dir.FullName, "drawing.clip");
        try
        {
            await File.WriteAllTextAsync(path, "one");
            var first = FileArtworkVersion.TryRead(path)!.Value;
            string cache = Path.Combine(dir.FullName, "negative.bin");
            var ledger = new ShellNoThumbnailLedger(cache);
            Assert.True(ledger.RecordNoThumbnail(path, FileThumbnailStamp.ForHandler(first)));
            ledger.FlushIfDirty();
            Assert.True(new ShellNoThumbnailLedger(cache).HasKnownNoThumbnail(path));
            var queue = new ShellThumbnailProxy.BatchQueue(2);
            var mode = ShellThumbnailProxy.ShellImageMode.Thumbnail;
            var old = queue.Admit(mode, 96, path, 1, source: first)!;
            var batch = new List<ShellThumbnailProxy.ProxyBatchRequest>();
            queue.TakeBatch(batch, 2);
            File.Move(path, path + ".old");
            await File.WriteAllTextAsync(path, "two");
            File.SetLastWriteTimeUtc(path, new DateTime(first.WriteTicks, DateTimeKind.Utc));
            var next = FileArtworkVersion.TryRead(path)!.Value;
            Assert.Equal(first.Length, next.Length);
            Assert.Equal(first.WriteTicks, next.WriteTicks);
            Assert.NotEqual(first, next);
            var reopened = new ShellNoThumbnailLedger(cache);
            Assert.False(reopened.HasKnownNoThumbnail(path, FileThumbnailStamp.ForHandler(next)));
            reopened.FlushIfDirty();
            var fresh = queue.Admit(mode, 96, path, 3, source: next)!;
            Assert.NotSame(old, fresh);
            Assert.False(old.Completion.TrySetResult(new(null, ConfirmedNoThumbnail: true)));
            Assert.True((await old.Completion.Task).Deferred);
            queue.Finish(old);
            Assert.Same(fresh, queue.Admit(mode, 96, path, 4, source: next));
            Assert.False(fresh.Completion.Task.IsCompleted);
        }
        finally { dir.Delete(recursive: true); }
    }

    [Fact]
    public async Task VisibleDemandPromotesSharedWorkAndDisplacesSpeculativeWork()
    {
        var queue = new ShellThumbnailProxy.BatchQueue(3);
        var mode = ShellThumbnailProxy.ShellImageMode.Icon;
        var first = queue.Admit(mode, 32, "first", 0, prefetch: true)!;
        var promoted = queue.Admit(mode, 32, "second", 0, prefetch: true)!;
        var last = queue.Admit(mode, 32, "third", 0, prefetch: true)!;
        Assert.Same(promoted, queue.Admit(mode, 32, "second", 1));
        var visible = queue.Admit(mode, 32, "visible", 1)!;
        Assert.True((await first.Completion.Task.WaitAsync(TimeSpan.FromSeconds(1))).Deferred);
        var batch = new List<ShellThumbnailProxy.ProxyBatchRequest>();
        queue.TakeBatch(batch, 2);
        Assert.Equal(new[] { promoted, visible, last }, batch);
    }

    [Fact]
    public async Task InvalidatedInFlightResultCannotCompleteOrRemoveANewerRequest()
    {
        var queue = new ShellThumbnailProxy.BatchQueue(2);
        var mode = ShellThumbnailProxy.ShellImageMode.Icon;
        var first = queue.Admit(mode, 32, "item", 0)!;
        var batch = new List<ShellThumbnailProxy.ProxyBatchRequest>();
        queue.TakeBatch(batch, 1);
        queue.Invalidate("ITEM");
        var second = queue.Admit(mode, 32, "item", 2)!;
        Assert.False(first.Completion.TrySetResult(new([1])));
        Assert.True((await first.Completion.Task).Deferred);
        queue.Finish(first);
        Assert.Same(second, queue.Admit(mode, 32, "item", 3));
        Assert.False(second.Completion.Task.IsCompleted);
    }

    [Fact]
    public async Task QueueSharesOnlyMatchingKeysAndRetiresExpiredWorkWithoutExtraction()
    {
        var queue = new ShellThumbnailProxy.BatchQueue(2);
        var mode = ShellThumbnailProxy.ShellImageMode.Thumbnail;
        var expired = queue.Admit(mode, 96, @"C:\a.jpg", 100)!;
        Assert.Same(expired, queue.Admit(mode, 96, @"C:\A.jpg", 200));
        var live = queue.Admit(mode, 128, @"C:\a.jpg", expired.ExpiresAt - 1)!;
        Assert.NotSame(expired, live);
        Assert.Null(queue.Admit(mode, 64, @"C:\b.jpg", 200));

        var batch = new List<ShellThumbnailProxy.ProxyBatchRequest>();
        queue.TakeBatch(batch, expired.ExpiresAt);
        Assert.Same(live, Assert.Single(batch));
        Assert.True(expired.Completion.Task.IsCompletedSuccessfully);
        Assert.True((await expired.Completion.Task).Deferred);
        Assert.False(queue.HasPending);
        Assert.Same(live, queue.Admit(mode, 128, @"C:\a.jpg", expired.ExpiresAt));
        queue.Finish(live);
        Assert.NotSame(live, queue.Admit(mode, 128, @"C:\a.jpg", expired.ExpiresAt));
    }

    [Fact]
    public void ManifestWriter_EncodesHeaderAndEntries()
    {
        var requests = new[]
        {
            NewRequest(ShellThumbnailProxy.ShellImageMode.Icon, @"C:\a.png", 48),
            NewRequest(ShellThumbnailProxy.ShellImageMode.Thumbnail, @"C:\b.jpg", 256),
            NewRequest(ShellThumbnailProxy.ShellImageMode.IconWithOverlays, @"C:\c.lnk", 32),
        };

        using var stream = new MemoryStream();
        ShellThumbnailProxy.WriteBatchManifest(stream, requests);
        using var reader = new BinaryReader(
            new MemoryStream(stream.ToArray()));

        Assert.Equal(0x4458_4231u, reader.ReadUInt32());
        Assert.Equal(1u, reader.ReadUInt32());
        Assert.Equal(3u, reader.ReadUInt32());

        Assert.Equal(1u, reader.ReadUInt32());
        Assert.Equal(48u, reader.ReadUInt32());
        Assert.Equal(@"C:\a.png", ReadPath(reader));

        Assert.Equal(0u, reader.ReadUInt32());
        Assert.Equal(256u, reader.ReadUInt32());
        Assert.Equal(@"C:\b.jpg", ReadPath(reader));

        Assert.Equal(2u, reader.ReadUInt32());
        Assert.Equal(32u, reader.ReadUInt32());
        Assert.Equal(@"C:\c.lnk", ReadPath(reader));

        Assert.Equal(0, reader.BaseStream.Length - reader.BaseStream.Position);
    }

    [Theory]
    [InlineData(1u, false)]
    [InlineData(2u, true)]
    public async Task FrameReader_OnlyExplicitAbsenceQualifiesForPersistentLedger(uint status, bool confirmed)
    {
        var request = NewRequest(ShellThumbnailProxy.ShellImageMode.Thumbnail, "report.docx", 48);
        using var stream = new MemoryStream(BuildFrame(0, status, []));
        var details = new List<string>();
        int failed = await ShellThumbnailProxy.ReadBatchFramesAsync(stream, [request], new bool[1],
            CancellationToken.None, failedItems: details);
        Assert.Equal(confirmed ? 0 : 1, failed);
        Assert.Equal(confirmed ? Array.Empty<string>() : new[] { "#0 Thumbnail 48px" }, details);
        Assert.DoesNotContain(details, line => line.Contains("report.docx", StringComparison.Ordinal));
        Assert.Equal(confirmed, (await request.Completion.Task).ConfirmedNoThumbnail);
    }

    [Fact]
    public async Task QueuedFileThatBecomesOnlineOnlyIsDeferredWithoutAHandlerFailure()
    {
        foreach (var mode in new[] { ShellThumbnailProxy.ShellImageMode.Thumbnail,
                     ShellThumbnailProxy.ShellImageMode.Icon, ShellThumbnailProxy.ShellImageMode.IconWithOverlays })
        {
            var request = NewRequest(mode, "placeholder.lnk", 48);
            using var stream = new MemoryStream(BuildFrame(0, 3, []));
            var details = new List<string>();
            int failed = await ShellThumbnailProxy.ReadBatchFramesAsync(stream, [request], new bool[1],
                CancellationToken.None, failedItems: details);
            Assert.Equal(0, failed);
            Assert.Empty(details);
            Assert.Equal(ShellThumbnailProxy.ExtractionResult.OnlineOnly, await request.Completion.Task);
        }
    }

    [Fact]
    public void RepeatedIconFailuresBackOffWithoutBlockingOtherImagesOrExplicitChanges()
    {
        var cache = new ShellImageRetryCache(8);
        var mode = ShellThumbnailProxy.ShellImageMode.Icon;
        const string path = "file.lnk";
        cache.Record(path, mode, 48, 0);
        cache.Record(path, mode, 48, 100); // Two callers saw the same failed request.
        Assert.True(cache.IsCoolingDown(path, mode, 48, 799));
        Assert.False(cache.IsCoolingDown(path, mode, 48, 800));
        cache.Record(path, mode, 48, 800);
        Assert.True(cache.IsCoolingDown(path, mode, 48, 2399));
        Assert.False(cache.IsCoolingDown(path, mode, 48, 2400));
        Assert.False(cache.IsCoolingDown(path, mode, 96, 1000));
        Assert.False(cache.IsCoolingDown(path, ShellThumbnailProxy.ShellImageMode.Thumbnail, 48, 1000));
        cache.Record("other.lnk", mode, 48, 900);
        cache.Invalidate("FILE.LNK");
        Assert.False(cache.IsCoolingDown(path, mode, 48, 1200));
        Assert.True(cache.IsCoolingDown("other.lnk", mode, 48, 1200));
        cache.Forget("other.lnk", mode, 48);
        Assert.False(cache.IsCoolingDown("other.lnk", mode, 48, 1200));
    }

    [Fact]
    public async Task FrameReader_CompletesRequestsInArrivalOrder()
    {
        byte[] okPayload = new byte[138];
        okPayload[0] = 0x42;
        okPayload[1] = 0x4D;
        byte[] frameOne = BuildFrame(1, 0, okPayload);
        byte[] frameZero = BuildFrame(0, 1, []); // failed extraction
        var requests = new[]
        {
            NewRequest(ShellThumbnailProxy.ShellImageMode.Icon, @"C:\a.png", 48),
            NewRequest(ShellThumbnailProxy.ShellImageMode.Icon, @"C:\b.png", 48),
        };

        using var stream = new MemoryStream([.. frameOne, .. frameZero]);
        var fulfilled = new bool[2];
        int failedCount = await ShellThumbnailProxy.ReadBatchFramesAsync(
            stream,
            requests,
            fulfilled,
            CancellationToken.None);

        Assert.Equal(1, failedCount);
        Assert.True(fulfilled[0] && fulfilled[1]);
        Assert.Equal(default(ShellThumbnailProxy.ExtractionResult), await requests[0].Completion.Task);
        Assert.Equal(
            okPayload,
            (await requests[1].Completion.Task).Bytes);
    }

    [Fact]
    public async Task FrameReader_LeavesUnfulfilledRequestsOnEarlyExit()
    {
        byte[] frameZero = BuildFrame(0, 0, new byte[138]);
        var requests = new[]
        {
            NewRequest(ShellThumbnailProxy.ShellImageMode.Icon, @"C:\a.png", 48),
            NewRequest(ShellThumbnailProxy.ShellImageMode.Icon, @"C:\b.png", 48),
        };

        using var stream = new MemoryStream(frameZero);
        var fulfilled = new bool[2];
        int failedCount = await ShellThumbnailProxy.ReadBatchFramesAsync(
            stream,
            requests,
            fulfilled,
            CancellationToken.None);

        Assert.Equal(0, failedCount);
        Assert.True(fulfilled[0]);
        Assert.False(fulfilled[1]);
        Assert.False(requests[1].Completion.Task.IsCompleted);
    }

    [Fact]
    public async Task FrameReader_RejectsDuplicateIndex()
    {
        byte[] frame = BuildFrame(0, 0, new byte[138]);
        var requests = new[]
        {
            NewRequest(ShellThumbnailProxy.ShellImageMode.Icon, @"C:\a.png", 48),
            NewRequest(ShellThumbnailProxy.ShellImageMode.Icon, @"C:\b.png", 48),
        };

        using var stream = new MemoryStream([.. frame, .. frame]);
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            ShellThumbnailProxy.ReadBatchFramesAsync(
                stream,
                requests,
                new bool[2],
                CancellationToken.None));
    }

    /// <summary>
    /// Pins the wire constants shared between the managed client and the
    /// Rust proxy; drifting either side silently breaks every icon load.
    /// </summary>
    [Fact]
    public void BatchProtocol_WireConstantsStayInSync()
    {
        string client = File.ReadAllText(GetRepoFile(
            "src/DeskBox/Helpers/ShellThumbnailProxy.cs"));
        string proxy = File.ReadAllText(GetRepoFile(
            "native/deskbox-thumbnail-proxy/src/main.rs"));

        Assert.Contains("0x4458_4231", client, StringComparison.Ordinal);
        Assert.Contains("0x4458_4231", proxy, StringComparison.Ordinal);
        Assert.Contains("--extract-batch", client, StringComparison.Ordinal);
        Assert.Contains("--extract-batch", proxy, StringComparison.Ordinal);
    }

    private static ShellThumbnailProxy.ProxyBatchRequest NewRequest(
        ShellThumbnailProxy.ShellImageMode mode,
        string path,
        int size) => new(
        mode,
        path,
        size,
        new TaskCompletionSource<ShellThumbnailProxy.ExtractionResult>(TaskCreationOptions.RunContinuationsAsynchronously));

    private static string ReadPath(BinaryReader reader)
    {
        int length = (int)reader.ReadUInt32();
        return System.Text.Encoding.Unicode.GetString(reader.ReadBytes(length));
    }

    private static byte[] BuildFrame(uint index, uint status, byte[] payload)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write(index);
        writer.Write(status);
        writer.Write((uint)payload.Length);
        writer.Write(payload);
        writer.Flush();
        return stream.ToArray();
    }

    private static string GetRepoFile(string relativePath)
    {
        string? directory = AppContext.BaseDirectory;
        while (!string.IsNullOrWhiteSpace(directory))
        {
            string candidate = Path.Combine(directory, relativePath.Replace('/', Path.DirectorySeparatorChar));
            if (File.Exists(candidate))
            {
                return candidate;
            }

            directory = Directory.GetParent(directory)?.FullName;
        }

        throw new FileNotFoundException($"Could not locate repository file: {relativePath}");
    }
}
