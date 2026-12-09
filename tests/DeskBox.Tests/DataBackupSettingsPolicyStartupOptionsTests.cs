using DeskBox.Services;

namespace DeskBox.Tests;

/// <summary>
/// <see cref="DataBackupSettingsPolicy.ReadStartupOptions"/> documents that it
/// must never throw: it reads raw settings before the full load. Two shapes
/// used to escape its catch filter — a non-object root (TryGetProperty throws
/// InvalidOperationException) and a non-integral or out-of-range number
/// (GetInt32 throws FormatException).
/// </summary>
public sealed class DataBackupSettingsPolicyStartupOptionsTests : IDisposable
{
    private readonly string _tempRoot;

    public DataBackupSettingsPolicyStartupOptionsTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "DeskBox.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempRoot);
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("\"text\"")]
    [InlineData("42")]
    [InlineData("true")]
    [InlineData("null")]
    public void ReadStartupOptions_NonObjectRoot_ReturnsDefaults(string json)
    {
        string settingsPath = Path.Combine(_tempRoot, "settings.json");
        File.WriteAllText(settingsPath, json);

        AutomaticBackupOptions options = DataBackupSettingsPolicy.ReadStartupOptions(settingsPath);

        Assert.Equal(AutomaticBackupOptions.Default, options);
    }

    [Theory]
    [InlineData("""{"automaticBackupIntervalMinutes":1.5}""")]
    [InlineData("""{"automaticBackupRetentionCount":1.5}""")]
    [InlineData("""{"automaticBackupIntervalMinutes":4294967296}""")]
    [InlineData("""{"automaticBackupRetentionCount":-99999999999}""")]
    [InlineData("""{"automaticBackupIntervalMinutes":1e3}""")]
    [InlineData("""{"automaticBackupRetentionCount":"14"}""")]
    public void ReadStartupOptions_NumberOutsideInt32_FallsBackToThatFieldDefault(string json)
    {
        string settingsPath = Path.Combine(_tempRoot, "settings.json");
        File.WriteAllText(settingsPath, json);

        AutomaticBackupOptions options = DataBackupSettingsPolicy.ReadStartupOptions(settingsPath);

        Assert.Equal(DataBackupSettingsPolicy.DefaultIntervalMinutes, options.IntervalMinutes);
        Assert.Equal(DataBackupSettingsPolicy.DefaultRetentionCount, options.RetentionCount);
    }

    [Fact]
    public void ReadStartupOptions_IntegralNumbers_AreStillRead()
    {
        // Guards the TryGetInt32 swap: a plain integer keeps its meaning.
        string settingsPath = Path.Combine(_tempRoot, "settings.json");
        File.WriteAllText(
            settingsPath,
            """{"automaticBackupEnabled":false,"automaticBackupIntervalMinutes":30,"automaticBackupRetentionCount":14}""");

        AutomaticBackupOptions options = DataBackupSettingsPolicy.ReadStartupOptions(settingsPath);

        Assert.False(options.IsEnabled);
        Assert.Equal(30, options.IntervalMinutes);
        Assert.Equal(14, options.RetentionCount);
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
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
