using Microsoft.Win32;

namespace DeskBox.Platform;

public static partial class Win32Helper
{
    internal const string ThumbnailProviderId = "{e357fccd-a995-4576-b01f-234630154e96}";
    internal const string ExtractImageId = "{bb2e617c-0920-11d1-9a0b-00c04fc2d6c1}";

    // Only inspect registration. Shell extensions still run exclusively in
    // the isolated preview process through IShellItemImageFactory.
    internal static string? GetThumbnailProviderIdentity(string extension) =>
        GetThumbnailProviderIdentity(extension, QueryThumbnailAssociation, ReadClassValue, GetLocalModuleStamp);

    internal static string? GetThumbnailProviderIdentity(
        string extension, Func<string, string, string?> association,
        Func<string, string?, string?> value, Func<string, string?> moduleStamp)
    {
        string? Handler(string? key, string contract)
        {
            string? id = key is null ? association(extension, contract) : value($@"{key}\ShellEx\{contract}", null);
            if (string.IsNullOrWhiteSpace(id)) return null;

            // A handler can be updated in place under the same class ID.
            // Only stable local registrations can supply a cross-run key.
            // Packaged/opaque registrations are still usable in this session.
            if (Guid.TryParse(id, out var clsid) &&
                value($@"CLSID\{clsid:B}\InprocServer32", null) is { } server &&
                moduleStamp(server.Trim().Trim('"')) is { } stamp)
                return $"{key}\0{contract}\0{clsid:B}\0{stamp}";
            return Guid.NewGuid().ToString("N");
        }

        string? Resolve(string? key) => Handler(key, ThumbnailProviderId) ?? Handler(key, ExtractImageId);

        // A UserChoice or a packaged registration can differ from the
        // machine's default ProgID. Windows also supports legacy IExtractImage.
        var provider = Resolve(null) ?? Resolve(extension) ?? Resolve($@"SystemFileAssociations\{extension}");
        if (provider is not null) return provider;
        string? progId = value(extension, null);
        if (!string.IsNullOrWhiteSpace(progId) && Resolve(progId) is { } handler) return handler;
        string? perceived = value(extension, "PerceivedType");
        return string.IsNullOrWhiteSpace(perceived) ? null : Resolve($@"SystemFileAssociations\{perceived}");
    }

    private static string? GetLocalModuleStamp(string path)
    {
        try
        {
            path = ManagedPath.Local(path);
            ManagedPath.CheckTree(path);
            var file = new FileInfo(path);
            if (!file.Exists || (file.Attributes & (FileAttributes.Offline | FileAttributes.ReparsePoint)) != 0)
                return null;
            return $"{file.FullName}\0{file.Length:x}\0{file.LastWriteTimeUtc.Ticks:x}";
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException
            or ArgumentException or NotSupportedException) { return null; }
    }

    private static string? QueryThumbnailAssociation(string extension, string iid)
    {
        const uint assocStrShellExtension = 16;
        var clsid = new char[64];
        uint length = (uint)clsid.Length;
        return AssocQueryString(AssocfNone, assocStrShellExtension, extension, iid, clsid, ref length) == 0 &&
            length is > 1 and <= 64 && Guid.TryParse(clsid.AsSpan(0, (int)length).TrimEnd('\0'), out var id)
                ? id.ToString("B") : null;
    }

    private static string? ReadClassValue(string path, string? name)
    {
        try
        {
            using var key = Registry.ClassesRoot.OpenSubKey(path);
            return key?.GetValue(name) as string;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException
            or ArgumentException) { return null; }
    }
}
