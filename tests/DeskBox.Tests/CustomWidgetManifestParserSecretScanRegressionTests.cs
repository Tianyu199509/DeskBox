using System.Diagnostics;
using System.Text.Json;
using DeskBox.Models;
using Xunit;

namespace DeskBox.Tests;

/// <summary>
/// Regression coverage for the manifest secret-interpolation scan. The scan used a backtracking regex
/// (\$\{[^}]*(?:\$secrets|\bsecrets)\.[A-Za-z0-9_]+) that re-scanned the rest of the string for every "${"
/// and was quadratic on crafted input; it is now a linear scan that must keep the same verdicts.
/// </summary>
public sealed class CustomWidgetManifestParserSecretScanRegressionTests
{
    private const string ForbiddenCode = CustomWidgetStrictAuthoringRules.SecretInterpolationForbiddenInViewOrState;

    [Theory]
    [InlineData("Token: ${$secrets.apiKey}", true)]
    [InlineData("${secrets.apiKey}", true)]
    [InlineData("${ Secrets.AB }", true)]
    [InlineData("${a}${secrets.b}", true)]
    [InlineData("${${secrets.b}", true)]
    [InlineData("${secrets._}", true)]
    [InlineData("${secrets.9}", true)]
    [InlineData("pre ${$secrets.k} post", true)]
    [InlineData("${$Secrets.K}", true)]
    [InlineData("${${x}${secrets.k}", true)]
    [InlineData("-${secrets.k}", true)]
    [InlineData("${secretsx.apiKey}", false)]
    [InlineData("${mysecrets.apiKey}", false)]
    [InlineData("${secrets.}", false)]
    [InlineData("${secrets.[", false)]
    [InlineData("${a} secrets.b", false)]
    [InlineData("${a}${b} secrets.c", false)]
    [InlineData("secrets.a", false)]
    [InlineData("$secrets.a", false)]
    [InlineData("${secrets", false)]
    [InlineData("${ Secrets.A } ${b}", true)]
    [InlineData("${\u0301secrets.k}", false)]
    [InlineData("${\u00E9}secrets.k", false)]
    [InlineData("\u4E2D${secrets.k}", true)]
    [InlineData("${\u4E2Dsecrets.k}", false)]
    [InlineData("secrets.k}", false)]
    [InlineData("${secrets.k", true)]
    public void SecretScan_KeepsRegexVerdicts_OnTargetedInputs(string text, bool expectedForbidden)
    {
        bool forbidden = ParseTextAndGetForbidden(text);

        Assert.Equal(expectedForbidden, forbidden);
    }

    [Fact]
    public void SecretScan_IsLinear_OnDenseInterpolationPrefixes_WithoutClosingBrace()
    {
        // Every "${" is a potential regex start and the scan has to prove that none of them reaches an
        // identifier after "secrets."; the old regex needed minutes for strings of this shape.
        string text = string.Concat(Enumerable.Repeat("${", 60_000)) + "secrets.[";
        Assert.Equal(120_009, text.Length);

        Stopwatch stopwatch = Stopwatch.StartNew();
        bool forbidden = ParseTextAndGetForbidden(text);
        stopwatch.Stop();

        Assert.False(forbidden);
        Assert.True(
            stopwatch.Elapsed < TimeSpan.FromSeconds(10),
            $"Secret scan took {stopwatch.ElapsedMilliseconds} ms for a {text.Length}-character template.");
    }

    [Fact]
    public void SecretScan_IsLinear_OnDenseNonMatchingSecretTokens()
    {
        // "secrets." followed by a non-identifier char occurs 25k times: every occurrence must be
        // examined once, never re-scanned from the beginning.
        string text = string.Concat(Enumerable.Repeat("${secrets.[ ", 25_000)) + "tail";

        Stopwatch stopwatch = Stopwatch.StartNew();
        bool forbidden = ParseTextAndGetForbidden(text);
        stopwatch.Stop();

        Assert.False(forbidden);
        Assert.True(
            stopwatch.Elapsed < TimeSpan.FromSeconds(10),
            $"Secret scan took {stopwatch.ElapsedMilliseconds} ms for a {text.Length}-character template.");
    }

    [Fact]
    public void SecretScan_StillFlagsSecretInsideLargeBenignTemplate()
    {
        string text = string.Concat(Enumerable.Repeat("${item.title} ", 20_000)) + "${$secrets.token}";

        bool forbidden = ParseTextAndGetForbidden(text);

        Assert.True(forbidden);
    }

    [Fact]
    public void SecretScan_DoesNotFlagPlainProseThatMentionsSecrets()
    {
        const string manifest = """
        {
          "schemaVersion": 1,
          "id": "custom.prose-secrets",
          "name": "Prose",
          "root": "main",
          "elements": {
            "main": { "type": "Stack", "children": ["t1", "t2"] },
            "t1": { "type": "Text", "text": "DeskBox never logs secrets. Check the network source instead." },
            "t2": { "type": "Text", "text": "${state.title} (secrets. are not allowed here)" }
          },
          "state": { "title": "Title" }
        }
        """;

        CustomWidgetParseResult parsed = CustomWidgetManifestParser.Parse(manifest);

        Assert.NotNull(parsed.Manifest);
        Assert.DoesNotContain(parsed.Diagnostics, d => d.IsError && d.Code == ForbiddenCode);
    }

    [Fact]
    public void SecretScan_StillRejectsSecretInterpolationInViewElement()
    {
        const string manifest = """
        {
          "schemaVersion": 1,
          "id": "custom.secret-in-view-regression",
          "name": "Secret In View",
          "settings": [
            { "key": "apiKey", "type": "secret", "label": "API Key" }
          ],
          "root": "main",
          "elements": {
            "main": { "type": "Stack", "children": ["secret_text"] },
            "secret_text": { "type": "Text", "text": "Token: ${$secrets.apiKey}" }
          }
        }
        """;

        CustomWidgetParseResult parsed = CustomWidgetManifestParser.Parse(manifest);

        Assert.False(parsed.IsValid);
        Assert.Contains(parsed.Diagnostics, d => d.IsError && d.Code == ForbiddenCode);
    }

    private static bool ParseTextAndGetForbidden(string text)
    {
        string manifest = """
        {
          "schemaVersion": 1,
          "id": "custom.secret-scan-regression",
          "name": "Secret Scan",
          "settings": [
            { "key": "apiKey", "type": "secret", "label": "API Key" }
          ],
          "root": "main",
          "elements": {
            "main": { "type": "Stack", "children": ["probe"] },
            "probe": { "type": "Text", "text": __TEXT__ }
          }
        }
        """;
        manifest = manifest.Replace("__TEXT__", JsonSerializer.Serialize(text), StringComparison.Ordinal);

        CustomWidgetParseResult parsed = CustomWidgetManifestParser.Parse(manifest);

        Assert.NotNull(parsed.Manifest);
        return parsed.Diagnostics.Any(d => d.IsError && d.Code == ForbiddenCode);
    }
}
