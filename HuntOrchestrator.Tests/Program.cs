using System.Numerics;
using HuntOrchestrator.Core.Fsm;
using HuntOrchestrator.Core.Gates;
using HuntOrchestrator.Core.Models;
using HuntOrchestrator.Core.Parsing;
using HuntOrchestrator.Core.PartyFinder;
using HuntOrchestrator.Core.Queue;

var passed = 0;
var failed = 0;

void RunTest(string name, Action body)
{
    try
    {
        body();
        Console.WriteLine($"[PASS] {name}");
        passed++;
    }
    catch (Exception ex)
    {
        Console.WriteLine($"[FAIL] {name}: {ex.Message}");
        failed++;
    }
}

void Assert(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
}

// 1. 喊话层开怪门控：可勾选词条与防误触排除词
RunTest("ChatPullGate_SelectableKeywords_And_ExclusionGuard", () =>
{
    var settings = new OrchestratorSettings();
    settings.EnsureDefaults();
    var evaluator = new ChatPullGateEvaluator();
    var t0 = new DateTime(2026, 12, 27, 10, 0, 0, DateTimeKind.Utc);

    // 先发送含排除词的倒计时喊话 -> 必须拦截！
    var blocked = evaluator.IngestMessage(t0, ChatChannelFlags.Shout, "喊话", "车头A", "30秒后开怪，先别开！", settings);
    Assert(blocked is not null && !blocked.IsPullSignal && blocked.MatchedExclusionKeyword is not null, "含排除词的喊话不应触发开怪信号");

    var eval1 = evaluator.Evaluate(t0.AddSeconds(1), t0, targetRendered: true, targetInCombat: false, settings);
    Assert(!eval1.Satisfied, "仅收到被排除词拦截的消息时不应放行");

    // 取消勾选“开怪”后，“开怪！”不应命中
    var pullRule = settings.ChatPullKeywords.First(k => k.Keyword == "开怪");
    pullRule.Enabled = false;
    evaluator.IngestMessage(t0.AddSeconds(2), ChatChannelFlags.Shout, "喊话", "车头A", "准备开怪", settings);
    var eval2 = evaluator.Evaluate(t0.AddSeconds(3), t0, targetRendered: true, targetInCombat: false, settings);
    Assert(!eval2.Satisfied, "取消勾选的词条不应触发开怪");

    // 重新勾选“开怪”，发送真正开怪喊话 -> 应放行
    pullRule.Enabled = true;
    evaluator.IngestMessage(t0.AddSeconds(4), ChatChannelFlags.Shout, "喊话", "车头A", "开怪了兄弟们", settings);
    var eval3 = evaluator.Evaluate(t0.AddSeconds(5), t0, targetRendered: true, targetInCombat: false, settings);
    Assert(eval3.Satisfied && eval3.MatchedKeyword == "开怪", $"应命中已勾选词条 '开怪'，实际：{eval3.Reason}");

    // 重置时间窗（模拟切换下一只怪）-> 上一只怪的喊话必须失效
    evaluator.ResetPullWindow(t0.AddSeconds(6));
    var eval4 = evaluator.Evaluate(t0.AddSeconds(7), t0.AddSeconds(6), targetRendered: true, targetInCombat: false, settings);
    Assert(!eval4.Satisfied, "切换目标重置窗口后，旧喊话不得误触发");
});

// 2. 喊话层整词匹配与车头限定
RunTest("ChatPullGate_WholeWord_And_ConductorFilter", () =>
{
    var settings = new OrchestratorSettings
    {
        ATrainConductorNames = "星海车头",
        ChatPullOnlyFromConductor = true,
        ChatPullKeywords = [new PullKeywordRule("pull", true, "英文开怪", useRegex: false, wholeWord: true)],
        ChatPullExclusionKeywords = [],
    };
    var evaluator = new ChatPullGateEvaluator();
    var t0 = new DateTime(2026, 12, 27, 10, 5, 0, DateTimeKind.Utc);

    // 非整词不匹配
    evaluator.IngestMessage(t0, ChatChannelFlags.Shout, "喊话", "星海车头", "catapult ready", settings);
    Assert(!evaluator.Evaluate(t0.AddSeconds(1), t0, true, false, settings).Satisfied, "整词模式不应误匹配 catapult");

    // 非车头玩家喊 pull 不放行
    evaluator.IngestMessage(t0.AddSeconds(2), ChatChannelFlags.Shout, "喊话", "路人甲", "pull now!", settings);
    Assert(!evaluator.Evaluate(t0.AddSeconds(3), t0, true, false, settings).Satisfied, "开启仅车头喊话时路人不应触发");

    // 车头喊 pull 放行
    evaluator.IngestMessage(t0.AddSeconds(4), ChatChannelFlags.Shout, "喊话", "星海车头", "pull now!", settings);
    Assert(evaluator.Evaluate(t0.AddSeconds(5), t0, true, false, settings).Satisfied, "指定车头整词 pull 应当放行");
});

// 3. 复合门控组合策略（AnyEnabled / ShoutRequiredWithCombatOrHp / ShoutOnly）
RunTest("PullGateController_CombinationModes", () =>
{
    var chat = new ChatPullGateEvaluator();
    var gate = new PullGateController(chat);
    var t0 = new DateTime(2026, 12, 27, 10, 10, 0, DateTimeKind.Utc);

    var settings = new OrchestratorSettings
    {
        GateCombinationMode = PullGateCombinationMode.ShoutRequiredWithCombatOrHp,
        EnablePartyAggroGate = true,
        PartyAggroThreshold = 2,
        EnableTargetHpGate = true,
        TargetHpThresholdPercent = 98f,
        EnableChatPullGate = true,
    };
    settings.EnsureDefaults();

    var snapNoCombat = new TargetCombatSnapshot(true, false, 1001, false, false, 100f, 0);
    var snapWithParty = new TargetCombatSnapshot(true, false, 1001, true, true, 99.5f, 2);

    // 只有队内引战没有喊话 -> 拦截
    Assert(!gate.Evaluate(t0, t0, snapWithParty, settings).ShouldEngage, "ShoutRequired 模式下缺少喊话不得放行");

    // 只有喊话没有战斗/血量 -> 拦截
    chat.IngestMessage(t0.AddSeconds(1), ChatChannelFlags.Shout, "喊话", "车头", "开怪！", settings);
    Assert(!gate.Evaluate(t0.AddSeconds(2), t0, snapNoCombat, settings).ShouldEngage, "ShoutRequired 模式下仅喊话未进战不得放行");

    // 喊话 + 队内引战都满足 -> 放行！
    var ok = gate.Evaluate(t0.AddSeconds(3), t0, snapWithParty, settings);
    Assert(ok.ShouldEngage && ok.ConditionCSatisfied && ok.ConditionASatisfied, "喊话+队内引战同时满足应当放行");

    // 切换为纯喊话模式 -> 即使未进战也可放行
    settings.GateCombinationMode = PullGateCombinationMode.ShoutOnly;
    Assert(gate.Evaluate(t0.AddSeconds(4), t0, snapNoCombat, settings).ShouldEngage, "ShoutOnly 模式应仅凭喊话放行");
});

// 4. 招募板筛选器测试
RunTest("PartyFinderFilter_Alias_Instance_Blacklist_Ranking", () =>
{
    var settings = new OrchestratorSettings();
    settings.EnsureDefaults();
    var target = new HuntTarget
    {
        Name = "女王蜂",
        Rank = HuntRank.A,
        ZoneName = "奥阔帕恰山",
        Instance = 2,
    };

    var listings = new[]
    {
        new PartyFinderListingSnapshot(1, "队长Full", "奥阔 2线 狩猎车", "TheHunt", true, false, 8, 0, 3500, 1),
        new PartyFinderListingSnapshot(2, "队长Pwd", "奥阔 2线 狩猎车", "TheHunt", true, true, 4, 4, 3500, 1),
        new PartyFinderListingSnapshot(3, "队长Ended", "奥阔 2线 已结束", "TheHunt", true, false, 5, 3, 3500, 1),
        new PartyFinderListingSnapshot(4, "队长WrongInst", "奥阔 1线 狩猎", "TheHunt", true, false, 6, 2, 3500, 1),
        new PartyFinderListingSnapshot(5, "队长NoInst", "奥阔 A车来人", "TheHunt", true, false, 5, 3, 3200, 1),
        new PartyFinderListingSnapshot(6, "队长Best", "奥阔 2线 A车速来", "TheHunt", true, false, 6, 2, 3550, 1),
    };

    var results = PartyFinderFilter.EvaluateListings(listings, target, settings);
    var accepted = results.Where(r => r.Accepted).ToList();
    Assert(accepted.Count == 2, $"应有 2 条候选通过，实际 {accepted.Count}");
    Assert(accepted[0].Listing.ListingId == 6, $"最佳候选应为 6 号（匹配2线+人数多+最新），实际为 {accepted[0].Listing.ListingId}");
});

// 5. 聊天解析与队列去重/击杀失效
RunTest("HuntChatParser_And_TargetQueue_Dedupe_Kill", () =>
{
    var settings = new OrchestratorSettings();
    var queue = new TargetQueueManager();
    var worlds = new Dictionary<string, uint>(StringComparer.OrdinalIgnoreCase) { ["紫水栈桥"] = 1043 };
    var t0 = new DateTime(2026, 12, 27, 10, 20, 0, DateTimeKind.Utc);

    var spawn = HuntChatParser.ParseMapLinkMessage(
        "Sonar",
        "[Sonar] [S] 紫水栈桥 凯撒贝希摩斯 奥阔帕恰山 (12.3, 24.5) ",
        "[Sonar] [S] 紫水栈桥 凯撒贝希摩斯 ",
        " ",
        isSonarTagged: true,
        territoryId: 1187,
        mapId: 857,
        zoneName: "奥阔帕恰山",
        mapCoords: new Vector2(12.3f, 24.5f),
        currentWorldId: 1043,
        currentWorldName: "紫水栈桥",
        worldNameToId: worlds,
        utcNow: t0);

    Assert(spawn is not null && !spawn.IsKill && spawn.Target.Rank == HuntRank.S && spawn.Target.Instance == 2, "Sonar S怪解析失败");
    Assert(queue.TryEnqueue(spawn!.Target, t0, settings, out _), "首次入队应成功");
    Assert(!queue.TryEnqueue(spawn.Target, t0.AddSeconds(10), settings, out _), "去重窗口内重复入队应拦截");

    queue.MarkKilled(1043, 1187, 2, spawn.Target.Name, out var matched);
    Assert(matched && queue.Count == 0, "击杀播报应立即移除队列目标");
});

// 6. 完整 7 状态 FSM 闭环（含跨服退队、招募降级、悬停喊话门控放行、AEAssist 4 接战与退场）
RunTest("Fsm_FullLifecycle_With_ShoutPullGate_And_EmergencyStop", () =>
{
    var host = new FakeOrchestratorHost();
    var queue = new TargetQueueManager();
    var chat = new ChatPullGateEvaluator();
    var pullGate = new PullGateController(chat);
    var fsm = new HuntOrchestratorFsm(host, queue, chat, pullGate);

    var settings = new OrchestratorSettings
    {
        Mode = OperationMode.SRank,
        AutoDispatchEnabled = true,
        EnableAutoPartyFinder = true,
        DryRunPartyFinder = true,
        EnablePartyAggroGate = true,
        PartyAggroThreshold = 3,
        EnableTargetHpGate = true,
        TargetHpThresholdPercent = 95f,
        EnableChatPullGate = true,
        GateCombinationMode = PullGateCombinationMode.AnyEnabled,
        AutoLeavePartyBeforeWorldTravel = true,
        AutoLeavePartyAfterSRankKill = true,
    };
    settings.EnsureDefaults();

    var target = new HuntTarget
    {
        Name = "凯撒贝希摩斯",
        Rank = HuntRank.S,
        WorldId = 1169,
        WorldName = "延夏",
        TerritoryId = 1187,
        MapId = 857,
        ZoneName = "奥阔帕恰山",
        Instance = 2,
        MapCoords = new Vector2(15f, 18f),
        Source = TargetSource.Sonar,
    };
    queue.TryEnqueue(target, host.UtcNow, settings, out _);

    // Tick 1: Idle -> PrepTravel
    fsm.Tick(settings);
    Assert(fsm.State == FsmState.PrepTravel, $"期望 PrepTravel，实际 {fsm.State}");

    // Tick 2: 在小队中且需跨服 -> 先自动退队
    host.Player = host.Player with { PartySize = 4, CurrentWorldId = 1043 };
    fsm.Tick(settings);
    Assert(host.LeavePartyCalls == 1, "跨服前必须先退队");

    // 退队完成 -> 发起跨服 -> 到达目标服与地图与2线 -> 进入 PartyFinderJoin
    host.Player = host.Player with { PartySize = 1 };
    fsm.Tick(settings);
    Assert(host.WorldTravelCalls == 1, "应调用 Lifestream 跨服");
    host.Player = host.Player with { CurrentWorldId = 1169, CurrentTerritoryId = 1187, CurrentInstance = 2 };
    fsm.Tick(settings);
    Assert(fsm.State == FsmState.PartyFinderJoin, $"期望 PartyFinderJoin，实际 {fsm.State}");

    // PF Dry-Run 完成 -> NavexTransit
    host.PfNextStatus = PartyFinderJoinStatus.DryRunCompleted;
    fsm.Tick(settings);
    Assert(fsm.State == FsmState.NavexTransit, $"期望 NavexTransit，实际 {fsm.State}");

    // 上坐骑 -> Navex 飞行至目标上方悬停点
    fsm.Tick(settings);
    Assert(host.MountCalls == 1, "应先召唤坐骑");
    host.Player = host.Player with { IsMounted = true, IsFlying = true };
    host.TargetObs = new TargetWorldObservation(true, 9999, "凯撒贝希摩斯", new Vector3(100, 10, 100), false, false, false, 100f, 0);
    fsm.Tick(settings);
    Assert(host.NavexMoveCalls == 1 && fsm.ActiveControlOwner == ControlOwner.Navex, "应由 Navex 接管飞行");

    // 抵达悬停上方点 -> HoverStandby
    host.Player = host.Player with { Position = new Vector3(100, 10 + settings.HoverAltitudeOffset, 100) };
    fsm.Tick(settings);
    Assert(fsm.State == FsmState.HoverStandby && host.NavexStopCalls >= 1 && !host.IsAEAssistActive, "抵达后应停止 Navex 并进入悬停观测，且 AEAssist 4 未启动");

    // 悬停期间尚未满足开怪条件 -> 保持 HoverStandby
    host.AdvanceSeconds(1);
    fsm.Tick(settings);
    Assert(fsm.State == FsmState.HoverStandby, "未满足开怪门控时必须保持悬停");

    // 聊天窗口收到喊话“开怪！” -> 喊话层核心门控放行 -> 进入 Combat！
    chat.IngestMessage(host.UtcNow, ChatChannelFlags.Shout, "喊话", "车头", "开怪！", settings);
    host.AdvanceSeconds(1);
    fsm.Tick(settings);
    Assert(fsm.State == FsmState.Combat, $"命中喊话词条后应进入 Combat，实际 {fsm.State}");

    // 降落 + 下坐骑 + 锁定目标 + 激活 AEAssist 4
    host.Player = host.Player with { IsFlying = false, Position = new Vector3(100, 10, 104) };
    fsm.Tick(settings); // 下坐骑
    Assert(host.DismountCalls == 1, "落地后应下坐骑");
    host.Player = host.Player with { IsMounted = false };
    fsm.Tick(settings); // 锁目标并启动 AEAssist 4
    Assert(host.TargetCalls == 1 && host.AEAssistEnableCalls == 1 && fsm.ActiveControlOwner == ControlOwner.AEAssist4, "应锁定目标并由 AEAssist 4 接管战斗");

    // 目标击杀 -> 关闭 AEAssist 4 -> PostCombat -> Idle
    host.TargetObs = host.TargetObs with { IsDead = true, HpPercent = 0f };
    fsm.Tick(settings);
    Assert(fsm.State == FsmState.PostCombat && !host.IsAEAssistActive, "目标死亡应立即关闭 AEAssist 4 并进入 PostCombat");
    fsm.Tick(settings);
    Assert(fsm.State == FsmState.Idle && fsm.GetKillsSnapshot().Count == 1, "收尾完成应记录击杀并返回 Idle");

    // 紧急停止测试
    fsm.StartManualTarget(target, settings);
    fsm.EmergencyStop(settings, "测试热键急停");
    Assert(fsm.State == FsmState.Idle && fsm.ActiveControlOwner == ControlOwner.None && !settings.AutoDispatchEnabled, "急停后应彻底复位");
});

// 7. 7S 与其他 S 怪区分 + 同服连打优先排序与过滤
RunTest("Tier7S_vs_OtherS_Classification_And_QueuePriority", () =>
{
    var settings = new OrchestratorSettings
    {
        Mode = OperationMode.SRank,
        Accept7SRank = true,
        AcceptOtherSRank = true,
        Prioritize7SOverOtherS = true,
        PrioritizeSameWorldBeforeCrossWorld = true,
    };
    var queue = new TargetQueueManager();
    var t0 = new DateTime(2026, 12, 27, 11, 0, 0, DateTimeKind.Utc);

    var crossWorld7S = new HuntTarget { Name = "跨服7S", Rank = HuntRank.S, WorldId = 1045, WorldName = "神意之地", TerritoryId = 1187, ZoneName = "奥阔帕恰山", DiscoveredUtc = t0 };
    var sameWorld6S = new HuntTarget { Name = "本服6S", Rank = HuntRank.S, WorldId = 1044, WorldName = "延夏", TerritoryId = 957, ZoneName = "萨维奈岛", DiscoveredUtc = t0.AddSeconds(1) };
    var sameWorld7S = new HuntTarget { Name = "本服7S", Rank = HuntRank.S, WorldId = 1044, WorldName = "延夏", TerritoryId = 1191, ZoneName = "遗产之地", DiscoveredUtc = t0.AddSeconds(2) };

    Assert(queue.TryEnqueue(crossWorld7S, t0, settings, out _), "跨服7S应入队");
    Assert(queue.TryEnqueue(sameWorld6S, t0.AddSeconds(1), settings, out _), "本服6S应入队");
    Assert(queue.TryEnqueue(sameWorld7S, t0.AddSeconds(2), settings, out _), "本服7S应入队");

    Assert(HuntExpansionCatalog.Is7S(sameWorld7S) && HuntExpansionCatalog.GetTierBadge(sameWorld7S) == "7S", "遗产之地应识别为 7S");
    Assert(HuntExpansionCatalog.IsOtherS(sameWorld6S) && HuntExpansionCatalog.GetTierBadge(sameWorld6S) == "6S", "萨维奈岛应识别为 6S（其他S）");

    // 期望出队顺序：本服7S -> 本服6S -> 跨服7S
    var first = queue.DequeueNext(t0.AddSeconds(3), settings, currentWorldId: 1044);
    var second = queue.DequeueNext(t0.AddSeconds(4), settings, currentWorldId: 1044);
    var third = queue.DequeueNext(t0.AddSeconds(5), settings, currentWorldId: 1044);
    Assert(first?.Name == "本服7S" && second?.Name == "本服6S" && third?.Name == "跨服7S",
        $"出队顺序不符合预期：{first?.Name} -> {second?.Name} -> {third?.Name}");

    // 关闭“接收其他版本 S 怪”后应拦截 6S、仅放行 7S
    settings.AcceptOtherSRank = false;
    var another6S = new HuntTarget { Name = "加雷马S", Rank = HuntRank.S, WorldId = 1044, TerritoryId = 958, ZoneName = "加雷马" };
    Assert(!queue.TryEnqueue(another6S, t0.AddSeconds(6), settings, out _), "关闭其他S接收后应拦截6S");
});

// 8. 喊话坐标关键词列表与纯文本地区+坐标解析
RunTest("ShoutCoordinateRelay_SelectableKeywords_And_PlainTextCoords", () =>
{
    var settings = new OrchestratorSettings
    {
        Mode = OperationMode.SRank,
        EnableShoutCoordinateRelay = true,
        ShoutCoordinateRequireKeyword = true,
        ShoutCoordinateAllowPlainTextCoords = true,
    };
    settings.EnsureDefaults();
    var relay = new ShoutCoordinateRelayEvaluator();
    var worlds = new Dictionary<string, uint>(StringComparer.OrdinalIgnoreCase) { ["延夏"] = 1044 };
    var t0 = new DateTime(2026, 12, 27, 11, 10, 0, DateTimeKind.Utc);

    // 命中排除词“已击杀”应拦截
    var deadOk = relay.TryEvaluate(t0, ChatChannelFlags.Shout, "喊话", "探点", "遗产之地 (18.5, 22.3) 已击杀",
        false, 0, 0, "", default, "", "", 1044, "延夏", worlds, _ => 861, settings, out _, out var deadRec);
    Assert(!deadOk && deadRec is { Accepted: false }, "含排除词的坐标喊话不应入队");

    // 命中关键词“下一只”+“7S”并提取纯文本地区、分线与坐标
    var ok = relay.TryEvaluate(t0.AddSeconds(1), ChatChannelFlags.Shout, "喊话", "探点", "下一只 7S 遗产之地 2线 (18.5, 22.3)",
        false, 0, 0, "", default, "", "", 1044, "延夏", worlds, _ => 861, settings, out var target, out var rec);
    Assert(ok && target is not null && rec is { Accepted: true }, "应成功解析喊话坐标");
    Assert(target!.TerritoryId == 1191 && target.Instance == 2 && target.ExpansionTier == HuntExpansionTier.Dawntrail7S,
        $"解析结果错误：Territory={target.TerritoryId}, Inst={target.Instance}, Tier={target.ExpansionTier}");
    Assert(MathF.Abs(target.MapCoords.X - 18.5f) < 0.01f && MathF.Abs(target.MapCoords.Y - 22.3f) < 0.01f, "坐标解析错误");

    // 全部取消勾选关键词后不应触发自动入队
    foreach (var r in settings.ShoutCoordinateKeywords) r.Enabled = false;
    var blockedByUncheck = relay.TryEvaluate(t0.AddSeconds(2), ChatChannelFlags.Shout, "喊话", "探点", "下一只 7S 树海 (12.0, 30.5)",
        false, 0, 0, "", default, "", "", 1044, "延夏", worlds, _ => 859, settings, out _, out _);
    Assert(!blockedByUncheck, "全部取消勾选关键词时不应放行");
});

// 9. 同服队列还有其他地区恶名精英（含击杀后喊话坐标入队）：绝不退队，自动传送与寻路！
RunTest("SameWorldChain_NoLeaveParty_AutoTeleportAndNavex_FromShout", () =>
{
    var host = new FakeOrchestratorHost();
    host.Player = host.Player with { CurrentWorldId = 1044, CurrentWorldName = "延夏", CurrentTerritoryId = 1187, CurrentInstance = 1, PartySize = 8 };
    var queue = new TargetQueueManager();
    var chat = new ChatPullGateEvaluator();
    var pullGate = new PullGateController(chat);
    var relay = new ShoutCoordinateRelayEvaluator();
    var fsm = new HuntOrchestratorFsm(host, queue, chat, pullGate);

    var settings = new OrchestratorSettings
    {
        Mode = OperationMode.SRank,
        AutoDispatchEnabled = true,
        AutoLeavePartyAfterSRankKill = true,
        KeepPartyWhenSameWorldHasMoreTargets = true,
        SameWorldKeepPartyPolicy = SameWorldKeepPartyPolicy.KeepForAnySameWorldMark,
        PostCombatHoldPartySeconds = 4,
        EnableAutoPartyFinder = true,
        EnableChatPullGate = true,
        GateCombinationMode = PullGateCombinationMode.ShoutOnly,
    };
    settings.EnsureDefaults();

    // 第 1 只本服 7S（奥阔帕恰山 1187）
    var first7S = new HuntTarget
    {
        Name = "7S一号",
        Rank = HuntRank.S,
        ExpansionTier = HuntExpansionTier.Dawntrail7S,
        WorldId = 1044,
        WorldName = "延夏",
        TerritoryId = 1187,
        MapId = 857,
        ZoneName = "奥阔帕恰山",
        Instance = 1,
        MapCoords = new Vector2(15f, 18f),
        Source = TargetSource.Sonar,
    };
    fsm.StartManualTarget(first7S, settings);
    // 同服同图同线且已在8人队 -> 直接进 NavexTransit
    fsm.Tick(settings);
    Assert(fsm.State == FsmState.NavexTransit, $"期望 NavexTransit，实际 {fsm.State}");

    // 飞行到达并悬停 -> 喊话开怪 -> 落地接战 -> 击杀进入 PostCombat
    host.Player = host.Player with { IsMounted = true, IsFlying = true, Position = new Vector3(100, 10 + settings.HoverAltitudeOffset, 100) };
    host.TargetObs = new TargetWorldObservation(true, 5001, "7S一号", new Vector3(100, 10, 100), false, false, false, 100f, 0);
    fsm.Tick(settings);
    Assert(fsm.State == FsmState.HoverStandby, "应进入 HoverStandby");

    chat.IngestMessage(host.UtcNow, ChatChannelFlags.Shout, "喊话", "车头", "开怪！", settings);
    host.AdvanceSeconds(1);
    fsm.Tick(settings);
    Assert(fsm.State == FsmState.Combat, "应进入 Combat");

    host.Player = host.Player with { IsFlying = false, IsMounted = false, Position = new Vector3(100, 10, 103) };
    fsm.Tick(settings);
    host.TargetObs = host.TargetObs with { IsDead = true, HpPercent = 0f };
    fsm.Tick(settings);
    Assert(fsm.State == FsmState.PostCombat, "击杀后应进入 PostCombat");

    // 击杀后 1 秒（保队宽限期内）收到同服其他区域喊话坐标：“下一只 7S 遗产之地 2线 (18.5, 22.3)”
    host.AdvanceSeconds(1);
    var worlds = new Dictionary<string, uint>(StringComparer.OrdinalIgnoreCase) { ["延夏"] = 1044 };
    var relayed = relay.TryEvaluate(host.UtcNow, ChatChannelFlags.Shout, "喊话", "探点", "下一只 7S 遗产之地 2线 (18.5, 22.3)",
        false, 0, 0, "", default, "", "", 1044, "延夏", worlds, _ => 861, settings, out var second7S, out _);
    Assert(relayed && second7S is not null, "喊话坐标应成功识别");
    queue.TryEnqueue(second7S!, host.UtcNow, settings, out _);

    // PostCombat 检测到本服队列仍有恶名精英 -> 绝不退队！直接切换至 Idle -> PrepTravel -> 传送遗产之地！
    fsm.Tick(settings);
    Assert(host.LeavePartyCalls == 0, $"同服队列有其他区域恶名精英时绝不应退队，实际退队次数={host.LeavePartyCalls}");
    Assert(fsm.State == FsmState.Idle, "应立即离开 PostCombat 准备出队下一目标");

    fsm.Tick(settings);
    Assert(fsm.State == FsmState.PrepTravel && fsm.CurrentTarget?.TerritoryId == 1191, "应立即出队喊话提及的遗产之地目标并进入 PrepTravel");

    fsm.Tick(settings);
    Assert(host.ZoneTeleportCalls == 1 && host.LeavePartyCalls == 0, "应直接传送至遗产之地且保持未退队");

    // 抵达遗产之地 2 线 -> 仍在 8 人队中，直接跳过招募板进入 NavexTransit 寻路！
    host.Player = host.Player with { CurrentTerritoryId = 1191, CurrentInstance = 2, IsMounted = true, IsFlying = true, Position = Vector3.Zero };
    host.TargetObs = default;
    fsm.Tick(settings);
    Assert(fsm.State == FsmState.NavexTransit, $"保留小队抵达目标图后应直接进入 NavexTransit，实际 {fsm.State}");
    fsm.Tick(settings);
    Assert(host.NavexMoveCalls >= 1 && host.LeavePartyCalls == 0, "应自动开始 Navex 寻路且全程未退队");
});

// 10. 国服 Sonar 节点校验：放行国服 28 服，拦截国际服 WorldId 与国际服节点地址
RunTest("CnSonarNode_28WorldsWhitelist_RejectsGlobal", () =>
{
    var settings = new OrchestratorSettings
    {
        Mode = OperationMode.SRank,
        EnforceCnSonarNodeOnly = true,
    };
    var queue = new TargetQueueManager();
    var t0 = new DateTime(2026, 12, 27, 12, 0, 0, DateTimeKind.Utc);

    Assert(CnWorldCatalog.IsCnWorldId(1043) && CnWorldCatalog.ResolveDataCenter(1043) == "猫小胖", "紫水栈桥应为国服猫小胖");
    Assert(CnWorldCatalog.IsCnWorldId(1169) && CnWorldCatalog.ResolveDataCenter(1169) == "猫小胖", "延夏应为国服猫小胖");
    Assert(CnWorldCatalog.IsCnWorldId(1167) && CnWorldCatalog.ResolveDataCenter(1167) == "陆行鸟", "红玉海应为国服陆行鸟");
    Assert(!CnWorldCatalog.IsCnWorldId(73) && !CnWorldCatalog.IsCnWorldId(402), "国际服服务器 ID 不应通过国服校验");
    Assert(CnWorldCatalog.LooksLikeGlobalSonarEndpoint("wss://relay.sonar.ffxiv.global"), "应识别国际服 Sonar 节点");
    Assert(!CnWorldCatalog.LooksLikeGlobalSonarEndpoint("wss://sonar-cn.ottercorp.top"), "不应误判国服 Sonar 节点");

    var globalSonarTarget = new HuntTarget
    {
        Name = "Arch Aethereater",
        Rank = HuntRank.S,
        WorldId = 73,
        WorldName = "Adamantoise",
        TerritoryId = 1187,
        ZoneName = "Urqopacha",
        Source = TargetSource.Sonar,
        DiscoveredUtc = t0,
    };
    Assert(!queue.TryEnqueue(globalSonarTarget, t0, settings, out var rejectReason) && rejectReason.Contains("非国服"),
        $"强制国服模式下必须拦截国际服 Sonar 目标，实际：{rejectReason}");

    var cnSonarTarget = new HuntTarget
    {
        Name = "凯撒贝希摩斯",
        Rank = HuntRank.S,
        WorldId = 1169,
        WorldName = "延夏",
        TerritoryId = 1187,
        ZoneName = "奥阔帕恰山",
        Source = TargetSource.Sonar,
        DiscoveredUtc = t0,
    };
    Assert(queue.TryEnqueue(cnSonarTarget, t0, settings, out _), "国服 28 服 Sonar 目标应正常入队");
});

// 11. SS 前置随从 vs SS 本体严格区分：前置绝不执行任何操作，直到 SS 本体从场景生成才前往
RunTest("SSMinion_Blocked_Until_SSBoss_SpawnsInScene", () =>
{
    // 1) 精确名称与 ID 分类（尤其校验「水晶化身」vs「水晶化身之王」、「克尔的侍从」vs「克尔」）
    Assert(SSCatalog.Classify(SSCatalog.SSCrystalIncarnationId, "水晶化身", null, HuntRank.SS) == SSEntityKind.SSMinion, "13407 应判为 SS 前置");
    Assert(SSCatalog.Classify(0, "水晶化身", "7.0 水晶化身 1号点位", HuntRank.SS) == SSEntityKind.SSMinion, "纯文本水晶化身应判为 SS 前置");
    Assert(SSCatalog.Classify(SSCatalog.SSArchAethereaterId, "水晶化身之王", null, HuntRank.SS) == SSEntityKind.SSBoss, "13406 应判为 SS 本体");
    Assert(SSCatalog.Classify(0, "水晶化身之王", "遗产之地 水晶化身之王 已刷", HuntRank.SS) == SSEntityKind.SSBoss, "水晶化身之王绝不能误判为前置");
    Assert(SSCatalog.Classify(0, "克尔的侍从", "克尔的侍从 前置", HuntRank.SS) == SSEntityKind.SSMinion, "克尔的侍从应判为 SS 前置");
    Assert(SSCatalog.Classify(0, "克尔", "萨维奈岛 克尔 本体已出", HuntRank.SS) == SSEntityKind.SSBoss, "克尔应判为 SS 本体");
    Assert(SSCatalog.Classify(0, "得到宽恕的流言", null, HuntRank.SS) == SSEntityKind.SSMinion, "得到宽恕的流言应判为 SS 前置");
    Assert(SSCatalog.Classify(0, "得到宽恕的叛乱", null, HuntRank.SS) == SSEntityKind.SSBoss, "得到宽恕的叛乱应判为 SS 本体");
    Assert(SSCatalog.Classify(0, "", "[SS] 遗产之地 2线", HuntRank.SS) == SSEntityKind.AmbiguousSS, "无本体名的模糊 SS 应判为 AmbiguousSS");

    // 2) 队列与状态机双重拦截 SS 前置与未确认生成的模糊 SS
    var settings = new OrchestratorSettings
    {
        Mode = OperationMode.SRank,
        AutoDispatchEnabled = true,
        IgnoreSSMinions = true,
        RequireSSBossConfirmedSpawned = true,
    };
    var queue = new TargetQueueManager();
    var host = new FakeOrchestratorHost();
    var chat = new ChatPullGateEvaluator();
    var fsm = new HuntOrchestratorFsm(host, queue, chat, new PullGateController(chat));
    var t0 = host.UtcNow;

    var minionTarget = new HuntTarget
    {
        MobNameId = SSCatalog.SSCrystalIncarnationId,
        Name = "水晶化身",
        Rank = HuntRank.SS,
        WorldId = 1169,
        WorldName = "延夏",
        TerritoryId = 1191,
        ZoneName = "遗产之地",
        Source = TargetSource.Sonar,
        DiscoveredUtc = t0,
    };
    Assert(!queue.TryEnqueue(minionTarget, t0, settings, out _), "SS 前置绝不能进入队列");
    Assert(!fsm.StartManualTarget(minionTarget, settings) && fsm.State == FsmState.Idle, "FSM 绝不能对 SS 前置执行任何操作");

    var ambiguousSS = new HuntTarget
    {
        Name = "",
        Rank = HuntRank.SS,
        SSEntityKind = SSEntityKind.AmbiguousSS,
        IsSSBossConfirmedSpawned = false,
        WorldId = 1169,
        TerritoryId = 1191,
        ZoneName = "遗产之地",
        Source = TargetSource.ShoutCoordinate,
        DiscoveredUtc = t0,
    };
    Assert(!queue.TryEnqueue(ambiguousSS, t0, settings, out _), "未确认 SS 本体生成前不得入队前往");

    // 3) 原生场景日志状态机（9332 -> 9334 撤退失败不触发；9332 -> 9331 本体生成才放行）
    var tracker = new SSReconSessionTracker();
    Assert(tracker.HandleLogMessage(SSCatalog.ReconStartedLogMessageId, 1191, 1169, t0) == SSReconLogOutcome.ReconStarted, "9332 应进入前置观察态");
    Assert(tracker.HandleLogMessage(SSCatalog.ReconFailedLogMessageId, 1191, 1169, t0.AddMinutes(3)) == SSReconLogOutcome.ReconFailed, "9334 应清空观察态");
    Assert(tracker.HandleLogMessage(SSCatalog.BossSpawnedLogMessageId, 1191, 1169, t0.AddMinutes(4)) == SSReconLogOutcome.None, "前置失败后不应触发 SS 本体生成");

    Assert(tracker.HandleLogMessage(SSCatalog.ReconStartedLogMessageId, 1191, 1169, t0.AddMinutes(5)) == SSReconLogOutcome.ReconStarted, "重新进入前置观察态");
    Assert(tracker.HandleLogMessage(SSCatalog.BossSpawnedLogMessageId, 1191, 1169, t0.AddMinutes(8)) == SSReconLogOutcome.BossSpawned, "前置全灭收到 9331 应确认 SS 本体已从场景生成");

    // 4) SS 本体确认生成后正常入队并执行
    var confirmedBoss = new HuntTarget
    {
        MobNameId = SSCatalog.SSArchAethereaterId,
        Name = "水晶化身之王",
        Rank = HuntRank.SS,
        SSEntityKind = SSEntityKind.SSBoss,
        IsSSBossConfirmedSpawned = true,
        WorldId = 1169,
        WorldName = "延夏",
        TerritoryId = 1191,
        ZoneName = "遗产之地",
        Source = TargetSource.SceneSSSpawn,
        DiscoveredUtc = t0,
    };
    Assert(queue.TryEnqueue(confirmedBoss, t0, settings, out _), "确认生成的 SS 本体应顺利入队");
    fsm.Tick(settings);
    Assert(fsm.State == FsmState.PrepTravel && fsm.CurrentTarget?.MobNameId == SSCatalog.SSArchAethereaterId,
        $"确认 SS 本体生成后 FSM 应立即出发前往，实际状态={fsm.State}");
});

// 12. 实测回归：A 车车头跨服图标清理 + 绝不因重名地图触发跨服/跨大区 + 精确世界坐标直传
RunTest("ATrain_NoCrossDcOrWorldHijack_And_CleanConductorName", () =>
{
    Assert(HuntChatParser.CleanPlayerName("星海车头\uE05D紫水栈桥") == "星海车头", "应剥离跨服图标与服务器后缀");
    Assert(HuntChatParser.MatchesConductor("\uE049星海车头\uE05D延夏", ["星海车头"]), "带跨服图标的车头应精准匹配");

    var worlds = new Dictionary<string, uint>(StringComparer.OrdinalIgnoreCase)
    {
        ["紫水栈桥"] = 1043,
        ["延夏"] = 1169,
        ["红玉海"] = 1167,
        ["拉诺西亚"] = 1042,
    };
    var t0 = new DateTime(2026, 12, 27, 21, 30, 0, DateTimeKind.Utc);
    var exactXZ = new Vector2(312.5f, -148.2f);

    // A 车车头在红玉海/延夏发 <flag>，严禁把“延夏/红玉海”解析成跨大区服务器，且不把“1/12 下一站”当怪物名！
    var parsed = HuntChatParser.ParseMapLinkMessage(
        "星海车头\uE05D紫水栈桥",
        "1/12 下一站 延夏 (18.2, 22.4) 2线",
        "1/12 下一站 延夏 ",
        " 2线",
        isSonarTagged: false,
        territoryId: 614,
        mapId: 354,
        zoneName: "延夏",
        mapCoords: new Vector2(18.2f, 22.4f),
        currentWorldId: 1043,
        currentWorldName: "紫水栈桥",
        worldNameToId: worlds,
        utcNow: t0,
        exactWorldXZ: exactXZ,
        bindToCurrentWorldOnly: true,
        knownZoneMobNames: ["安迦达", "象魔"]);

    Assert(parsed is not null, "A 车解析失败");
    Assert(parsed!.Target.WorldId == 1043 && parsed.Target.WorldName == "紫水栈桥",
        $"A 车必须严格绑定当前服 1043，不得误解析为延夏！实际={parsed.Target.WorldId}/{parsed.Target.WorldName}");
    Assert(string.IsNullOrEmpty(parsed.Target.Name),
        $"A 车未含真实怪名时 Name 应为空（交由 NotoriousMonster 实体表锁定），实际={parsed.Target.Name}");
    Assert(parsed.Target.ExactWorldXZ == exactXZ, "应保留 MapLinkPayload 精确世界平面坐标");

    // 即使在 A 车 FSM 中强行塞入外服 WorldId，默认 AllowWorldTravelInATrain=false 也绝不调用 Lifestream 跨服
    var host = new FakeOrchestratorHost();
    var queue = new TargetQueueManager();
    var chat = new ChatPullGateEvaluator();
    var fsm = new HuntOrchestratorFsm(host, queue, chat, new PullGateController(chat));
    var settings = new OrchestratorSettings
    {
        Mode = OperationMode.ATrain,
        AutoDispatchEnabled = true,
        AllowWorldTravelInATrain = false,
        AllowCrossDataCenterTravel = false,
    };
    var bogusCrossWorld = new HuntTarget
    {
        Rank = HuntRank.A,
        WorldId = 1167, // 红玉海（外大区）
        WorldName = "红玉海",
        TerritoryId = 1188,
        ZoneName = "克扎玛乌卡湿地",
        MapCoords = new Vector2(15f, 15f),
        ExactWorldXZ = new Vector2(100f, 100f),
        DiscoveredUtc = host.UtcNow,
    };
    fsm.StartManualTarget(bogusCrossWorld, settings);
    fsm.Tick(settings);
    Assert(host.WorldTravelCalls == 0, "A 车模式下绝不允许调用 Lifestream 跨服/跨大区！");
});

// 13. 实测回归：车头文字倒数结束 & 原生系统倒计时结束 -> 自动触发自动攻击 + 启用 AEAssist 4 循环！
RunTest("ATrain_CountdownEnd_And_SystemCountdown_AutoEngagesAEAssist4", () =>
{
    var host = new FakeOrchestratorHost();
    host.Player = host.Player with { IsMounted = false, IsFlying = false, Position = new Vector3(100, 10, 103) };
    host.TargetObs = new TargetWorldObservation(true, 7777, "女王蜂", new Vector3(100, 10, 100), false, false, false, 100f, 0);
    host.NearbyMob = new HuntTarget
    {
        EntityId = 7777,
        Name = "女王蜂",
        Rank = HuntRank.A,
        WorldId = 1043,
        TerritoryId = 1188,
        ZoneName = "克扎玛乌卡湿地",
        WorldPosition = new Vector3(100, 10, 100),
    };

    var queue = new TargetQueueManager();
    var chat = new ChatPullGateEvaluator();
    var fsm = new HuntOrchestratorFsm(host, queue, chat, new PullGateController(chat));
    var settings = new OrchestratorSettings
    {
        Mode = OperationMode.ATrain,
        AutoDispatchEnabled = true,
        AutoEngageNearbyHuntInIdle = true,
        ATrainConductorNames = "星海车头",
        ChatPullOnlyFromConductor = true,
        EnableChatPullGate = true,
        GateCombinationMode = PullGateCombinationMode.AnyEnabled,
    };
    settings.EnsureDefaults();

    // 1) 空闲态在怪旁等车头：车头喊“5秒后开怪” -> 2秒时绝不抢开
    fsm.Tick(settings);
    chat.IngestMessage(host.UtcNow, ChatChannelFlags.Shout, "喊话", "星海车头\uE05D紫水栈桥", "5秒后开怪", settings);
    host.AdvanceSeconds(2);
    fsm.Tick(settings);
    Assert(fsm.State == FsmState.Idle && host.AEAssistEnableCalls == 0, "倒数未结束绝不应提前开循环");

    // 2) 5 秒倒数归零 -> 自动采用附近 A 怪 -> 进入 Combat -> 锁目标 + 自动攻击 + 启动 AEAssist 4！
    host.AdvanceSeconds(3.5);
    fsm.Tick(settings);
    Assert(fsm.State == FsmState.Combat, $"倒数结束后应自动进入 Combat，实际={fsm.State}");
    fsm.Tick(settings);
    Assert(host.TargetCalls >= 1 && host.AutoAttackCalls >= 1 && host.AEAssistEnableCalls >= 1,
        $"应自动锁定目标、触发自动攻击并启动 AEAssist 4（Target={host.TargetCalls}, AA={host.AutoAttackCalls}, AE={host.AEAssistEnableCalls}）");

    // 3) 独立验证游戏原生 /countdown 系统提示“开始战斗！”即使在仅车头模式下也正常放行
    var chat2 = new ChatPullGateEvaluator();
    var t0 = new DateTime(2026, 12, 27, 21, 35, 0, DateTimeKind.Utc);
    chat2.IngestMessage(t0, ChatChannelFlags.SystemCountdown, "系统倒计时", "", "开始战斗！", settings);
    var res = chat2.Evaluate(t0.AddSeconds(0.5), t0, targetRendered: true, targetInCombat: false, settings);
    Assert(res.Satisfied, $"原生 /countdown 结束提示“开始战斗！”必须放行开怪，实际={res.Reason}");
});

// 14. 截图复现回归：骑坐骑在木人前 7.5m（不可飞行住宅区）-> 不中止 -> 进入 HoverStandby -> 6条车头消息 -> 下坐骑 -> 启动 AEAssist 4！
RunTest("DummyAt7_5m_GroundMount_EntersHoverStandby_Dismounts_And_StartsAEAssist4", () =>
{
    var host = new FakeOrchestratorHost
    {
        FlightReady = false, // 住宅区高脚孤丘不可飞行（飞行=False）
    };
    host.Player = host.Player with
    {
        CurrentWorldId = 1183,
        CurrentWorldName = "银泪湖",
        CurrentTerritoryId = 341,
        CurrentInstance = 0,
        IsMounted = true,
        IsFlying = false,
        Position = new Vector3(-136.6f, 12.1f, -69.9f), // 距木人正好 7.5m！
    };
    host.TargetObs = new TargetWorldObservation(true, 8888, "木人", new Vector3(-136.6f, 12.1f, -77.4f), false, false, false, 100f, 0);
    host.PfNextStatus = PartyFinderJoinStatus.DryRunCompleted;

    var queue = new TargetQueueManager();
    var chat = new ChatPullGateEvaluator();
    var fsm = new HuntOrchestratorFsm(host, queue, chat, new PullGateController(chat));
    var settings = new OrchestratorSettings
    {
        Mode = OperationMode.ATrain,
        AutoDispatchEnabled = true,
        EnableAutoPartyFinder = true,
        DryRunPartyFinder = true,
        ATrainConductorNames = "老公他是谁啊",
        ChatPullOnlyFromConductor = true,
        EnableChatPullGate = true,
        GateCombinationMode = PullGateCombinationMode.AnyEnabled,
    };
    settings.EnsureDefaults();
    settings.ChatPullKeywords.Add(new PullKeywordRule("[打] 就会很快的跑走了", true, "聊天提取"));

    var dummy = new HuntTarget
    {
        EntityId = 8888,
        Name = "木人",
        Rank = HuntRank.B,
        WorldId = 1183,
        WorldName = "银泪湖",
        TerritoryId = 341,
        ZoneName = "高脚孤丘",
        WorldPosition = new Vector3(-136.6f, 12.1f, -77.4f),
        Source = TargetSource.Manual,
        DiscoveredUtc = host.UtcNow,
    };

    fsm.StartManualTarget(dummy, settings);
    fsm.Tick(settings); // PrepTravel -> PartyFinderJoin
    fsm.Tick(settings); // PartyFinderJoin -> NavexTransit
    fsm.Tick(settings); // NavexTransit：7.5m <= 9.0m 直接进入 HoverStandby，绝不中止回 Idle！
    Assert(fsm.State == FsmState.HoverStandby, $"7.5m 地面木人应直接进入 HoverStandby，实际={fsm.State}");

    // 模拟 6 条真实车头倒数消息
    string[] lines =
    [
        "5s短倒已经开始请注意",
        "4s 建议大家不要猫塑自己，而是鱼塑自己。",
        "3s 因为如果有人骂你，然后你说\"我也不懂喵\"，对方很有可能会觉得你是***。",
        "2s 但如果对方骂你的时候，你两个眼睛往外张开，然后嘟起嘴巴，让嘴唇接触放在一起",
        "1s \"啵啵啵啵啵\"",
    ];
    foreach (var line in lines)
    {
        chat.IngestMessage(host.UtcNow, ChatChannelFlags.Shout, "喊话", "老公他是谁啊水晶塔", line, settings);
        host.AdvanceSeconds(1);
        fsm.Tick(settings);
        Assert(fsm.State == FsmState.HoverStandby && host.DismountCalls == 0, $"倒数期间({line})必须保持骑乘悬停等待");
    }

    // 第 6 条：[打] 就会很快的跑走了 -> 立刻进 Combat -> 下坐骑 -> 锁目标 + 自动攻击 + 启动 AEAssist 4！
    chat.IngestMessage(host.UtcNow, ChatChannelFlags.Shout, "喊话", "老公他是谁啊水晶塔", "[打] 就会很快的跑走了", settings);
    host.AdvanceSeconds(0.1);
    fsm.Tick(settings);
    Assert(fsm.State == FsmState.Combat, $"命中 [打] 就会很快的跑走了 应立即进 Combat，实际={fsm.State}");

    fsm.Tick(settings); // 处于坐骑上且距离 7.5m <= 10m -> 直接下坐骑！
    Assert(host.DismountCalls == 1, "应立即执行下坐骑操作");

    host.Player = host.Player with { IsMounted = false };
    fsm.Tick(settings); // 下坐骑后立即锁目标 + 自动攻击 + 启动 AEAssist 4！
    Assert(host.TargetCalls >= 1 && host.AutoAttackCalls >= 1 && host.AEAssistEnableCalls >= 1,
        "下坐骑后必须锁定木人、触发自动攻击并启动 AEAssist 4");
});

// 15. 截图复现回归：Navex 异步规划启动宽限 + 词条列表反序列化去重 + AE/Sonar 默语噪音屏蔽
RunTest("NavexAsyncPlanningGrace_And_ConfigDedup_And_EchoNoiseFilter", () =>
{
    // 1) 词条列表重复去重（修复 96/116、90/90 问题）
    var settings = new OrchestratorSettings();
    settings.EnsureDefaults();
    var baseCount = settings.ChatPullKeywords.Count;
    settings.ChatPullKeywords.AddRange(OrchestratorSettings.CreateDefaultPullKeywords());
    settings.ChatPullKeywords.Add(new PullKeywordRule("[打] 就会很快的跑走了", true, "聊天提取"));
    settings.ChatPullKeywords.Add(new PullKeywordRule("[打] 就会很快的跑走了", true, "聊天提取"));
    settings.EnsureDefaults();
    Assert(settings.ChatPullKeywords.Count == baseCount + 1,
        $"去重后应为 {baseCount + 1} 条（保留自定义词条），实际={settings.ChatPullKeywords.Count}");

    // 2) AEAssist / Sonar 默语状态通知（含方框字母图标 \uE071\uE075）绝不能误触发“已开”
    var chat = new ChatPullGateEvaluator();
    var t0 = new DateTime(2026, 12, 27, 21, 50, 0, DateTimeKind.Utc);
    Assert(chat.IngestMessage(t0, ChatChannelFlags.Echo, "默语", "AE", "自动选择敌人：已开启", settings) is null, "AE 默语不应进入开怪门控");
    Assert(chat.IngestMessage(t0, ChatChannelFlags.Echo, "默语", "", "\uE071\uE075 自动选择敌人：已开启", settings) is null, "带方框图标的 AE 默语不应进入开怪门控");
    Assert(chat.IngestMessage(t0, ChatChannelFlags.Echo, "默语", "", "AE 亲信战友与自动避险：已开启", settings) is null, "AE 前缀默语不应进入开怪门控");
    Assert(chat.IngestMessage(t0, ChatChannelFlags.Echo, "默语", "Sonar", "Rank S: 阿姆斯特朗 was just killed", settings) is null, "Sonar 默语不应进入开怪门控");

    // 3) Navex 774m 远程寻路异步规划期间（前 1.5s IsNavexMoving=false），绝不能提前中止任务
    var host = new FakeOrchestratorHost { SimulateAsyncPlanningDelay = true };
    host.Player = host.Player with { IsMounted = true, IsFlying = true, Position = Vector3.Zero };
    var fsm = new HuntOrchestratorFsm(host, new TargetQueueManager(), chat, new PullGateController(chat));
    settings.EnableAutoPartyFinder = false;
    var farTarget = new HuntTarget
    {
        Rank = HuntRank.A,
        WorldId = host.Player.CurrentWorldId,
        TerritoryId = host.Player.CurrentTerritoryId,
        Instance = host.Player.CurrentInstance,
        WorldPosition = new Vector3(774f, 20f, 0f),
        Source = TargetSource.ATrainChat,
        DiscoveredUtc = host.UtcNow,
    };
    fsm.StartManualTarget(farTarget, settings);
    fsm.Tick(settings); // PrepTravel -> NavexTransit
    fsm.Tick(settings); // 发起 Navex.Move.To（此时 IsNavexMoving 仍为 false，模拟异步规划中）
    for (var i = 0; i < 10; i++)
    {
        host.AdvanceSeconds(0.15);
        fsm.Tick(settings);
        Assert(fsm.State == FsmState.NavexTransit, $"异步规划启动宽限期内绝不能中止任务，第{i}次 Tick 状态={fsm.State}");
    }
});

// 16. 战斗中目标被旁边 FATE 切走 -> 自动重锁回当前狩猎怪 + 默认关闭 AEAssist 自动选敌
RunTest("Combat_RelocksHuntTarget_WhenDriftedToFateMob", () =>
{
    var settings = new OrchestratorSettings();
    settings.EnsureDefaults();
    Assert(!settings.EnableAEAssistAutoTarget, "默认必须关闭 AEAssist 自动选敌，防 FATE 抢目标");
    Assert(settings.LockHuntTargetDuringCombat, "默认必须开启战斗期间狩猎目标锁");

    var host = new FakeOrchestratorHost { FlightReady = false };
    host.Player = host.Player with { IsMounted = false, IsFlying = false, Position = new Vector3(100, 10, 103), CurrentTargetEntityId = 9001 };
    host.TargetObs = new TargetWorldObservation(true, 9001, "狩猎A怪", new Vector3(100, 10, 100), false, true, true, 90f, 3);
    var chat = new ChatPullGateEvaluator();
    var fsm = new HuntOrchestratorFsm(host, new TargetQueueManager(), chat, new PullGateController(chat));
    settings.EnableAutoPartyFinder = false;
    var mob = new HuntTarget
    {
        EntityId = 9001,
        Name = "狩猎A怪",
        Rank = HuntRank.A,
        WorldId = host.Player.CurrentWorldId,
        TerritoryId = host.Player.CurrentTerritoryId,
        Instance = host.Player.CurrentInstance,
        WorldPosition = new Vector3(100, 10, 100),
        DiscoveredUtc = host.UtcNow,
    };
    fsm.StartManualTarget(mob, settings);
    fsm.Tick(settings); // PrepTravel -> NavexTransit
    fsm.Tick(settings); // NavexTransit -> HoverStandby
    fsm.Tick(settings); // HoverStandby -> Combat (条件A/B满足)
    fsm.Tick(settings); // 首次锁目标并激活 AEAssist 4
    var targetCallsAfterStart = host.TargetCalls;

    // 模拟当前目标意外切到了旁边的 FATE 小怪 (EntityId = 12345)
    host.Player = host.Player with { CurrentTargetEntityId = 12345, InCombat = true };
    host.AdvanceSeconds(0.5);
    fsm.Tick(settings);
    Assert(host.TargetCalls > targetCallsAfterStart, "检测到目标偏离狩猎怪时应立即重新锁回原狩猎怪");
});

// 17. 进招募改为可选项 + 开启后严格只选「本地招募 -> 怪物狩猎」选项卡，拒绝跨服招募与非狩猎招募
RunTest("PartyFinder_LocalWorldHuntOnly_And_OptionalToggle", () =>
{
    var settings = new OrchestratorSettings();
    settings.EnsureDefaults();
    Assert(!settings.EnableAutoPartyFinder, "进招募默认应为关闭的可选项");

    var target = new HuntTarget
    {
        Name = "凯撒贝希摩斯",
        Rank = HuntRank.S,
        WorldId = 1183,
        WorldName = "银泪湖",
        ZoneName = "奥阔帕恰山",
        Instance = 1,
    };

    var listings = new[]
    {
        new PartyFinderListingSnapshot(101, "跨服队长", "奥阔 1线 7S", "TheHunt", true, false, 6, 2, 3550, 1183, IsLocalWorld: false, CurrentWorldId: 1183),
        new PartyFinderListingSnapshot(102, "本地高难", "奥阔 1线 7S", "HighEndDuty", false, false, 6, 2, 3550, 1183, IsLocalWorld: true, CurrentWorldId: 1183),
        new PartyFinderListingSnapshot(103, "异服本地", "奥阔 1线 7S", "TheHunt", true, false, 6, 2, 3550, 1201, IsLocalWorld: true, CurrentWorldId: 1201),
        new PartyFinderListingSnapshot(104, "本服狩猎", "奥阔 1线 7S", "TheHunt", true, false, 5, 3, 3500, 1183, IsLocalWorld: true, CurrentWorldId: 1183),
    };

    var eval = PartyFinderFilter.EvaluateListings(listings, target, settings);
    var accepted = eval.Where(r => r.Accepted).ToList();
    Assert(accepted.Count == 1 && accepted[0].Listing.ListingId == 104,
        $"应仅通过本服本地怪物狩猎招募 104，实际通过数={accepted.Count}");
    Assert(eval.First(r => r.Listing.ListingId == 101).Reason.Contains("本地招募"), "跨服招募必须明确标注非本地招募拦截");
});

// 18. S 怪侧专项验证：真实国服 Sonar <红茶川> 与 Rank S: 解析 + 同大区放行 / 跨大区防循环拦截
RunTest("SRank_SameDcGuard_And_RealCnSonarBracketGlyphParsing", () =>
{
    var worlds = new Dictionary<string, uint>(StringComparer.OrdinalIgnoreCase)
    {
        ["银泪湖"] = 1183,
        ["红茶川"] = 1201,
        ["红玉海"] = 1167,
    };
    var t0 = new DateTime(2026, 12, 27, 22, 20, 0, DateTimeKind.Utc);

    // 真实截图格式：Rank S: 阿姆斯特朗 加雷马 ( 29.1 , 21.0 ) <红茶川> was just killed
    var parsedKill = HuntChatParser.ParseMapLinkMessage(
        "Sonar",
        "Rank S: 阿姆斯特朗 加雷马 ( 29.1 , 21.0 ) <\uE05D红茶川> was just killed",
        "Rank S: 阿姆斯特朗 ",
        " <\uE05D红茶川> was just killed",
        isSonarTagged: true,
        territoryId: 958,
        mapId: 697,
        zoneName: "加雷马",
        mapCoords: new Vector2(29.1f, 21.0f),
        currentWorldId: 1200,
        currentWorldName: "银泪湖",
        worldNameToId: worlds,
        utcNow: t0);

    Assert(parsedKill is not null && parsedKill.IsKill, "应识别真实国服 Sonar 击杀播报");
    Assert(parsedKill!.Target.Rank == HuntRank.S, $"应解析为 S 级，实际={parsedKill.Target.Rank}");
    Assert(parsedKill.Target.WorldId == 1201 && parsedKill.Target.WorldName == "红茶川",
        $"应剥离 \\uE05D 图标并准确解析为红茶川(1201)，实际={parsedKill.Target.WorldId}/{parsedKill.Target.WorldName}");
    Assert(parsedKill.Target.Name == "阿姆斯特朗", $"怪名应剔除 Rank S: 前缀，实际={parsedKill.Target.Name}");

    // 同大区校验：豆豆柴(银泪湖 1200) -> 豆豆柴(红茶川 1201) 允许；-> 陆行鸟(红玉海 1167) 拦截防循环！
    var settings = new OrchestratorSettings { Mode = OperationMode.SRank, AllowCrossDataCenterTravel = false };
    settings.EnsureDefaults();
    var queue = new TargetQueueManager();

    var sameDcS = new HuntTarget { Name = "同大区7S", Rank = HuntRank.S, WorldId = 1201, WorldName = "红茶川", TerritoryId = 1187, ZoneName = "奥阔帕恰山", Source = TargetSource.Sonar, DiscoveredUtc = t0 };
    var otherDcS = new HuntTarget { Name = "跨大区7S", Rank = HuntRank.S, WorldId = 1167, WorldName = "红玉海", TerritoryId = 1187, ZoneName = "奥阔帕恰山", Source = TargetSource.Sonar, DiscoveredUtc = t0 };

    Assert(queue.TryEnqueue(sameDcS, t0, settings, out _, currentWorldId: 1200), "同大区 S 怪应允许入队");
    Assert(!queue.TryEnqueue(otherDcS, t0, settings, out var reason, currentWorldId: 1200) && reason.Contains("外大区"),
        $"未开启允许跨大区时应直接在入队阶段拦截外大区 S 怪，实际={reason}");
});

// 19. S 狩猎侧带车 + 倒数开怪 + 显式跨区播报解析
RunTest("SRank_ConductorCountdown_And_EffectiveConductorNames", () =>
{
    var settings = new OrchestratorSettings
    {
        Mode = OperationMode.SRank,
        AutoDispatchEnabled = true,
        EnableSRankConductorMode = true,
        ATrainConductorNames = "A车车头",
        SRankConductorNames = "S车总指挥",
        ChatPullOnlyFromConductor = true,
        EnableChatPullGate = true,
        GateCombinationMode = PullGateCombinationMode.ShoutOnly,
        CrossDataCenterPolicy = CrossDataCenterPolicy.AfterCurrentDcExhausted,
    };
    settings.EnsureDefaults();

    // S 怪模式优先使用 SRankConductorNames；若留空则回退 ATrainConductorNames
    Assert(settings.EffectiveConductorNames.Count == 1 && settings.EffectiveConductorNames[0] == "S车总指挥",
        "S 怪模式应优先使用 S 车车头名单");
    var fallbackSettings = new OrchestratorSettings { Mode = OperationMode.SRank, ATrainConductorNames = "共用车头", SRankConductorNames = "" };
    Assert(fallbackSettings.EffectiveConductorNames.Count == 1 && fallbackSettings.EffectiveConductorNames[0] == "共用车头",
        "S 车车头留空时应自动回退沿用 A 车车头名单");

    // 验证 S 车车头显式跨区播报解析：“本区吃完，跨大区去红玉海 奥阔帕恰山 (12.0, 18.0)”
    var worlds = new Dictionary<string, uint>(StringComparer.OrdinalIgnoreCase) { ["银泪湖"] = 1183, ["红玉海"] = 1167 };
    var parsedCross = HuntChatParser.ParseMapLinkMessage(
        "S车总指挥\uE05D银泪湖",
        "本区吃完，跨大区去红玉海 奥阔帕恰山 (12.0, 18.0)",
        "本区吃完，跨大区去红玉海 ",
        "",
        isSonarTagged: false,
        territoryId: 1187,
        mapId: 857,
        zoneName: "奥阔帕恰山",
        mapCoords: new Vector2(12f, 18f),
        currentWorldId: 1183,
        currentWorldName: "银泪湖",
        worldNameToId: worlds,
        utcNow: new DateTime(2026, 12, 27, 22, 30, 0, DateTimeKind.Utc),
        bindToCurrentWorldOnly: false);
    Assert(parsedCross is not null && parsedCross.Target.WorldId == 1167 && parsedCross.Target.WorldName == "红玉海",
        $"应解析 S 车车头显式跨大区目标红玉海(1167)，实际={parsedCross?.Target.WorldId}/{parsedCross?.Target.WorldName}");

    // 验证 S 车车头倒数开怪：路人/A车车头喊话拦截，S 车总指挥倒数结束立即放行接战并启动 AEAssist 4
    var host = new FakeOrchestratorHost { FlightReady = false };
    host.Player = host.Player with { CurrentWorldId = 1183, CurrentWorldName = "银泪湖", CurrentTerritoryId = 1187, CurrentInstance = 1, IsMounted = false, Position = new Vector3(100, 10, 103) };
    host.TargetObs = new TargetWorldObservation(true, 6666, "7S测试怪", new Vector3(100, 10, 100), false, false, false, 100f, 0);
    var chat = new ChatPullGateEvaluator();
    var fsm = new HuntOrchestratorFsm(host, new TargetQueueManager(), chat, new PullGateController(chat));
    var sTarget = new HuntTarget
    {
        EntityId = 6666,
        Name = "7S测试怪",
        Rank = HuntRank.S,
        ExpansionTier = HuntExpansionTier.Dawntrail7S,
        WorldId = 1183,
        WorldName = "银泪湖",
        TerritoryId = 1187,
        Instance = 1,
        WorldPosition = new Vector3(100, 10, 100),
        DiscoveredUtc = host.UtcNow,
    };

    fsm.StartManualTarget(sTarget, settings);
    fsm.Tick(settings); // PrepTravel -> NavexTransit
    fsm.Tick(settings); // NavexTransit -> HoverStandby
    Assert(fsm.State == FsmState.HoverStandby, $"期望 HoverStandby，实际={fsm.State}");

    // A 车车头（非当前 S 车车头）喊开怪必须被拦截
    chat.IngestMessage(host.UtcNow, ChatChannelFlags.Shout, "喊话", "A车车头", "开怪！", settings);
    host.AdvanceSeconds(1);
    fsm.Tick(settings);
    Assert(fsm.State == FsmState.HoverStandby, "非指定 S 车车头喊话不得放行开怪");

    // S 车总指挥喊“5秒后开怪” -> 3秒时保持等待 -> 5秒后自动放行进入 Combat 并启动 AEAssist 4
    chat.IngestMessage(host.UtcNow, ChatChannelFlags.Shout, "喊话", "S车总指挥\uE05D银泪湖", "5秒后开怪", settings);
    host.AdvanceSeconds(3);
    fsm.Tick(settings);
    Assert(fsm.State == FsmState.HoverStandby, "S 车车头倒数未结束前必须保持悬停");

    host.AdvanceSeconds(2.5);
    fsm.Tick(settings);
    Assert(fsm.State == FsmState.Combat, $"S 车车头倒数归零后应进入 Combat，实际={fsm.State}");
    fsm.Tick(settings);
    Assert(host.AEAssistEnableCalls == 1 && host.AutoAttackCalls >= 1, "S 车倒数开怪后应触发自动攻击并启动 AEAssist 4");
});

// 20. 本大区指定等级吃完 -> 确认宽限 + 新刷抢占取消 + 大区白名单 + 登出/选人界面的跨大区容错与独立长超时
RunTest("CrossDcEscalation_AfterCurrentDcExhausted_Grace_Preemption_And_LogoutResilience", () =>
{
    var host = new FakeOrchestratorHost();
    host.Player = host.Player with { CurrentWorldId = 1200, CurrentWorldName = "银泪湖", CurrentTerritoryId = 1187, CurrentInstance = 1, PartySize = 4 };
    var queue = new TargetQueueManager();
    var chat = new ChatPullGateEvaluator();
    var fsm = new HuntOrchestratorFsm(host, queue, chat, new PullGateController(chat));

    var settings = new OrchestratorSettings
    {
        Mode = OperationMode.SRank,
        AutoDispatchEnabled = true,
        Accept7SRank = true,
        AcceptOtherSRank = false, // 仅吃 7S
        CrossDataCenterPolicy = CrossDataCenterPolicy.AfterCurrentDcExhausted,
        AllowedCrossDataCenters = CnDataCenterFlags.LuXingNiao | CnDataCenterFlags.MaoXiaoPang, // 允许陆行鸟/猫小胖，不允许莫古力
        CrossDcExhaustionGraceSeconds = 8,
        CrossDcTravelTimeoutSeconds = 120,
        TravelTimeoutSeconds = 25,
    };
    settings.EnsureDefaults();

    // 1) 大区白名单校验：莫古力(白银乡 1172) 拦截；陆行鸟(红玉海 1167) 放行入队
    var blockedMoGuLi = new HuntTarget { Name = "莫古力7S", Rank = HuntRank.S, WorldId = 1172, WorldName = "白银乡", TerritoryId = 1187, ZoneName = "奥阔帕恰山", Source = TargetSource.Sonar, DiscoveredUtc = host.UtcNow };
    var allowedLuXingNiao = new HuntTarget { Name = "陆行鸟7S", Rank = HuntRank.S, WorldId = 1167, WorldName = "红玉海", TerritoryId = 1187, ZoneName = "奥阔帕恰山", Source = TargetSource.Sonar, DiscoveredUtc = host.UtcNow };
    var sameDcTarget = new HuntTarget { Name = "豆豆柴7S", Rank = HuntRank.S, WorldId = 1201, WorldName = "红茶川", TerritoryId = 1191, ZoneName = "遗产之地", Source = TargetSource.Sonar, DiscoveredUtc = host.UtcNow };

    Assert(!queue.TryEnqueue(blockedMoGuLi, host.UtcNow, settings, out var wlReason, currentWorldId: 1200) && wlReason.Contains("白名单"),
        $"不在白名单的莫古力大区应被拦截，实际={wlReason}");
    Assert(queue.TryEnqueue(allowedLuXingNiao, host.UtcNow, settings, out _, currentWorldId: 1200), "白名单内的陆行鸟 7S 应允许入队");

    // 2) 本区暂无目标 -> 进入 8s 跨大区确认宽限，期间不立即出队跨区！
    fsm.Tick(settings);
    Assert(fsm.State == FsmState.Idle && fsm.StatusSummary.Contains("跨大区前往"),
        $"本区吃完时应进入跨大区确认宽限而非瞬间跨区，实际状态={fsm.State}, 摘要={fsm.StatusSummary}");

    // 3) 宽限进行到第 3 秒时，本大区(豆豆柴/红茶川)突然新刷一只 7S -> 立即取消跨区，优先吃本区 7S！
    host.AdvanceSeconds(3);
    Assert(queue.TryEnqueue(sameDcTarget, host.UtcNow, settings, out _, currentWorldId: 1200), "本大区新刷 7S 应入队");
    fsm.Tick(settings);
    Assert(fsm.State == FsmState.PrepTravel && fsm.CurrentTarget?.WorldId == 1201,
        $"宽限期内本区新刷 7S 必须立刻抢占取消跨区，实际目标={fsm.CurrentTarget?.DisplayTitle}");

    // 跳过本区目标（模拟吃完） -> 回到 Idle -> 重新开始 8s 宽限 -> 超过 8s 后正式触发跨大区！
    fsm.SkipCurrentTarget(settings, "模拟本区最后一只已吃完");
    fsm.Tick(settings); // 开始 8s 宽限
    Assert(fsm.State == FsmState.Idle, "跳过本区最后一只后应重新进入确认宽限");
    host.AdvanceSeconds(8.5);
    fsm.Tick(settings);
    Assert(fsm.State == FsmState.PrepTravel && fsm.CurrentTarget?.WorldId == 1167,
        $"确认宽限期满后应正式出队陆行鸟跨大区目标，实际={fsm.State}/{fsm.CurrentTarget?.DisplayTitle}");

    // 4) 跨大区前自动退队 -> 发起 Lifestream 跨大区 -> 登出至选人界面 (IsLoggedIn=false, IsLifestreamBusy=true) 持续 60s（远超普通 25s 超时但 < 120s 跨区超时）绝不丢目标不中止！
    fsm.Tick(settings); // PartySize=4 -> 强制退队
    Assert(host.LeavePartyCalls >= 1, "跨大区前必须强制退队");
    host.Player = host.Player with { PartySize = 1 };
    fsm.Tick(settings); // 发起 Lifestream 跨大区
    Assert(host.WorldTravelCalls == 1, "应调用 Lifestream 跨大区");

    host.Player = host.Player with { IsLoggedIn = false, IsReady = false };
    host.IsLifestreamBusy = true;
    host.AdvanceSeconds(60);
    fsm.Tick(settings);
    Assert(fsm.State == FsmState.PrepTravel && fsm.CurrentTarget?.WorldId == 1167,
        $"跨大区登出切区 60s 期间必须保持 PrepTravel 与当前目标不丢失，实际={fsm.State}/{fsm.CurrentTarget?.WorldId}");

    // 5) 跨区超时兜底（>120s）仍能安全回收至 Idle
    host.AdvanceSeconds(65);
    fsm.Tick(settings);
    Assert(fsm.State == FsmState.Idle && fsm.CurrentTarget is null, "超过跨大区专用超时后应安全中止复位");
});

// 21. 调试选项：地图 B 怪映射为 S 怪保留对应版本分层（7S/6S）并正常走完 S 怪队列过滤与调度
RunTest("DebugTreatBRankAsSRank_TierMapping_And_FullSRankFlow", () =>
{
    var settings = new OrchestratorSettings
    {
        Mode = OperationMode.SRank,
        AutoDispatchEnabled = true,
        DebugTreatBRankAsSRank = true,
        DebugAutoEnqueueVisibleBRanks = true,
        Accept7SRank = true,
        AcceptOtherSRank = false,
    };
    settings.EnsureDefaults();
    var queue = new TargetQueueManager();
    var t0 = new DateTime(2026, 12, 27, 22, 40, 0, DateTimeKind.Utc);

    // 模拟 7.0 地图 B 怪被调试开关映射为 S 怪 -> 自动归类为 7S 并放行入队
    var bOn70AsS = new HuntTarget
    {
        Name = "7.0测试B怪",
        Rank = HuntRank.S,
        ExpansionTier = HuntExpansionCatalog.ResolveTier(1187, "奥阔帕恰山"),
        WorldId = 1183,
        WorldName = "银泪湖",
        TerritoryId = 1187,
        ZoneName = "奥阔帕恰山",
        Source = TargetSource.ShoutCoordinate,
        Reporter = "DebugBAsS",
        DiscoveredUtc = t0,
    };
    Assert(HuntExpansionCatalog.Is7S(bOn70AsS) && bOn70AsS.DisplayTitle.StartsWith("[7S]"),
        $"7.0 图 B 怪映射为 S 怪后应标记为 7S，实际={bOn70AsS.DisplayTitle}");
    Assert(queue.TryEnqueue(bOn70AsS, t0, settings, out _, currentWorldId: 1183), "映射为 7S 的 B 怪应顺利进入 S 怪队列");

    // 模拟 6.0 地图 B 怪被映射为 6S -> 当仅接收 7S 时应与真实 6S 一致地被 AcceptOtherSRank=false 拦截！
    var bOn60AsS = new HuntTarget
    {
        Name = "6.0测试B怪",
        Rank = HuntRank.S,
        ExpansionTier = HuntExpansionCatalog.ResolveTier(957, "萨维奈岛"),
        WorldId = 1183,
        WorldName = "银泪湖",
        TerritoryId = 957,
        ZoneName = "萨维奈岛",
        Source = TargetSource.ShoutCoordinate,
        Reporter = "DebugBAsS",
        DiscoveredUtc = t0,
    };
    Assert(!queue.TryEnqueue(bOn60AsS, t0, settings, out _, currentWorldId: 1183), "开启仅收 7S 时，6.0 图映射的 B 怪也应按 6S 规则被过滤");
});

// 22. 截图复现回归：S 车车头发送“下一站 银泪湖 延夏 ( 18.4 , 16.1 )” -> 解析银泪湖(1183) -> 不与本服延夏去重 -> 立即跨区并传送至延夏寻路！
RunTest("STrain_ScreenshotRepro_NextStopYinLeiHu_YanXia_CrossDcAndTeleport", () =>
{
    var worlds = new Dictionary<string, uint>(StringComparer.OrdinalIgnoreCase)
    {
        ["紫水栈桥"] = 1043,
        ["延夏"] = 1169,
        ["银泪湖"] = 1183, // 故意使用非默认 RowId 验证按服务器名回退大区与实时注册能力！
    };
    var t0 = new DateTime(2026, 12, 27, 22, 44, 8, DateTimeKind.Utc);

    // 1) 同服无服务器前缀：“下一站 延夏 ( 18.4 , 16.1 ), 请在s怪处原地等待” -> 保持本服 1043，绝不误认成延夏服(1169)
    var localStop = HuntChatParser.ParseMapLinkMessage(
        "",
        "下一站 延夏 ( 18.4 , 16.1 ),请在s怪处原地等待",
        "下一站 ",
        ",请在s怪处原地等待",
        isSonarTagged: false,
        territoryId: 614,
        mapId: 354,
        zoneName: "延夏",
        mapCoords: new Vector2(18.4f, 16.1f),
        currentWorldId: 1043,
        currentWorldName: "紫水栈桥",
        worldNameToId: worlds,
        utcNow: t0,
        bindToCurrentWorldOnly: false,
        hasMapLink: true);
    Assert(localStop is not null && localStop.Target.WorldId == 1043,
        $"本服无服务器名报点应保持 1043，实际={localStop?.Target.WorldId}/{localStop?.Target.WorldName}");

    // 2) 30 秒后车头报跨区：“下一站 银泪湖 延夏 ( 18.4 , 16.1 )\n格里达尼亚新街  银泪湖  烈士庵”
    var crossStop = HuntChatParser.ParseMapLinkMessage(
        "",
        "下一站 银泪湖 延夏 ( 18.4 , 16.1 )\n格里达尼亚新街 \uE06F 银泪湖 \uE06F 烈士庵",
        "下一站 银泪湖 ",
        "\n格里达尼亚新街 \uE06F 银泪湖 \uE06F 烈士庵",
        isSonarTagged: false,
        territoryId: 614,
        mapId: 354,
        zoneName: "延夏",
        mapCoords: new Vector2(18.4f, 16.1f),
        currentWorldId: 1043,
        currentWorldName: "紫水栈桥",
        worldNameToId: worlds,
        utcNow: t0.AddSeconds(30),
        bindToCurrentWorldOnly: false,
        hasMapLink: true);
    Assert(crossStop is not null && crossStop.Target.WorldId == 1183 && crossStop.Target.WorldName == "银泪湖",
        $"应精准解析为跨大区目标银泪湖(1183)，实际={crossStop?.Target.WorldId}/{crossStop?.Target.WorldName}");

    // 3) 完整队列与 FSM：允许跨大区(吃完跨区) + 附近存在未进战B怪 -> 绝不与本服延夏去重，立刻跨大区去银泪湖，落地格里达尼亚新街后自动传送延夏并开始 Navex 寻路！
    var host = new FakeOrchestratorHost();
    host.Player = host.Player with { CurrentWorldId = 1043, CurrentWorldName = "紫水栈桥", CurrentTerritoryId = 614, CurrentInstance = 0, Position = new Vector3(10, 0, 10) };
    host.NearbyMob = new HuntTarget { EntityId = 5555, Name = "测试B怪", Rank = HuntRank.S, WorldId = 1043, TerritoryId = 614 };
    var queue = new TargetQueueManager();
    var chat = new ChatPullGateEvaluator();
    var fsm = new HuntOrchestratorFsm(host, queue, chat, new PullGateController(chat));
    var settings = new OrchestratorSettings
    {
        Mode = OperationMode.SRank,
        AutoDispatchEnabled = true,
        EnableSRankConductorMode = true,
        DebugTreatBRankAsSRank = true,
        Accept7SRank = true,
        AcceptOtherSRank = true,
        CrossDataCenterPolicy = CrossDataCenterPolicy.AfterCurrentDcExhausted,
        AllowedCrossDataCenters = CnDataCenterFlags.All,
        CrossDcExhaustionGraceSeconds = 8,
    };
    settings.EnsureDefaults();

    localStop!.Target.Rank = HuntRank.S;
    crossStop!.Target.Rank = HuntRank.S;
    Assert(queue.TryEnqueue(localStop.Target, host.UtcNow, settings, out _, currentWorldId: 1043), "本服延夏应入队");
    queue.DequeueNext(host.UtcNow, settings, currentWorldId: 1043); // 模拟已打完本服延夏

    host.AdvanceSeconds(30);
    Assert(queue.TryEnqueue(crossStop.Target, host.UtcNow, settings, out var enqReason, currentWorldId: 1043),
        $"跨区银泪湖延夏绝不能被本服延夏误去重，实际={enqReason}");

    // Tick 1: S 车车头显式跨区目标直接出队 -> PrepTravel
    fsm.Tick(settings);
    Assert(fsm.State == FsmState.PrepTravel && fsm.CurrentTarget?.WorldId == 1183,
        $"应立即出队银泪湖并进入 PrepTravel，实际={fsm.State}/{fsm.CurrentTarget?.DisplayTitle}");

    // Tick 2: 发起 Lifestream 跨大区至银泪湖
    fsm.Tick(settings);
    Assert(host.WorldTravelCalls == 1, "应调用 Lifestream 跨大区至银泪湖");

    // 模拟跨大区耗时 45 秒（大于普通 25s 超时）且登录后的实时 CurrentWorldId 与解析 ID 不同（1200 vs 1183）但服务器名同为“银泪湖”
    host.FailNextZoneTeleports = 1; // 模拟落地初期首次 Lifestream.Teleport(108) 返回 false
    host.AdvanceSeconds(45);
    host.Player = host.Player with { CurrentWorldId = 1200, CurrentWorldName = "银泪湖", CurrentTerritoryId = 132, IsLoggedIn = true, IsReady = true };
    fsm.Tick(settings); // 落地首帧：留出 1.5s 稳定期，不立刻调用 Teleport，也不重复跨服
    Assert(host.WorldTravelCalls == 1 && host.ZoneTeleportCalls == 0 && fsm.State == FsmState.PrepTravel,
        "已身处银泪湖时绝不应重复跨服，且落地首帧应先等待 1.5s 稳定窗口再发传送");

    // 1.5s 后首次尝试传送失败 -> 绝不立即退回 Idle，等待 1.5s 自动重试并成功！
    host.AdvanceSeconds(1.6);
    fsm.Tick(settings);
    Assert(fsm.State == FsmState.PrepTravel && host.ZoneTeleportCalls == 1,
        $"首次 Teleport 返回 false 时应保持 PrepTravel 并等待重试，实际={fsm.State}");

    host.AdvanceSeconds(1.6);
    fsm.Tick(settings);
    Assert(fsm.State == FsmState.PrepTravel && host.ZoneTeleportCalls == 2,
        "1.5s 后自动重试传送至延夏应成功触发");

    // 传送延夏读条 5 秒期间绝不能因为之前跨区已耗时 45s 而误判 25s 超时！
    host.AdvanceSeconds(5);
    host.Player = host.Player with { IsCasting = true };
    fsm.Tick(settings);
    Assert(fsm.State == FsmState.PrepTravel, $"跨大区落地后读条传送目标地图期间不应误判超时，实际={fsm.State}");

    // 模拟传送抵达延夏(614) -> 进入 NavexTransit 寻路到指定坐标
    host.Player = host.Player with { IsCasting = false, CurrentTerritoryId = 614, IsMounted = true, IsFlying = true };
    fsm.Tick(settings);
    Assert(fsm.State == FsmState.NavexTransit, $"抵达延夏后应进入 NavexTransit，实际={fsm.State}");
    fsm.Tick(settings);
    Assert(host.NavexMoveCalls >= 1, "抵达延夏后应立即调用 Navex 寻路前往目标坐标");
});

// 23. A 车落地开模式：收到车头坐标直接飞向目标点，检测到 A 怪后跳过悬停与所有开怪门控，直接落地攻击并启动 AEAssist 4
RunTest("ATrain_InstantPullOnArrival_BypassesHoverAndPullGates", () =>
{
    var host = new FakeOrchestratorHost();
    host.Player = host.Player with
    {
        CurrentWorldId = 1043,
        CurrentWorldName = "紫水栈桥",
        CurrentTerritoryId = 1188,
        CurrentInstance = 1,
        IsMounted = true,
        IsFlying = true,
        Position = new Vector3(20, 30, 20),
    };
    host.TargetObs = new TargetWorldObservation(true, 4444, "女王蜂", new Vector3(100, 10, 100), false, false, false, 100f, 0);

    var queue = new TargetQueueManager();
    var chat = new ChatPullGateEvaluator();
    var fsm = new HuntOrchestratorFsm(host, queue, chat, new PullGateController(chat));
    var settings = new OrchestratorSettings
    {
        Mode = OperationMode.ATrain,
        AutoDispatchEnabled = true,
        ATrainInstantPullOnArrival = true,
        EnableAutoPartyFinder = false,
        // 故意开启极其严格的纯喊话门控且不发任何喊话 -> 落地开模式必须完全跳过这些门控！
        GateCombinationMode = PullGateCombinationMode.ShoutOnly,
        EnableChatPullGate = true,
    };
    settings.EnsureDefaults();

    var aRank = new HuntTarget
    {
        Name = "女王蜂",
        Rank = HuntRank.A,
        WorldId = 1043,
        WorldName = "紫水栈桥",
        TerritoryId = 1188,
        ZoneName = "克扎玛乌卡湿地",
        Instance = 1,
        WorldPosition = new Vector3(100, 10, 100),
        Source = TargetSource.ATrainChat,
        DiscoveredUtc = host.UtcNow,
    };
    queue.TryEnqueue(aRank, host.UtcNow, settings, out _);

    fsm.Tick(settings); // Idle -> PrepTravel
    fsm.Tick(settings); // PrepTravel -> NavexTransit
    Assert(fsm.State == FsmState.NavexTransit, $"期望 NavexTransit，实际={fsm.State}");

    // 远程飞行接近阶段：发起 Navex 移动
    fsm.Tick(settings);
    Assert(host.NavexMoveCalls == 1 && fsm.State == FsmState.NavexTransit, "远程阶段应正常由 Navex 飞向目标");

    // 飞抵目标 8m 内（未发任何开怪喊话、血量 100%、队友引战=0）-> 跳过 HoverStandby 直接进入 Combat！
    host.Player = host.Player with { Position = new Vector3(100, 10, 106), IsFlying = false };
    fsm.Tick(settings);
    Assert(fsm.State == FsmState.Combat, $"落地开模式飞抵检测到 A 怪应跳过 HoverStandby 直接进 Combat，实际={fsm.State}");

    // 下坐骑 -> 锁定目标 + 自动攻击 + 启动 AEAssist 4！
    fsm.Tick(settings);
    Assert(host.DismountCalls == 1, "落地开进入 Combat 后应立即下坐骑");
    host.Player = host.Player with { IsMounted = false };
    fsm.Tick(settings);
    Assert(host.TargetCalls >= 1 && host.AutoAttackCalls >= 1 && host.AEAssistEnableCalls == 1,
        "下坐骑后应立即锁定 A 怪、触发自动攻击并启动 AEAssist 4");
});

// 24. A 车残血提前报下一只坐标：上一只怪死瞬间角色仍短暂处于 InCombat/IsCasting，绝不发非法传送也不卡死，脱战稳定后丝滑传送下一只！
RunTest("ATrain_LowHpNextStopQueued_WaitsOutOfCombatBeforeTeleport_NoDeadlock", () =>
{
    var host = new FakeOrchestratorHost();
    host.Player = host.Player with
    {
        CurrentWorldId = 1043,
        CurrentWorldName = "紫水栈桥",
        CurrentTerritoryId = 1188,
        CurrentInstance = 1,
        IsMounted = false,
        IsFlying = false,
        InCombat = false,
        Position = new Vector3(100, 10, 103),
    };
    host.TargetObs = new TargetWorldObservation(true, 4444, "第一只A怪", new Vector3(100, 10, 100), false, true, true, 12f, 4);

    var queue = new TargetQueueManager();
    var chat = new ChatPullGateEvaluator();
    var fsm = new HuntOrchestratorFsm(host, queue, chat, new PullGateController(chat));
    var settings = new OrchestratorSettings
    {
        Mode = OperationMode.ATrain,
        AutoDispatchEnabled = true,
        ATrainInstantPullOnArrival = true,
        EnableAutoPartyFinder = false,
    };
    settings.EnsureDefaults();

    var mob1 = new HuntTarget
    {
        EntityId = 4444,
        Name = "第一只A怪",
        Rank = HuntRank.A,
        WorldId = 1043,
        WorldName = "紫水栈桥",
        TerritoryId = 1188,
        Instance = 1,
        WorldPosition = new Vector3(100, 10, 100),
        Source = TargetSource.ATrainChat,
        DiscoveredUtc = host.UtcNow,
    };
    fsm.StartManualTarget(mob1, settings);
    fsm.Tick(settings); // PrepTravel -> NavexTransit
    fsm.Tick(settings); // NavexTransit -> Combat (落地开)
    fsm.Tick(settings); // 启动 AEAssist 4
    host.Player = host.Player with { InCombat = true };
    Assert(fsm.State == FsmState.Combat, "应处于第一只 A 怪战斗态");

    // 1) 第一只 A 怪 12% 血量时，车头提前发了另一张图（遗产之地 1191）的第二只 A 怪坐标！
    var mob2 = new HuntTarget
    {
        Name = "第二只A怪",
        Rank = HuntRank.A,
        WorldId = 1043,
        WorldName = "紫水栈桥",
        TerritoryId = 1191,
        ZoneName = "遗产之地",
        Instance = 1,
        MapCoords = new Vector2(20f, 20f),
        Source = TargetSource.ATrainChat,
        DiscoveredUtc = host.UtcNow,
    };
    Assert(queue.TryEnqueue(mob2, host.UtcNow, settings, out _), "残血期间车头发送的下一只 A 怪应顺利排队");

    // 2) 第一只怪死亡的瞬间，角色仍在战斗态/读条中 (InCombat=true, IsCasting=true)
    host.TargetObs = host.TargetObs with { IsDead = true, HpPercent = 0f };
    host.Player = host.Player with { InCombat = true, IsCasting = true };
    fsm.Tick(settings); // Combat -> PostCombat
    Assert(fsm.State == FsmState.PostCombat, "怪死应进入 PostCombat");

    // 接下来 1.5s 仍处于战斗态 -> PostCombat 必须耐心等待脱战，绝不发起任何非法传送！
    for (var i = 0; i < 15; i++)
    {
        host.AdvanceSeconds(0.1);
        fsm.Tick(settings);
        Assert(fsm.State == FsmState.PostCombat && host.ZoneTeleportCalls == 0,
            $"角色尚未脱战时绝不能提前触发传送（第{i}次 Tick 状态={fsm.State}, 传送次数={host.ZoneTeleportCalls}）");
    }

    // 3) 角色终于脱战 (InCombat=false, IsCasting=false) -> 等满 0.6s 动作锁缓冲 -> 自动出队第二只 A 怪并安全传送遗产之地！
    host.Player = host.Player with { InCombat = false, IsCasting = false };
    host.AdvanceSeconds(0.2);
    fsm.Tick(settings);
    Assert(fsm.State == FsmState.PostCombat && host.ZoneTeleportCalls == 0, "刚脱战 0.2s 仍在动作锁缓冲期，暂不传送");

    host.AdvanceSeconds(0.65);
    fsm.Tick(settings); // PostCombat -> Idle
    Assert(fsm.State == FsmState.Idle, $"脱战稳定后应完成收尾回到 Idle，实际={fsm.State}");

    fsm.Tick(settings); // Idle -> PrepTravel (第二只A怪)
    Assert(fsm.State == FsmState.PrepTravel && fsm.CurrentTarget?.TerritoryId == 1191, "应自动出队车头提前发送的第二只 A 怪");

    fsm.Tick(settings); // 发起安全传送至遗产之地！
    Assert(host.ZoneTeleportCalls == 1, $"脱战后应准确触发 1 次安全传送，实际={host.ZoneTeleportCalls}");
});

// 25. 截图复现回归：车头玩梗提及上一只已死怪名（“一刻也没有为泥人的离去哀悼...伊尔美格 (23.1, 28.7)”）-> 不污染新点位怪名，也不被旧点位死尸误杀寻路！
RunTest("ATrain_ScreenshotRepro_PreviousDeadMobMemeName_DoesNotPoisonOrAbortNextStop", () =>
{
    var worlds = new Dictionary<string, uint>(StringComparer.OrdinalIgnoreCase) { ["银泪湖"] = 1200, ["静语庄园"] = 1106 };
    var t0 = new DateTime(2026, 12, 27, 23, 16, 30, DateTimeKind.Utc);

    var parsed = HuntChatParser.ParseMapLinkMessage(
        "妮米图\uE05D静语庄园",
        "一刻也没有为泥人的离去哀悼，即将到达战场的是...伊尔美格 ( 23.1 , 28.7 )\n群花馆",
        "一刻也没有为泥人的离去哀悼，即将到达战场的是...",
        "\n群花馆",
        isSonarTagged: false,
        territoryId: 816,
        mapId: 492,
        zoneName: "伊尔美格",
        mapCoords: new Vector2(23.1f, 28.7f),
        currentWorldId: 1200,
        currentWorldName: "银泪湖",
        worldNameToId: worlds,
        utcNow: t0,
        exactWorldXZ: new Vector2(450f, 320f),
        bindToCurrentWorldOnly: true,
        knownZoneMobNames: ["泥人", "欧里庇得斯"]);

    Assert(parsed is not null, "解析失败");
    Assert(string.IsNullOrEmpty(parsed!.Target.Name),
        $"A 车玩梗文本绝不能把刚死掉的“泥人”套成新点位怪名，实际={parsed.Target.Name}");
    Assert(parsed.Target.WorldId == 1200, "A 车必须保持当前服银泪湖");

    // 即使旧位置 (0,0,0) 附近还有刚死掉的“泥人”尸体，赶往 (450, 320) 的 NavexTransit 绝不能被误判为“目标已死亡，中止寻路”！
    var host = new FakeOrchestratorHost();
    host.Player = host.Player with { CurrentWorldId = 1200, CurrentWorldName = "银泪湖", CurrentTerritoryId = 816, IsMounted = true, IsFlying = true, Position = new Vector3(0, 10, 0) };
    host.TargetObs = new TargetWorldObservation(true, 9991, "泥人", new Vector3(2, 10, 2), IsDead: true, InCombat: false, HasTarget: false, HpPercent: 0f, PartyMembersEngagingTarget: 0);
    var queue = new TargetQueueManager();
    var chat = new ChatPullGateEvaluator();
    var fsm = new HuntOrchestratorFsm(host, queue, chat, new PullGateController(chat));
    var settings = new OrchestratorSettings { Mode = OperationMode.ATrain, AutoDispatchEnabled = true, EnableSameZoneCloserAetheryteTeleport = false };
    settings.EnsureDefaults();

    parsed.Target.Rank = HuntRank.A;
    Assert(fsm.HandleConductorAnnouncement(parsed.Target, host.UtcNow, settings, 1200, out _), "新点位应入队");
    fsm.Tick(settings); // Idle -> PrepTravel
    fsm.Tick(settings); // PrepTravel -> NavexTransit
    fsm.Tick(settings); // NavexTransit：忽略 500m 外的泥人死尸，正常发起 Navex 飞向 (450, 320)！
    Assert(fsm.State == FsmState.NavexTransit && host.NavexMoveCalls == 1,
        $"旧点位 500m 外的死尸绝不能中止新点位寻路，实际状态={fsm.State}, MoveCalls={host.NavexMoveCalls}");
});

// 26. 截图复现回归：车头喊话+呼喊双发同点位不打断不重复；原坐标没怪/车头改报黑风海立即抢占切换；空点悬停自动超时取消不卡死！
RunTest("ATrain_ScreenshotRepro_DoublePost_And_EmptySpotPreemption_And_InvalidHoverCancel", () =>
{
    var host = new FakeOrchestratorHost();
    host.Player = host.Player with { CurrentWorldId = 1200, CurrentWorldName = "银泪湖", CurrentTerritoryId = 817, IsMounted = true, IsFlying = true, Position = new Vector3(10, 20, 10) };
    host.TargetObs = default; // 模拟点位上并没有怪！

    var queue = new TargetQueueManager();
    var chat = new ChatPullGateEvaluator();
    var fsm = new HuntOrchestratorFsm(host, queue, chat, new PullGateController(chat));
    var settings = new OrchestratorSettings
    {
        Mode = OperationMode.ATrain,
        AutoDispatchEnabled = true,
        ATrainInstantPullOnArrival = true,
        EnableSameZoneCloserAetheryteTeleport = false,
    };
    settings.EnsureDefaults();

    var rakTika1 = new HuntTarget { Rank = HuntRank.A, WorldId = 1200, WorldName = "银泪湖", TerritoryId = 817, ZoneName = "拉凯提卡大森林", MapCoords = new Vector2(25.9f, 24.1f), WorldPosition = new Vector3(100, 10, 100), Source = TargetSource.ATrainChat, DiscoveredUtc = host.UtcNow };
    var rakTika2 = new HuntTarget { Rank = HuntRank.A, WorldId = 1200, WorldName = "银泪湖", TerritoryId = 817, ZoneName = "拉凯提卡大森林", MapCoords = new Vector2(25.9f, 24.1f), WorldPosition = new Vector3(100, 10, 100), Source = TargetSource.ATrainChat, DiscoveredUtc = host.UtcNow };
    var tempest1 = new HuntTarget { Rank = HuntRank.A, WorldId = 1200, WorldName = "银泪湖", TerritoryId = 818, ZoneName = "黑风海", MapCoords = new Vector2(36.2f, 19.6f), Source = TargetSource.ATrainChat, DiscoveredUtc = host.UtcNow };
    var tempest2 = new HuntTarget { Rank = HuntRank.A, WorldId = 1200, WorldName = "银泪湖", TerritoryId = 818, ZoneName = "黑风海", MapCoords = new Vector2(36.2f, 19.6f), Source = TargetSource.ATrainChat, DiscoveredUtc = host.UtcNow };

    // 1) 车头喊话+呼喊双发拉凯提卡 (25.9, 24.1) -> 仅启动一次，第二条静默忽略且队列不积压
    Assert(fsm.HandleConductorAnnouncement(rakTika1, host.UtcNow, settings, 1200, out _), "第一条拉凯提卡应入队");
    fsm.Tick(settings); // Idle -> PrepTravel
    fsm.Tick(settings); // PrepTravel -> NavexTransit
    fsm.Tick(settings); // 启动 Navex 寻路
    Assert(!fsm.HandleConductorAnnouncement(rakTika2, host.UtcNow, settings, 1200, out _), "同点位第二条呼喊应静默忽略");
    Assert(fsm.State == FsmState.NavexTransit && queue.Count == 0, "同点位双发绝不能打断寻路或重复入队");

    // 2) 抵达拉凯提卡空点进入 HoverStandby，但没怪 -> 此时车头播报黑风海 (36.2, 19.6) -> 立刻放弃空点切换前往黑风海！
    host.Player = host.Player with { Position = new Vector3(100, 10 + settings.HoverAltitudeOffset, 100) };
    fsm.Tick(settings);
    Assert(fsm.State == FsmState.HoverStandby, "抵达空点暂入 HoverStandby 等待渲染");

    Assert(fsm.HandleConductorAnnouncement(tempest1, host.UtcNow, settings, 1200, out _), "车头新位置黑风海应立即抢占空点");
    Assert(fsm.State == FsmState.PrepTravel && fsm.CurrentTarget?.TerritoryId == 818,
        $"应立即放弃拉凯提卡空点并切至黑风海 PrepTravel，实际={fsm.State}/{fsm.CurrentTarget?.ZoneName}");
    Assert(!fsm.HandleConductorAnnouncement(tempest2, host.UtcNow, settings, 1200, out _), "黑风海第二条呼喊应静默忽略");

    // 3) 即使车头没有再报新点位，抵达一个无怪空点后也不会卡 180s：落地开模式 8s 自动取消无效悬停返回 Idle！
    host.Player = host.Player with { CurrentTerritoryId = 818, Position = new Vector3(100, 10 + settings.HoverAltitudeOffset, 100) };
    fsm.CurrentTarget!.WorldPosition = new Vector3(100, 10, 100);
    fsm.Tick(settings); // PrepTravel -> NavexTransit
    fsm.Tick(settings); // NavexTransit -> HoverStandby (空点)
    Assert(fsm.State == FsmState.HoverStandby, "进入空点观测");
    host.AdvanceSeconds(8.5);
    fsm.Tick(settings);
    Assert(fsm.State == FsmState.Idle, $"空点超过 8s 仍无目标渲染应自动取消无效悬停回 Idle，实际={fsm.State}");
});

// 27. 截图复现回归：车头纯文本跨区集结指令（“即将前往下一片战场——伊修加德” + “请自行跨服前往—— 雷克兰德-奥斯塔尔严命城大水晶处等待”）
// 仅在设定 A/S 车头后生效；跨区落地后自动传送指定大水晶，完成后安全回到 Idle 待命！
RunTest("ConductorRelocateCommand_RequiresConfiguredConductor_CrossesAndTeleportsToRallyAetheryte", () =>
{
    var worlds = new Dictionary<string, uint>(StringComparer.OrdinalIgnoreCase)
    {
        ["紫水栈桥"] = 1043,
        ["伊修加德"] = 1186,
        ["银泪湖"] = 1200,
    };

    var settings = new OrchestratorSettings
    {
        Mode = OperationMode.ATrain,
        AutoDispatchEnabled = true,
        EnableConductorWorldTransferCommands = true,
        AllowCrossDcForConductorRelocate = true,
        CrossDataCenterPolicy = CrossDataCenterPolicy.Disabled, // 普通 A 车默认禁止跨区，但车头显式集结指令应允许跨区！
        AllowedCrossDataCenters = CnDataCenterFlags.All,
        ATrainConductorNames = "", // 先故意不设车头！
    };
    settings.EnsureDefaults();

    // 1) 解析截图原话第一句 + 第二句
    var ok1 = HuntChatParser.TryParseConductorRelocateCommand(
        "即将前往下一片战场——伊修加德",
        worlds, settings, out var cmd1);
    Assert(ok1 && cmd1 is not null && cmd1.WorldId == 1186 && cmd1.WorldName == "伊修加德" && cmd1.TerritoryId == 0,
        $"第一句应解析为目标服务器 伊修加德(1186)，实际={cmd1}");

    var ok2 = HuntChatParser.TryParseConductorRelocateCommand(
        "请自行跨服前往—— 雷克兰德-奥斯塔尔严命城大水晶处等待，预计等待2-3分钟。",
        worlds, settings, out var cmd2);
    Assert(ok2 && cmd2 is not null && cmd2.WorldId == 0 && cmd2.TerritoryId == 813 && cmd2.ZoneName == "雷克兰德" && cmd2.PreferredAetheryteName == "奥斯塔尔严命城",
        $"第二句应解析为 雷克兰德(813) + 奥斯塔尔严命城，实际={cmd2}");

    // 2) 未设定车头时必须严格拦截不生效！
    var host = new FakeOrchestratorHost();
    host.Player = host.Player with { CurrentWorldId = 1043, CurrentWorldName = "紫水栈桥", CurrentTerritoryId = 818, PartySize = 4 };
    var queue = new TargetQueueManager();
    var chat = new ChatPullGateEvaluator();
    var fsm = new HuntOrchestratorFsm(host, queue, chat, new PullGateController(chat));

    Assert(!fsm.HandleConductorRelocateCommand(cmd1!, host.UtcNow, settings, 1043, "紫水栈桥", 0, out var noCondReason) && noCondReason.Contains("未设定"),
        $"未设定 A/S 车头时绝不能执行跨区集结指令，实际={noCondReason}");
    Assert(fsm.State == FsmState.Idle && host.WorldTravelCalls == 0, "未设定车头时应保持 Idle");

    // 3) 设定车头“妮米图”后：第一句立即启动跨大区前往伊修加德；第二句自动合并集结水晶“雷克兰德-奥斯塔尔严命城”！
    settings.ATrainConductorNames = "妮米图";
    Assert(fsm.HandleConductorRelocateCommand(cmd1!, host.UtcNow, settings, 1043, "紫水栈桥", 0, out _), "设定车头后第一句应立即启动跨区集结");
    Assert(fsm.State == FsmState.PrepTravel && fsm.CurrentTarget is { IsTravelOnly: true, WorldId: 1186 },
        $"应立即进入 PrepTravel 跨区至伊修加德，实际={fsm.State}/{fsm.CurrentTarget?.DisplayTitle}");

    Assert(fsm.HandleConductorRelocateCommand(cmd2!, host.UtcNow, settings, 1043, "紫水栈桥", 490, out _), "第二句应自动合并集结大水晶");
    Assert(fsm.CurrentTarget!.TerritoryId == 813 && fsm.CurrentTarget.PreferredAetheryteName == "奥斯塔尔严命城",
        $"合并后应带上雷克兰德与奥斯塔尔严命城，实际={fsm.CurrentTarget.DisplayTitle}");

    // 4) 跨大区前强制退队 -> 调用 Lifestream 跨大区至伊修加德 -> 落地后等待 1.5s -> 传送至指定大水晶“奥斯塔尔严命城” -> 抵达雷克兰德后直接回 Idle 待命（绝不进 NavexTransit）！
    fsm.Tick(settings); // 退队
    Assert(host.LeavePartyCalls == 1, "跨大区前应先自动退队");
    host.Player = host.Player with { PartySize = 1 };
    fsm.Tick(settings); // 跨区去伊修加德
    Assert(host.WorldTravelCalls == 1, "应调用 Lifestream 跨大区至伊修加德");

    host.AdvanceSeconds(35);
    host.Player = host.Player with { CurrentWorldId = 1186, CurrentWorldName = "伊修加德", CurrentTerritoryId = 132 };
    fsm.Tick(settings); // 落地稳定 1.5s
    host.AdvanceSeconds(1.6);
    fsm.Tick(settings); // 传送至雷克兰德-奥斯塔尔严命城！
    Assert(host.ZoneTeleportCalls == 1 && host.LastPreferredAetheryteName == "奥斯塔尔严命城",
        $"落地伊修加德后应精准传送至“奥斯塔尔严命城”，实际传送次数={host.ZoneTeleportCalls}, 水晶={host.LastPreferredAetheryteName}");

    host.Player = host.Player with { CurrentTerritoryId = 813 };
    fsm.Tick(settings); // 抵达雷克兰德大水晶 -> 纯集结任务完成，安全回到 Idle 等车头下一步！
    Assert(fsm.State == FsmState.Idle && host.NavexMoveCalls == 0,
        $"抵达集结大水晶后应直接回到 Idle 待命而不触发 Navex 寻路，实际={fsm.State}");
});

Console.WriteLine($"测试完成：通过 {passed} 项，失败 {failed} 项。");
return failed == 0 ? 0 : 1;

sealed class FakeOrchestratorHost : IOrchestratorHost
{
    public DateTime UtcNow { get; private set; } = new(2026, 12, 27, 10, 0, 0, DateTimeKind.Utc);
    public PlayerObservation Player { get; set; } = new(
        IsLoggedIn: true, IsReady: true, IsDead: false, InCombat: false,
        IsMounted: false, IsFlying: false, IsBetweenAreas: false, IsCasting: false,
        CurrentWorldId: 1043, CurrentWorldName: "紫水栈桥",
        CurrentTerritoryId: 1188, CurrentMapId: 858, CurrentInstance: 1,
        PartySize: 1, Position: Vector3.Zero);

    public TargetWorldObservation TargetObs { get; set; }
    public HuntTarget? NearbyMob { get; set; }
    public PartyFinderJoinStatus PfNextStatus { get; set; } = PartyFinderJoinStatus.Searching;

    public int LeavePartyCalls { get; private set; }
    public int WorldTravelCalls { get; private set; }
    public int ZoneTeleportCalls { get; private set; }
    public string? LastPreferredAetheryteName { get; private set; }
    public int FailNextZoneTeleports { get; set; }
    public int MountCalls { get; private set; }
    public int DismountCalls { get; private set; }
    public int NavexMoveCalls { get; private set; }
    public int NavexStopCalls { get; private set; }
    public int TargetCalls { get; private set; }
    public int AutoAttackCalls { get; private set; }
    public int AEAssistEnableCalls { get; private set; }

    public bool IsLifestreamAvailable => true;
    public bool IsLifestreamBusy { get; set; }
    public bool IsNavexAvailable => true;
    public bool IsNavexReady => true;
    public bool FlightReady { get; set; } = true;
    public bool IsNavexFlightReady => FlightReady;
    public bool SimulateAsyncPlanningDelay { get; set; }
    public bool IsNavexMoving { get; set; }
    public bool IsAEAssistAvailable => true;
    public bool IsAEAssistActive { get; private set; }

    public void AdvanceSeconds(double sec) => UtcNow = UtcNow.AddSeconds(sec);
    public PlayerObservation ObservePlayer() => Player;
    public TargetWorldObservation ObserveTarget(HuntTarget target) => TargetObs;
    public HuntTarget? FindNearbyAliveHuntMob(float maxDistanceMeters, OrchestratorSettings settings) => NearbyMob;

    public bool TryStartWorldTravel(uint worldId, string worldName, bool allowCrossDataCenter, out string error) { WorldTravelCalls++; error = ""; return true; }
    public bool TryTeleportToZoneNearestAetheryte(uint territoryId, Vector2 mapCoords, out string error, string? preferredAetheryteName = null)
    {
        ZoneTeleportCalls++;
        LastPreferredAetheryteName = preferredAetheryteName;
        if (FailNextZoneTeleports > 0)
        {
            FailNextZoneTeleports--;
            error = "Lifestream.Teleport(108) 返回 false";
            return false;
        }
        error = "";
        return true;
    }
    public bool TryTeleportToCloserAetheryteInSameZone(uint territoryId, Vector3 playerWorldPos, Vector2 targetMapCoords, float minAdvantageCoords, out string detail) { detail = ""; return false; }
    public bool TryChangeInstance(uint instance, out string error) { error = ""; return true; }
    public void AbortLifestream() => IsLifestreamBusy = false;

    public void LeaveParty() => LeavePartyCalls++;
    public void TryMount(uint mountId) => MountCalls++;
    public void TryDismount() => DismountCalls++;
    public void TryJumpTakeOff() { }
    public bool TryTargetEntity(ulong entityId) { TargetCalls++; return true; }
    public void TryStartAutoAttack() => AutoAttackCalls++;
    public void ApplySoloFallbackPrep(OrchestratorSettings settings) { }

    public void BeginPartyFinderJoin(HuntTarget target, OrchestratorSettings settings) { }
    public PartyFinderJoinStatus PollPartyFinderJoin(HuntTarget target, OrchestratorSettings settings, out string statusDetail)
    {
        statusDetail = PfNextStatus.ToString();
        return PfNextStatus;
    }
    public void CancelPartyFinderJoin() { }

    public Vector3? ResolveTargetToWorld(HuntTarget target) => new(100, 10, 100);
    public Vector3? QueryNearestFlightPoint(Vector3 point) => point;
    public Vector3? QueryNearestGroundPoint(Vector3 point) => point;
    public bool TryNavexMoveTo(Vector3 destination, bool fly, float tolerance, out string error)
    {
        NavexMoveCalls++;
        IsNavexMoving = !SimulateAsyncPlanningDelay;
        error = "";
        return true;
    }
    public void StopNavex()
    {
        NavexStopCalls++;
        IsNavexMoving = false;
    }

    public bool TryEnableAEAssist(OrchestratorSettings settings, out string error)
    {
        AEAssistEnableCalls++;
        IsAEAssistActive = true;
        error = "";
        return true;
    }
    public void DisableAEAssist(OrchestratorSettings settings, bool useNoCastingLock) => IsAEAssistActive = false;
}
