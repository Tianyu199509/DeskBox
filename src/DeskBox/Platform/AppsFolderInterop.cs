using System.Runtime.InteropServices;

namespace DeskBox.Platform;

/// <summary>Reads the current user's visible packaged apps from the Shell on a COM-initialized STA.</summary>
internal static class AppsFolderInterop
{
    private const string AppsFolderPrefix = "shell:AppsFolder\\";
    private static readonly string[] ParsingPrefixes =
    [
        AppsFolderPrefix,
        "shell:::{4234d49b-0245-4df3-b780-3893943456e1}\\",
        "::{4234d49b-0245-4df3-b780-3893943456e1}\\"
    ];

    internal static string? GetLaunchTarget(string? appUserModelId) =>
        TryNormalizePackagedApplicationId(appUserModelId, out string id)
            ? AppsFolderPrefix + id
            : null;

    internal static bool TryNormalizePackagedApplicationId(
        string? parsingName,
        out string appUserModelId)
    {
        appUserModelId = string.Empty;
        string candidate = parsingName?.Trim() ?? string.Empty;
        foreach (string prefix in ParsingPrefixes)
        {
            if (candidate.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                candidate = candidate[prefix.Length..];
                break;
            }
        }

        int separatorIndex = candidate.IndexOf('!');
        if (candidate.Length is 0 or > 1024 ||
            separatorIndex <= 0 ||
            separatorIndex >= candidate.Length - 1 ||
            candidate.Contains('\0') ||
            candidate.Contains('\\') ||
            candidate.Contains('/') ||
            candidate.IndexOfAny([':', '"', '%']) >= 0 ||
            candidate.Any(char.IsWhiteSpace))
        {
            return false;
        }

        appUserModelId = candidate;
        return true;
    }

    private static readonly Guid ShellItem = new("43826d1e-e718-42ee-bc55-a1e261c37bfe");
    private static readonly Guid EnumItems = new("94f60519-2850-4924-aa5a-d15e84868039");
    private static readonly Guid EnumShellItems = new("70629033-e363-4a28-a567-0db78006e6d7");

    internal static unsafe IReadOnlyList<(string Name, string Id)> EnumeratePackagedApps()
    {
        var apps = new List<(string, string)>();
        int hr = Shell32NativeMethods.SHCreateItemFromParsingName("shell:AppsFolder", 0, ShellItem, out nint folder);
        if (hr < 0 || folder == 0)
        {
            return apps;
        }

        nint enumerator = 0;
        try
        {
            // IShellItem::BindToHandler(BHID_EnumItems, IID_IEnumShellItems).
            var bind = (delegate* unmanaged[Stdcall]<nint, nint, Guid*, Guid*, nint*, int>)(*(nint**)folder)[3];
            Guid handler = EnumItems;
            Guid iid = EnumShellItems;
            if (bind(folder, 0, &handler, &iid, &enumerator) < 0 || enumerator == 0)
            {
                return apps;
            }

            var next = (delegate* unmanaged[Stdcall]<nint, uint, nint*, uint*, int>)(*(nint**)enumerator)[3];
            while (true)
            {
                nint item = 0;
                uint fetched = 0;
                try
                {
                    if (next(enumerator, 1, &item, &fetched) != 0 || fetched == 0 || item == 0)
                    {
                        break;
                    }

                    const uint ParentRelativeParsing = 0x80018001;
                    const uint NormalDisplay = 0;
                    if (TryNormalizePackagedApplicationId(
                            ReadName(item, ParentRelativeParsing), out string id) &&
                        ReadName(item, NormalDisplay) is { Length: > 0 } name)
                    {
                        apps.Add((name, id));
                    }
                }
                finally
                {
                    if (item != 0) Marshal.Release(item);
                }
            }

            return apps;
        }
        finally
        {
            if (enumerator != 0) Marshal.Release(enumerator);
            Marshal.Release(folder);
        }
    }

    private static unsafe string? ReadName(nint item, uint format)
    {
        // IShellItem::GetDisplayName returns a CoTaskMem-allocated string.
        var getName = (delegate* unmanaged[Stdcall]<nint, uint, nint*, int>)(*(nint**)item)[5];
        nint value = 0;
        try
        {
            return getName(item, format, &value) >= 0 ? Marshal.PtrToStringUni(value) : null;
        }
        finally
        {
            Marshal.FreeCoTaskMem(value);
        }
    }
}
