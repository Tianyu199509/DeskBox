using DeskBox.Platform;
using DeskBox.Helpers;

namespace DeskBox.Services;

internal enum ShortcutTargetKind
{
    LocalFileSystem,
    Unc,
    NetworkDrive,
    UriOrShellNamespace,
    Unknown
}

internal enum ShortcutTargetStatus
{
    Existing,
    Missing,
    Unverifiable
}

internal readonly record struct ShortcutTargetProbeResult(
    ShortcutTargetKind Kind,
    ShortcutTargetStatus Status,
    bool TargetIsDirectory)
{
    internal bool IsBroken => Status == ShortcutTargetStatus.Missing;
}

/// <summary>
/// Classifies shortcut targets without treating an unavailable network target
/// as a definitively broken link. Network probing belongs to Explorer, which
/// can handle credentials, reconnects and shell namespace targets correctly.
/// </summary>
internal static class ShortcutTargetProbe
{
    internal static ShortcutTargetProbeResult Probe(
        string shortcutPath,
        string? targetPath)
    {
        if (string.IsNullOrWhiteSpace(shortcutPath) || !File.Exists(shortcutPath))
        {
            return new(
                ShortcutTargetKind.Unknown,
                ShortcutTargetStatus.Missing,
                TargetIsDirectory: false);
        }

        try
        {
            string expanded = ShortcutLaunchPolicy.ExpandTargetPath(targetPath);
            var result = ProbeCandidate(expanded);
            if (!result.IsBroken && expanded.Length > 0)
            {
                return result;
            }

            // WOW64 links can store the 64-bit path alongside a KnownFolderDataBlock.
            if (result.IsBroken && TryResolveProgramFilesX86Counterpart(targetPath, expanded, out string x86Path))
            {
                result = ProbeCandidate(x86Path);
                if (!result.IsBroken)
                {
                    return result;
                }
            }

            string? effective = ShortcutHelper.TryReadEffectiveTargetPath(shortcutPath);
            if (!string.IsNullOrWhiteSpace(effective) &&
                !string.Equals(effective, targetPath, StringComparison.OrdinalIgnoreCase))
            {
                result = ProbeCandidate(ShortcutLaunchPolicy.ExpandTargetPath(effective));
            }

            // Start-menu links can expose a stale filesystem hint while their
            // authoritative PIDL identifies an application in the Shell namespace.
            if (result.IsBroken && IsAppsFolderTarget(shortcutPath))
            {
                return new(ShortcutTargetKind.UriOrShellNamespace, ShortcutTargetStatus.Unverifiable, false);
            }

            return result;
        }
        catch
        {
            return new(ShortcutTargetKind.Unknown, ShortcutTargetStatus.Unverifiable, false);
        }
    }

    private static bool IsAppsFolderTarget(string shortcutPath)
    {
        // A child of AppsFolder often reports just its AppUserModelID as its
        // parsing name. Check the root SHITEMID, never a GUID in child data.
        return ShellLinkVtableInterop.TryReadRawPidlBytes(shortcutPath, out byte[] pidl) &&
               pidl.Length >= 22 && pidl[0] == 20 && pidl[1] == 0 && pidl[2] == 0x1f &&
               new Guid(pidl.AsSpan(4, 16)) == new Guid("4234D49B-0245-4DF3-B780-3893943456E1");
    }

    private static ShortcutTargetProbeResult ProbeCandidate(string expanded)
    {
        if (expanded.Length == 0)
        {
            return new(ShortcutTargetKind.UriOrShellNamespace, ShortcutTargetStatus.Unverifiable, false);
        }

        ShortcutTargetKind kind = Classify(expanded);
        if (kind != ShortcutTargetKind.LocalFileSystem)
        {
            return new(kind, ShortcutTargetStatus.Unverifiable, false);
        }

        try
        {
            // Exists() hides access failures, including RedirectionGuard rejecting
            // traversal of a junction. Only definite absence should start repair.
            FileAttributes attributes = File.GetAttributes(expanded);
            return new(kind, ShortcutTargetStatus.Existing, (attributes & FileAttributes.Directory) != 0);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return new(kind, ShortcutTargetStatus.Missing, false);
        }
    }

    /// <summary>
    /// Unified, cache-backed local target resolver shared by
    /// <see cref="ItemDropBehaviorPolicy"/> and <see cref="ShortcutLaunchPolicy"/>
    /// so pure-PIDL, KnownFolderDataBlock, and WOW64 <c>.lnk</c> items agree
    /// identically across hover, drop, and double-click without touching UNC/network paths.
    /// </summary>
    private readonly record struct CachedShortcutResolution(
        bool Success,
        string ResolvedLocalTarget,
        bool TargetIsDirectory,
        bool HasStoredArguments,
        long LastWriteUtcTicks,
        long FileLength,
        long ExpiresTick64);

    private const int ShortcutResolutionCacheTtlMs = 2_000;
    private const int MaxShortcutResolutionCacheEntries = 256;

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, CachedShortcutResolution> s_localTargetCache =
        new(StringComparer.OrdinalIgnoreCase);

    private static bool TryGetFileStamp(string path, out bool exists, out long lastWriteUtcTicks, out long length)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists)
            {
                exists = false;
                lastWriteUtcTicks = 0;
                length = 0;
                return true;
            }

            exists = true;
            lastWriteUtcTicks = info.LastWriteTimeUtc.Ticks;
            length = info.Length;
            return true;
        }
        catch
        {
            exists = false;
            lastWriteUtcTicks = 0;
            length = 0;
            return false;
        }
    }

    internal static bool TryResolveShortcutLocalTarget(
        string shortcutPath,
        string? targetPathHint,
        out string resolvedLocalTarget,
        out bool targetIsDirectory,
        out bool hasStoredArguments)
    {
        resolvedLocalTarget = string.Empty;
        targetIsDirectory = false;
        hasStoredArguments = false;

        if (string.IsNullOrWhiteSpace(shortcutPath) ||
            !DeskBox.Helpers.ShortcutHelper.IsShellLinkPath(shortcutPath))
        {
            return false;
        }

        long now = Environment.TickCount64;
        string cacheKey = string.IsNullOrWhiteSpace(targetPathHint)
            ? shortcutPath
            : string.Concat(shortcutPath, "\0", targetPathHint);
        bool hasStamp = TryGetFileStamp(shortcutPath, out bool shortcutExists, out long stampTicks, out long stampLength);
        if (hasStamp &&
            s_localTargetCache.TryGetValue(cacheKey, out CachedShortcutResolution cached) &&
            now < cached.ExpiresTick64 &&
            cached.LastWriteUtcTicks == stampTicks &&
            cached.FileLength == stampLength)
        {
            resolvedLocalTarget = cached.ResolvedLocalTarget;
            targetIsDirectory = cached.TargetIsDirectory;
            hasStoredArguments = cached.HasStoredArguments;
            return cached.Success;
        }

        bool resolved = TryResolveShortcutLocalTargetCore(
            shortcutPath,
            targetPathHint,
            shortcutExists,
            out resolvedLocalTarget,
            out targetIsDirectory,
            out hasStoredArguments);

        if (hasStamp)
        {
            if (s_localTargetCache.Count >= MaxShortcutResolutionCacheEntries)
            {
                s_localTargetCache.Clear();
            }

            s_localTargetCache[cacheKey] = new CachedShortcutResolution(
                resolved,
                resolvedLocalTarget,
                targetIsDirectory,
                hasStoredArguments,
                stampTicks,
                stampLength,
                now + ShortcutResolutionCacheTtlMs);
        }

        return resolved;
    }

    private static bool TryResolveShortcutLocalTargetCore(
        string shortcutPath,
        string? targetPathHint,
        bool shortcutExists,
        out string resolvedLocalTarget,
        out bool targetIsDirectory,
        out bool hasStoredArguments)
    {
        resolvedLocalTarget = string.Empty;
        targetIsDirectory = false;
        hasStoredArguments = false;

        ShortcutInfo? storedMetadata = shortcutExists
            ? DeskBox.Helpers.ShortcutHelper.ReadStoredMetadata(shortcutPath)
            : null;
        hasStoredArguments = !string.IsNullOrWhiteSpace(storedMetadata?.Arguments);

        string? rawCandidate = string.IsNullOrWhiteSpace(targetPathHint) ||
            (shortcutExists && targetPathHint.Length is 258 or 259)
            ? storedMetadata?.TargetPath : targetPathHint;

        string? fallbackMissingLocalExpanded = null;
        if (!string.IsNullOrWhiteSpace(rawCandidate))
        {
            string expandedRaw = ShortcutLaunchPolicy.ExpandTargetPath(rawCandidate);
            if (expandedRaw.Length == 0 ||
                Classify(expandedRaw) != ShortcutTargetKind.LocalFileSystem)
            {
                return false;
            }

            bool rawIsDirectory = ShortcutLaunchPolicy.IsExpandedTargetDirectory(expandedRaw);
            if (rawIsDirectory || SafeFileExists(expandedRaw))
            {
                resolvedLocalTarget = expandedRaw;
                targetIsDirectory = rawIsDirectory;
                return true;
            }

            if (TryResolveProgramFilesX86Counterpart(rawCandidate, expandedRaw, out string x86Counterpart))
            {
                bool x86IsDirectory = ShortcutLaunchPolicy.IsExpandedTargetDirectory(x86Counterpart);
                if (x86IsDirectory || SafeFileExists(x86Counterpart))
                {
                    resolvedLocalTarget = x86Counterpart;
                    targetIsDirectory = x86IsDirectory;
                    return true;
                }
            }

            fallbackMissingLocalExpanded = expandedRaw;
        }

        if (shortcutExists &&
            DeskBox.Helpers.ShortcutHelper.TryReadEffectiveTargetPath(shortcutPath) is
                { Length: > 0 } effectiveTarget &&
            !string.Equals(effectiveTarget, rawCandidate, StringComparison.OrdinalIgnoreCase))
        {
            string expandedEffective = ShortcutLaunchPolicy.ExpandTargetPath(effectiveTarget);
            if (expandedEffective.Length == 0 ||
                Classify(expandedEffective) != ShortcutTargetKind.LocalFileSystem)
            {
                return false;
            }

            bool effectiveIsDirectory = ShortcutLaunchPolicy.IsExpandedTargetDirectory(expandedEffective);
            resolvedLocalTarget = expandedEffective;
            targetIsDirectory = effectiveIsDirectory;
            return true;
        }

        if (fallbackMissingLocalExpanded is { Length: > 0 })
        {
            resolvedLocalTarget = fallbackMissingLocalExpanded;
            targetIsDirectory = false;
            return true;
        }

        return false;

        static bool SafeFileExists(string path)
        {
            try
            {
                return File.Exists(path);
            }
            catch
            {
                return false;
            }
        }
    }

    internal static bool TryResolveProgramFilesX86Counterpart(
        string? rawTargetPath,
        string expandedTargetPath,
        out string counterpartPath)
    {
        counterpartPath = string.Empty;
        if (string.IsNullOrWhiteSpace(expandedTargetPath))
        {
            return false;
        }

        string? commonX64 = Environment.GetEnvironmentVariable("ProgramW6432") is { Length: > 0 }
            ? Environment.GetEnvironmentVariable("CommonProgramW6432") ??
              Environment.GetEnvironmentVariable("CommonProgramFiles")
            : Environment.GetEnvironmentVariable("CommonProgramFiles");
        string? commonX86 = Environment.GetEnvironmentVariable("CommonProgramFiles(x86)");
        if (TryReplaceDirectoryPrefix(expandedTargetPath, commonX64, commonX86, out counterpartPath))
        {
            return true;
        }

        string? programFilesX64 = Environment.GetEnvironmentVariable("ProgramW6432") ??
                                  Environment.GetEnvironmentVariable("ProgramFiles");
        string? programFilesX86 = Environment.GetEnvironmentVariable("ProgramFiles(x86)");
        if (TryReplaceDirectoryPrefix(expandedTargetPath, programFilesX64, programFilesX86, out counterpartPath))
        {
            return true;
        }

        if (!string.IsNullOrWhiteSpace(rawTargetPath))
        {
            string trimmedRaw = ShortcutShellPath.Unquote(rawTargetPath);
            if (!string.IsNullOrWhiteSpace(commonX86) &&
                HasPrefixWithPathBoundary(trimmedRaw, "%CommonProgramFiles%"))
            {
                counterpartPath = commonX86.TrimEnd('\\', '/') +
                                  Environment.ExpandEnvironmentVariables(trimmedRaw["%CommonProgramFiles%".Length..]);
                return !string.Equals(counterpartPath, expandedTargetPath, StringComparison.OrdinalIgnoreCase);
            }

            if (!string.IsNullOrWhiteSpace(programFilesX86) &&
                HasPrefixWithPathBoundary(trimmedRaw, "%ProgramFiles%"))
            {
                counterpartPath = programFilesX86.TrimEnd('\\', '/') +
                                  Environment.ExpandEnvironmentVariables(trimmedRaw["%ProgramFiles%".Length..]);
                return !string.Equals(counterpartPath, expandedTargetPath, StringComparison.OrdinalIgnoreCase);
            }
        }

        return false;
    }

    private static bool TryReplaceDirectoryPrefix(
        string fullPath,
        string? sourcePrefix,
        string? replacementPrefix,
        out string replacedPath)
    {
        replacedPath = string.Empty;
        if (string.IsNullOrWhiteSpace(sourcePrefix) ||
            string.IsNullOrWhiteSpace(replacementPrefix))
        {
            return false;
        }

        string normalizedSource = sourcePrefix.TrimEnd('\\', '/');
        string normalizedReplacement = replacementPrefix.TrimEnd('\\', '/');
        if (normalizedSource.Length == 0 ||
            normalizedReplacement.Length == 0 ||
            string.Equals(normalizedSource, normalizedReplacement, StringComparison.OrdinalIgnoreCase) ||
            !HasPrefixWithPathBoundary(fullPath, normalizedSource))
        {
            return false;
        }

        replacedPath = normalizedReplacement + fullPath[normalizedSource.Length..];
        return true;
    }

    private static bool HasPrefixWithPathBoundary(string value, string prefix)
    {
        if (!value.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (value.Length == prefix.Length)
        {
            return true;
        }

        char next = value[prefix.Length];
        return next == '\\' || next == '/';
    }

    internal static ShortcutTargetKind Classify(string? targetPath)
    {
        if (string.IsNullOrWhiteSpace(targetPath))
        {
            return ShortcutTargetKind.Unknown;
        }

        string candidate;
        try
        {
            candidate = Environment.ExpandEnvironmentVariables(ShortcutShellPath.Unquote(targetPath));
        }
        catch
        {
            candidate = ShortcutShellPath.Unquote(targetPath);
        }
        if (IsUncPath(candidate))
        {
            return ShortcutTargetKind.Unc;
        }

        if ((candidate.StartsWith(@"\\?\", StringComparison.Ordinal) && !ShortcutShellPath.IsExtendedDrive(candidate)) ||
            candidate.StartsWith(@"\\.\", StringComparison.Ordinal))
        {
            return ShortcutTargetKind.Unknown;
        }

        if (Uri.TryCreate(candidate, UriKind.Absolute, out Uri? uri) &&
            !uri.IsFile)
        {
            return ShortcutTargetKind.UriOrShellNamespace;
        }

        if (!Path.IsPathFullyQualified(candidate))
        {
            return ShortcutTargetKind.Unknown;
        }

        if (IsNetworkDrive(candidate))
        {
            return ShortcutTargetKind.NetworkDrive;
        }

        return ShortcutTargetKind.LocalFileSystem;
    }

    internal static bool IsUncPath(string? path)
    {
        return path?.StartsWith(@"\\", StringComparison.Ordinal) == true &&
            (path.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase) ||
             (!path.StartsWith(@"\\?\", StringComparison.Ordinal) && !path.StartsWith(@"\\.\", StringComparison.Ordinal)));
    }

    private static bool IsNetworkDrive(string path)
    {
        try
        {
            string? root = ShortcutShellPath.IsExtendedDrive(path) ? path.Substring(4, 3) : Path.GetPathRoot(path);
            if (string.IsNullOrWhiteSpace(root))
            {
                return true;
            }

            DriveType driveType = new DriveInfo(root).DriveType;
            return driveType is DriveType.Network or
                DriveType.NoRootDirectory or
                DriveType.Unknown;
        }
        catch
        {
            // An unavailable mapped drive is still unverifiable. Returning
            // true keeps it out of the local missing-target branch.
            return true;
        }
    }
}
