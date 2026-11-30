using DeskBox.Services;

namespace DeskBox.Tests;

/// <summary>
/// DA-1 review regression (DA1-F01): the one-time legacy settings migration
/// (BaseDirectory/data/settings.json -> data directory) used to create the
/// primary with a direct File.WriteAllTextAsync. A write interrupted there
/// left a torn settings.json, the next launch loaded it, quarantined it, and
/// fell back to defaults - and because the primary then existed the migration
/// was never retried. The migration must go through ResilientJsonStore so an
/// interrupted write leaves no primary at all.
/// </summary>
public sealed class SettingsLegacyMigrationAtomicityTests : IDisposable
{
    private readonly string _tempRoot = Directory.CreateDirectory(
        Path.Combine(Path.GetTempPath(), "DeskBox.Tests", Guid.NewGuid().ToString("N")))
        .FullName;

    [Fact]
    public void LegacyMigration_CreatesPrimaryOnlyThroughResilientJsonStore()
    {
        string source = File.ReadAllText(
            TestPaths.FromRepository("src/DeskBox/Services/SettingsService.cs"));

        int methodStart = source.IndexOf(
            "private async Task MigrateLegacySettingsIfNeededAsync()",
            StringComparison.Ordinal);
        Assert.True(methodStart >= 0, "legacy migration method was renamed or removed");

        int methodEnd = source.IndexOf(
            "public async Task SaveAsync(bool notifySubscribers = true)",
            methodStart,
            StringComparison.Ordinal);
        Assert.True(methodEnd > methodStart, "could not bound the legacy migration method body");

        string methodBody = source[methodStart..methodEnd];

        Assert.Contains("ResilientJsonStore.SaveAsync(_settingsPath, json)", methodBody);
        Assert.DoesNotContain("File.WriteAllTextAsync(_settingsPath", methodBody);
        Assert.DoesNotContain("File.WriteAllBytesAsync(_settingsPath", methodBody);
        Assert.DoesNotContain("File.AppendAllText", methodBody);
    }

    [Fact]
    public async Task ResilientSeedWrite_InterruptedAfterPartialTempWrite_LeavesNoPrimary()
    {
        string storePath = Path.Combine(_tempRoot, "settings.json");

        await Assert.ThrowsAsync<IOException>(() =>
            ResilientJsonStore.SaveAsync(
                storePath,
                async tempPath =>
                {
                    // The durable half of the payload reaches the temp file
                    // before the "power loss".
                    await File.WriteAllTextAsync(tempPath, "{\"schemaVersion\":21,\"theme\":\"Sys");
                    throw new IOException("simulated power loss");
                },
                static (_, _, _, _) => { },
                static _ => Task.CompletedTask));

        // No primary means the next launch sees "nothing migrated yet" and
        // retries from the legacy source instead of quarantine + defaults.
        Assert.False(File.Exists(storePath));
        Assert.False(File.Exists(ResilientJsonStore.GetBackupPath(storePath)));
        Assert.Empty(Directory.EnumerateFiles(_tempRoot));
    }

    [Fact]
    public async Task ResilientSeedWrite_Completed_CreatesExactPrimaryWithoutTempLeftovers()
    {
        string storePath = Path.Combine(_tempRoot, "settings.json");
        const string legacyJson = "{\"schemaVersion\":1,\"theme\":\"Dark\",\"widgets\":[]}";

        await ResilientJsonStore.SaveAsync(storePath, legacyJson);

        Assert.Equal(legacyJson, await File.ReadAllTextAsync(storePath));
        Assert.Empty(Directory.EnumerateFiles(_tempRoot, "*.tmp"));
        // A first-ever commit has no previous primary to rotate.
        Assert.False(File.Exists(ResilientJsonStore.GetBackupPath(storePath)));
        Assert.Single(Directory.EnumerateFiles(_tempRoot));
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
            {
                Directory.Delete(_tempRoot, recursive: true);
            }
        }
        catch
        {
            // Best effort.
        }
    }
}
