namespace DeskBox.Tests;

/// <summary>
/// Prevents reintroducing Windows API patterns that trigger heuristic antivirus
/// detections (e.g. Kaspersky PDM:Trojan.Win32.Generic) or bypass Explorer COM
/// delegation via cross-process memory writes / PPID spoofing.
/// </summary>
public sealed class AntivirusBehaviorGuardrailTests
{
    private static readonly string[] ForbiddenTokens =
    [
        "VirtualAllocEx",
        "WriteProcessMemory",
        "ReadProcessMemory",
        "CreateRemoteThread",
        "PROC_THREAD_ATTRIBUTE_PARENT_PROCESS",
        "UpdateProcThreadAttribute",
        "InitializeProcThreadAttributeList",
        "SetKernelObjectSecurity"
    ];

    [Fact]
    public void ProductionSources_DoNotReferenceRemoteMemoryInjectionOrPpidSpoofingApis()
    {
        string[] sourceRoots =
        [
            TestPaths.FromRepository("src/DeskBox"),
            TestPaths.FromRepository("src/DeskBox.Updater")
        ];

        var violations = new List<string>();
        foreach (string root in sourceRoots)
        {
            foreach (string path in Directory.EnumerateFiles(root, "*.cs", SearchOption.AllDirectories))
            {
                string normalized = path.Replace('\\', '/');
                if (normalized.Contains("/obj/", StringComparison.OrdinalIgnoreCase) ||
                    normalized.Contains("/bin/", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                foreach (string rawLine in File.ReadLines(path))
                {
                    int commentIndex = rawLine.IndexOf("//", StringComparison.Ordinal);
                    string codeLine = commentIndex >= 0 ? rawLine[..commentIndex] : rawLine;
                    foreach (string token in ForbiddenTokens)
                    {
                        if (codeLine.Contains(token, StringComparison.Ordinal))
                        {
                            violations.Add($"{normalized}: {token}");
                        }
                    }
                }
            }
        }

        Assert.Empty(violations);
    }

    [Fact]
    public void LegacyRemoteProcessMemoryHelperFile_IsRemoved()
    {
        Assert.False(File.Exists(TestPaths.FromRepository(
            "src/DeskBox/Platform/RemoteProcessMemoryNativeMethods.cs")));
    }
}
