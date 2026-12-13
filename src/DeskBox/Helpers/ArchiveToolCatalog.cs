using DeskBox.Models;
using Microsoft.Win32;

namespace DeskBox.Helpers;

internal sealed record ArchiveTool(string Id, string Executable)
{
    internal string AlternateFormat => Id == ArchiveToolIds.WinRar ? "rar" : "7z";

    internal bool MatchesExtension(string verb, string label) =>
        string.Equals(label.Trim(), Id, StringComparison.OrdinalIgnoreCase) ||
        (Id == ArchiveToolIds.Bandizip && verb == "{0001dead-9bf7-4cfa-8a5c-de8679340001}") ||
        (Id == ArchiveToolIds.NanaZip && verb == "{469d94e9-6af4-4395-b396-99b1308f8ce5}");
}

/// <summary>Only installed, known GUI entry points. Never search the widget folder or PATH.</summary>
internal static class ArchiveToolCatalog
{
    private static readonly object Gate = new();
    private static ArchiveTool[]? _installed;
    private static long _refreshAt;

    private static Task? _discovery;

    // Keep registry and filesystem probes off the pointer/UI thread. A cold
    // cache falls back to DeskBox until discovery finishes.
    internal static Task RefreshAsync(bool force = false)
    {
        lock (Gate)
        {
            if (_discovery is { IsCompleted: false }) return _discovery;
            if (!force && _installed is not null && Environment.TickCount64 < _refreshAt)
                return Task.CompletedTask;
            return _discovery = Task.Run(() =>
            {
                var tools = Discover();
                lock (Gate)
                {
                    _installed = tools;
                    _refreshAt = Environment.TickCount64 + 30_000;
                }
            });
        }
    }

    internal static void WarmUp() => _ = RefreshAsync();

    internal static IReadOnlyList<ArchiveTool> Installed
    {
        get
        {
            WarmUp();
            lock (Gate) return _installed ?? [];
        }
    }

    internal static void Invalidate()
    {
        lock (Gate) _installed = null;
        WarmUp();
    }

    internal static ArchiveTool? Resolve(string preference, IReadOnlyList<ArchiveTool> tools) =>
        preference switch
        {
            ArchiveToolIds.BuiltIn => null,
            ArchiveToolIds.Auto => tools.FirstOrDefault(),
            _ => tools.FirstOrDefault(t => t.Id == preference)
        };

    private static ArchiveTool[] Discover()
    {
        var tools = new List<ArchiveTool>();
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string[] roots = [Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            Path.Combine(local, "Programs"), local];
        foreach (var (id, exe) in new[]
        {
            (ArchiveToolIds.Bandizip, "Bandizip.exe"),
            (ArchiveToolIds.SevenZip, "7zG.exe"),
            (ArchiveToolIds.WinRar, "WinRAR.exe"),
            (ArchiveToolIds.NanaZip, "NanaZipG.exe")
        })
        {
            try
            {
                var candidates = new List<string>();
                if (id == ArchiveToolIds.NanaZip)
                    candidates.Add(Path.Combine(local, "Microsoft", "WindowsApps", exe));
                foreach (var hive in new[] { Registry.CurrentUser, Registry.LocalMachine })
                {
                    using var app = hive.OpenSubKey($@"Software\Microsoft\Windows\CurrentVersion\App Paths\{exe}");
                    if (app?.GetValue(null) is string registered)
                        candidates.Add(registered.Trim().Trim('"'));
                    using var vendor = hive.OpenSubKey($@"Software\{id}");
                    if (id == ArchiveToolIds.SevenZip && vendor?.GetValue("Path") is string folder)
                        candidates.Add(Path.Combine(folder, exe));
                    if (id == ArchiveToolIds.WinRar && (vendor?.GetValue("exe64") ?? vendor?.GetValue("exe32")) is string winRar)
                        candidates.Add(winRar);
                    using var uninstall = hive.OpenSubKey($@"Software\Microsoft\Windows\CurrentVersion\Uninstall\{id}");
                    if (uninstall?.GetValue("InstallLocation") is string install)
                        candidates.Add(Path.Combine(install.Trim('"'), exe));
                }
                candidates.AddRange(roots.Where(Path.IsPathFullyQualified).Select(root => Path.Combine(root, id, exe)));
                string? path = candidates.FirstOrDefault(candidate =>
                    Path.IsPathFullyQualified(candidate) && char.IsAsciiLetter(candidate[0]) && candidate[1] == ':' &&
                    string.Equals(Path.GetFileName(candidate), exe, StringComparison.OrdinalIgnoreCase) && File.Exists(candidate));
                if (path is not null) tools.Add(new(id, path));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or System.Security.SecurityException)
            {
                App.Log($"[Archive] Cannot locate {id}: {ex.Message}");
            }
        }
        return tools.ToArray();
    }
}
