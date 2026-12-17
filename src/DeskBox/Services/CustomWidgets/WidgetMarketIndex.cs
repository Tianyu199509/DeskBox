using System.Text;
using System.Text.Json;
using DeskBox.Models;
using DeskBox.Services.CustomWidgets;

namespace DeskBox.Services;

internal sealed record WidgetMarketRelease(string Id, string Version, string Minimum, string? Maximum,
    string Path, string Hash, string Category, int Order, bool Featured, string[] Tags,
    string Icon, IReadOnlyDictionary<string,string> Names, IReadOnlyDictionary<string,string> Descriptions)
{
    internal bool Supports(Version app) =>
        CustomWidgetManifestParser.TryParseLooseVersion(Minimum,out var min) && app >= min &&
        (Maximum is null || CustomWidgetManifestParser.TryParseLooseVersion(Maximum,out var max) && app<=max);
}

/// <summary>The signature covers the exact UTF-8 object, including routes, names, version ranges and package hashes.</summary>
internal sealed record WidgetMarketIndex(long Revision, IReadOnlyList<WidgetMarketRelease> Releases, IReadOnlySet<string> Retired)
{
    internal const int Limit = 512*1024;
    internal static readonly WidgetMarketIndex Empty = new(0,[],new HashSet<string>());

    internal static byte[] SigningBytes(JsonElement signed) =>
        Encoding.UTF8.GetBytes("DeskBox.WidgetMarket.v2\n"+signed.GetRawText());

    internal static WidgetMarketIndex Parse(string raw, string? publicKey = null)
    {
        if (Encoding.UTF8.GetByteCount(raw)>Limit) throw new InvalidDataException("Market index too large.");
        using var doc=JsonDocument.Parse(raw,new JsonDocumentOptions { MaxDepth=12, AllowDuplicateProperties=false });
        var root=doc.RootElement;
        var signed=root.GetProperty("signed");
        if (!CustomWidgetCatalogSignatureVerifier.VerifyPreimageSignature(SigningBytes(signed),
            Text(root,"contentSha256",64),Text(root,"signature",256),publicKey))
            throw new InvalidDataException("Invalid market signature.");
        return ReadPayload(signed);
    }

    internal static WidgetMarketIndex ReadPayload(JsonElement signed)
    {
        long revision=signed.GetProperty("revision").GetInt64();
        if (signed.GetProperty("schemaVersion").GetInt32()!=3 || revision<=0 || Text(signed,"keyId",40)!="official")
            throw new InvalidDataException("Unsupported market index.");
        var releases=new List<WidgetMarketRelease>();
        var retired=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seen=new HashSet<(string,Version)>();
        foreach (var item in signed.GetProperty("templates").EnumerateArray())
        {
            string id=Text(item,"id",64);
            if (!char.IsAsciiLetterOrDigit(id[0]) || id.StartsWith("deskbox.",StringComparison.Ordinal) ||
                id.Any(c=>!(char.IsAsciiLetterLower(c)||char.IsAsciiDigit(c)||c is '-' or '_' or '.')) || id.Contains(".."))
                throw new InvalidDataException("Use a canonical lower-case short template ID.");
            if (item.TryGetProperty("deprecated",out var removed) && removed.GetBoolean())
            {
                if (!retired.Add(id)) throw new InvalidDataException("Duplicate tombstone.");
                continue;
            }
            string version=Text(item,"version",32);
            string floor=Text(item,"minAppVersion",32);
            string? ceiling=item.TryGetProperty("maxAppVersion",out _) ? Text(item,"maxAppVersion",32) : null;
            if (!Version.TryParse(version,out var parsed) || parsed.Build<0 || parsed.Revision>=0 ||
                parsed.ToString()!=version || !seen.Add((id,parsed)) || !Version.TryParse(floor,out _) ||
                !CustomWidgetManifestParser.TryParseLooseVersion(floor,out var min) ||
                ceiling is not null && (!Version.TryParse(ceiling,out _) ||
                    !CustomWidgetManifestParser.TryParseLooseVersion(ceiling,out var max) || max<min))
                throw new InvalidDataException($"Invalid version track for {id}.");
            string path=Text(item,"bundlePath",160);
            string hash=Text(item,"sha256",64);
            if (path!=$"packages/{id}/{version}.dbxwidget" || hash.Length!=64 || !hash.All(char.IsAsciiHexDigit))
                throw new InvalidDataException($"Invalid release path or digest for {id}.");
            string category=Text(item,"category",20);
            if (category is not ("tools" or "live" or "ai" or "habits")) throw new InvalidDataException("Unknown category.");
            string[] tags=item.TryGetProperty("tags",out var values)
                ? values.EnumerateArray().Select(x=>x.GetString()??"").ToArray() : [];
            if (tags.Length>16 || tags.Any(t=>t.Length is 0 or >48)) throw new InvalidDataException("Invalid market tags.");
            releases.Add(new(id,version,floor,ceiling,path,hash.ToLowerInvariant(),category,
                item.TryGetProperty("sortOrder",out var order) ? order.GetInt32() : 1000,
                item.TryGetProperty("featured",out var feature) && feature.GetBoolean(),tags,
                item.TryGetProperty("icon",out _) ? Text(item,"icon",16) : "✨",
                Labels(item,"names"),Labels(item,"descriptions")));
        }
        if (releases.Any(x=>retired.Contains(x.Id))) throw new InvalidDataException("A retired template cannot have active releases.");
        return new(revision,releases,retired);
    }

    internal IEnumerable<WidgetMarketRelease> Select(Version client)
    {
        foreach (var group in Releases.GroupBy(r=>r.Id,StringComparer.Ordinal))
        {
            var compatible=group.Where(r=>r.Supports(client)).MaxBy(r=>Version.Parse(r.Version));
            if (compatible is not null) yield return compatible;
            else if (group.Where(r=>CustomWidgetManifestParser.TryParseLooseVersion(r.Minimum,out var floor) && floor>client).MinBy(r=>Version.Parse(r.Minimum)) is { } future)
                yield return future;
        }
    }

    private static string Text(JsonElement obj,string key,int limit)
    {
        string value=obj.GetProperty(key).GetString()??"";
        if (string.IsNullOrWhiteSpace(value)||value.Length>limit) throw new InvalidDataException($"Invalid {key}.");
        return value;
    }

    private static Dictionary<string,string> Labels(JsonElement item,string key)
    {
        var labels=new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
        foreach(var pair in item.GetProperty(key).EnumerateObject())
        {
            if (!CustomWidgetLocaleCatalog.IsValidCultureCode(pair.Name)) throw new InvalidDataException("Invalid locale.");
            labels.Add(pair.Name,Text(item.GetProperty(key),pair.Name,300));
        }
        if (labels.Count==0) throw new InvalidDataException($"Missing {key}.");
        return labels;
    }
}
