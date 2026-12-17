using DeskBox.Helpers;
using DeskBox.Models;
using DeskBox.Services;
using System.Diagnostics;

namespace DeskBox.Platform;

/// <summary>Runs an installed archiver directly. A failed or cancelled command
/// must never be replayed with a second tool after the first one started.</summary>
internal static class ArchiveToolRunner
{
    internal static ProcessStartInfo BuildCommand(
        ArchiveTool tool, bool extract, bool dialog, string target, IReadOnlyList<string> paths)
    {
        if (paths.Count == 0 || !Path.IsPathFullyQualified(target) || !Path.IsPathFullyQualified(tool.Executable) ||
            paths.Any(path => !Path.IsPathFullyQualified(path)) || (extract && paths.Count != 1))
            throw new ArgumentException("Expected absolute archive paths.");

        var info = new ProcessStartInfo(tool.Executable)
        {
            UseShellExecute = false,
            WorkingDirectory = Path.GetDirectoryName(tool.Executable)!
        };
        var args = info.ArgumentList;
        switch (tool.Id)
        {
            case ArchiveToolIds.Bandizip:
                args.Add(extract ? "x" : dialog ? "cd" : "a");
                if (extract)
                {
                    args.Add("-aou");
                    args.Add("-o:" + target);
                }
                else
                {
                    if (!dialog) args.Add("-y");
                    args.Add(target);
                }
                break;
            case ArchiveToolIds.SevenZip:
            case ArchiveToolIds.NanaZip:
                args.Add(extract ? "x" : "a");
                if (dialog) args.Add("-ad");
                if (extract)
                {
                    args.Add("-aou");
                    args.Add("-o" + target);
                }
                else
                {
                    if (!dialog) args.Add("-t" + Path.GetExtension(target).TrimStart('.'));
                    args.Add(target);
                }
                break;
            case ArchiveToolIds.WinRar:
                if (dialog) throw new NotSupportedException("Use the registered WinRAR Add to archive command.");
                args.Add(extract ? "x" : "a");
                args.Add("-cfg-");
                if (extract) args.Add("-or");
                else
                {
                    args.Add("-ep1");
                    args.Add("-af" + Path.GetExtension(target).TrimStart('.'));
                    args.Add(target);
                }
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(tool));
        }
        foreach (string path in paths) args.Add(path);
        if (extract && tool.Id == ArchiveToolIds.WinRar)
            args.Add(Path.TrimEndingDirectorySeparator(target) + Path.DirectorySeparatorChar);
        return info;
    }

    internal static async Task RunAsync(ArchiveMenuPlan plan, ArchiveAction action, string? destination,
        CancellationToken cancellationToken)
    {
        if (plan.Extract != (action is ArchiveAction.ExtractHere or ArchiveAction.ExtractNamed or ArchiveAction.ExtractTo))
            throw new ArgumentException("Archive operation does not match the selection.");
        if (action == ArchiveAction.ExtractTo && string.IsNullOrWhiteSpace(destination))
            throw new ArgumentException("A destination is required.");
        if (plan.Paths.Any(path => !File.Exists(path) && !Directory.Exists(path)))
            throw new FileNotFoundException("The selection changed before the archiver started.");

        if (plan.Extract)
        {
            for (int i = 0; i < plan.Paths.Length; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                string target = action switch
                {
                    ArchiveAction.ExtractHere => plan.Parent,
                    ArchiveAction.ExtractNamed => FileService.GetAvailablePath(Path.Combine(plan.Parent, plan.Names[i])),
                    _ => destination!
                };
                string source = plan.Paths[i];
                if (Path.GetExtension(source).Equals(".zip", StringComparison.OrdinalIgnoreCase))
                    ArchiveZipService.ValidateExternalExtraction(source, target, cancellationToken);
                if (!await StartAsync(BuildCommand(plan.Tool, true, false, target, [source]), cancellationToken))
                    return;
            }
            return;
        }

        bool separate = action == ArchiveAction.SeparateZip;
        string extension = action == ArchiveAction.Alternate ? plan.Tool.AlternateFormat : "zip";
        for (int i = 0; i < (separate ? plan.Paths.Length : 1); i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string[] inputs = separate ? [plan.Paths[i]] : plan.Paths;
            string name = separate ? plan.Names[i] : plan.Name;
            string desired = Path.Combine(plan.Parent, name + "." + extension);
            if (action == ArchiveAction.CreateDialog)
            {
                await StartAsync(BuildCommand(plan.Tool, false, true, FileService.GetAvailablePath(desired), inputs),
                    cancellationToken);
                return;
            }

            // Never ask an "add" command to update an existing user archive.
            // Write to a new sibling, then commit without overwriting, including races.
            string staging = Path.Combine(plan.Parent, $".deskbox-{Guid.NewGuid():N}.partial.{extension}");
            try
            {
                if (!await StartAsync(BuildCommand(plan.Tool, false, false, staging, inputs), cancellationToken))
                    return;
                if (new FileInfo(staging).Length == 0) throw new InvalidDataException("Empty archive.");
                ArchiveFileOps.CommitPartialArchive(staging, desired);
            }
            finally { ArchiveFileOps.TryDeletePartialArchive(staging); }
        }
    }

    private static async Task<bool> StartAsync(ProcessStartInfo info, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var process = new Process { StartInfo = info };
        (await ProcessEnvironmentSyncService.GetAsync().ConfigureAwait(false)).Apply(info);
        token.ThrowIfCancellationRequested();
        if (!process.Start()) throw new IOException("Unable to start archiver.");
        // Do not abandon an in-flight writer and clean up its output underneath it.
        await process.WaitForExitAsync().ConfigureAwait(false);
        if (process.ExitCode is 255 or 130) return false;
        if (process.ExitCode != 0) throw new IOException($"Archive tool returned {process.ExitCode}.");
        return true;
    }
}
