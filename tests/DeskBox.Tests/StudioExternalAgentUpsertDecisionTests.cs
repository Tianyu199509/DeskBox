using DeskBox.Controls.Studio;
using DeskBox.FileSafety;
using DeskBox.Models;
using Xunit;

namespace DeskBox.Tests;

/// <summary>
/// 外部 Agent 提交广播（studio.evt.agent-upserted）到达工坊时如何处置当前会话。
/// 事件不带 stageId，工坊只能靠目标和内容识别；识别错了会让「放到桌面」绕过 stage_commit，
/// 或者把 A 格子的共创历史盖到 B 格子上。
/// </summary>
public sealed class StudioExternalAgentUpsertDecisionTests
{
    private const string ManifestV1 =
        "{\"id\":\"deskbox.decide.a\",\"schemaVersion\":1,\"elements\":{\"root\":{\"type\":\"Text\",\"text\":\"v1\"}}}";

    private const string ManifestV2 =
        "{\"id\":\"deskbox.decide.a\",\"schemaVersion\":1,\"elements\":{\"root\":{\"type\":\"Text\",\"text\":\"v2\"}}}";

    private const string ManifestOtherWidget =
        "{\"id\":\"deskbox.decide.b\",\"schemaVersion\":1,\"elements\":{\"root\":{\"type\":\"Text\",\"text\":\"other\"}}}";

    private const string LogicV1 = "export function onInit(ctx) { ctx.computed.banner = 'v1'; }";

    private static string? Sha(string? manifestJson, string? logicJs = null) =>
        StudioCommitAndWorkspaceCoordinator.ComputeExternalUpsertBundleSha(manifestJson, logicJs, null);

    // F1：编辑模式 + 绑定暂存，外部提交了别的格子。
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void EditModeWithPendingStage_CommitOfAnotherWidget_IsIgnoredAndBindingKept(bool isWaitingMcp)
    {
        StudioCommitAndWorkspaceCoordinator.StudioExternalAgentUpsertDecision decision =
            StudioCommitAndWorkspaceCoordinator.DecideExternalAgentUpsert(
                hasPendingStage: true,
                targetWidgetId: "deskbox.decide.a",
                upsertedWidgetId: "deskbox.decide.b",
                currentBundleSha: Sha(ManifestV1, LogicV1),
                pendingStageBundleSha: Sha(ManifestV1, LogicV1),
                committedBundleSha: Sha(ManifestOtherWidget),
                isWaitingMcp: isWaitingMcp,
                isAgentChannelCreateDraft: false);

        Assert.False(decision.Adopt);
        Assert.False(decision.ReleasePendingStage);
    }

    // 绑定暂存的编辑会话：同一格子的提交才有资格释放绑定（等不等 MCP 都一样）。
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void EditModeWithPendingStage_CommitOfSameWidget_ReleasesBindingAndAdopts(bool isWaitingMcp)
    {
        StudioCommitAndWorkspaceCoordinator.StudioExternalAgentUpsertDecision decision =
            StudioCommitAndWorkspaceCoordinator.DecideExternalAgentUpsert(
                hasPendingStage: true,
                targetWidgetId: "deskbox.decide.a",
                upsertedWidgetId: "DESKBOX.DECIDE.A",
                currentBundleSha: Sha(ManifestV1, LogicV1),
                pendingStageBundleSha: Sha(ManifestV1, LogicV1),
                committedBundleSha: Sha(ManifestV2, LogicV1),
                isWaitingMcp: isWaitingMcp,
                isAgentChannelCreateDraft: false);

        Assert.True(decision.Adopt);
        Assert.True(decision.ReleasePendingStage);
    }

    // F1：创建模式 + 绑定暂存，没在等 MCP、频道也不是 Agent MCP（例如从首屏横幅打开的暂存预览）。
    // 没有目标可比，内容对不上就是无关提交：不能像以前那样先清绑定再返回，
    // 否则用户再点「放到桌面」会按本地创作走 CreateCustomWidgetAsync(allowTrustedJsonAuthoring:true)。
    [Theory]
    [InlineData(false, false)]
    public void CreateModeWithPendingStage_NotWaiting_UnrelatedContent_IsIgnoredAndBindingKept(
        bool isWaitingMcp,
        bool isAgentChannelCreateDraft)
    {
        StudioCommitAndWorkspaceCoordinator.StudioExternalAgentUpsertDecision decision =
            StudioCommitAndWorkspaceCoordinator.DecideExternalAgentUpsert(
                hasPendingStage: true,
                targetWidgetId: null,
                upsertedWidgetId: "deskbox.decide.b",
                currentBundleSha: Sha(ManifestV1, LogicV1),
                pendingStageBundleSha: Sha(ManifestV1, LogicV1),
                committedBundleSha: Sha(ManifestOtherWidget),
                isWaitingMcp: isWaitingMcp,
                isAgentChannelCreateDraft: isAgentChannelCreateDraft);

        Assert.False(decision.Adopt);
        Assert.False(decision.ReleasePendingStage);
    }

    // 创建模式在等 MCP（或偏好 Agent MCP 频道）时，内容不同也采纳：那多半是 Agent 的新一版，
    // 会话内容被替换后暂存绑定随之释放。这是原有行为，保持不变。
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void CreateModeWithPendingStage_WaitingForAgent_AdoptsDifferentContentAndReleasesBinding(
        bool isWaitingMcp,
        bool isAgentChannelCreateDraft)
    {
        StudioCommitAndWorkspaceCoordinator.StudioExternalAgentUpsertDecision decision =
            StudioCommitAndWorkspaceCoordinator.DecideExternalAgentUpsert(
                hasPendingStage: true,
                targetWidgetId: null,
                upsertedWidgetId: "deskbox.decide.b",
                currentBundleSha: Sha(ManifestV1, LogicV1),
                pendingStageBundleSha: Sha(ManifestV1, LogicV1),
                committedBundleSha: Sha(ManifestOtherWidget),
                isWaitingMcp: isWaitingMcp,
                isAgentChannelCreateDraft: isAgentChannelCreateDraft);

        Assert.True(decision.Adopt);
        Assert.True(decision.ReleasePendingStage);
    }

    // 创建模式 + 绑定暂存：暂存的内容被外部提交了。哪怕不在等待、频道也不是 Agent MCP，
    // 也必须采纳并释放绑定，否则用户再点「放到桌面」会按本地创作重复建一个格子。
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void CreateModeWithPendingStage_CommitOfStagedContent_IsAdoptedAndBindingReleased(
        bool isWaitingMcp,
        bool isAgentChannelCreateDraft)
    {
        StudioCommitAndWorkspaceCoordinator.StudioExternalAgentUpsertDecision decision =
            StudioCommitAndWorkspaceCoordinator.DecideExternalAgentUpsert(
                hasPendingStage: true,
                targetWidgetId: null,
                upsertedWidgetId: "deskbox.decide.a",
                currentBundleSha: Sha(ManifestV1, LogicV1),
                pendingStageBundleSha: Sha(ManifestV1, LogicV1),
                committedBundleSha: Sha(ManifestV1, LogicV1),
                isWaitingMcp: isWaitingMcp,
                isAgentChannelCreateDraft: isAgentChannelCreateDraft);

        Assert.True(decision.Adopt);
        Assert.True(decision.ReleasePendingStage);
    }

    // 用户装载暂存后又在预览里改了两笔：当前内容已不等于暂存内容，但外部提交的仍是暂存内容。
    [Fact]
    public void CreateModeWithPendingStage_UserEditedAfterLoad_StagedCommitIsStillRecognised()
    {
        StudioCommitAndWorkspaceCoordinator.StudioExternalAgentUpsertDecision decision =
            StudioCommitAndWorkspaceCoordinator.DecideExternalAgentUpsert(
                hasPendingStage: true,
                targetWidgetId: null,
                upsertedWidgetId: "deskbox.decide.a",
                currentBundleSha: Sha(ManifestV2, LogicV1),
                pendingStageBundleSha: Sha(ManifestV1, LogicV1),
                committedBundleSha: Sha(ManifestV1, LogicV1),
                isWaitingMcp: false,
                isAgentChannelCreateDraft: false);

        Assert.True(decision.Adopt);
        Assert.True(decision.ReleasePendingStage);
    }

    // F2：没绑定暂存、编辑模式在等 MCP，Agent 提交的却是别的格子。不能把 B 灌进 A 的会话。
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void EditModeWithoutPendingStage_CommitOfAnotherWidget_IsNotAdoptedEvenWhileWaiting(bool isWaitingMcp)
    {
        StudioCommitAndWorkspaceCoordinator.StudioExternalAgentUpsertDecision decision =
            StudioCommitAndWorkspaceCoordinator.DecideExternalAgentUpsert(
                hasPendingStage: false,
                targetWidgetId: "deskbox.decide.a",
                upsertedWidgetId: "deskbox.decide.b",
                currentBundleSha: null,
                pendingStageBundleSha: null,
                committedBundleSha: null,
                isWaitingMcp: isWaitingMcp,
                isAgentChannelCreateDraft: false);

        Assert.False(decision.Adopt);
        Assert.False(decision.ReleasePendingStage);
    }

    [Fact]
    public void EditModeWithoutPendingStage_CommitOfSameWidget_IsAdopted()
    {
        StudioCommitAndWorkspaceCoordinator.StudioExternalAgentUpsertDecision decision =
            StudioCommitAndWorkspaceCoordinator.DecideExternalAgentUpsert(
                hasPendingStage: false,
                targetWidgetId: "deskbox.decide.a",
                upsertedWidgetId: "deskbox.decide.a",
                currentBundleSha: null,
                pendingStageBundleSha: null,
                committedBundleSha: null,
                isWaitingMcp: false,
                isAgentChannelCreateDraft: false);

        Assert.True(decision.Adopt);
        Assert.False(decision.ReleasePendingStage);
    }

    [Theory]
    [InlineData(true, false, true)]
    [InlineData(false, true, true)]
    [InlineData(false, false, false)]
    public void CreateModeWithoutPendingStage_AdoptsOnlyWhenWaitingOrOnAgentMcpChannel(
        bool isWaitingMcp,
        bool isAgentChannelCreateDraft,
        bool expected)
    {
        StudioCommitAndWorkspaceCoordinator.StudioExternalAgentUpsertDecision decision =
            StudioCommitAndWorkspaceCoordinator.DecideExternalAgentUpsert(
                hasPendingStage: false,
                targetWidgetId: null,
                upsertedWidgetId: "deskbox.decide.b",
                currentBundleSha: null,
                pendingStageBundleSha: null,
                committedBundleSha: null,
                isWaitingMcp: isWaitingMcp,
                isAgentChannelCreateDraft: isAgentChannelCreateDraft);

        Assert.Equal(expected, decision.Adopt);
        Assert.False(decision.ReleasePendingStage);
    }

    // 暂存绑定只能在内容真正落进会话之后释放：HandleManifestCandidate 返回 false 时会话里还是暂存 X，
    // 这时绑定和目标都必须原样留着，否则下一次「放到桌面」会走宿主可信写入。源码契约，防止回退。
    [Fact]
    public void OnExternalAgentWidgetUpserted_ReleasesPendingStageBindingOnlyAfterContentIsApplied()
    {
        string source = File.ReadAllText(TestPaths.FromRepository(
            "src/DeskBox/Controls/Studio/StudioCommitAndWorkspaceCoordinator.cs"));
        int methodStart = source.IndexOf("internal void OnExternalAgentWidgetUpserted(", StringComparison.Ordinal);
        int methodEnd = source.IndexOf("private async Task FinalizeExternalAgentCommitAndCloseAsync(", StringComparison.Ordinal);
        Assert.True(methodStart >= 0 && methodEnd > methodStart);
        string body = source[methodStart..methodEnd];

        const string releaseStatement = "_session.PendingAgentStageId = null;";
        int applyIndex = body.IndexOf("bool applied = _shell.Generation.HandleManifestCandidate(", StringComparison.Ordinal);
        int notAppliedIndex = body.IndexOf("if (!applied)", StringComparison.Ordinal);
        int restoreIndex = body.IndexOf("_session.PendingAgentStageId = prevPendingStageId;", StringComparison.Ordinal);
        int restoreTargetIndex = body.IndexOf("_session.TargetWidgetId = prevTargetWidgetId;", StringComparison.Ordinal);
        int firstReleaseIndex = body.IndexOf(releaseStatement, StringComparison.Ordinal);
        int lastReleaseIndex = body.LastIndexOf(releaseStatement, StringComparison.Ordinal);
        int finalizeIndex = body.IndexOf("_ = FinalizeExternalAgentCommitAndCloseAsync(", StringComparison.Ordinal);

        Assert.True(applyIndex >= 0, "adoption call not found");
        Assert.True(notAppliedIndex > applyIndex, "the !applied guard must follow the adoption call");
        Assert.True(restoreIndex > notAppliedIndex, "the !applied branch must restore the pending-stage binding");
        Assert.True(restoreTargetIndex > notAppliedIndex, "the !applied branch must restore the session target");
        Assert.True(lastReleaseIndex > restoreIndex, "the binding must be released only after the content was applied");

        // 精确哈希相等就收尾的分支：清绑定、标记已提交、落盘会话三者必须都在同一个分支里，
        // 且这个分支在采纳调用之前就 return。
        Assert.True(firstReleaseIndex >= 0 && firstReleaseIndex < applyIndex, "finalize branch must release the binding itself");
        Assert.True(finalizeIndex > firstReleaseIndex && finalizeIndex < applyIndex, "finalize branch must precede the adoption call");
        string finalizeBranch = body[firstReleaseIndex..finalizeIndex];
        Assert.Contains("IsCommitted = true", finalizeBranch, StringComparison.Ordinal);
        Assert.Contains("_sessionStore.", finalizeBranch, StringComparison.Ordinal);
    }

    // 语义指纹要能跨过宿主盖章（暂存时和提交时各盖一次，updatedAtUtc 必然不同），
    // 这正是旧的精确哈希比较在真实流程里永远不相等的原因。
    [Fact]
    public void BundleSha_IgnoresProvenanceStamps_ButNotContentOrScript()
    {
        string staged = CustomWidgetManifestMetadataStamper.StampProvenance(
            ManifestV1,
            origin: CustomWidgetOriginKinds.Agent,
            isCustomized: true,
            updatedAtUtc: "2026-11-30T00:00:00.0000000+00:00");
        string committed = CustomWidgetManifestMetadataStamper.StampProvenance(
            staged,
            origin: CustomWidgetOriginKinds.Community,
            isCustomized: true,
            updatedAtUtc: "2026-11-30T09:00:00.0000000+00:00");

        Assert.NotEqual(
            CustomWidgetAgentStageStore.ComputeManifestHash(staged),
            CustomWidgetAgentStageStore.ComputeManifestHash(committed));
        Assert.Equal(Sha(staged, LogicV1), Sha(committed, LogicV1));
        Assert.NotEqual(Sha(staged, LogicV1), Sha(committed, LogicV1.Replace("v1", "v2", StringComparison.Ordinal)));
        Assert.NotEqual(Sha(staged), Sha(CustomWidgetManifestMetadataStamper.StampProvenance(
            ManifestV2,
            origin: CustomWidgetOriginKinds.Agent,
            isCustomized: true,
            updatedAtUtc: "2026-11-30T00:00:00.0000000+00:00")));
    }

    [Fact]
    public void BundleSha_IsNullForMissingManifest()
    {
        Assert.Null(Sha(null));
        Assert.Null(Sha(string.Empty));
        Assert.Null(Sha("   "));
    }

    // 走一遍真实文本：暂存盖一次章、提交再盖一次章，决策仍然认得出是同一份内容。
    [Fact]
    public void CreateModeWithPendingStage_RealStampedStageAndCommitTexts_Match()
    {
        string staged = CustomWidgetManifestMetadataStamper.StampProvenance(
            ManifestV1,
            origin: CustomWidgetOriginKinds.Agent,
            isCustomized: true,
            updatedAtUtc: "2026-11-30T00:00:00.0000000+00:00");
        string committed = CustomWidgetManifestMetadataStamper.StampProvenance(
            staged,
            origin: CustomWidgetOriginKinds.Agent,
            isCustomized: true,
            updatedAtUtc: "2026-11-30T00:01:00.0000000+00:00");

        StudioCommitAndWorkspaceCoordinator.StudioExternalAgentUpsertDecision decision =
            StudioCommitAndWorkspaceCoordinator.DecideExternalAgentUpsert(
                hasPendingStage: true,
                targetWidgetId: null,
                upsertedWidgetId: "deskbox.decide.a",
                currentBundleSha: Sha(staged, LogicV1),
                pendingStageBundleSha: Sha(staged, LogicV1),
                committedBundleSha: Sha(committed, LogicV1),
                isWaitingMcp: false,
                isAgentChannelCreateDraft: false);

        Assert.True(decision.Adopt);
        Assert.True(decision.ReleasePendingStage);
    }
}
