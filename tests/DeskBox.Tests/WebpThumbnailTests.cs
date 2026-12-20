using DeskBox.Helpers;
using System.Runtime.InteropServices;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;
using Wic = DeskBox.Helpers.WicBuiltInThumbnailDecoder;

namespace DeskBox.Tests;

public sealed class WebpThumbnailTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("DeskBox-WebP-");

    // 120x80 red test frames. The transparent sample has a clear left half.
    // The animation changes from red to blue. No OS WebP encoder is required.
    private const string Lossy = "UklGRlwAAABXRUJQVlA4IFAAAABQBQCdASp4AFAAPm02mUmkIyKhIMgAgA2JaQB2APwAAAxvdTfRtQ5xlAPdTfRtQ5xk/0AA/upl///zBK/IN2of//aWfqWfqWf4qAAAAAAAAA==";
    private const string Lossless = "UklGRiQAAABXRUJQVlA4TBcAAAAvd8ATAAfQnX43ov9hABLC//1SRP9TVwA=";
    private const string Alpha = "UklGRiwAAABXRUJQVlA4TCAAAAAvd8ATEA8wO/M9EfMf8CDMNqo/7RlM4h4R/Q/AqqqDAg==";
    private const string Animation = "UklGRoYAAABXRUJQVlA4WAoAAAACAAAAdwAATwAAQU5JTQYAAAAAAAAAAABBTk1GKgAAAAAAAAAAAHcAAE8AAAAAAAJWUDhMEQAAAC93wBMAB9Cdfjei/4GI6H8AAEFOTUYoAAAAAAAAAAAAdwAATwAAAAAAAFZQOEwQAAAAL3fAEwAHUMsofP8DEdH/AA==";
    private const string Rotate90 = "UklGRlgAAABXRUJQVlA4WAoAAAAIAAAAdwAATwAAVlA4TBcAAAAvd8ATAAfQnX43ov9hABLC//1SRP9TVwBFWElGGgAAAE1NACoAAAAIAAEBEgADAAAAAQAGAAAAAAAA";
    private string FilePath => Path.Combine(_root.FullName, "缩略图 测试.WEBP");
    public void Dispose() => _root.Delete(recursive: true);

    private static Task<Wic.DecodeResult> MissingCodec(string path, int size) =>
        throw new COMException("No Windows WebP codec", unchecked((int)0x88982F50));

    [Theory]
    [InlineData(Lossy, 48, 48, 32)]
    [InlineData(Lossless, 96, 96, 64)]
    [InlineData(Alpha, 24, 24, 16)]
    [InlineData(Animation, 48, 48, 32)]
    [InlineData(Rotate90, 48, 32, 48)]
    [InlineData(Lossless, 256, 120, 80)]
    public async Task MissingExtensionUsesBundledFirstFrame(string encoded, int size, int width, int height)
    {
        File.WriteAllBytes(FilePath, Convert.FromBase64String(encoded));
        Assert.True(IconHelper.IsImageFile(FilePath));
        var result = await WebpThumbnailDecoder.DecodeAsync(FilePath, size, MissingCodec);
        Assert.Equal(Wic.DecodeStatus.Success, result.Status);
        Assert.True(ShellThumbnailProxy.IsVisibleBitmapPayload(result.Bytes!));

        // Exercise a real Windows BMP reader on the result, independently of
        // WebP registration. Check both channels and actual alpha, not just a header.
        using var stream = new InMemoryRandomAccessStream();
        using var writer = new DataWriter(stream);
        writer.WriteBytes(result.Bytes!);
        await writer.StoreAsync();
        await writer.FlushAsync();
        stream.Seek(0);
        var bmp = await BitmapDecoder.CreateAsync(BitmapDecoder.BmpDecoderId, stream);
        Assert.Equal((uint)width, bmp.PixelWidth);
        Assert.Equal((uint)height, bmp.PixelHeight);
        var pixels = (await bmp.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Straight,
            new BitmapTransform(), ExifOrientationMode.IgnoreExifOrientation,
            ColorManagementMode.DoNotColorManage)).DetachPixelData();
        Assert.Equal(encoded == Alpha ? 0 : 255, pixels[3]);
        Assert.True(pixels[^2] > 180 && pixels[^4] < 60);
        Assert.Equal(255, pixels[^1]);
    }

    [Fact]
    public async Task HungOptionalCodecDoesNotBlockTheBundledDecoder()
    {
        File.WriteAllBytes(FilePath, Convert.FromBase64String(Alpha));
        var stalled = new TaskCompletionSource<Wic.DecodeResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            var result = await WebpThumbnailDecoder.DecodeAsync(FilePath, 48, (_, _) => stalled.Task)
                .WaitAsync(TimeSpan.FromSeconds(15));
            Assert.Equal(Wic.DecodeStatus.Success, result.Status);
            Assert.NotNull(result.Bytes);
        }
        finally
        {
            stalled.TrySetResult(new(Wic.DecodeStatus.Unsupported));
        }
    }

    [Fact]
    public async Task PartialAndLockedFilesRecoverAfterCompletion()
    {
        byte[] full = Convert.FromBase64String(Lossless);
        File.WriteAllBytes(FilePath, full[..20]);
        for (int i = 0; i < 3; i++)
        {
            var partial = await WebpThumbnailDecoder.DecodeAsync(FilePath, 48, MissingCodec);
            Assert.Equal(Wic.DecodeStatus.Transient, partial.Status);
            Assert.Equal(i == 2, partial.RetryAt > Environment.TickCount64);
        }
        File.WriteAllBytes(FilePath, full);
        using (File.Open(FilePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            Assert.Equal(Wic.DecodeStatus.Transient,
                (await WebpThumbnailDecoder.DecodeAsync(FilePath, 48, MissingCodec)).Status);
        Assert.Equal(Wic.DecodeStatus.Success,
            (await WebpThumbnailDecoder.DecodeAsync(FilePath, 48, MissingCodec)).Status);
    }

    [Fact]
    public async Task InvalidFileDoesNotSpinOrPoisonReplacementWithSameTimestampAndSize()
    {
        var full = Convert.FromBase64String(Lossless);
        File.WriteAllBytes(FilePath, new byte[full.Length]);
        DateTime time = File.GetLastWriteTimeUtc(FilePath);
        int calls = 0;
        Task<Wic.DecodeResult> Unavailable(string _, int size)
        {
            calls++;
            return Task.FromResult(new Wic.DecodeResult(Wic.DecodeStatus.Unsupported));
        }
        for (int i = 0; i < 2; ++i)
        {
            var invalid = await WebpThumbnailDecoder.DecodeAsync(FilePath, 48, Unavailable);
            Assert.Equal(Wic.DecodeStatus.Unsupported, invalid.Status);
            Assert.Null(invalid.Bytes);
        }
        Assert.Equal(1, calls);
        string next = Path.Combine(_root.FullName, "new.webp");
        File.WriteAllBytes(next, full);
        File.SetLastWriteTimeUtc(next, time);
        File.Move(next, FilePath, overwrite: true);
        var recovered = await WebpThumbnailDecoder.DecodeAsync(FilePath, 48, Unavailable);
        Assert.Equal(Wic.DecodeStatus.Success, recovered.Status);
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task ExplicitWindowsDecoderWinsAndRestrictedImagesNeverUseProxy()
    {
        File.WriteAllBytes(FilePath, Convert.FromBase64String(Lossless));
        var bytes = Wic.EncodeBgraAsBitmapV5(1, 1, [3, 1, 5, 255]);
        var result = await WebpThumbnailDecoder.DecodeAsync(FilePath, 48,
            (_, _) => Task.FromResult(new Wic.DecodeResult(Wic.DecodeStatus.Success, bytes)));
        Assert.Same(bytes, result.Bytes);
        var restricted = await WebpThumbnailDecoder.DecodeAsync(FilePath, 48,
            (_, _) => Task.FromResult(new Wic.DecodeResult(Wic.DecodeStatus.Restricted)));
        Assert.Equal(Wic.DecodeStatus.Restricted, restricted.Status);
        Assert.Null(restricted.Bytes);
    }
}
