using System.Text.RegularExpressions;
using DeskBox.Services;

namespace DeskBox.Tests;

/// <summary>
/// Contract for <c>SettingsIpcClient.MethodTimeouts</c> (PR-4 review). The
/// client falls back to a flat 15s ceiling for every method without an
/// entry, and a client-side timeout never stops the main-process handler:
/// the settings window reports "failed" while the main process keeps working
/// and commits whatever the command was doing. Whole-tree commands (copy,
/// walk, delete) and commands that queue on the backup-service gate must
/// therefore declare an explicit ceiling above the default, graded like the
/// rest of their family. This pins the entries the PR-4 review added so a
/// later cleanup cannot silently drop them back to 15s.
/// </summary>
public sealed class SettingsIpcMethodTimeoutContractTests
{
    private static readonly TimeSpan DefaultCeiling = TimeSpan.FromSeconds(15);

    private static readonly Regex EntryPattern = new(
        @"\[\s*SettingsIpcMethods\.(?<name>\w+)\s*\]\s*=\s*(?<expr>[^\r\n]+?)\s*,",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex FromPattern = new(
        @"^TimeSpan\.From(?<unit>Milliseconds|Seconds|Minutes|Hours|Days)\((?<value>\d+(?:\.\d+)?)\)$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    [Theory]
    [InlineData(nameof(SettingsIpcMethods.DataAppDataCommit), 30)]
    [InlineData(nameof(SettingsIpcMethods.DataAppDataPreview), 10)]
    [InlineData(nameof(SettingsIpcMethods.DataAppDataCleanupLegacy), 10)]
    [InlineData(nameof(SettingsIpcMethods.DataAppDataOverview), 2)]
    [InlineData(nameof(SettingsIpcMethods.RestoreConfirm), 10)]
    [InlineData(nameof(SettingsIpcMethods.RestoreCancel), 10)]
    public void WholeTreeAndGateQueuedCommands_DeclareExplicitCeilingsAboveTheDefault(
        string methodName,
        int minimumMinutes)
    {
        IReadOnlyDictionary<string, TimeSpan> ceilings = ReadDeclaredCeilings();

        Assert.True(
            ceilings.TryGetValue(methodName, out TimeSpan ceiling),
            $"{methodName} has no MethodTimeouts entry, so it falls back to the " +
            $"{DefaultCeiling.TotalSeconds}s default while its main-side handler " +
            "keeps running after the client gives up.");

        TimeSpan minimum = TimeSpan.FromMinutes(minimumMinutes);
        Assert.True(
            ceiling == Timeout.InfiniteTimeSpan || ceiling >= minimum,
            $"{methodName} ceiling {ceiling} is below the {minimum} its family needs.");
    }

    [Fact]
    public void DeclaredCeilings_ParseAndAreAllAboveTheDefault()
    {
        IReadOnlyDictionary<string, TimeSpan> ceilings = ReadDeclaredCeilings();

        Assert.NotEmpty(ceilings);
        foreach ((string methodName, TimeSpan ceiling) in ceilings)
        {
            Assert.True(
                ceiling == Timeout.InfiniteTimeSpan || ceiling > DefaultCeiling,
                $"{methodName} declares {ceiling}, which is not above the " +
                $"{DefaultCeiling.TotalSeconds}s default (the entry is dead weight).");
        }
    }

    private static IReadOnlyDictionary<string, TimeSpan> ReadDeclaredCeilings()
    {
        string source = File.ReadAllText(
            TestPaths.FromRepository("src/DeskBox/Services/SettingsIpcClient.cs"));
        var ceilings = new Dictionary<string, TimeSpan>(StringComparer.Ordinal);

        foreach (Match match in EntryPattern.Matches(source))
        {
            string expression = match.Groups["expr"].Value.Trim();
            if (expression == "Timeout.InfiniteTimeSpan")
            {
                ceilings[match.Groups["name"].Value] = Timeout.InfiniteTimeSpan;
                continue;
            }

            Match from = FromPattern.Match(expression);
            Assert.True(
                from.Success,
                $"Unrecognized ceiling expression '{expression}' for " +
                $"{match.Groups["name"].Value}; extend the test parser.");

            double value = double.Parse(
                from.Groups["value"].Value,
                System.Globalization.CultureInfo.InvariantCulture);
            TimeSpan ceiling = from.Groups["unit"].Value switch
            {
                "Milliseconds" => TimeSpan.FromMilliseconds(value),
                "Seconds" => TimeSpan.FromSeconds(value),
                "Minutes" => TimeSpan.FromMinutes(value),
                "Hours" => TimeSpan.FromHours(value),
                "Days" => TimeSpan.FromDays(value),
                _ => throw new InvalidOperationException("Unreachable unit."),
            };
            ceilings[match.Groups["name"].Value] = ceiling;
        }

        return ceilings;
    }
}
