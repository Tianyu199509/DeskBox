using System.Collections.Concurrent;
using DeskBox.Platform;
using Windows.Graphics.Imaging;
using Windows.UI;

namespace DeskBox.Services;

internal readonly record struct GlanceImagePalette(Color Primary, Color Secondary);

internal sealed record GlanceImageAnalysis(
    GlanceImagePalette Palette,
    byte[] LuminanceGrid,
    byte[] BrightRatioGrid,
    int GridWidth,
    int GridHeight,
    int SourceWidth,
    int SourceHeight,
    byte[]? CoverageGrid = null,
    bool HasPalette = true);

/// <summary>
/// Extracts a compact two-color palette and an 8x8 spatial luminance grid from
/// Glance images. Images are decoded once to a tiny sample and cached by
/// path/write stamp so rotation and layout changes do no repeated work.
/// </summary>
internal sealed class GlanceImagePaletteService
{
    private const uint SampleEdge = 40;
    private const int DefaultGridSize = 8;
    private const int MaxCacheEntries = 80;
    private const int MaxFailedEntries = 64;
    private const long StatFastPathTtlMs = 2000;
    private const double BrightPixelLuminanceThreshold = 0.34;

    private static readonly double[] SrgbToLinearLut = CreateSrgbToLinearLut();

    public static GlanceImagePaletteService Shared { get; } = new();

    private sealed record CacheEntry(GlanceImageAnalysis Analysis, long AccessOrder);
    private sealed record FailedStampEntry(long FileLength, long LastWriteTicks, long RecordedAtMs);
    private sealed record PathStatCacheEntry(string CacheKey, long RecordedAtMs);

    private readonly object _cacheGate = new();
    private readonly Dictionary<string, CacheEntry> _cache = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, FailedStampEntry> _failedPaths = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, PathStatCacheEntry> _recentPathKeys = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, Lazy<Task<GlanceImageAnalysis?>>> _inFlightAnalyses =
        new(StringComparer.OrdinalIgnoreCase);
    private long _accessOrder;

    public bool TryGetCachedAnalysis(
        string? path,
        out GlanceImageAnalysis? analysis)
    {
        analysis = null;
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        string resolvedPath = Win32Helper.ResolveUnvirtualizedPhysicalPath(path);
        long nowMs = Environment.TickCount64;
        string? cacheKey = null;

        lock (_cacheGate)
        {
            if (_recentPathKeys.TryGetValue(resolvedPath, out PathStatCacheEntry? statEntry) &&
                (nowMs - statEntry.RecordedAtMs) < StatFastPathTtlMs)
            {
                cacheKey = statEntry.CacheKey;
            }
        }

        if (cacheKey is null)
        {
            if (!TryCreateCacheKey(resolvedPath, out string computedKey))
            {
                return false;
            }

            cacheKey = computedKey;
            lock (_cacheGate)
            {
                _recentPathKeys[resolvedPath] = new PathStatCacheEntry(cacheKey, nowMs);
            }
        }

        lock (_cacheGate)
        {
            if (_cache.TryGetValue(cacheKey, out CacheEntry? cached))
            {
                _cache[cacheKey] = cached with { AccessOrder = ++_accessOrder };
                analysis = cached.Analysis;
                return true;
            }
        }

        return false;
    }

    public async Task<GlanceImagePalette?> GetPaletteAsync(
        string? path,
        CancellationToken cancellationToken = default)
    {
        GlanceImageAnalysis? analysis = await GetAnalysisAsync(path, cancellationToken).ConfigureAwait(false);
        return analysis is { HasPalette: true } ? analysis.Palette : null;
    }

    public async Task<GlanceImageAnalysis?> GetAnalysisAsync(
        string? path,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        string resolvedPath = Win32Helper.ResolveUnvirtualizedPhysicalPath(path);
        if (!TryCreateCacheKey(resolvedPath, out string cacheKey, out long fileLength, out long writeTicks))
        {
            return null;
        }

        lock (_cacheGate)
        {
            _recentPathKeys[resolvedPath] = new PathStatCacheEntry(cacheKey, Environment.TickCount64);
            if (_cache.TryGetValue(cacheKey, out CacheEntry? cached))
            {
                _cache[cacheKey] = cached with { AccessOrder = ++_accessOrder };
                return cached.Analysis;
            }

            if (_failedPaths.TryGetValue(resolvedPath, out FailedStampEntry? failed) &&
                failed.FileLength == fileLength &&
                failed.LastWriteTicks == writeTicks &&
                (Environment.TickCount64 - failed.RecordedAtMs) < 60_000)
            {
                return null;
            }
        }

        Lazy<Task<GlanceImageAnalysis?>> inFlight = _inFlightAnalyses.GetOrAdd(
            cacheKey,
            _ => new Lazy<Task<GlanceImageAnalysis?>>(
                () => ComputeAndCacheAnalysisAsync(resolvedPath, cacheKey, fileLength, writeTicks)));

        try
        {
            return await inFlight.Value.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            if (inFlight.IsValueCreated && inFlight.Value.IsCompleted)
            {
                _inFlightAnalyses.TryRemove(new KeyValuePair<string, Lazy<Task<GlanceImageAnalysis?>>>(cacheKey, inFlight));
            }
        }
    }

    private async Task<GlanceImageAnalysis?> ComputeAndCacheAnalysisAsync(
        string resolvedPath,
        string cacheKey,
        long fileLength,
        long writeTicks)
    {
        try
        {
            GlanceImageAnalysis? analysis = await Task.Run(async () =>
            {
                await using var fileStream = new FileStream(
                    resolvedPath,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete,
                    bufferSize: 4096,
                    FileOptions.Asynchronous | FileOptions.SequentialScan);
                using var stream = fileStream.AsRandomAccessStream();
                BitmapDecoder decoder = await BitmapDecoder.CreateAsync(stream).AsTask().ConfigureAwait(false);
                uint rawWidth = Math.Max(1, decoder.PixelWidth);
                uint rawHeight = Math.Max(1, decoder.PixelHeight);
                uint orientedWidth = Math.Max(1, decoder.OrientedPixelWidth);
                uint orientedHeight = Math.Max(1, decoder.OrientedPixelHeight);
                uint targetWidth = Math.Max(1, Math.Min(SampleEdge, rawWidth));
                uint targetHeight = Math.Max(1, Math.Min(SampleEdge, rawHeight));
                var transform = new BitmapTransform
                {
                    ScaledWidth = targetWidth,
                    ScaledHeight = targetHeight,
                    InterpolationMode = BitmapInterpolationMode.Fant
                };

                PixelDataProvider provider;
                try
                {
                    provider = await decoder.GetPixelDataAsync(
                        BitmapPixelFormat.Bgra8,
                        BitmapAlphaMode.Premultiplied,
                        transform,
                        ExifOrientationMode.RespectExifOrientation,
                        ColorManagementMode.ColorManageToSRgb).AsTask().ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    App.LogVerbose($"[GlanceImagePalette] sRGB color manage fallback for '{resolvedPath}': {ex.Message}");
                    provider = await decoder.GetPixelDataAsync(
                        BitmapPixelFormat.Bgra8,
                        BitmapAlphaMode.Premultiplied,
                        transform,
                        ExifOrientationMode.RespectExifOrientation,
                        ColorManagementMode.DoNotColorManage).AsTask().ConfigureAwait(false);
                }

                byte[] pixels = provider.DetachPixelData();
                GlanceImagePalette? palette = ExtractPalette(pixels);
                bool hasPalette = palette is not null;

                bool rotated = rawWidth != orientedWidth && rawHeight != orientedHeight;
                int sampleWidth = (int)(rotated ? targetHeight : targetWidth);
                int sampleHeight = (int)(rotated ? targetWidth : targetHeight);
                if ((long)sampleWidth * sampleHeight * 4 > pixels.Length)
                {
                    sampleWidth = (int)targetWidth;
                    sampleHeight = (int)targetHeight;
                }

                if (!hasPalette)
                {
                    int emptyCells = DefaultGridSize * DefaultGridSize;
                    return new GlanceImageAnalysis(
                        new GlanceImagePalette(Color.FromArgb(0xFF, 0, 0, 0), Color.FromArgb(0xFF, 0, 0, 0)),
                        new byte[emptyCells],
                        new byte[emptyCells],
                        DefaultGridSize,
                        DefaultGridSize,
                        (int)orientedWidth,
                        (int)orientedHeight,
                        new byte[emptyCells],
                        HasPalette: false);
                }

                (byte[] luminanceGrid, byte[] brightRatioGrid, byte[] coverageGrid) =
                    ExtractLuminanceGridWithCoverage(
                        pixels,
                        sampleWidth,
                        sampleHeight,
                        DefaultGridSize,
                        DefaultGridSize);
                return new GlanceImageAnalysis(
                    palette!.Value,
                    luminanceGrid,
                    brightRatioGrid,
                    DefaultGridSize,
                    DefaultGridSize,
                    (int)orientedWidth,
                    (int)orientedHeight,
                    coverageGrid,
                    HasPalette: true);
            }).ConfigureAwait(false);

            if (analysis is null)
            {
                RecordFailure(resolvedPath, fileLength, writeTicks);
                return null;
            }

            lock (_cacheGate)
            {
                _failedPaths.Remove(resolvedPath);
                _cache[cacheKey] = new CacheEntry(analysis, ++_accessOrder);
                if (_cache.Count > MaxCacheEntries)
                {
                    string oldestKey = _cache.MinBy(pair => pair.Value.AccessOrder).Key;
                    _cache.Remove(oldestKey);
                }
            }

            return analysis;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            RecordFailure(resolvedPath, fileLength, writeTicks);
            App.LogVerbose($"[GlanceImagePalette] Failed to sample '{resolvedPath}': {ex.Message}");
            return null;
        }
    }

    private void RecordFailure(string resolvedPath, long fileLength, long writeTicks)
    {
        lock (_cacheGate)
        {
            _failedPaths[resolvedPath] = new FailedStampEntry(fileLength, writeTicks, Environment.TickCount64);
            if (_failedPaths.Count > MaxFailedEntries)
            {
                string? oldest = null;
                long oldestTs = long.MaxValue;
                foreach (KeyValuePair<string, FailedStampEntry> entry in _failedPaths)
                {
                    if (entry.Value.RecordedAtMs < oldestTs)
                    {
                        oldestTs = entry.Value.RecordedAtMs;
                        oldest = entry.Key;
                    }
                }

                if (oldest is not null)
                {
                    _failedPaths.Remove(oldest);
                }
            }
        }
    }

    internal static (byte[] LuminanceGrid, byte[] BrightRatioGrid) ExtractLuminanceGrid(
        ReadOnlySpan<byte> bgraPixels,
        int width,
        int height,
        int gridWidth = DefaultGridSize,
        int gridHeight = DefaultGridSize)
    {
        (byte[] luminanceGrid, byte[] brightRatioGrid, _) = ExtractLuminanceGridWithCoverage(
            bgraPixels,
            width,
            height,
            gridWidth,
            gridHeight);
        return (luminanceGrid, brightRatioGrid);
    }

    internal static (byte[] LuminanceGrid, byte[] BrightRatioGrid, byte[] CoverageGrid) ExtractLuminanceGridWithCoverage(
        ReadOnlySpan<byte> bgraPixels,
        int width,
        int height,
        int gridWidth = DefaultGridSize,
        int gridHeight = DefaultGridSize)
    {
        int safeGridWidth = Math.Max(1, gridWidth);
        int safeGridHeight = Math.Max(1, gridHeight);
        int cellCount = safeGridWidth * safeGridHeight;
        byte[] luminanceGrid = new byte[cellCount];
        byte[] brightRatioGrid = new byte[cellCount];
        byte[] coverageGrid = new byte[cellCount];

        if (width <= 0 || height <= 0 || bgraPixels.Length < (long)width * height * 4)
        {
            return (luminanceGrid, brightRatioGrid, coverageGrid);
        }

        Span<double> luminanceSum = cellCount <= 128
            ? stackalloc double[cellCount]
            : new double[cellCount];
        Span<double> brightSum = cellCount <= 128
            ? stackalloc double[cellCount]
            : new double[cellCount];
        Span<double> weightSum = cellCount <= 128
            ? stackalloc double[cellCount]
            : new double[cellCount];
        Span<int> slotCount = cellCount <= 128
            ? stackalloc int[cellCount]
            : new int[cellCount];

        for (int y = 0; y < height; y++)
        {
            int gyStart = Math.Clamp((y * safeGridHeight) / height, 0, safeGridHeight - 1);
            int gyEnd = height < safeGridHeight
                ? Math.Clamp((((y + 1) * safeGridHeight) - 1) / height, gyStart, safeGridHeight - 1)
                : gyStart;
            int rowOffset = y * width * 4;

            for (int x = 0; x < width; x++)
            {
                int pixelIndex = rowOffset + (x * 4);
                byte alphaByte = bgraPixels[pixelIndex + 3];
                int gxStart = Math.Clamp((x * safeGridWidth) / width, 0, safeGridWidth - 1);
                int gxEnd = width < safeGridWidth
                    ? Math.Clamp((((x + 1) * safeGridWidth) - 1) / width, gxStart, safeGridWidth - 1)
                    : gxStart;

                if (alphaByte < 26)
                {
                    for (int gy = gyStart; gy <= gyEnd; gy++)
                    {
                        int cellRowOffset = gy * safeGridWidth;
                        for (int gx = gxStart; gx <= gxEnd; gx++)
                        {
                            slotCount[cellRowOffset + gx]++;
                        }
                    }

                    continue;
                }

                byte blueByte = bgraPixels[pixelIndex];
                byte greenByte = bgraPixels[pixelIndex + 1];
                byte redByte = bgraPixels[pixelIndex + 2];
                if (alphaByte < 255)
                {
                    int half = alphaByte / 2;
                    redByte = (byte)Math.Min(255, ((redByte * 255) + half) / alphaByte);
                    greenByte = (byte)Math.Min(255, ((greenByte * 255) + half) / alphaByte);
                    blueByte = (byte)Math.Min(255, ((blueByte * 255) + half) / alphaByte);
                }

                double luminance =
                    (0.2126 * SrgbToLinearLut[redByte]) +
                    (0.7152 * SrgbToLinearLut[greenByte]) +
                    (0.0722 * SrgbToLinearLut[blueByte]);
                double weight = alphaByte / 255.0;

                for (int gy = gyStart; gy <= gyEnd; gy++)
                {
                    int cellRowOffset = gy * safeGridWidth;
                    for (int gx = gxStart; gx <= gxEnd; gx++)
                    {
                        int cellIndex = cellRowOffset + gx;
                        luminanceSum[cellIndex] += luminance * weight;
                        if (luminance >= BrightPixelLuminanceThreshold)
                        {
                            brightSum[cellIndex] += weight;
                        }
                        weightSum[cellIndex] += weight;
                        slotCount[cellIndex]++;
                    }
                }
            }
        }

        for (int i = 0; i < cellCount; i++)
        {
            int slots = slotCount[i];
            double totalWeight = weightSum[i];
            if (slots > 0)
            {
                coverageGrid[i] = (byte)Math.Clamp(Math.Round((totalWeight / slots) * 255.0), 0, 255);
            }

            if (totalWeight <= 0)
            {
                continue;
            }

            luminanceGrid[i] = (byte)Math.Clamp(Math.Round((luminanceSum[i] / totalWeight) * 255.0), 0, 255);
            brightRatioGrid[i] = (byte)Math.Clamp(Math.Round((brightSum[i] / totalWeight) * 255.0), 0, 255);
        }

        return (luminanceGrid, brightRatioGrid, coverageGrid);
    }

    private static bool TryCreateCacheKey(string? path, out string cacheKey) =>
        TryCreateCacheKey(path, out cacheKey, out _, out _);

    private static bool TryCreateCacheKey(
        string? path,
        out string cacheKey,
        out long fileLength,
        out long writeTicks)
    {
        cacheKey = string.Empty;
        fileLength = 0;
        writeTicks = 0;
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            return false;
        }

        try
        {
            var fileInfo = new FileInfo(path);
            fileLength = fileInfo.Length;
            writeTicks = fileInfo.LastWriteTimeUtc.Ticks;
            cacheKey = $"{fileInfo.FullName}|{fileLength}|{writeTicks}";
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static double[] CreateSrgbToLinearLut()
    {
        double[] lut = new double[256];
        for (int i = 0; i < 256; i++)
        {
            double channel = i / 255.0;
            lut[i] = channel <= 0.04045
                ? channel / 12.92
                : Math.Pow((channel + 0.055) / 1.055, 2.4);
        }
        return lut;
    }

    internal static GlanceImagePalette? ExtractPalette(ReadOnlySpan<byte> bgraPixels)
    {
        if (bgraPixels.Length < 4)
        {
            return null;
        }

        bool hasAnySample = false;
        (double R, double G, double B, double Weight) first = default;
        for (int i = 0; i <= bgraPixels.Length - 4; i += 4)
        {
            if (!TryReadWeightedSample(bgraPixels, i, out var sample))
            {
                continue;
            }

            if (!hasAnySample || sample.Weight > first.Weight)
            {
                first = sample;
                hasAnySample = true;
            }
        }

        if (!hasAnySample)
        {
            return null;
        }

        (double R, double G, double B, double Weight) second = first;
        double bestSecondScore = -1;
        for (int i = 0; i <= bgraPixels.Length - 4; i += 4)
        {
            if (!TryReadWeightedSample(bgraPixels, i, out var sample))
            {
                continue;
            }

            double score = ColorDistanceSquared(sample, first) * sample.Weight;
            if (score > bestSecondScore)
            {
                bestSecondScore = score;
                second = sample;
            }
        }

        if (ColorDistanceSquared(first, second) < 64)
        {
            return new GlanceImagePalette(ToColor(first), ToColor(first));
        }

        for (int iteration = 0; iteration < 6; iteration++)
        {
            var firstAccumulator = new ColorAccumulator();
            var secondAccumulator = new ColorAccumulator();
            for (int i = 0; i <= bgraPixels.Length - 4; i += 4)
            {
                if (!TryReadWeightedSample(bgraPixels, i, out var sample))
                {
                    continue;
                }

                if (ColorDistanceSquared(sample, first) <= ColorDistanceSquared(sample, second))
                {
                    firstAccumulator.Add(sample);
                }
                else
                {
                    secondAccumulator.Add(sample);
                }
            }

            if (firstAccumulator.Weight > 0)
            {
                first = firstAccumulator.ToSample();
            }

            if (secondAccumulator.Weight > 0)
            {
                second = secondAccumulator.ToSample();
            }
        }

        double firstWeight = 0;
        double secondWeight = 0;
        for (int i = 0; i <= bgraPixels.Length - 4; i += 4)
        {
            if (!TryReadWeightedSample(bgraPixels, i, out var sample))
            {
                continue;
            }

            if (ColorDistanceSquared(sample, first) <= ColorDistanceSquared(sample, second))
            {
                firstWeight += sample.Weight;
            }
            else
            {
                secondWeight += sample.Weight;
            }
        }

        return firstWeight >= secondWeight
            ? new GlanceImagePalette(ToColor(first), ToColor(second))
            : new GlanceImagePalette(ToColor(second), ToColor(first));
    }

    private static bool TryReadWeightedSample(
        ReadOnlySpan<byte> bgraPixels,
        int index,
        out (double R, double G, double B, double Weight) sample)
    {
        double alpha = bgraPixels[index + 3] / 255.0;
        if (alpha < 0.10)
        {
            sample = default;
            return false;
        }

        double red = Math.Clamp(bgraPixels[index + 2] / alpha, 0, 255);
        double green = Math.Clamp(bgraPixels[index + 1] / alpha, 0, 255);
        double blue = Math.Clamp(bgraPixels[index] / alpha, 0, 255);
        double maximum = Math.Max(red, Math.Max(green, blue));
        double minimum = Math.Min(red, Math.Min(green, blue));
        double saturation = (maximum - minimum) / 255.0;
        double luminance = ((red * 0.2126) + (green * 0.7152) + (blue * 0.0722)) / 255.0;
        double midtoneWeight = 0.72 + ((1.0 - Math.Abs(luminance - 0.52)) * 0.28);
        double weight = alpha * (0.48 + (saturation * 0.92)) * midtoneWeight;
        sample = (red, green, blue, weight);
        return true;
    }

    private static double ColorDistanceSquared(
        (double R, double G, double B, double Weight) first,
        (double R, double G, double B, double Weight) second)
    {
        double red = first.R - second.R;
        double green = first.G - second.G;
        double blue = first.B - second.B;
        return (red * red) + (green * green) + (blue * blue);
    }

    private static Color ToColor((double R, double G, double B, double Weight) sample) =>
        Color.FromArgb(
            0xFF,
            (byte)Math.Clamp(Math.Round(sample.R), 0, 255),
            (byte)Math.Clamp(Math.Round(sample.G), 0, 255),
            (byte)Math.Clamp(Math.Round(sample.B), 0, 255));

    private struct ColorAccumulator
    {
        public double Red;
        public double Green;
        public double Blue;
        public double Weight;

        public void Add((double R, double G, double B, double Weight) sample)
        {
            Red += sample.R * sample.Weight;
            Green += sample.G * sample.Weight;
            Blue += sample.B * sample.Weight;
            Weight += sample.Weight;
        }

        public readonly (double R, double G, double B, double Weight) ToSample() =>
            (Red / Weight, Green / Weight, Blue / Weight, Weight);
    }
}
