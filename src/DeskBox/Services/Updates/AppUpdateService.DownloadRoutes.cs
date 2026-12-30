using System.Buffers;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using DeskBox.Models;

namespace DeskBox.Services;

public sealed partial class AppUpdateService
{
    private readonly Func<bool> _isChinaRegion;
    private static readonly Lazy<HttpClient> SharedMirrorClient = new(() => CreateUpdateHttpClient(isMirror: true));
    private readonly HttpClient? _mirrorHttpClient;
    internal Func<bool> AutoSwitchDownloadRoute { get; init; } = static () => true;
    internal TimeProvider DownloadClock { get; init; } = TimeProvider.System;

    // Only the active network attempt is selectable. A user switch cancels its reads,
    // while the outer download keeps ownership of the temporary file and its offset.
    private readonly object _routeGate = new();
    private List<Uri>? _selectableRoutes;
    private CancellationTokenSource? _routeCancellation;
    private Uri? _currentRoute;
    private Uri? _requestedRoute;

    public Task<bool> SwitchDownloadRouteAsync(string host)
    {
        lock (_routeGate)
        {
            Uri? route = _selectableRoutes?.Find(candidate => candidate.Host == host);
            if (route is null || route == _currentRoute || _routeCancellation is null)
                return Task.FromResult(false);
            _requestedRoute = route;
            _routeCancellation.Cancel();
            return Task.FromResult(true);
        }
    }

    private sealed record InstallerTransfer(Uri Origin, long? Size, FileStream File, IncrementalHash Hash,
        IProgress<AppUpdateDownloadProgress>? Progress, bool ShowRoutes, CancellationToken Caller);

    private async Task<AppUpdateDownloadResult> DownloadInstallerBytesAsync(
        AppUpdateManifest manifest, Uri origin, string tempPath, string digest,
        IProgress<AppUpdateDownloadProgress>? progress, CancellationToken cancellationToken)
    {
        List<Uri> routes = UpdateDownloadRoutes.ForInstaller(manifest, origin, _isChinaRegion(), CurrentInstallerArchitectureSuffix);
        var visited = new HashSet<Uri>();
        int automaticSwitches = 0;
        bool retriedConnection = false;
        Uri route = origin;
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        await using var file = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None,
            128 * 1024, useAsync: true);
        var transfer = new InstallerTransfer(origin, manifest.Size > 0 ? manifest.Size : null,
            file, hash, progress, routes.Count > 1, cancellationToken);
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            visited.Add(route);
            Uri? next = automaticSwitches < 2
                ? routes.Find(candidate => !visited.Contains(candidate))
                : null;
            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            lock (_routeGate)
            {
                _selectableRoutes = routes;
                _routeCancellation = attempt;
                _currentRoute = route;
            }

            AppUpdateDownloadResult failure;
            bool interrupted = false;
            Uri? requested;
            try
            {
                await ReadInstallerRouteAsync(route, transfer, next is not null, attempt.Token).ConfigureAwait(false);
                lock (_routeGate)
                {
                    _routeCancellation = null;
                }
                var actual = hash.GetHashAndReset();
                if (Convert.ToHexString(actual).Equals(digest, StringComparison.OrdinalIgnoreCase))
                    return AppUpdateDownloadResult.Completed(tempPath);
                // The corrupt prefix could have come from either side of a resumed request.
                file.SetLength(0);
                failure = AppUpdateDownloadResult.Failed(AppUpdateDownloadFailureKind.HashMismatch);
            }
            catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException)
            {
                cancellationToken.ThrowIfCancellationRequested();
                // A header/body timeout is not caller cancellation. On a
                // single route, resume verified bytes instead of forcing
                // the user to restart the entire download. Never retry a
                // bad certificate, response, redirect, hash or policy denial.
                interrupted = !attempt.IsCancellationRequested &&
                    ex is OperationCanceledException or HttpRequestException
                    {
                        HttpRequestError: HttpRequestError.ConnectionError or
                            HttpRequestError.NameResolutionError or HttpRequestError.ResponseEnded
                    };
                failure = AppUpdateDownloadResult.Failed(AppUpdateDownloadFailureKind.Network, ex.Message);
            }
            finally
            {
                lock (_routeGate)
                {
                    requested = _requestedRoute;
                    _selectableRoutes = null;
                    _requestedRoute = null;
                    _currentRoute = null;
                    _routeCancellation = null;
                }
            }

            Uri? replacement = requested;
            if (replacement is null && next is not null && AutoSwitchDownloadRoute())
            {
                replacement = next;
                automaticSwitches++;
            }
            if (replacement is null && interrupted && !retriedConnection && automaticSwitches == 0)
            {
                retriedConnection = true;
                App.Log($"[Update] Retrying interrupted transfer from {route.Host}, offset={file.Length}");
                await Task.Delay(350, cancellationToken).ConfigureAwait(false);
                continue;
            }
            if (replacement is null) return failure;
            App.Log($"[Update] Switching download from {route.Host} to {replacement.Host}, offset={file.Length}, reason={(requested is null ? failure.FailureKind.ToString() : "manual")}");
            route = replacement;
        }
    }

    private async Task<HttpResponseMessage> OpenInstallerStreamAsync(Uri route, Uri origin, long? offset, CancellationToken token)
    {
        bool mirror = route != origin;
        HttpClient client = mirror ? _mirrorHttpClient ?? SharedMirrorClient.Value : _httpClient;
        Uri target = route;
        for (int hop = 0; ; hop++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, target);
            request.Headers.AcceptEncoding.ParseAdd("identity");
            if (offset.HasValue) request.Headers.Range = new RangeHeaderValue(offset, null);
            var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            if (!mirror || (int)response.StatusCode is < 300 or >= 400) return response;
            using (response)
            {
                if (hop >= 4 || response.Headers.Location is not { } location ||
                    !Uri.TryCreate(target, location, out var redirect) ||
                    redirect.Scheme != "https" || !redirect.IsDefaultPort || redirect.UserInfo.Length != 0 ||
                    !(redirect == origin || redirect.Host == route.Host ||
                      redirect.Host is "release-assets.githubusercontent.com" or "objects.githubusercontent.com"))
                    throw new HttpRequestException("Untrusted installer mirror redirect.");
                target = redirect;
            }
        }
    }

    // A 200 response replaces the partial file; only a matching 206 can append to it.
    private static (long? Total, bool Restarted) PrepareInstallerResponse(HttpResponseMessage response, InstallerTransfer transfer)
    {
        long? total = transfer.Size;
        var file = transfer.File;
        long offset = file.Length;
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentType?.MediaType == "text/html" || response.Content.Headers.ContentEncoding.Any(e => e != "identity"))
            throw new HttpRequestException("Expected an unencoded installer.");
        bool restarted = false;
        if (response.StatusCode == HttpStatusCode.PartialContent)
        {
            var range = response.Content.Headers.ContentRange;
            if (range?.Unit != "bytes" || range.From != offset || range.Length is not > 0 ||
                range.To != range.Length - 1 || (total.HasValue && range.Length != total))
                throw new HttpRequestException("Invalid installer Content-Range.");
            total ??= range.Length;
        }
        else if (response.StatusCode == HttpStatusCode.OK)
        {
            if (total.HasValue && response.Content.Headers.ContentLength is long length && length != total)
                throw new HttpRequestException("Incorrect installer size.");
            total ??= response.Content.Headers.ContentLength;
            restarted = offset > 0;
            if (restarted)
            {
                file.SetLength(0);
                // Bytes already hashed for the previous route are being replaced.
                transfer.Hash.GetHashAndReset();
            }
        }
        else throw new HttpRequestException($"Unexpected installer response {(int)response.StatusCode}.");

        return (total, restarted);
    }

    private async Task ReadInstallerRouteAsync(Uri route, InstallerTransfer transfer, bool hasAutomaticFallback,
        CancellationToken attempt)
    {
        var file = transfer.File;
        var progress = transfer.Progress;
        string? host = transfer.ShowRoutes ? route.Host : null;
        progress?.Report(new AppUpdateDownloadProgress(file.Length, transfer.Size, host));
        long? resumeAt = file.Length > 0 && transfer.Size.HasValue ? file.Length : null;
        using var response = await OpenInstallerStreamAsync(route, transfer.Origin, resumeAt, attempt).ConfigureAwait(false);
        var (total, restarted) = PrepareInstallerResponse(response, transfer);
        if (restarted) progress?.Report(new AppUpdateDownloadProgress(0, total, host, true));
        await using var stream = await response.Content.ReadAsStreamAsync(attempt).ConfigureAwait(false);
        file.Position = file.Length;
        long windowStart = DownloadClock.GetTimestamp();
        long windowOffset = file.Position;
        using var readTimeout = CancellationTokenSource.CreateLinkedTokenSource(attempt);
        byte[] buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
        try
        {
            while (true)
            {
                readTimeout.CancelAfter(TimeSpan.FromSeconds(30));
                int count;
                try
                {
                    count = await stream.ReadAsync(buffer.AsMemory(), readTimeout.Token).ConfigureAwait(false);
                }
                catch (IOException ex)
                {
                    throw new HttpRequestException(HttpRequestError.ResponseEnded, "Installer connection interrupted.", ex);
                }
                readTimeout.CancelAfter(Timeout.InfiniteTimeSpan);
                if (count == 0) break;
                if (total.HasValue && count > total - file.Position)
                    throw new HttpRequestException("Installer exceeds expected size.");
                await file.WriteAsync(buffer.AsMemory(0, count), transfer.Caller).ConfigureAwait(false);
                transfer.Hash.AppendData(buffer, 0, count);
                progress?.Report(new AppUpdateDownloadProgress(file.Position, total, host, restarted));
                var elapsed = DownloadClock.GetElapsedTime(windowStart);
                if (hasAutomaticFallback && elapsed.TotalSeconds >= 20)
                {
                    if (AutoSwitchDownloadRoute() && UpdateDownloadRoutes.IsSlow(file.Position - windowOffset, elapsed, total - file.Position))
                        throw new HttpRequestException("Sustained low installer download speed.");
                    windowStart = DownloadClock.GetTimestamp();
                    windowOffset = file.Position;
                }
                if (total == file.Position) break;
            }
            if (total.HasValue && file.Position != total)
                throw new HttpRequestException(HttpRequestError.ResponseEnded, "Incomplete installer response.");
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }
}
