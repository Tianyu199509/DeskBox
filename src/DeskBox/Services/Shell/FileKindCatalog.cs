using DeskBox.Models;
using Microsoft.Win32;

namespace DeskBox.Services;

/// <summary>
/// A directory pass uses one immutable view of Windows' extension defaults.
/// Only registered associations are shared. No file's actual System.Kind
/// result can leak into another file with the same extension.
/// </summary>
internal sealed class FileKindCatalog
{
    private static readonly object Gate = new();
    private static FileKindCatalog? _current;
    private readonly long _readAt = Environment.TickCount64;
    private readonly Dictionary<string, string> _defaults;
    private readonly HashSet<string> _handlers;

    internal FileKindCatalog(Dictionary<string, string> defaults, HashSet<string> handlers)
    {
        _defaults = defaults;
        _handlers = handlers;
    }

    // Called off the UI thread. Avoid retaining provider or COM objects.
    internal static FileKindCatalog Read()
    {
        lock (Gate)
        {
            if (_current is not null && Environment.TickCount64 - _current._readAt < 60000) return _current;
            var kinds = new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
            var handlers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\KindMap");
                if (key is not null)
                {
                    foreach (var name in key.GetValueNames())
                    {
                        if (key.GetValue(name) is not string raw) continue;
                        var value = raw.Split(';', 2)[0].Trim().ToLowerInvariant();
                        if (value.Length > 0) kinds[name] = value;
                    }
                }
                using var registered = Registry.LocalMachine.OpenSubKey(
                    @"SOFTWARE\Microsoft\Windows\CurrentVersion\PropertySystem\PropertyHandlers");
                if (registered is not null) handlers.UnionWith(registered.GetSubKeyNames());
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            {
                // The built-in classification and an individual lookup for
                // ambiguous types continue to work on restricted systems.
                handlers.Add("*");
            }
            return _current = new(kinds, handlers);
        }
    }

    internal readonly record struct Decision(string Kind, bool RequiresInstance);

    internal Decision Resolve(string path)
    {
        string ext = Path.GetExtension(path);
        if (ext.Length == 0) return new("", true);
        string kind = _defaults.GetValueOrDefault(ext, "");
        bool ambiguous = WidgetStackGroupingService.ClassifyExtension(path) == WidgetStackCategory.Other;
        bool probe = ambiguous && (_handlers.Contains(ext) || _handlers.Contains("*"));
        return new(kind, probe);
    }
}
