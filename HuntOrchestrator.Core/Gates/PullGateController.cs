using HuntOrchestrator.Core.Models;

namespace HuntOrchestrator.Core.Gates;

/// <summary>
/// F5 防抢开复合核心门控控制器：
/// - 条件 A：队内多人引战（已渲染队友 InCombat && TargetObjectId == targetEntityId 人数 >= N）
/// - 条件 B：目标血量/状态兜底（目标 InCombat && TargetObjectId != 0 && HP% <= Threshold）
/// - 条件 C：聊天窗口喊话开怪词条控制（可勾选词条 + 防误触排除词 + 频道与新鲜度窗口）
/// </summary>
public sealed class PullGateController
{
    private readonly ChatPullGateEvaluator _chatEvaluator;

    public PullGateController(ChatPullGateEvaluator chatEvaluator)
    {
        _chatEvaluator = chatEvaluator;
    }

    public PullGateEvaluation Evaluate(
        DateTime utcNow,
        DateTime hoverEnteredUtc,
        TargetCombatSnapshot snapshot,
        OrchestratorSettings settings)
    {
        var condAEnabled = settings.EnablePartyAggroGate;
        var condASatisfied = condAEnabled
            && snapshot.TargetRendered
            && snapshot.PartyMembersEngagingTarget >= settings.PartyAggroThreshold;

        var condBEnabled = settings.EnableTargetHpGate;
        var condBCombatOk = !settings.RequireTargetInCombatForHpGate
            || (snapshot.TargetInCombat && snapshot.TargetHasTarget);
        var condBSatisfied = condBEnabled
            && snapshot.TargetRendered
            && condBCombatOk
            && snapshot.TargetHpPercent <= settings.TargetHpThresholdPercent;

        var condCEnabled = settings.EnableChatPullGate;
        var chatResult = _chatEvaluator.Evaluate(
            utcNow,
            hoverEnteredUtc,
            snapshot.TargetRendered,
            snapshot.TargetInCombat,
            settings);
        var condCSatisfied = condCEnabled && chatResult.Satisfied;

        bool shouldEngage;
        string summaryReason;

        switch (settings.GateCombinationMode)
        {
            case PullGateCombinationMode.ShoutOnly:
                shouldEngage = condCSatisfied;
                summaryReason = shouldEngage
                    ? $"[纯喊话模式] {chatResult.Reason}"
                    : $"[纯喊话模式] {chatResult.Reason}";
                break;

            case PullGateCombinationMode.ShoutRequiredWithCombatOrHp:
            {
                var combatOrHpOk = condASatisfied || condBSatisfied;
                shouldEngage = condCSatisfied && combatOrHpOk;
                if (shouldEngage)
                {
                    var second = condASatisfied
                        ? $"队内引战 {snapshot.PartyMembersEngagingTarget}/{settings.PartyAggroThreshold}"
                        : $"目标血量 {snapshot.TargetHpPercent:F1}% <= {settings.TargetHpThresholdPercent:F1}%";
                    summaryReason = $"[喊话+复核放行] {chatResult.Reason} + {second}";
                }
                else if (!condCSatisfied)
                {
                    summaryReason = $"[喊话+复核等待] {chatResult.Reason}";
                }
                else
                {
                    summaryReason = $"[喊话已放行，等待战斗复核] 队内引战 {snapshot.PartyMembersEngagingTarget}/{settings.PartyAggroThreshold}，目标血量 {snapshot.TargetHpPercent:F1}%";
                }
                break;
            }

            case PullGateCombinationMode.AnyEnabled:
            default:
                shouldEngage = condASatisfied || condBSatisfied || condCSatisfied;
                if (condCSatisfied)
                {
                    summaryReason = $"[条件C-喊话放行] {chatResult.Reason}";
                }
                else if (condASatisfied)
                {
                    summaryReason = $"[条件A-队内引战] {snapshot.PartyMembersEngagingTarget}/{settings.PartyAggroThreshold} 名队友已锁定并进战";
                }
                else if (condBSatisfied)
                {
                    summaryReason = $"[条件B-目标血量兜底] 目标进战且血量 {snapshot.TargetHpPercent:F1}% <= {settings.TargetHpThresholdPercent:F1}%";
                }
                else
                {
                    summaryReason = $"悬停等待中（队友 {snapshot.PartyMembersEngagingTarget}/{settings.PartyAggroThreshold} | 目标HP {snapshot.TargetHpPercent:F1}% | {chatResult.Reason}）";
                }
                break;
        }

        return new PullGateEvaluation(
            shouldEngage,
            condAEnabled,
            condASatisfied,
            snapshot.PartyMembersEngagingTarget,
            settings.PartyAggroThreshold,
            condBEnabled,
            condBSatisfied,
            snapshot.TargetRendered,
            snapshot.TargetInCombat,
            snapshot.TargetHasTarget,
            snapshot.TargetHpPercent,
            settings.TargetHpThresholdPercent,
            condCEnabled,
            condCSatisfied,
            chatResult.MatchedKeyword,
            chatResult.Sender,
            chatResult.ChannelLabel,
            chatResult.Text,
            chatResult.AgeSeconds,
            summaryReason);
    }
}

public readonly record struct TargetCombatSnapshot(
    bool TargetRendered,
    bool TargetDead,
    ulong TargetEntityId,
    bool TargetInCombat,
    bool TargetHasTarget,
    float TargetHpPercent,
    int PartyMembersEngagingTarget);
