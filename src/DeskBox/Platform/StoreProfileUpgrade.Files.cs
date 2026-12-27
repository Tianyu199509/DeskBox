using System.Security.Cryptography;

namespace DeskBox.Platform;

internal static partial class StoreProfileUpgrade
{
    private static bool IsFileError(Exception ex) =>
        ex is IOException or UnauthorizedAccessException or System.Security.SecurityException;

    private static bool TryOptional(Action work)
    {
        try { work(); return true; }
        catch (Exception ex) when (IsFileError(ex))
        {
            App.Log($"[StoreMigration] Archive deferred: {ex.Message}");
            return false;
        }
    }

    private static bool MatchesSource(string saved, string source, string? alias) =>
        Same(saved, source) || (alias != null && Same(saved, alias));

    private static bool ReceiptMatches(string receipt, string source, string? alias = null)
    {
        bool matches = false;
        TryOptional(() => matches = Exists(receipt) && MatchesSource(File.ReadAllText(receipt), source, alias));
        return matches;
    }

    private static bool ArchivePriorData(string source, string? recovery, string target,
        string? targetRecovery, bool split, bool scanRetired, bool activeSource, out bool found)
    {
        bool any = false;
        bool complete = true;
        void Archive(string path, string destination)
        {
            complete &= TryOptional(() =>
            {
                CheckAncestors(path);
                if (!Exists(path)) return;
                any = true;
                CopyTree(path, destination, keepBoth: true);
            });
        }

        Archive(Path.Combine(source, "backups"), Path.Combine(target, "backups"));
        if (targetRecovery != null)
        {
            if (!string.IsNullOrWhiteSpace(recovery)) Archive(recovery, targetRecovery);
            string alternate = Path.Combine(targetRecovery, split ? "legacy-store" : "legacy-cache");
            if (scanRetired)
            {
                string[] retired = [];
                complete &= TryOptional(() =>
                {
                    CheckAncestors(source);
                    if (Exists(source)) retired = Directory.GetDirectories(source, "data.migrated-to-appdata*");
                });
                foreach (string saved in retired)
                    Archive(saved, Path.Combine(alternate, Path.GetFileName(saved)));
            }
            if (!activeSource)
                Archive(Path.Combine(source, "data"), Path.Combine(alternate, "data"));
            else
            {
                // An unavailable .bak with a validated primary may be saved
                // later, but must never replace a newer live backup.
                any = true;
                foreach (string name in new[] { "settings.json.bak", "widget-layout.json.bak" })
                {
                    complete &= TryOptional(() =>
                    {
                        string file = Path.Combine(source, "data", name);
                        CheckAncestors(file);
                        if (!Exists(file) || Exists(Path.Combine(target, "data", name))) return;
                        string archive = Path.Combine(alternate, "omitted-backups");
                        CheckAncestors(archive);
                        Directory.CreateDirectory(archive);
                        CopyFile(file, Path.Combine(archive, name), true);
                    });
                }
            }
        }
        if (split && (activeSource || any))
        {
            foreach (string name in new[] { ".direct-sync-watermark.v1", StoreUserAssetMigrationFileOps.MigrationSentinelFileName })
            {
                complete &= TryOptional(() =>
                {
                    string path = Path.Combine(source, name);
                    CheckAncestors(path);
                    if (!Exists(path) || Exists(Path.Combine(target, name))) return;
                    CheckAncestors(target);
                    Directory.CreateDirectory(target);
                    CopyFile(path, Path.Combine(target, name), false);
                });
            }
        }
        found = any;
        return complete;
    }

    // The only optional subtree here is the rebuildable data/cache. All
    // attachment stores, clipboard payloads and unknown files are mandatory.
    private static void CopyProfile(string from, string stage)
    {
        CheckAncestors(from);
        CheckAncestors(stage);
        Directory.CreateDirectory(stage);
        foreach (string entry in Directory.EnumerateFileSystemEntries(from))
        {
            string name = Path.GetFileName(entry);
            string dest = Path.Combine(stage, name);
            void CopyEntry()
            {
                if (Attributes(entry).HasFlag(FileAttributes.Directory))
                    CopyDirectory(entry, dest, keepBoth: false, fillMissing: false);
                else CopyFile(entry, dest, false);
            }

            if (Same(name, "cache") && Directory.Exists(entry))
            {
                TryOptional(CopyEntry);
                continue;
            }
            if ((Same(name, "settings.json.bak") && IsSettings(Path.Combine(from, "settings.json"))) ||
                (Same(name, "widget-layout.json.bak") && IsLayout(Path.Combine(from, "widget-layout.json"))))
            {
                TryOptional(CopyEntry);
                continue;
            }
            try { CopyEntry(); }
            catch (Exception ex) when (IsFileError(ex))
            {
                ex.Data["StoreEntry"] = name.ToLowerInvariant() switch
                {
                    "quick-capture" or "widgets" or "custom-widgets" or "clipboard" or "glance" or
                    "settings.json" or "settings.json.bak" or "widget-layout.json" or "widget-layout.json.bak" => name,
                    _ => "data"
                };
                throw;
            }
        }
    }

    private static T RetrySharingViolation<T>(Func<T> read)
    {
        for (int attempt = 0; ; attempt++)
        {
            try { return read(); }
            catch (IOException ex) when (attempt < 2 && (ex.HResult & 0xffff) is 32 or 33)
            {
                Thread.Sleep(60 << attempt);
            }
        }
    }

    private static string ReadRequired(string file) => RetrySharingViolation(() => File.ReadAllText(file));

    internal static void CopyTree(string from, string to, bool keepBoth, bool fillMissing = false,
        Action? onEntry = null)
    {
        CheckDistinct(from, to);
        CheckAncestors(from);
        CheckAncestors(to);
        CopyDirectory(from, to, keepBoth, fillMissing, onEntry);
    }

    private static void CopyDirectory(string from, string to, bool keepBoth, bool fillMissing, Action? onEntry = null)
    {
        Directory.CreateDirectory(to);
        foreach (string entry in Directory.EnumerateFileSystemEntries(from))
        {
            onEntry?.Invoke();
            string dest = Path.Combine(to, Path.GetFileName(entry));
            FileAttributes attrs = Attributes(entry);
            if (Exists(dest) && fillMissing && !attrs.HasFlag(FileAttributes.Directory)) continue;
            if (attrs.HasFlag(FileAttributes.Directory)) CopyDirectory(entry, dest, keepBoth, fillMissing, onEntry);
            else CopyFile(entry, dest, keepBoth);
        }
    }

    private static void CopyFile(string from, string to, bool keepBoth)
    {
        using var input = RetrySharingViolation(() => new FileStream(from, FileMode.Open, FileAccess.Read, FileShare.Read));
        byte[] hash = SHA256.HashData(input);
        if (Exists(to))
        {
            if (Matches(to, hash)) return;
            if (!keepBoth) throw new IOException("Destination changed while copying.");
            string conflict = Path.GetFileNameWithoutExtension(to) +
                "-legacy-" + Convert.ToHexString(hash.AsSpan(0, 8)) + Path.GetExtension(to);
            if (conflict.Length > 255)
                conflict = "legacy-" + Convert.ToHexString(hash) + (Path.GetExtension(to).Length <= 32 ? Path.GetExtension(to) : "");
            to = Path.Combine(Path.GetDirectoryName(to)!, conflict);
            if (Exists(to) && Matches(to, hash)) return;
        }

        string tmp = Path.Combine(Path.GetDirectoryName(to)!, Path.GetRandomFileName());
        try
        {
            using (var output = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                input.Position = 0;
                input.CopyTo(output);
                output.Flush(flushToDisk: true);
            }
            if (!Matches(tmp, hash)) throw new IOException("Profile copy verification failed.");
            File.SetLastWriteTimeUtc(tmp, File.GetLastWriteTimeUtc(from));
            File.Move(tmp, to);
        }
        finally { StoreUserAssetMigrationFileOps.TryDeleteFileQuietly(tmp); }
    }

    private static bool Matches(string file, byte[] hash)
    {
        using var stream = File.OpenRead(file);
        return SHA256.HashData(stream).AsSpan().SequenceEqual(hash);
    }

    private static void WriteMarker(string path, string value)
    {
        CheckAncestors(Path.GetDirectoryName(path)!);
        string temp = Path.Combine(Path.GetDirectoryName(path)!, Path.GetRandomFileName());
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(System.Text.Encoding.UTF8.GetBytes(value));
                stream.Flush(flushToDisk: true);
            }
            File.Move(temp, path, overwrite: true);
        }
        finally { StoreUserAssetMigrationFileOps.TryDeleteFileQuietly(temp); }
    }

    private static FileAttributes Attributes(string path)
    {
        FileAttributes attributes = File.GetAttributes(path);
        if (attributes.HasFlag(FileAttributes.ReparsePoint))
            throw new IOException("Cannot migrate a redirected profile entry: " + path) { Data = { ["StoreRedirect"] = true } };
        return attributes;
    }

    private static bool Exists(string path)
    {
        try { _ = Attributes(path); return true; }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return false; }
    }

    private static void CheckAncestors(string path)
    {
        var ancestors = new Stack<string>();
        for (DirectoryInfo? dir = new(StoreMigrationPaths.Physical(path)); dir is not null; dir = dir.Parent)
            ancestors.Push(dir.FullName);
        foreach (string parent in ancestors) _ = Exists(parent);
    }

    private static string Normalize(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
    private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private static void CheckDistinct(string a, string b)
    {
        string first = Normalize(StoreMigrationPaths.Physical(a)) + Path.DirectorySeparatorChar;
        string second = Normalize(StoreMigrationPaths.Physical(b)) + Path.DirectorySeparatorChar;
        if (first.StartsWith(second, StringComparison.OrdinalIgnoreCase) ||
            second.StartsWith(first, StringComparison.OrdinalIgnoreCase))
            throw new IOException("Overlapping profile directories.");
    }
}
