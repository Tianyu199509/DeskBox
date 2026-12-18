namespace DeskBox.Services;

public sealed record IconDeliveryDiagnostic(
    long NativeImages, long NativeIconFallbacks, long WicImages, long WicMisses,
    long WidgetResults, long RecommendationResults, long SearchResults,
    long MissingImages, long ProvisionalImages,
    long LastRecommendationListMs, long LastRecommendationFirstIconMs,
    long PackageLargerFrameRecoveries, long PackageLogoRecoveries);

// Process totals only. Neither filenames nor queries belong in the support bundle.
internal static class IconDeliveryDiagnostics
{
    private static long _nativeImages, _nativeIcons, _wicImages, _wicMisses;
    private static long _widgetResults, _recommendationResults, _searchResults, _missing, _provisional;
    private static long _listMs = -1, _firstIconMs = -1;
    private static long _largerFrameRecoveries, _logoRecoveries;

    internal static void RecordPackageRecovery(bool usedLogo) =>
        Interlocked.Increment(ref (usedLogo ? ref _logoRecoveries : ref _largerFrameRecoveries));

    internal static void RecordNative(bool isImage) =>
        Interlocked.Increment(ref (isImage ? ref _nativeImages : ref _nativeIcons));

    internal static void RecordWic(bool success) =>
        Interlocked.Increment(ref (success ? ref _wicImages : ref _wicMisses));

    internal static void RecordWidget(bool hasIcon, bool provisional) =>
        RecordResult(ref _widgetResults, hasIcon, provisional);

    internal static void RecordSearch(bool recommendation, bool hasIcon, bool provisional) =>
        RecordResult(ref (recommendation ? ref _recommendationResults : ref _searchResults), hasIcon, provisional);

    private static void RecordResult(ref long results, bool hasIcon, bool provisional)
    {
        Interlocked.Increment(ref results);
        if (!hasIcon) Interlocked.Increment(ref _missing);
        else if (provisional) Interlocked.Increment(ref _provisional);
    }

    internal static void RecordRecommendationList(long elapsedMs)
    {
        Interlocked.Exchange(ref _listMs, elapsedMs);
        Interlocked.Exchange(ref _firstIconMs, -1);
    }

    internal static void RecordFirstRecommendationIcon(long elapsedMs) =>
        Interlocked.CompareExchange(ref _firstIconMs, elapsedMs, -1);

    internal static IconDeliveryDiagnostic Snapshot() => new(
        Interlocked.Read(ref _nativeImages), Interlocked.Read(ref _nativeIcons),
        Interlocked.Read(ref _wicImages), Interlocked.Read(ref _wicMisses),
        Interlocked.Read(ref _widgetResults), Interlocked.Read(ref _recommendationResults),
        Interlocked.Read(ref _searchResults), Interlocked.Read(ref _missing),
        Interlocked.Read(ref _provisional), Interlocked.Read(ref _listMs), Interlocked.Read(ref _firstIconMs),
        Interlocked.Read(ref _largerFrameRecoveries), Interlocked.Read(ref _logoRecoveries));
}
