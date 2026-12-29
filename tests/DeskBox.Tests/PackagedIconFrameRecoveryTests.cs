using DeskBox.Helpers;
using Kind = DeskBox.Helpers.GenericShellIconMatcher.FrameKind;
using Status = DeskBox.Helpers.IconHelper.IconLoadStatus;
using Extraction = DeskBox.Helpers.ShellThumbnailProxy.ExtractionResult;

namespace DeskBox.Tests;

public sealed class PackagedIconFrameRecoveryTests
{
    private static byte[] Page(int size) => size switch
    {
        24 => GenericShellIconMatcherTests.Page(size, 17, 22),
        32 => GenericShellIconMatcherTests.Page(size, 23, 30),
        48 => GenericShellIconMatcherTests.Page(size, 34, 44),
        96 => GenericShellIconMatcherTests.Page(size, 64, 84),
        _ => GenericShellIconMatcherTests.Page(size, 166, 232)
    };

    private static byte[] WithRoundingNoise(byte[] frame, int changed, int delta)
    {
        byte[] copy = frame.ToArray();
        int size = BitConverter.ToInt32(copy, 18);
        int center = size * (size / 2) + size / 2;
        for (int i = 0; i < changed; i++)
        {
            int channel = 138 + (center - changed / 2 + i) * 4;
            Assert.Equal(255, copy[channel + 3]);
            copy[channel] += (byte)delta;
        }
        return copy;
    }

    [Theory]
    [InlineData(48, 24, 17, 22)]
    [InlineData(96, 32, 23, 30)]
    [InlineData(96, 48, 34, 44)]
    [InlineData(256, 48, 34, 44)]
    public async Task SelectedNativeFrameIsVerifiedAgainstItsOwnCanvas(
        int request, int actual, int width, int height)
    {
        byte[] original = GenericShellIconMatcherTests.Page(request, width, height);
        Assert.True(ShellThumbnailProxy.IsLikelyPaddedIconPayload(original));
        byte[] candidate = Assert.IsType<byte[]>(ShellThumbnailProxy.SelectNativeFrame(original, Page(actual)));
        int size = GenericShellIconMatcher.ReferenceSize(candidate, request);
        Assert.Equal(actual, size);
        Assert.Equal(Kind.Unverified, GenericShellIconMatcher.Compare(candidate, Page(request), true));
        var kind = GenericShellIconMatcher.Compare(candidate, Page(size), true);
        Assert.Equal(Kind.Generic, kind);
        byte[] logo = [1, 2, 3];
        var resolved = await IconHelper.SelectRegisteredPackageArtworkAsync(
            request, candidate, Status.Ready, kind,
            size => Task.FromResult(new Extraction(candidate)),
            _ => throw new InvalidOperationException("A small retry is never proof of recovery."),
            () => Task.FromResult<byte[]?>(logo));
        Assert.Same(logo, resolved.Bytes);
        Assert.Equal(Status.Ready, resolved.Status);
    }

    [Fact]
    public async Task ChannelRoundingIsOnlyARecoveryHintForAnIdentifiedPackage()
    {
        var reference = Page(48);
        var frame = WithRoundingNoise(reference, 11, 2);
        Assert.False(GenericShellIconMatcher.Matches(frame, reference));
        Assert.Equal(Kind.Artwork, GenericShellIconMatcher.Compare(frame, reference, false));
        var kind = GenericShellIconMatcher.Compare(frame, reference, true);
        Assert.Equal(Kind.NearGeneric, kind);
        var larger = WithRoundingNoise(Page(96), 11, 1);
        byte[]? logo = null;
        async Task<(byte[]? Bytes, Status Status)> Resolve() =>
            await IconHelper.SelectRegisteredPackageArtworkAsync(48, frame, Status.Ready, kind,
                _ => Task.FromResult(new Extraction(larger)),
                size => Task.FromResult<byte[]?>(Page(size)), () => Task.FromResult(logo));
        var missing = await Resolve();
        Assert.Same(frame, missing.Bytes);
        Assert.Equal(Status.RetryLater, missing.Status);
        logo = [3, 2, 1];
        var recovered = await Resolve();
        Assert.Same(logo, recovered.Bytes);
        Assert.Equal(Status.Ready, recovered.Status);
    }

    [Fact]
    public async Task DistinctLightLogosRemainAuthoritative()
    {
        var reference = Page(48);
        var differentAlpha = reference.ToArray();
        differentAlpha[138 + 4 * (24 * 48 + 24) + 3]--;
        foreach (var frame in new[] { differentAlpha, WithRoundingNoise(reference, 1, 3),
                     WithRoundingNoise(reference, 18, 1) })
        {
            var kind = GenericShellIconMatcher.Compare(frame, reference, true);
            Assert.Equal(Kind.Artwork, kind);
            var result = await IconHelper.SelectRegisteredPackageArtworkAsync(
                48, frame, Status.Ready, kind, _ => throw new InvalidOperationException(),
                _ => throw new InvalidOperationException(), () => throw new InvalidOperationException());
            Assert.Same(frame, result.Bytes);
            Assert.Equal(Status.Ready, result.Status);
        }
    }

    [Theory]
    [InlineData("padded")]
    [InlineData("transient")]
    [InlineData("missing-reference")]
    [InlineData("incomparable")]
    [InlineData("blank")]
    [InlineData("smaller")]
    [InlineData("valid")]
    public async Task OnlyDistinctUnpaddedHigherResolutionRetriesCanBecomeFinal(string scenario)
    {
        var frame = scenario switch
        {
            "padded" => GenericShellIconMatcherTests.Page(96, 33, 43),
            "blank" => new byte[138],
            "smaller" => Page(48),
            _ => GenericShellIconMatcherTests.Page(96, 73, 77)
        };
        int calls = 0;
        var result = await IconHelper.SelectRegisteredPackageArtworkAsync(
            48, Page(48), Status.Ready, Kind.Generic,
            request =>
            {
                Assert.Equal(96, request);
                return Task.FromResult(new Extraction(frame, Transient: scenario == "transient"));
            },
            size => Task.FromResult<byte[]?>(scenario switch
            {
                "missing-reference" => null,
                "incomparable" => Page(48),
                _ => Page(size)
            }),
            () => { calls++; return Task.FromResult<byte[]?>(null); });
        if (scenario == "valid")
        {
            Assert.Equal(0, calls);
            Assert.Same(frame, result.Bytes);
            Assert.Equal(Status.Ready, result.Status);
        }
        else
        {
            Assert.Equal(1, calls);
            Assert.Null(result.Bytes);
            Assert.Equal(Status.RetryLater, result.Status);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CooldownDoesNotLaunchAnotherShellRequest(bool unavailable)
    {
        var status = unavailable ? Status.ProxyUnavailable : Status.RetryLater;
        var result = await IconHelper.SelectRegisteredPackageArtworkAsync(48, null, status, Kind.Unverified,
            _ => throw new InvalidOperationException(), _ => throw new InvalidOperationException(),
            () => Task.FromException<byte[]?>(new TimeoutException()));
        Assert.Null(result.Bytes);
        Assert.Equal(status, result.Status);
    }

    [Fact]
    public async Task RemovedExecutableIndexFallsBackToTheTargetsOwnDefaultResource()
    {
        string key = $"source:{Guid.NewGuid():N}|removed-index:size=48";
        try
        {
            string exe = Path.Combine(Environment.SystemDirectory, "cmd.exe");
            var loader = new IconHelper.DisplayIconLoader(Path.ChangeExtension(exe, ".lnk"),
                new IconHelper.IconSource(exe, 32766, UsesExplicitIconIndex: true), true, 48, key)
            {
                ReadShellIcon = (path, _, _) =>
                {
                    Assert.Equal(exe, path);
                    return Task.FromResult(new Extraction(Page(48)));
                },
                ReadGenericIcon = size => Task.FromResult<byte[]?>(Page(size))
            };
            var resolved = await loader.ReadAsync(false);
            Assert.Equal(Status.Ready, resolved.Status);
            Assert.NotNull(resolved.Bytes);
            Assert.True(IconPngEncoder.TryDecodePngHasVisiblePixels(resolved.Bytes));
            Assert.Equal(resolved.Bytes, IconHelper.GetCachedIconBytesForTest(key));
        }
        finally { IconHelper.RemoveCachedIconBytesForTest(key); }
    }

    [Fact]
    public async Task ExecutableShortcutAlsoChecksReturnedRatherThanRequestedSize()
    {
        string key = $"source:{Guid.NewGuid():N}|test:size=96";
        try
        {
            string target = Path.Combine(Environment.SystemDirectory, "cmd.exe");
            var loader = new IconHelper.DisplayIconLoader(Path.ChangeExtension(target, ".lnk"),
                new IconHelper.IconSource(target), true, 96, key)
            {
                ReadShellIcon = (path, size, overlay) =>
                {
                    Assert.False(overlay);
                    Assert.Equal(96, size);
                    return Task.FromResult(new Extraction(Page(48)));
                },
                ReadGenericIcon = size =>
                {
                    Assert.Equal(48, size);
                    return Task.FromResult<byte[]?>(Page(size));
                }
            };
            var resolved = await loader.ReadAsync(false);
            Assert.Equal(Status.Ready, resolved.Status);
            Assert.NotNull(resolved.Bytes);
            Assert.False(IconHelper.CompressBmpPayloadToPngIfPossible(Page(48)).AsSpan()
                .SequenceEqual(resolved.Bytes));
        }
        finally { IconHelper.RemoveCachedIconBytesForTest(key); }
    }
}
