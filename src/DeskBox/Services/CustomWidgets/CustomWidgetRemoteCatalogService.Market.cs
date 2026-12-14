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
            if (index.Revision<current.Revision) throw new InvalidDataException("Stale market index.");
            if (index.Revision==current.Revision)
            {
                if (File.Exists(IndexFile) && File.ReadAllText(IndexFile)!=json) throw new InvalidDataException("Conflicting catalog revisions.");
                return false;
            }
            foreach (var release in index.Releases)
                if (current.Releases.Any(r=>r.Id==release.Id && r.Version==release.Version && r.Hash!=release.Hash))
                    throw new InvalidDataException("An existing release cannot change its package digest.");
            Directory.CreateDirectory(_cacheDirectory);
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

    private async Task<bool> RefreshMarketAsync(CancellationToken ct)
    {
        foreach (string url in new[] {PrimaryMarketUrl,MirrorMarketUrl})
        {
            try
            {
                using var response=await CustomWidgetNetworkSecurity.SendGetWithValidatedRedirectsAsync(
                    _httpClient,new Uri(url),requireTrustedOfficialHost:true,cancellationToken:ct).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode) continue;
                var raw=await ReadBoundedUtf8StringAsync(response.Content,WidgetMarketIndex.Limit,ct).ConfigureAwait(false);
                if (raw is not null) return InstallIndex(raw,url==MirrorMarketUrl);
            }
            catch (Exception) when (!ct.IsCancellationRequested) { }
        }
        ct.ThrowIfCancellationRequested();
        return false;
    }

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
                Name=release.Names.Values.First(),DefaultTitle=release.Names.Values.First(),Names=release.Names,
                Description=release.Descriptions.Values.First(),Descriptions=release.Descriptions,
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
            if (_openedPackages.TryGetValue(release.Hash,out var ready)) return ready;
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
                Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                string temp=file+"."+Guid.NewGuid().ToString("N")+".tmp";
                try
                {
                    await File.WriteAllBytesAsync(temp,bytes,ct).ConfigureAwait(false);
                    File.Move(temp,file,overwrite:true);
                }
                finally { File.Delete(temp); }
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
