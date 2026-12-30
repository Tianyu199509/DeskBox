using System.Runtime.CompilerServices;
using System.Text;
using DeskBox.Helpers;
using DeskBox.Platform;
using Microsoft.UI.Xaml.Media.Imaging;

namespace DeskBox.Tests;

public sealed class ShellAssociationCacheTests
{
    [Theory]
    [InlineData("drawing.clip", false)]
    [InlineData("image.jpg", true)]
    [InlineData("movie.mp4", true)]
    public void WarmLookupUsesTheSameRevisionAsColdThumbnailTasks(string path, bool media)
    {
        string scope = Guid.NewGuid().ToString("N");
        var stamp = new FileThumbnailStamp(100, 1536, false);
        int revision = IconHelper.ShellArtworkRevision;
        string Key(int version) => IconHelper.ThumbnailPathPrefix(scope, path, media, version) +
            $"{stamp.FileSize:x}:{stamp.LastWriteTimeUtcTicks:x}:decode=96";
        var stale = (BitmapImage)RuntimeHelpers.GetUninitializedObject(typeof(BitmapImage));
        var current = (BitmapImage)RuntimeHelpers.GetUninitializedObject(typeof(BitmapImage));
        BitmapImage? Warm() => IconHelper.TryGetWarmIcon(path, false, stamp, false, false, 96,
            out var image, out _, out _, scope) ? image : null;
        try
        {
            IconHelper.IndexThumbnailTaskForTest(Key(revision + 1), Task.FromResult<BitmapImage?>(stale));
            Assert.Same(media ? stale : null, Warm());
            IconHelper.IndexThumbnailTaskForTest(Key(revision), Task.FromResult<BitmapImage?>(current));
            Assert.Same(current, Warm());
        }
        finally { IconHelper.ClearCacheScope(scope); }
        Assert.False(IconHelper.HasThumbnailCacheEntryForTest(Key(revision + 1)));
        Assert.False(IconHelper.HasThumbnailCacheEntryForTest(Key(revision)));
    }

    [Fact]
    public async Task SimultaneousColdRequestsShareOneProbeAndWarmLookupsNeverWait()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        int calls = 0;
        var old = new ShellAssociationCache(_ =>
        {
            Interlocked.Increment(ref calls);
            started.TrySetResult();
            if (!release.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException();
            return "old";
        });
        var fresh = new ShellAssociationCache(_ => "replacement");
        Assert.False(old.TryRead(".clip", out _));
        Assert.Equal(0, calls);
        var first = old.ResolveAsync(".clip");
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.False(old.TryRead(".CLIP", out _));
            for (int i = 0; i < 128; i++) Assert.Same(first, old.ResolveAsync(".CLIP"));
            Assert.Equal("replacement", await fresh.ResolveAsync(".clip"));
        }
        finally { release.Set(); }
        Assert.Equal("old", await first);
        Assert.Equal(1, calls);
        Assert.True(fresh.TryRead(".CLIP", out var actual));
        Assert.Equal("replacement", actual);
    }

    [Fact]
    public void NegativeCacheChecksProviderAndModuleVersionWhenReopeningAnUnchangedDocument()
    {
        var dir = Directory.CreateTempSubdirectory("DeskBox-ThumbnailProvider-");
        try
        {
            var clsid = Guid.NewGuid();
            const string module = @"C:\Vendor\PrivateHandler.dll";
            string provider = clsid.ToString("B");
            string key = Path.Combine(dir.FullName, "v3.bin");
            string path = Path.Combine(dir.FullName, "private-drawing.clip");
            string? revision = "version-1";
            string Identity() => Win32Helper.GetThumbnailProviderIdentity(".clip",
                (_, iid) => iid == Win32Helper.ThumbnailProviderId ? provider : null,
                (path, _) => path == $@"CLSID\{provider}\InprocServer32" ? module : null,
                name => revision is null ? null : $"{name}|{revision}")!;
            var stamp = new FileThumbnailStamp(10, 123456, false);
            ShellNoThumbnailLedger Open(string snapshot) => new(key, _ => (true, stamp), _ => snapshot);
            var old = Open(Identity());
            Assert.True(old.RecordNoThumbnail(path));
            old.FlushIfDirty();
            Assert.True(Open(Identity()).HasKnownNoThumbnail(path));
            revision = "version-2";
            var updated = Open(Identity());
            Assert.False(updated.HasKnownNoThumbnail(path));
            Assert.False(updated.HasKnownNoThumbnail(path, stamp, allowDiskProbe: false));
            revision = "version-1";
            provider = Guid.NewGuid().ToString("B");
            Assert.False(Open(Identity()).HasKnownNoThumbnail(path));
            provider = clsid.ToString("B");
            revision = null;
            Assert.NotEqual(Identity(), Identity());
            Assert.False(Open(Identity()).HasKnownNoThumbnail(path));
            string raw = Encoding.UTF8.GetString(File.ReadAllBytes(key));
            Assert.DoesNotContain("private-drawing", raw, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("PrivateHandler", raw, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(provider, raw, StringComparison.OrdinalIgnoreCase);
        }
        finally { dir.Delete(recursive: true); }
    }

    [Fact]
    public void LateSuccessAndFailureCannotRewriteTheNewAssociationLedger()
    {
        var dir = Directory.CreateTempSubdirectory("DeskBox-LateThumbnail-");
        try
        {
            var ledger = new ShellNoThumbnailLedger(Path.Combine(dir.FullName, "ledger.bin"));
            var stamp = new FileThumbnailStamp(9, 88, false);
            string path = Path.Combine(dir.FullName, "test.clip");
            long old = ledger.Revision;
            ledger.Clear();
            Assert.False(ledger.RecordNoThumbnail(path, stamp, old));
            Assert.False(ledger.HasKnownNoThumbnail(path, stamp));
            Assert.True(ledger.RecordNoThumbnail(path, stamp, ledger.Revision));
            ledger.Invalidate(path, old);
            Assert.True(ledger.HasKnownNoThumbnail(path, stamp, allowDiskProbe: false));
            ledger.Invalidate(path, ledger.Revision);
            Assert.False(ledger.HasKnownNoThumbnail(path, stamp));
            ledger.FlushIfDirty();
        }
        finally { dir.Delete(recursive: true); }
    }

    [Fact]
    public void RetiredWorkerCannotThrottleOrResetReplacementProvider()
    {
        const string path = "old.clip";
        const ShellThumbnailProxy.ShellImageMode mode = ShellThumbnailProxy.ShellImageMode.Thumbnail;
        var queue = new ShellThumbnailProxy.BatchQueue(2);
        var old = queue.Admit(mode, 96, path, 1)!.Registration;
        queue.Invalidate();
        ShellThumbnailProxy.InvalidateAssociations();
        var fresh = queue.Admit(mode, 96, path, 2)!.Registration;
        Assert.NotSame(old, fresh);
        old.Failures.Record(path, mode, 96, 10);
        Assert.False(fresh.Failures.IsCoolingDown(path, mode, 96, 11));
        fresh.Failures.Record(path, mode, 96, 12);
        old.Failures.Forget(path, mode, 96);
        Assert.True(fresh.Failures.IsCoolingDown(path, mode, 96, 13));
        fresh.Failures.Invalidate(path);
    }
}
