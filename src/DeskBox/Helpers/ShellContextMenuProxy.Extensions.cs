using DeskBox.Models;
using DeskBox.Services;
using DeskBox.Services.ShellIntegration;
using Microsoft.Win32;
using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace DeskBox.Helpers;

internal static partial class ShellContextMenuProxy
{
    internal sealed record ExtensionCommand(int Token, string Verb, string Label, byte[]? Icon)
    {
        public string Id { get; } = FileMenuPreferences.ExtensionPrefix + Verb;
        public List<ExtensionCommand> Children { get; } = [];
        public string? SystemGlyph => Verb switch
        {
            "pintohome" => "\uE718",
            "unpinfromhome" => "\uE77A",
            "pintohomefile" => "\uE734",
            "unpinfromhomefile" => "\uE735",
            "setdesktopwallpaper" => "\uE91B",
            "rotate90" or "rotate270" => "\uE7AD",
            "print" => "\uE749",
            _ => null
        };
        public bool IsSystem => SystemGlyph is not null;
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
                        var items = SelectModernCommands(ParseExtensions(lines), paths, HasExplorerCommandHandler);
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
            string verb = fields[4].ToLowerInvariant();
            var entry = new ExtensionCommand(id, verb, label,
                fields[5].Length == 0 ? null : Convert.FromHexString(fields[5]));
            if (fields[2] == "1") branches.Add(id, entry);
            if (parent == 0) roots.Add(entry);
            else branches[parent].Children.Add(entry);
        }

        return roots;
    }

    // IContextMenu includes legacy handlers, file-class verbs and targets
    // contributed by Send To. Keep only known system commands and identifiable
    // application commands here. Never rebuild or renumber invocation tokens.
    internal static IReadOnlyList<ExtensionCommand> SelectModernCommands(
        IReadOnlyList<ExtensionCommand> roots, string[] paths, Func<string, string, bool> registered)
    {
        if (paths.Length == 0 || paths.Any(ShortcutHelper.IsShortcutPath)) return [];
        bool executable = paths.Any(path => ElevatedFileLauncher.ExecutableExtensions.Contains(Path.GetExtension(path)));
        var result = new List<ExtensionCommand>();
        var labels = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in roots)
        {
            if (string.IsNullOrWhiteSpace(entry.Label) || string.IsNullOrWhiteSpace(entry.Verb)) continue;
            // Binary selections should not pick up wildcard text-edit verbs.
            if (executable && entry.Children.Count == 0) continue;
            if (!entry.IsSystem)
            {
                if (Guid.TryParse(entry.Verb, out var clsid) && (clsid == Guid.Empty || IsDeskBoxHandler(clsid)))
                    continue;
                if (IsWildcardTextEditor(entry.Verb) && paths.Any(IsBinaryDocument)) continue;
                if (!registered(paths[0], entry.Verb)) continue;
            }
            if (labels.Add(entry.Label)) result.Add(entry);
        }
        // Some handlers publish the same command in their own submenu and
        // at the root. A hidden or discarded branch must not mask an unrelated row.
        var nested = result.SelectMany(item => item.Children).Select(child => child.Label)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        return result.Where(item => item.Children.Count > 0 || !nested.Contains(item.Label)).ToArray();
    }

    // Both packaged editors register on * and are returned even for photos
    // and archives. Use their canonical command IDs, independent of UI language.
    private static bool IsWildcardTextEditor(string verb) => verb is
        "{ca6cc9f1-867a-481e-951e-a28c5e4f01ea}" or // Windows Notepad
        "{e6950302-61f0-4feb-97db-855e30d4a991}";  // Notepad++

    private static bool IsBinaryDocument(string path) =>
        // .ts can be TypeScript rather than a transport stream.
        (IconHelper.IsMediaFile(path) && !path.EndsWith(".ts", StringComparison.OrdinalIgnoreCase)) ||
        Path.GetExtension(path).ToLowerInvariant() is
            ".pdf" or ".doc" or ".docx" or ".xls" or ".xlsx" or ".ppt" or ".pptx" or
            ".zip" or ".7z" or ".rar" or ".tar" or ".gz" or ".cab" or ".iso" or
            ".dll" or ".sys" or ".ico" or ".mp3" or ".aac" or ".wav" or ".flac" or ".m4a";

    private static bool IsDeskBoxHandler(Guid id) =>
        id == new Guid(ShellContextMenuConstants.DirectItemMenuClsid) ||
        id == new Guid(ShellContextMenuConstants.StoreItemMenuClsid) ||
        id == new Guid(ShellContextMenuConstants.DirectBackgroundMenuClsid) ||
        id == new Guid(ShellContextMenuConstants.StoreBackgroundMenuClsid);

    // Named verbs (e.g. file transfer providers) may have a registered
    // ExplorerCommandHandler. An icon or a shell\command alone is not evidence.
    private static bool HasExplorerCommandHandler(string path, string verb)
    {
        if (verb.IndexOfAny(['\\', '/', '\0']) >= 0) return false;
        try
        {
            if (Guid.TryParse(verb, out var command))
            {
                using var registration = Registry.ClassesRoot.OpenSubKey($@"PackagedCom\ClassIndex\{command:B}");
                return registration is not null;
            }
            string[] scopes = Directory.Exists(path)
                ? ["Directory", "Folder", "AllFilesystemObjects"]
                : ["*", "AllFilesystemObjects", $@"SystemFileAssociations\{Path.GetExtension(path)}"];
            foreach (string scope in scopes)
            {
                using var key = Registry.ClassesRoot.OpenSubKey($@"{scope}\shell\{verb}");
                if (Guid.TryParse(key?.GetValue("ExplorerCommandHandler") as string, out var id) &&
                    id != Guid.Empty && !IsDeskBoxHandler(id)) return true;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
        return false;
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
    private static string CatalogPath => Path.Combine(DeskBoxDataPathService.Current.RootPath, "cache", "menu-apps-v2.txt");

    // Remember only broad selection kinds, never the file names or paths.
    // Two-field entries from earlier versions are available under File until
    // the corresponding application is seen in a more specific context.
    internal static Dictionary<string, string> ReadExtensionNames(FileMenuExample example)
    {
        if (example == FileMenuExample.RecycleBin) return [];
        int mask = ContextMask(example);
        return ReadCatalog().Where(pair => (pair.Value.Mask & mask) != 0)
            .ToDictionary(pair => pair.Key, pair => pair.Value.Name);
    }

    private static int ContextMask(FileMenuExample example) =>
        1 << (int)(example == FileMenuExample.StackMember ? FileMenuExample.File : example);

    private static int SelectionMask(string[] paths)
    {
        if (paths.Length > 1) return ContextMask(FileMenuExample.Multiple);
        string path = paths[0];
        if (Directory.Exists(path)) return ContextMask(FileMenuExample.Folder);
        if (ArchiveMenuPlan.IsArchive(path)) return ContextMask(FileMenuExample.Archive);
        return ContextMask(Path.GetExtension(path).Equals(".exe", StringComparison.OrdinalIgnoreCase)
            ? FileMenuExample.Application : FileMenuExample.File);
    }

    private static Dictionary<string, (string Name, int Mask)> ReadCatalog()
    {
        var names = new Dictionary<string, (string Name, int Mask)>();
        try
        {
            if (new FileInfo(CatalogPath) is { Exists: true, Length: <= 200000 })
            foreach (string line in File.ReadLines(CatalogPath).Take(128))
            {
                var fields = line.Split('\t');
                if (fields.Length is < 2 or > 3 || !FileMenuPreferences.IsExtension(fields[0]) ||
                    fields[0].Length > 200 || fields[1].Length is 0 or > 180) continue;
                int mask = fields.Length == 3 && int.TryParse(fields[2], out int parsed) && parsed > 0
                    ? parsed : ContextMask(FileMenuExample.File);
                names[fields[0]] = (fields[1], mask);
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        return names;
    }

    private static void RememberExtensions(IReadOnlyList<ExtensionCommand> items, string[] paths)
    {
        try
        {
            int mask = SelectionMask(paths);
            lock (CatalogLock)
            {
                var names = ReadCatalog();
                bool changed = false;
                foreach (var item in items.Where(i => !i.IsSystem))
                {
                    bool known = names.TryGetValue(item.Id, out var existing);
                    if ((known && existing.Name == item.Label && (existing.Mask & mask) != 0) ||
                        (!known && names.Count >= 128) ||
                        item.Label.Contains('\\') || item.Id.Contains('\\') ||
                        paths.Any(path => Path.GetFileNameWithoutExtension(path) is { Length: > 0 } stem &&
                            (item.Label.Contains(stem, StringComparison.OrdinalIgnoreCase) ||
                             item.Id.Contains(stem, StringComparison.OrdinalIgnoreCase)))) continue;
                    names[item.Id] = (item.Label, existing.Mask | mask);
                    changed = true;
                }
                if (!changed) return;
                Directory.CreateDirectory(Path.GetDirectoryName(CatalogPath)!);
                File.WriteAllLines(CatalogPath, names.Select(pair => pair.Key + "\t" + pair.Value.Name + "\t" + pair.Value.Mask.ToString(CultureInfo.InvariantCulture)));
            }
        }
        catch (Exception ex) { App.Log($"[FileMenu] App list unavailable: {ex.Message}"); }
    }
}
