using DeskBox.Models;
using DeskBox.Services;
using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace DeskBox.Helpers;

internal static partial class ShellContextMenuProxy
{
    internal sealed record ExtensionCommand(int Token, string Id, string Label, bool IsSystem, byte[]? Icon)
    {
        public List<ExtensionCommand> Children { get; } = [];
    }

    internal sealed class ExtensionSession(Process child, IReadOnlyList<ExtensionCommand> items) : IDisposable
    {
        private Process? _child = child;
        internal IReadOnlyList<ExtensionCommand> Items => items;

        // Detach synchronously: MenuFlyout.Closed normally follows Click immediately.
        internal async Task<bool> InvokeAsync(int token)
        {
            var process = Interlocked.Exchange(ref _child, null);
            if (process is null) return false;
            using (process)
            {
                try
                {
                    GrantForegroundTo(process.Id);
                    await process.StandardInput.WriteLineAsync(token.ToString(CultureInfo.InvariantCulture));
                    process.StandardInput.Close();
                    await process.WaitForExitAsync().ConfigureAwait(false);
                    return process.ExitCode is 0 or 7;
                }
                catch (Exception ex)
                {
                    App.Log($"[FileMenu] Invoke failed: {ex.Message}");
                    return false;
                }
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _child, null) is { } process)
                _ = Task.Run(() => CloseSessionAsync(process));
        }
    }

    private static async Task CloseSessionAsync(Process process)
    {
        using (process)
        using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(1)))
        {
            try
            {
                process.StandardInput.Close();
                await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            }
            catch { TryKill(process); }
        }
    }

    internal static Task<ExtensionSession?> QueryExtensionsAsync(string[] paths, CancellationToken token) =>
        Task.Run(async () =>
        {
            if (paths.Length is 0 or > 32 || paths.Sum(path => path.Length + 3) > 30000 ||
                paths.Any(path => !Path.IsPathFullyQualified(path) ||
                    !string.Equals(Path.GetDirectoryName(path), Path.GetDirectoryName(paths[0]), StringComparison.Ordinal)))
                return null;
            var info = new ProcessStartInfo(ResolveProxyExecutablePath())
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true,
                RedirectStandardOutput = true, StandardOutputEncoding = Encoding.UTF8,
                StandardInputEncoding = new UTF8Encoding(false)
            };
            info.ArgumentList.Add("--context-menu-items");
            foreach (string path in paths) info.ArgumentList.Add(path);
            var process = new Process { StartInfo = info };
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(4));
            try
            {
                timeout.Token.ThrowIfCancellationRequested();
                if (!StartProxyProcess(process)) throw new IOException("Shell proxy unavailable");
                var lines = new List<string>();
                while (await process.StandardOutput.ReadLineAsync(timeout.Token) is { } line)
                {
                    if (line == "done")
                    {
                        var items = ParseExtensions(lines);
                        RememberExtensions(items, paths);
                        return new ExtensionSession(process, items);
                    }
                    if (line.Length > 21000 || lines.Count >= 128) break;
                    lines.Add(line);
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { App.Log($"[FileMenu] Query failed: {ex.Message}"); }
            TryKill(process);
            process.Dispose();
            return null;
        });

    internal static IReadOnlyList<ExtensionCommand> ParseExtensions(IEnumerable<string> lines)
    {
        var roots = new List<ExtensionCommand>();
        var branches = new Dictionary<int, ExtensionCommand>();
        var nested = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int token = 0;
        foreach (var line in lines)
        {
            string[] fields = line.Split('\t');
            if (fields.Length != 6 || !int.TryParse(fields[0], out int id) || id != ++token ||
                !int.TryParse(fields[1], out int parent) || (parent != 0 && !branches.ContainsKey(parent)) ||
                fields[2] is not ("0" or "1") || fields[3].Length is 0 or > 180 || fields[4].Length > 180 ||
                fields[5].Length > 20000 || token > 128)
                throw new InvalidDataException("Invalid menu item");
            string label = CleanLabel(fields[3]);
            string verb = fields[4];
            bool system = verb is "pintohome" or "unpinfromhome" or "pintohomefile" or "unpinfromhomefile"
                or "previousversions" or "windows.share" or "sendto" or "pin" or "unpin" or "startpin"
                or "startunpin" or "taskbarpin" or "taskbarunpin" or "restore" ||
                (verb.Length == 0 && fields[5].Length == 0);
            string key = verb.Length > 0 ? verb : label.ToLowerInvariant();
            var entry = new ExtensionCommand(id, FileMenuPreferences.ExtensionPrefix + key,
                label, system, fields[5].Length == 0 ? null : Convert.FromHexString(fields[5]));
            if (fields[2] == "1") branches.Add(id, entry);
            if (parent == 0) roots.Add(entry);
            else
            {
                branches[parent].Children.Add(entry);
                nested.Add(label);
            }
        }

        return roots.Where(item => item.Children.Count > 0 || !nested.Contains(item.Label))
            .DistinctBy(item => item.Label).ToArray();
    }

    private static string CleanLabel(string label)
    {
        int mnemonic = label.LastIndexOf("(&", StringComparison.Ordinal);
        if (mnemonic >= 0 && mnemonic + 3 < label.Length && label[mnemonic + 3] == ')')
            label = label.Remove(mnemonic, 4);
        return label.Replace("&&", "\0").Replace("&", "").Replace("\0", "&").Trim();
    }

    // The settings window may run in a different process. Cache only top-level
    // names, never child labels (recent targets), paths, icons or invocation tokens.
    private static readonly object CatalogLock = new();
    private static string CatalogPath => Path.Combine(DeskBoxDataPathService.Current.RootPath, "cache", "menu-apps.txt");

    internal static Dictionary<string, string> ReadExtensionNames()
    {
        var names = new Dictionary<string, string>();
        try
        {
            if (new FileInfo(CatalogPath) is { Exists: true, Length: <= 200000 })
                foreach (string line in File.ReadLines(CatalogPath).Take(128))
                    if (line.Split('\t') is [string key, string label] && FileMenuPreferences.IsExtension(key)
                        && key.Length <= 200 && label.Length is > 0 and <= 180)
                        names[key] = label;
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        return names;
    }

    private static void RememberExtensions(IReadOnlyList<ExtensionCommand> items, string[] paths)
    {
        try
        {
            lock (CatalogLock)
            {
                var names = ReadExtensionNames();
                bool changed = false;
                foreach (var item in items.Where(i => !i.IsSystem))
                {
                    if (names.GetValueOrDefault(item.Id) == item.Label || names.Count >= 128 ||
                        item.Label.Contains('\\') || item.Id.Contains('\\') ||
                        paths.Any(path => Path.GetFileNameWithoutExtension(path) is { Length: > 0 } stem &&
                            (item.Label.Contains(stem, StringComparison.OrdinalIgnoreCase) ||
                             item.Id.Contains(stem, StringComparison.OrdinalIgnoreCase)))) continue;
                    names[item.Id] = item.Label;
                    changed = true;
                }
                if (!changed) return;
                Directory.CreateDirectory(Path.GetDirectoryName(CatalogPath)!);
                File.WriteAllLines(CatalogPath, names.Select(pair => pair.Key + "\t" + pair.Value));
            }
        }
        catch (Exception ex) { App.Log($"[FileMenu] App list unavailable: {ex.Message}"); }
    }
}
