using DeskBox.Helpers;
using Status = DeskBox.Helpers.IconHelper.IconLoadStatus;

namespace DeskBox.Tests;

public sealed class ExecutableShortcutIconTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("DeskBox-exe-icon-");
    private readonly string _cacheKey = $"source:{Guid.NewGuid():N}|path:shortcut:size=48";
    private readonly byte[] _page = GenericShellIconMatcherTests.Page(48, 34, 44);
    private readonly List<string> _requests = [];

    private string Link => Path.Combine(_root.FullName, "工具 app.LNK");
    private string EmptyTarget => Path.Combine(_root.FullName, "no resources.EXE");

    public void Dispose()
    {
        IconHelper.RemoveCachedIconBytesForTest(_cacheKey);
        _root.Delete(recursive: true);
    }

    private Task<(byte[]? Bytes, Status Status, long RetryAt)> ReadAsync(
        string target, byte[]? reference, Func<string, byte[]> shell,
        bool hideArrow = true, bool explicitIndex = false)
    {
        var source = new IconHelper.IconSource(target, UsesExplicitIconIndex: explicitIndex);
        var loader = new IconHelper.DisplayIconLoader(Link, source, hideArrow, 40, _cacheKey)
        {
            ReadShellIcon = (path, size, overlays) =>
            {
                Assert.Equal(48, size);
                Assert.Equal(!hideArrow, overlays);
                _requests.Add(path);
                return Task.FromResult(new ShellThumbnailProxy.ExtractionResult(shell(path)));
            },
            ReadGenericIcon = size =>
            {
                Assert.True(hideArrow);
                Assert.Equal(48, size);
                return Task.FromResult(reference);
            }
        };
        return loader.ReadAsync(shared: false);
    }

    [Fact]
    public async Task GenericExeFrameFallsThroughToNativeResourceBeforeCaching()
    {
        string executable = Path.Combine(Environment.SystemDirectory, "cmd.exe");
        var result = await ReadAsync(executable, _page, _ => _page.ToArray());
        Assert.Equal(Status.Ready, result.Status);
        Assert.Equal(executable, Assert.Single(_requests));
        Assert.NotNull(result.Bytes);
        Assert.True(IconPngEncoder.TryDecodePngHasVisiblePixels(result.Bytes));
        Assert.False(IconHelper.CompressBmpPayloadToPngIfPossible(_page).AsSpan().SequenceEqual(result.Bytes));
        Assert.Equal(result.Bytes, IconHelper.GetCachedIconBytesForTest(_cacheKey));
    }

    [Fact]
    public async Task GenericExeAndLinkAreRetryableAndTheNextLinkFrameCanRecover()
    {
        File.WriteAllBytes(EmptyTarget, []);
        var missing = await ReadAsync(EmptyTarget, _page, _ => _page.ToArray());
        Assert.Equal(new[] { EmptyTarget, Link }, _requests);
        Assert.Equal(Status.RetryLater, missing.Status);
        Assert.Null(missing.Bytes);
        Assert.False(IconHelper.HasCachedIconBytesForTest(_cacheKey));

        var real = GenericShellIconMatcherTests.Page(48, 34, 44);
        real[138 + (24 * 48 + 24) * 4] ^= 1; // A near-white logo with one different byte.
        _requests.Clear();
        var recovered = await ReadAsync(EmptyTarget, _page, path => path == Link ? real : _page);
        Assert.Equal(new[] { EmptyTarget, Link }, _requests);
        Assert.Equal(Status.Ready, recovered.Status);
        Assert.Equal(IconHelper.CompressBmpPayloadToPngIfPossible(real), recovered.Bytes);
        Assert.Equal(recovered.Bytes, IconHelper.GetCachedIconBytesForTest(_cacheKey));
    }

    [Fact]
    public async Task MissingReferenceKeepsArtworkVisibleWithoutCachingAnUnverifiedFrame()
    {
        var provisional = await ReadAsync(EmptyTarget, null, _ => _page);
        Assert.Same(_page, provisional.Bytes);
        Assert.Equal(Status.RetryLater, provisional.Status);
        Assert.False(IconHelper.HasCachedIconBytesForTest(_cacheKey));
        Assert.Equal(EmptyTarget, Assert.Single(_requests));
    }

    [Fact]
    public async Task MissingExplicitResourceTriesDefaultThenLinkAndReusesOnlyTheRecoveredFrame()
    {
        File.WriteAllBytes(EmptyTarget, []);
        byte[] real = GenericShellIconMatcherTests.Page(48, 28, 28);
        var result = await ReadAsync(EmptyTarget, _page, path => path == Link ? real : _page, explicitIndex: true);
        Assert.Equal(new[] { EmptyTarget, Link }, _requests);
        Assert.Equal(Status.Ready, result.Status);
        Assert.Equal(IconHelper.CompressBmpPayloadToPngIfPossible(real), result.Bytes);

        _requests.Clear();
        var warm = await ReadAsync(EmptyTarget, _page, _ => throw new InvalidOperationException(), explicitIndex: true);
        Assert.Empty(_requests);
        Assert.Equal(result.Bytes, warm.Bytes);
    }

    [Fact]
    public async Task SimilarWhiteTargetWithDistinctArtworkWinsWithoutFallback()
    {
        byte[] white = _page.ToArray();
        white[138 + (22 * 48 + 20) * 4] ^= 1;
        var result = await ReadAsync(EmptyTarget, _page, _ => white);
        Assert.Equal(EmptyTarget, Assert.Single(_requests));
        Assert.Equal(Status.Ready, result.Status);
        Assert.Equal(IconHelper.CompressBmpPayloadToPngIfPossible(white), result.Bytes);
    }

    [Fact]
    public async Task OverlayModeUsesTheOriginalLinkWithoutFilteringIt()
    {
        var result = await ReadAsync(Link, _page, _ => _page, hideArrow: false);
        Assert.Equal(Link, Assert.Single(_requests));
        Assert.Equal(Status.Ready, result.Status);
        Assert.Equal(IconHelper.CompressBmpPayloadToPngIfPossible(_page), result.Bytes);
    }

    [Theory]
    [InlineData(@"\\server.invalid\share\app.exe")]
    [InlineData(@"\\?\UNC\server.invalid\share\app.exe")]
    public async Task RemoteExecutableDoesNotStartAdditionalReadsOrCacheGenericArtwork(string target)
    {
        long started = Environment.TickCount64;
        var result = await ReadAsync(target, _page, _ => _page);
        Assert.Equal(target, Assert.Single(_requests));
        Assert.Same(_page, result.Bytes);
        Assert.Equal(Status.RetryLater, result.Status);
        Assert.True(result.RetryAt > started);
        Assert.False(IconHelper.HasCachedIconBytesForTest(_cacheKey));
    }

    [Fact]
    public async Task ExplicitExecutableResourceDoesNotQueryTheShell()
    {
        string executable = Path.Combine(Environment.SystemDirectory, "cmd.exe");
        var result = await ReadAsync(executable, _page, _ => _page, explicitIndex: true);
        Assert.Empty(_requests);
        Assert.Equal(Status.Ready, result.Status);
        Assert.NotNull(result.Bytes);
        Assert.True(IconPngEncoder.TryDecodePngHasVisiblePixels(result.Bytes));
    }
}
