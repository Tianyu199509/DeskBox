using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using DeskBox.Models;
using DeskBox.Platform;

namespace DeskBox.Services;

public sealed partial class CustomWidgetRemoteCatalogService
{
    internal const string PrimaryMarketUrl = "https://deskbox.fun/widgets/catalog.v2.json";
    internal const string MirrorMarketUrl = "https://raw.githubusercontent.com/Tianyu199509/DeskBox/main/catalog/widgets.v2.json";
    private readonly string? _marketPublicKey;
    private readonly SemaphoreSlim _packageGate = new(1,1);
    private readonly ConcurrentDictionary<string,CustomWidgetTemplateBundle> _openedPackages = new();
    private WidgetMarketIndex? _marketIndex;
    private long _marketStamp;
    private bool _preferMirror;
    private string IndexFile => Path.Combine(_cacheDirectory,"catalog.v2.json");
    private string PackageFile(WidgetMarketRelease release) => Path.Combine(_cacheDirectory,"packages",release.Hash+".dbxwidget");

    private WidgetMarketIndex CurrentMarket()
    {
        long stamp=File.GetLastWriteTimeUtc(IndexFile).Ticks;
        lock (_snapshotLock)
        {
            if (_marketIndex is not null && _marketStamp==stamp) return _marketIndex;
            try
            {
                if (File.Exists(IndexFile) && new FileInfo(IndexFile).Length<=WidgetMarketIndex.Limit)
                {
                    var next=WidgetMarketIndex.Parse(File.ReadAllText(IndexFile),_marketPublicKey);
                    if (next.Revision>(_marketIndex?.Revision??0)) _marketIndex=next;
                }
            }
            catch (Exception ex) { App.Log($"[Market] Ignored unreadable index ({ex.GetType().Name})."); }
            _marketStamp=stamp;
            _cachedMergedTemplates=null;
            return _marketIndex??=WidgetMarketIndex.Empty;
        }
    }

    internal bool InstallIndex(string json,bool mirror=false)
    {
        var index=WidgetMarketIndex.Parse(json,_marketPublicKey);
        lock (_snapshotLock)
        {
            var current=CurrentMarket();
            if (index.Revision < current.Revision) throw new InvalidDataException("Stale market index.");
            // Compare the verified payload, not the envelope. ECDSA signatures can differ for identical bytes.
            string payloadHash = JsonNode.Parse(json)!["contentSha256"]!.GetValue<string>().ToLowerInvariant();
            if (index.Revision == current.Revision && File.Exists(IndexFile))
            {
                string? savedHash = JsonNode.Parse(File.ReadAllText(IndexFile))?["contentSha256"]?.GetValue<string>();
                if (!string.Equals(savedHash, payloadHash, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("Conflicting catalog revisions.");
                _preferMirror = mirror;
                return false;
            }

            Directory.CreateDirectory(_cacheDirectory);
            // Keep release identities across delisting, even when their package bytes have been evicted.
            string historyPath = Path.Combine(_cacheDirectory, "market-history.json");
            var history = File.Exists(historyPath)
                ? JsonNode.Parse(File.ReadAllText(historyPath))!.AsObject() : new JsonObject();
            long highest = history["revision"]?.GetValue<long>() ?? 0;
            if (index.Revision < highest || index.Revision == highest && history["digest"]?.ToString() != payloadHash)
                throw new InvalidDataException("Conflicting or stale market revision.");
            foreach (var release in current.Releases.Concat(index.Releases))
            {
                if (history[release.Path] is { } previous && previous.ToString() != release.Hash)
                    throw new InvalidDataException("An existing release cannot change its package digest.");
                history[release.Path] = release.Hash;
            }
            history["revision"] = index.Revision;
            history["digest"] = payloadHash;
            CustomWidgetStorageFileOps.ReplaceTextFileAtomically(historyPath, history.ToJsonString());
            CustomWidgetStorageFileOps.ReplaceTextFileAtomically(IndexFile,json);
            _marketIndex=index;
            _marketStamp=File.GetLastWriteTimeUtc(IndexFile).Ticks;
            _preferMirror=mirror;
            _cachedMergedTemplates=null;
            var keep=index.Releases.Select(x=>x.Hash).ToHashSet();
            foreach (var digest in _openedPackages.Keys)
                if (!keep.Contains(digest)) _openedPackages.TryRemove(digest,out _);
            return true;
        }
    }

    private enum MarketRefresh { Unchanged, Updated, Failed }

    private async Task<MarketRefresh> RefreshMarketAsync(CustomWidgetRemoteCatalogCacheMeta meta, bool force, CancellationToken ct)
    {
        foreach (string url in new[] { PrimaryMarketUrl, MirrorMarketUrl })
        {
            try
            {
                bool conditional = !force && meta.MarketSourceUrl == url && !string.IsNullOrEmpty(meta.MarketETag)
                    && File.Exists(IndexFile) && CurrentMarket().Revision > 0;
                using var response = await CustomWidgetNetworkSecurity.SendGetWithValidatedRedirectsAsync(
                    _httpClient, new Uri(url), requireTrustedOfficialHost: true, configureRequest: request =>
                    {
                        if (force) request.Headers.CacheControl = new CacheControlHeaderValue { NoCache = true };
                        else if (conditional) request.Headers.TryAddWithoutValidation("If-None-Match", meta.MarketETag);
                    }, cancellationToken: ct).ConfigureAwait(false);
                if (response.StatusCode == HttpStatusCode.NotModified && conditional)
                    return MarketRefresh.Unchanged;
                if (!response.IsSuccessStatusCode) continue;
                string? raw = await ReadBoundedUtf8StringAsync(response.Content, WidgetMarketIndex.Limit, ct).ConfigureAwait(false);
                if (raw is null) continue;
                bool changed = InstallIndex(raw, url == MirrorMarketUrl);
                meta.MarketSourceUrl = url;
                meta.MarketETag = response.Headers.ETag?.ToString();
                return changed ? MarketRefresh.Updated : MarketRefresh.Unchanged;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                App.Log($"[Market] Index refresh failed ({ex.GetType().Name}).");
            }
        }
        ct.ThrowIfCancellationRequested();
        return MarketRefresh.Failed;
    }

    private static string DefaultLabel(IReadOnlyDictionary<string, string> labels) =>
        labels.GetValueOrDefault("zh-CN") ?? labels.GetValueOrDefault("en-US") ??
        labels.OrderBy(pair => pair.Key, StringComparer.Ordinal).First().Value;

    private void OverlayMarket(List<CustomWidgetCatalogEntry> entries)
    {
        var index=CurrentMarket();
        entries.RemoveAll(e=>index.Retired.Contains(NormalizeTemplateId(e.Id)));
        foreach (var release in index.Select(CustomWidgetManifestParser.CurrentAppVersion))
        {
            if (IsLegacyRetired(release.Id)) continue;
            var prior=entries.FirstOrDefault(e=>NormalizeTemplateId(e.Id).Equals(release.Id,StringComparison.OrdinalIgnoreCase));
            bool supported=release.Supports(CustomWidgetManifestParser.CurrentAppVersion);
            if (prior is not null && !prior.RequiresClientUpgrade && (!supported ||
                !IsStrictlyNewerVersion(release.Version,prior.Version)))
            {
                entries[entries.IndexOf(prior)]=prior with { Market=release };
                continue;
            }
            _openedPackages.TryGetValue(release.Hash,out var cached);
            var card=new CustomWidgetCatalogEntry
            {
                Id=release.Id,ManifestId="deskbox."+release.Id,Version=release.Version,Market=release,
                Name=DefaultLabel(release.Names),DefaultTitle=DefaultLabel(release.Names),Names=release.Names,
                DefaultWidth=prior?.DefaultWidth ?? 324,DefaultHeight=prior?.DefaultHeight ?? 360,
                BadgeColorHex=prior?.BadgeColorHex ?? "#3B82F6",
                Description=DefaultLabel(release.Descriptions),Descriptions=release.Descriptions,
                IconGlyph=release.Icon,MinAppVersion=release.Minimum,IsRemoteOnly=prior?.IsRemoteOnly??true,
                IsRemoteUpgraded=prior is {IsRemoteOnly:false},ManifestJson=cached?.ManifestJson,LogicJs=cached?.LogicJs,
                Locales=cached?.Locales,PackageRequired=cached is null && supported
            };
            if (prior is null) entries.Add(card);
            else entries[entries.IndexOf(prior)]=card;
        }
    }

    private readonly ConcurrentDictionary<string,byte> _fetching = new();

    private void QueueMarketUpgrade(CustomWidgetCatalogEntry card)
    {
        if (!_fetching.TryAdd(card.Id,0)) return;
        _ = Task.Run(async () =>
        {
            try
            {
                if (await OpenMarketTemplateAsync(card.Id).ConfigureAwait(false) is not null)
                    CatalogUpdated?.Invoke(this,EventArgs.Empty);
            }
            catch (Exception ex) { App.Log($"[Market] Background update deferred ({ex.GetType().Name})."); }
            finally { _fetching.TryRemove(card.Id,out _); }
        });
    }

    // OpenMarketTemplateAsync stays strict for OTA and remix. An interactive install may offer
    // a known built-in copy when the selected package is unavailable, never a different template.
    internal async Task<(CustomWidgetTemplateBundle? Bundle, bool UsedBuiltIn)> ResolveInstallationAsync(
        string id, string? culture = null, CancellationToken ct = default)
    {
        string key = NormalizeTemplateId(id);
        if (key.Length == 0 || IsDeprecated(key)) return (null, false);
        var entry = GetMergedOfficialTemplates().FirstOrDefault(e => e.Id.Equals(key, StringComparison.OrdinalIgnoreCase));
        if (entry is null || entry.RequiresClientUpgrade) return (null, false);

        if (!entry.IsRemoteOnly && !entry.IsRemoteUpgraded && CustomWidgetTemplates.IsKnownBuiltInTemplate(key))
        {
            var local = CustomWidgetTemplates.GetTemplateBundle(key, culture);
            if (ReferenceEquals(this, Shared)) WidgetRemix.Remember(local);
            return (local, false);
        }

        var bundle = await OpenMarketTemplateAsync(key, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if (IsDeprecated(key)) return (null, false);
        if (bundle is null)
        {
            if (!entry.PackageRequired || !CustomWidgetTemplates.IsKnownBuiltInTemplate(key)) return (null, false);
            return (CustomWidgetTemplates.GetTemplateBundle(key, culture), true);
        }
        return (bundle with
        {
            ManifestJson = CustomWidgetTemplates.ApplyCultureSpecificOfficialTemplateDefaults(key, bundle.ManifestJson, culture)
        }, false);
    }

    internal async Task<CustomWidgetTemplateBundle?> OpenMarketTemplateAsync(string id,CancellationToken ct=default)
    {
        string key=NormalizeTemplateId(id);
        var entry=GetMergedOfficialTemplates().FirstOrDefault(e=>e.Id.Equals(key,StringComparison.OrdinalIgnoreCase));
        if (entry is null || entry.RequiresClientUpgrade) return null;
        if (!entry.PackageRequired)
        {
            if (string.IsNullOrWhiteSpace(entry.ManifestJson)) return null;
            var existing=new CustomWidgetTemplateBundle(entry.Id,entry.ManifestJson,entry.Locales,entry.LogicJs);
            if (ReferenceEquals(this,Shared)) WidgetRemix.Remember(existing);
            return existing;
        }
        if (entry.Market is not { } release) return null;
        await _packageGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (IsDeprecated(key)) return null;
            if (_openedPackages.TryGetValue(release.Hash, out var ready))
                return CurrentMarket().Select(CustomWidgetManifestParser.CurrentAppVersion)
                    .Any(r => r.Id == release.Id && r.Hash == release.Hash && r.Version == release.Version) ? ready : null;
            string file=PackageFile(release);
            byte[]? bytes=null;
            if (File.Exists(file) && new FileInfo(file).Length is >0 and <=MaxRemoteBundleBytes)
            {
                var saved=await File.ReadAllBytesAsync(file,ct).ConfigureAwait(false);
                if (DigestMatches(saved,release)) bytes=saved;
            }
            bool local=bytes is not null;
            if (!local)
            {
                var sources = _preferMirror ? new[]{MirrorMarketUrl,PrimaryMarketUrl} : new[]{PrimaryMarketUrl,MirrorMarketUrl};
                foreach (var source in sources)
                {
                    try
                    {
                        var uri=new Uri(new Uri(source),release.Path);
                        using var res=await CustomWidgetNetworkSecurity.SendGetWithValidatedRedirectsAsync(
                            _httpClient,uri,requireTrustedOfficialHost:true,cancellationToken:ct).ConfigureAwait(false);
                        if (!res.IsSuccessStatusCode) continue;
                        var data=await ReadBoundedBytesAsync(res.Content,MaxRemoteBundleBytes,ct).ConfigureAwait(false);
                        if (data is not null && DigestMatches(data,release)) { bytes=data; break; }
                    }
                    catch (Exception) when (!ct.IsCancellationRequested) { }
                }
            }
            ct.ThrowIfCancellationRequested();
            if (bytes is null) return null;
            var package=await ValidatePackageAsync(release,bytes).ConfigureAwait(false);
            if (!local)
            {
                await LocalStateFileOps.WriteBytesAtomicallyAsync(file, bytes, ct).ConfigureAwait(false);
            }
            lock (_snapshotLock)
            {
                if (IsDeprecated(key) || !CurrentMarket().Select(CustomWidgetManifestParser.CurrentAppVersion)
                    .Any(r=>r.Id==release.Id && r.Hash==release.Hash && r.Version==release.Version)) return null;
                _openedPackages[release.Hash]=package;
                _cachedMergedTemplates=null;
            }
            if (ReferenceEquals(this,Shared)) WidgetRemix.Remember(package);
            return package;
        }
        finally { _packageGate.Release(); }
    }

    private static bool DigestMatches(byte[] data,WidgetMarketRelease release) =>
        data.Length is >0 and <=MaxRemoteBundleBytes &&
        Convert.ToHexStringLower(SHA256.HashData(data))==release.Hash;

    internal static async Task<CustomWidgetTemplateBundle> ValidatePackageAsync(WidgetMarketRelease release,byte[] data)
    {
        if (!DigestMatches(data,release) || data.Length<4 || data[0]!=80 || data[1]!=75)
            throw new InvalidDataException("Invalid package digest or format.");
        var loaded=await CustomWidgetPackageService.ReadPackageBundleFromBytesAsync(data,markExternalAsCommunity:false).ConfigureAwait(false);
        if (loaded.Manifest.Id!="deskbox."+release.Id || loaded.Manifest.Version!=release.Version ||
            !WidgetFeatureRequirements.MeetsFloor(loaded.RawJson,release.Minimum))
            throw new InvalidDataException("The package does not match the signed release.");
        return new(release.Id,loaded.RawJson,loaded.Locales,loaded.LogicJs);
    }
}
