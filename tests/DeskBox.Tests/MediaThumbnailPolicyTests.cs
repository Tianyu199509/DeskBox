using DeskBox.Helpers;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;
using Windows.Storage.FileProperties;
using Wic = DeskBox.Helpers.WicBuiltInThumbnailDecoder;

namespace DeskBox.Tests;

public sealed class MediaThumbnailPolicyTests
{
    [Theory]
    [InlineData("app.EXE")]
    [InlineData("art.ico")]
    [InlineData("screen.scr")]
    [InlineData("app.appref-ms")]
    [InlineData("admin.msc")]
    [InlineData("settings.cpl")]
    [InlineData("link.lnk")]
    [InlineData("web.URL")]
    public void InstanceIconsAreExcludedFromTypeSharing(string path)
    {
        Assert.True(IconHelper.RequiresInstanceIcon(path));
        Assert.False(IconHelper.IsSharedExtensionIconCandidate(path, false, true));
    }

    [Fact]
    public void TypeAndMediaChoicesAreNotInstanceIconRequests()
    {
        Assert.False(IconHelper.RequiresInstanceIcon("readme.txt"));
        Assert.False(IconHelper.RequiresInstanceIcon("photo.jpg"));
    }

    [Fact]
    public void OnlyAnImageCanCompleteTheNativePreview()
    {
        Assert.True(IconHelper.IsNativeThumbnailImage(ThumbnailType.Image));
        Assert.False(IconHelper.IsNativeThumbnailImage(ThumbnailType.Icon));
    }

    [Fact]
    public async Task NoCodecIsFinalUnlessTheNativeRequestItselfFailed()
    {
        var unavailable = await Wic.DecodeAsync("photo.webp", 48);
        Assert.Equal(Wic.DecodeStatus.Unsupported, unavailable.Status);
        Assert.Null(IconHelper.MediaRetryAt(false, unavailable));
        Assert.Equal(0L, IconHelper.MediaRetryAt(true, unavailable));
        Assert.Null(IconHelper.MediaRetryAt(true, new(Wic.DecodeStatus.Success)));
        Assert.Null(IconHelper.MediaRetryAt(true, new(Wic.DecodeStatus.Restricted)));
        Assert.Equal(123L, IconHelper.MediaRetryAt(false, new(Wic.DecodeStatus.Transient, RetryAt: 123)));
    }

    [Fact]
    public void OfflineAndOversizedSourcesAreRestrictedBeforeOpeningAStream()
    {
        const long limit = 512L * 1024 * 1024;
        Assert.False(Wic.IsRestricted(limit, (uint)FileAttributes.Normal));
        Assert.True(Wic.IsRestricted(limit + 1, (uint)FileAttributes.Normal));
        Assert.True(Wic.IsRestricted(1024, (uint)FileAttributes.Offline));
        Assert.True(Wic.IsRestricted(1024, 0x00400000)); // FILE_ATTRIBUTE_RECALL_ON_DATA_ACCESS
    }

    [Fact]
    public void CooldownPreservesDeadlineAndOnlyAppliesToTheFailedVersion()
    {
        string path = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.png");
        var stamp = new FileThumbnailStamp(10, 123, false);
        try
        {
            Assert.Equal(0L, Wic.RecordFailure(path, default, 100));
            long deadline = Wic.RecordFailure(path, stamp, 100);
            Assert.Equal(30100L, deadline);
            Assert.Equal(deadline, Wic.RetryAt(path, stamp, 101));
            Assert.Equal(0L, Wic.RetryAt(path, stamp with { FileSize = 11 }, 101));
            Assert.Equal(0L, Wic.RetryAt(path, stamp with { LastWriteTimeUtcTicks = 124 }, 101));
            Assert.Equal(deadline, Wic.RetryAt(path, stamp, deadline - 1));
            Assert.Equal(0L, Wic.RetryAt(path, stamp, deadline));
            Wic.Invalidate(path);
            Assert.Equal(0L, Wic.RetryAt(path, stamp, 102));
        }
        finally { Wic.Invalidate(path); }
    }

    [Theory]
    [InlineData(".jpg")]
    [InlineData(".png")]
    public async Task BuiltInDecoder_ResizesRealImageAfterPartialFileIsReplaced(string extension)
    {
        var dir = Directory.CreateTempSubdirectory();
        string path = Path.Combine(dir.FullName, "素材" + extension);
        try
        {
            await File.WriteAllBytesAsync(path, [0xff, 0xd8]);
            var partial = await Wic.DecodeAsync(path, 48);
            Assert.Null(partial.Bytes);

            bool png = extension == ".png";
            using var stream = new InMemoryRandomAccessStream();
            var encoder = await BitmapEncoder.CreateAsync(
                png ? BitmapEncoder.PngEncoderId : BitmapEncoder.JpegEncoderId, stream);
            var pixels = new byte[120 * 80 * 4];
            for (int i = 0; i < pixels.Length; i += 4)
            {
                pixels[i + 2] = 200;
                pixels[i + 3] = png && i < pixels.Length / 2 ? (byte)0 : (byte)255;
            }
            encoder.SetPixelData(BitmapPixelFormat.Bgra8, png ? BitmapAlphaMode.Straight : BitmapAlphaMode.Ignore,
                120, 80, 96, 96, pixels);
            await encoder.FlushAsync();
            stream.Seek(0);
            using (var output = File.Create(path)) await stream.AsStreamForRead().CopyToAsync(output);

            var result = await Wic.DecodeAsync(path, 48);
            Assert.Equal(Wic.DecodeStatus.Success, result.Status);
            var bytes = Assert.IsType<byte[]>(result.Bytes);
            Assert.Equal(48, BitConverter.ToInt32(bytes, 18));
            Assert.Equal(32, Math.Abs(BitConverter.ToInt32(bytes, 22)));
        }
        finally
        {
            Wic.Invalidate(path);
            dir.Delete(recursive: true);
        }
    }

    [Fact]
    public void WarmLookupDoesNotLoadTheLedgerOrEvictANewerStamp()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            string path = Path.Combine(dir.FullName, "document.pdf");
            string backing = Path.Combine(dir.FullName, "ledger.bin");
            var stamp = new FileThumbnailStamp(100, 123, false);
            var writer = new ShellNoThumbnailLedger(backing);
            writer.RecordNoThumbnail(path, stamp);
            writer.FlushIfDirty();

            var reader = new ShellNoThumbnailLedger(backing);
            bool Warm(FileThumbnailStamp version) => IconHelper.IsSharedExtensionWarmIconFinal(
                path, version, false, reader, registeredThumbnailProviderOverride: true);
            Assert.False(Warm(stamp));
            Assert.True(reader.HasKnownNoThumbnail(path, stamp));
            Assert.False(Warm(stamp with { LastWriteTimeUtcTicks = 122 }));
            Assert.True(Warm(stamp));
        }
        finally { dir.Delete(recursive: true); }
    }
}
