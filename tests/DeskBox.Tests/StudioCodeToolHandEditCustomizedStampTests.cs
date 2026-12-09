using System.Text.Json;
using DeskBox.Controls.Studio;
using DeskBox.Models;
using DeskBox.Services;
using Xunit;

namespace DeskBox.Tests;

/// <summary>
/// 工坊「在代码工具里打开」一个已上桌的官方格子后，用户 / Agent 直接改真实目录里的文件。
/// 清单本身还是 origin=official、isCustomized=false，下一次内置模板升级或官方 OTA 会把它当 pristine 覆盖掉。
/// 监视器检测到语义改动后要就地补 isCustomized，让它退出自动升级轨道。
/// </summary>
public sealed class StudioCodeToolHandEditCustomizedStampTests
{
    private const string CreatedUtc = "2026-01-01T00:00:00.0000000+00:00";

    private const string OfficialPristine =
        "{\"id\":\"deskbox.handedit.clock\",\"schemaVersion\":1,\"version\":\"1.0.0\",\"origin\":\"official\"," +
        "\"isCustomized\":false,\"createdAtUtc\":\"" + CreatedUtc + "\",\"updatedAtUtc\":\"2026-01-01T00:00:00.0000000+00:00\"," +
        "\"root\":\"root\",\"elements\":{\"root\":{\"type\":\"Text\",\"text\":\"Clock\"}}}";

    private const string HandEdited = "{\"id\":\"deskbox.handedit.clock\",\"schemaVersion\":1,\"version\":\"1.0.0\",\"origin\":\"official\"," +
        "\"isCustomized\":false,\"createdAtUtc\":\"" + CreatedUtc + "\",\"updatedAtUtc\":\"2026-11-30T08:00:00.0000000+00:00\"," +
        "\"root\":\"root\",\"elements\":{\"root\":{\"type\":\"Text\",\"text\":\"My Clock\"}}}";

    private static string? Stamp(
        string? diskManifest,
        string? diskLogic = null,
        CustomWidgetLocaleCatalog? diskLocales = null,
        string? sessionManifest = OfficialPristine,
        string? sessionLogic = null,
        CustomWidgetLocaleCatalog? sessionLocales = null,
        IReadOnlyList<CustomWidgetTemplateBundle>? knownOfficialReleases = null) =>
        StudioCommitAndWorkspaceCoordinator.BuildCustomizedStampForHandEditedOfficialWorkspace(
            diskManifest, diskLogic, diskLocales, sessionManifest, sessionLogic, sessionLocales, knownOfficialReleases);

    [Fact]
    public void HandEditedOfficialManifest_IsStampedCustomized_AndLeavesTheAutoUpgradeTrack()
    {
        Assert.True(CustomWidgetManifestMetadataStamper.ShouldAllowAutomaticOfficialUpgrade(HandEdited));

        string? stamped = Stamp(HandEdited);

        Assert.NotNull(stamped);
        Assert.False(CustomWidgetManifestMetadataStamper.ShouldAllowAutomaticOfficialUpgrade(stamped));
        // 用户改的内容原样保留，只多了 isCustomized=true 和新的 updatedAtUtc；origin 和创建时间不动。
        using JsonDocument doc = JsonDocument.Parse(stamped!);
        JsonElement root = doc.RootElement;
        Assert.True(root.GetProperty("isCustomized").GetBoolean());
        Assert.Equal(CustomWidgetOriginKinds.Official, root.GetProperty("origin").GetString());
        Assert.Equal("deskbox.handedit.clock", root.GetProperty("id").GetString());
        Assert.Equal(CreatedUtc, root.GetProperty("createdAtUtc").GetString());
        Assert.Equal("My Clock", root.GetProperty("elements").GetProperty("root").GetProperty("text").GetString());
    }

    [Fact]
    public void ScriptOnlyEdit_IsStillStamped()
    {
        string? stamped = Stamp(
            OfficialPristine,
            diskLogic: "export function onInit(ctx) { ctx.computed.banner = 'tick'; }");

        Assert.NotNull(stamped);
        Assert.False(CustomWidgetManifestMetadataStamper.ShouldAllowAutomaticOfficialUpgrade(stamped));
    }

    [Fact]
    public void LocaleOnlyEdit_IsStillStamped()
    {
        CustomWidgetLocaleCatalog editedLocales = CustomWidgetLocaleCatalog.ParseCatalogJson(
            """
            {
              "en-US": { "title": "My Clock" }
            }
            """);
        Assert.True(editedLocales.HasAnyLocale);

        string? stamped = Stamp(OfficialPristine, diskLocales: editedLocales);

        Assert.NotNull(stamped);
        Assert.False(CustomWidgetManifestMetadataStamper.ShouldAllowAutomaticOfficialUpgrade(stamped));
    }

    [Theory]
    [InlineData("\"isCustomized\":true", "\"origin\":\"official\"", true)]
    [InlineData("\"isCustomized\":false", "\"origin\":\"local\"", false)]
    [InlineData("\"isCustomized\":false", "\"origin\":\"community\"", false)]
    [InlineData("\"isCustomized\":false", "\"origin\":\"agent\"", false)]
    public void ManifestOutsideTheOfficialPristineState_IsLeftAlone(
        string customizedFragment,
        string originFragment,
        bool customized)
    {
        string manifest = OfficialPristine
            .Replace("\"isCustomized\":false", customizedFragment, StringComparison.Ordinal)
            .Replace("\"origin\":\"official\"", originFragment, StringComparison.Ordinal)
            .Replace("\"text\":\"Clock\"", customized ? "\"text\":\"Clock\"" : "\"text\":\"Changed\"", StringComparison.Ordinal);

        Assert.Null(Stamp(manifest));
    }

    [Fact]
    public void FormattingOnlyEdit_IsNotStamped()
    {
        // 只是编辑器把 JSON 重新排了版，语义没变：不能让格子平白失去自动升级。
        string reformatted = OfficialPristine
            .Replace(":{", ": {", StringComparison.Ordinal)
            .Replace(",", ", ", StringComparison.Ordinal);

        Assert.NotEqual(OfficialPristine, reformatted);
        Assert.Null(Stamp(reformatted));
    }

    [Fact]
    public void ProvenanceOnlyEdit_IsNotStamped()
    {
        // 只改了盖章字段（origin / isCustomized 之外的 updatedAtUtc），内容没变。
        string restamped = CustomWidgetManifestMetadataStamper.StampProvenance(
            OfficialPristine,
            origin: CustomWidgetOriginKinds.Official,
            isCustomized: false,
            updatedAtUtc: "2026-11-30T09:00:00.0000000+00:00");

        Assert.NotEqual(OfficialPristine, restamped);
        Assert.Null(Stamp(restamped));
    }

    [Fact]
    public void ContentMatchingAKnownOfficialRelease_IsNotStamped()
    {
        // 宿主自己做的内置模板升级 / 官方 OTA：磁盘内容相对会话变了，但它就是某个官方发布版本。
        // 把它当成手改会让 pristine 的官方格子永久退出自动升级。
        var release = new CustomWidgetTemplateBundle("deskbox.handedit.clock", HandEdited, null, null);

        Assert.Null(Stamp(HandEdited, knownOfficialReleases: [release]));
    }

    [Fact]
    public void HandEditDifferentFromEveryKnownOfficialRelease_IsStamped()
    {
        var pristine = new CustomWidgetTemplateBundle("deskbox.handedit.clock", OfficialPristine, null, null);

        string? stamped = Stamp(HandEdited, knownOfficialReleases: [pristine]);

        Assert.NotNull(stamped);
        Assert.False(CustomWidgetManifestMetadataStamper.ShouldAllowAutomaticOfficialUpgrade(stamped));
    }

    [Fact]
    public void UnparseableOrMissingInput_IsNotStamped()
    {
        Assert.Null(Stamp("{ not json"));
        Assert.Null(Stamp(null));
        Assert.Null(Stamp(string.Empty));
        Assert.Null(Stamp(HandEdited, sessionManifest: null));
        Assert.Null(Stamp(HandEdited, sessionManifest: "   "));
    }
}
