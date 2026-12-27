using System.Numerics;
using HuntOrchestrator.Core.Gates;
using HuntOrchestrator.Core.Models;
using HuntOrchestrator.Core.Queue;

namespace HuntOrchestrator.Core.Fsm;

/// <summary>
/// A/S 级狩猎总控有限状态机（FSM）：
/// Idle -> PrepTravel -> PartyFinderJoin -> NavexTransit -> HoverStandby -> Combat -> PostCombat -> Idle
/// 严格保证单一控制权（Lifestream / Navex / AEAssist 4 互斥）、每阶段独立超时、卡死检测与紧急停止复位。
/// </summary>
public sealed class HuntOrchestratorFsm
{
    private const int MaxLogCount = 300;
    private const int MaxKillCount = 100;

    private readonly IOrchestratorHost _host;
    private readonly TargetQueueManager _queue;
    private readonly ChatPullGateEvaluator _chatGate;
    private readonly PullGateController _pullGate;
    private readonly object _logLock = new();
    private readonly List<FsmLogEntry> _logs = new(MaxLogCount);
    private readonly List<KillRecord> _kills = new(MaxKillCount);

    public FsmState State { get; private set; } = FsmState.Idle;
    public ControlOwner ActiveControlOwner { get; private set; } = ControlOwner.None;
    public HuntTarget? CurrentTarget { get; private set; }
    public PullGateEvaluation? LastGateEvaluation { get; private set; }
    public string StatusSummary { get; private set; } = "空闲待命";
    public DateTime StateEnteredUtc { get; private set; } = DateTime.UtcNow;

    // 阶段内部状态
    private bool _travelWorldRequested;
    private DateTime _nextWorldTravelAttemptUtc;
    private bool _travelIsCrossDc;
    private bool _travelZoneRequested;
    private int _zoneTeleportRetryCount;
    private DateTime _nextZoneTeleportAttemptUtc;
    private bool _sameZoneTeleportChecked;
    private bool _travelInstanceRequested;
    private int _instanceRetryCount;
    private DateTime _nextInstanceRetryUtc;
    private DateTime _nextLeavePartyAttemptUtc;
    private DateTime _crossDcGraceStartedUtc;

    private bool _pfStarted;
    private bool _pfCompletedForCurrentTarget;

    private bool _transitMoveIssued;
    private DateTime _transitMoveIssuedUtc;
    private bool _transitRefinedToEntity;
    private Vector3 _transitDestination;
    private int _transitRetryCount;
    private DateTime _lastMountAttemptUtc;
    private DateTime _lastJumpAttemptUtc;
    private Vector3 _stuckAnchorPos;
    private DateTime _stuckAnchorUtc;

    private bool _combatLandingIssued;
    private bool _combatAEAssistStarted;
    private int _combatEnableAttempts;
    private DateTime _nextCombatEnableAttemptUtc;
    private DateTime _nextTargetRelockUtc;
    private DateTime _combatTargetMissingSinceUtc;
    private bool _combatSawInCombat;
    private DateTime _outOfCombatSinceUtc;
    private DateTime _lastDismountAttemptUtc;
    private string _engageReason = string.Empty;

    private bool _postCombatKillRecorded;
    private bool _postCombatSawInCombat;
    private DateTime _postCombatOutOfCombatUtc;
    private bool _prepSawInCombat;
    private DateTime _prepOutOfCombatUtc;
    private HuntExpansionTier _lastCompletedTier = HuntExpansionTier.Unknown;
    private ulong _idleObservedMobEntityId;
    private DateTime _idleObservedSinceUtc;

    public HuntOrchestratorFsm(
        IOrchestratorHost host,
        TargetQueueManager queue,
        ChatPullGateEvaluator chatGate,
        PullGateController pullGate)
    {
        _host = host;
        _queue = queue;
        _chatGate = chatGate;
        _pullGate = pullGate;
    }

    public IReadOnlyList<FsmLogEntry> GetLogsSnapshot()
    {
        lock (_logLock) return _logs.ToArray();
    }

    public IReadOnlyList<KillRecord> GetKillsSnapshot()
    {
        lock (_logLock) return _kills.ToArray();
    }

    public void ClearLogs()
    {
        lock (_logLock) _logs.Clear();
    }

    public void LogExternal(string level, string message) => Log(level, message);

    /// <summary>
    /// 统一处理 A/S 车车头的新点位播报：
    /// 1) 若车头在喊话+呼喊连续双发与 CurrentTarget 相同的点位，静默忽略，不打断当前寻路/传送，也不重复入队；
    /// 2) 若当前正在赶路（PrepTravel/PartyFinderJoin/NavexTransit）或处于“空点悬停”（HoverStandby 且未渲染到存活怪），
    ///    车头播报了【新点位】（例如原坐标没怪/换图），立即抢占放弃旧空点并切换前往新点位；
    /// 3) 若当前正在 Combat / PostCombat（车头在当前怪残血时提前发下一只），正常入队排队，等当前怪打完脱战后自动衔接！
    /// </summary>
    public bool HandleConductorAnnouncement(HuntTarget target, DateTime utcNow, OrchestratorSettings settings, uint currentWorldId, out string reason)
    {
        if (CurrentTarget is not null && State != FsmState.Idle)
        {
            // 1) 与当前正在执行的目标是同一个点位（常见：车头同时在喊话+呼喊双发相同坐标）
            if (TargetQueueManager.IsSameLocationTarget(CurrentTarget, target))
            {
                if (CurrentTarget.Instance == 0 && target.Instance > 0)
                    CurrentTarget.Instance = target.Instance;
                reason = "与当前执行目标同点位（车头双发重复报点），已保持当前流程";
                return false;
            }

            // 2) 非战斗态且尚未在旧点位发现存活怪时，车头播报了全新位置 -> 立即抢占切换至最新点位（不卡在空点！）
            var canPreempt = State is FsmState.PrepTravel or FsmState.PartyFinderJoin or FsmState.NavexTransit;
            if (State == FsmState.HoverStandby)
            {
                var curObs = _host.ObserveTarget(CurrentTarget);
                if (!curObs.FoundInObjectTable || curObs.IsDead)
                    canPreempt = true;
            }

            if (canPreempt && settings.AutoDispatchEnabled && settings.Mode != OperationMode.MonitorOnly)
            {
                // 先通过队列合法性校验（SS前置/跨大区白名单/7S过滤等）
                if (!_queue.TryEnqueue(target, utcNow, settings, out var checkReason, currentWorldId))
                {
                    reason = checkReason;
                    return false;
                }

                // A 车模式直接切最新点位；S 车模式仅在非跨区或允许跨区时切
                var isCrossDc = target.WorldId != 0 && currentWorldId != 0 &&
                                !Parsing.CnWorldCatalog.IsSameDataCenter(currentWorldId, target.WorldId, null, target.WorldName);
                if (!isCrossDc || settings.CrossDataCenterPolicy != CrossDataCenterPolicy.Disabled)
                {
                    _queue.RemoveById(target.Id);
                    var oldTitle = CurrentTarget.DisplayTitle;
                    ReleaseAllControl(settings, $"车头更新新点位 {target.DisplayTitle}");
                    CurrentTarget = target;
                    _chatGate.ResetPullWindow(utcNow);
                    ResetPerTargetFlags();
                    reason = $"已切换至车头最新点位（替代原空点/旧点 {oldTitle}）";
                    Log("INFO", $"车头播报新点位 {target.DisplayTitle}，立即放弃原未接战目标 {oldTitle} 并切换前往");
                    TransitionTo(FsmState.PrepTravel, $"切换至车头新点位：{target.DisplayTitle}", utcNow);
                    return true;
                }

                reason = "已入队（等待当前步骤完成）";
                return true;
            }
        }

        return _queue.TryEnqueue(target, utcNow, settings, out reason, currentWorldId);
    }

    /// <summary>
    /// 处理车头纯文本跨服/跨区集结指令（仅限已配置 A/S 车头时生效）：
    /// - 第一句（如“即将前往下一片战场——伊修加德”）：生成 IsTravelOnly 跨区任务，战斗中排队、非战斗中立刻跨区；
    /// - 第二句（如“请自行跨服前往——雷克兰德-奥斯塔尔严命城大水晶处等待”）：自动合并到正在执行或排队中的跨区任务上，
    ///   落地目标服后再自动传到指定集结大水晶并返回 Idle 待命。
    /// </summary>
    public bool HandleConductorRelocateCommand(
        Parsing.ConductorRelocateParseResult cmd,
        DateTime utcNow,
        OrchestratorSettings settings,
        uint currentWorldId,
        string currentWorldName,
        uint mapId,
        out string reason)
    {
        if (!settings.EnableConductorWorldTransferCommands)
        {
            reason = "车头跨区集结指令开关未启用";
            return false;
        }

        // 严格硬门控：仅限已设定 A 或 S 车头后才生效！
        var hasConfiguredConductor = settings.Mode switch
        {
            OperationMode.ATrain => settings.ParsedConductorNames.Count > 0,
            OperationMode.SRank => settings.EnableSRankConductorMode && settings.EffectiveConductorNames.Count > 0,
            _ => false,
        };
        if (!hasConfiguredConductor)
        {
            reason = "未设定 A/S 车头，已忽略纯文本跨区集结发言";
            return false;
        }

        var hasWorld = cmd.WorldId != 0 || !string.IsNullOrWhiteSpace(cmd.WorldName);
        var hasRally = cmd.TerritoryId != 0 || !string.IsNullOrWhiteSpace(cmd.PreferredAetheryteName);

        // 情况 A：仅包含集结地图/大水晶（无服务器名，如第二句“请自行跨服前往——雷克兰德-奥斯塔尔严命城大水晶处等待”）
        if (!hasWorld && hasRally)
        {
            if (CurrentTarget is { IsTravelOnly: true })
            {
                if (cmd.TerritoryId != 0) CurrentTarget.TerritoryId = cmd.TerritoryId;
                if (!string.IsNullOrWhiteSpace(cmd.ZoneName)) CurrentTarget.ZoneName = cmd.ZoneName;
                if (mapId != 0) CurrentTarget.MapId = mapId;
                if (!string.IsNullOrWhiteSpace(cmd.PreferredAetheryteName)) CurrentTarget.PreferredAetheryteName = cmd.PreferredAetheryteName;
                reason = $"已将集结水晶补充至当前跨区任务：{CurrentTarget.DisplayTitle}";
                Log("INFO", reason);
                return true;
            }

            if (_queue.TryAttachRallyPointToQueuedRelocate(cmd.TerritoryId, cmd.ZoneName, cmd.PreferredAetheryteName, out var merged) && merged is not null)
            {
                if (mapId != 0) merged.MapId = mapId;
                reason = $"已将集结水晶合并至排队中的跨区任务：{merged.DisplayTitle}";
                Log("INFO", reason);
                return true;
            }
        }

        var relocateTarget = new HuntTarget
        {
            IsTravelOnly = true,
            Rank = settings.Mode == OperationMode.SRank ? HuntRank.S : HuntRank.A,
            WorldId = hasWorld ? cmd.WorldId : currentWorldId,
            WorldName = hasWorld ? cmd.WorldName : currentWorldName,
            TerritoryId = cmd.TerritoryId,
            MapId = mapId,
            ZoneName = cmd.ZoneName,
            PreferredAetheryteName = cmd.PreferredAetheryteName,
            Source = TargetSource.ConductorRelocate,
            Reporter = "ConductorRelocate",
            DiscoveredUtc = utcNow,
        };

        // 若已在执行相同的跨区集结任务（如喊话+呼喊双发），仅合并补充信息不重复打断
        if (CurrentTarget is { IsTravelOnly: true } && State != FsmState.Idle)
        {
            var sameTargetWorld =
                (CurrentTarget.WorldId != 0 && relocateTarget.WorldId != 0 && CurrentTarget.WorldId == relocateTarget.WorldId) ||
                (!string.IsNullOrWhiteSpace(CurrentTarget.WorldName) &&
                 string.Equals(CurrentTarget.WorldName, relocateTarget.WorldName, StringComparison.OrdinalIgnoreCase));
            if (sameTargetWorld)
            {
                if (relocateTarget.TerritoryId != 0) CurrentTarget.TerritoryId = relocateTarget.TerritoryId;
                if (!string.IsNullOrWhiteSpace(relocateTarget.ZoneName)) CurrentTarget.ZoneName = relocateTarget.ZoneName;
                if (!string.IsNullOrWhiteSpace(relocateTarget.PreferredAetheryteName)) CurrentTarget.PreferredAetheryteName = relocateTarget.PreferredAetheryteName;
                reason = "与当前跨区集结目标相同（重复报点），已保持执行";
                return false;
            }
        }

        // 大区白名单与跨区权限预检
        var isCrossDc = relocateTarget.WorldId != 0 && currentWorldId != 0 &&
                        !Parsing.CnWorldCatalog.IsSameDataCenter(currentWorldId, relocateTarget.WorldId, currentWorldName, relocateTarget.WorldName);
        if (isCrossDc)
        {
            if (!settings.AllowCrossDcForConductorRelocate && settings.CrossDataCenterPolicy == CrossDataCenterPolicy.Disabled)
            {
                reason = $"已拦截车头跨大区集结指令 ({relocateTarget.WorldName}，未开启允许跨大区)";
                return false;
            }

            if (!Parsing.CnWorldCatalog.IsAllowedCrossDataCenterTarget(currentWorldId, relocateTarget.WorldId, settings.AllowedCrossDataCenters, relocateTarget.WorldName))
            {
                var dcName = Parsing.CnWorldCatalog.ResolveDataCenter(relocateTarget.WorldId, relocateTarget.WorldName);
                reason = $"已拦截车头跨大区集结指令：大区 ({dcName}/{relocateTarget.WorldName}) 不在白名单中";
                return false;
            }
        }

        // 正在战斗/收尾时不打断当前战斗，直接入队等怪死脱战后立即跨区！
        if (State is FsmState.Combat or FsmState.PostCombat)
        {
            return _queue.TryEnqueue(relocateTarget, utcNow, settings, out reason, currentWorldId);
        }

        // 非战斗态（空闲/赶路中/空点悬停）：立刻启动跨区集结！
        if (settings.AutoDispatchEnabled && settings.Mode != OperationMode.MonitorOnly)
        {
            ReleaseAllControl(settings, $"执行车头跨区集结指令 {relocateTarget.DisplayTitle}");
            CurrentTarget = relocateTarget;
            _chatGate.ResetPullWindow(utcNow);
            ResetPerTargetFlags();
            reason = $"已立即启动跨区集结：{relocateTarget.DisplayTitle}（命中词：{cmd.MatchedKeyword}）";
            Log("INFO", reason);
            TransitionTo(FsmState.PrepTravel, $"车头跨区集结：{relocateTarget.DisplayTitle}", utcNow);
            return true;
        }

        return _queue.TryEnqueue(relocateTarget, utcNow, settings, out reason, currentWorldId);
    }

    public bool StartManualTarget(HuntTarget target, OrchestratorSettings settings)
    {
        var ssKind = target.SSEntityKind != Parsing.SSEntityKind.NotSS
            ? target.SSEntityKind
            : Parsing.SSCatalog.Classify(target.MobNameId, target.Name, null, target.Rank);
        if (settings.IgnoreSSMinions && ssKind == Parsing.SSEntityKind.SSMinion)
        {
            Log("WARN", $"已阻止执行 SS 前置目标：{target.DisplayTitle}（等待 SS 本体生成）");
            return false;
        }

        var now = _host.UtcNow;
        ReleaseAllControl(settings, "切换至手动目标");
        CurrentTarget = target;
        _chatGate.ResetPullWindow(now);
        ResetPerTargetFlags();
        Log("INFO", $"手动启动目标：{target.DisplayTitle}");
        TransitionTo(FsmState.PrepTravel, $"手动启动目标 {target.DisplayTitle}", now);
        return true;
    }

    public void SkipCurrentTarget(OrchestratorSettings settings, string reason = "用户跳过当前目标")
    {
        var now = _host.UtcNow;
        Log("WARN", reason);
        ReleaseAllControl(settings, reason);
        CurrentTarget = null;
        LastGateEvaluation = null;
        TransitionTo(FsmState.Idle, reason, now);
    }

    public void EmergencyStop(OrchestratorSettings settings, string reason = "触发全局紧急停止")
    {
        var now = _host.UtcNow;
        settings.AutoDispatchEnabled = false;
        Log("ERROR", $"[紧急停止] {reason}");
        ReleaseAllControl(settings, reason);
        CurrentTarget = null;
        LastGateEvaluation = null;
        TransitionTo(FsmState.Idle, $"已紧急停止：{reason}", now);
    }

    public void NotifyKillReport(uint worldId, uint territoryId, uint instance, string? mobName, OrchestratorSettings settings)
    {
        _queue.MarkKilled(worldId, territoryId, instance, mobName, out _);

        if (!settings.CancelCurrentOnKillReport || CurrentTarget is null || State == FsmState.Idle || State == FsmState.PostCombat)
            return;

        if (TargetQueueManager.MatchesTarget(CurrentTarget, worldId, territoryId, instance, mobName))
        {
            CurrentTarget.IsKilled = true;
            var msg = $"收到击杀播报，中止当前目标：{CurrentTarget.DisplayTitle}";
            Log("WARN", msg);
            if (State == FsmState.Combat)
            {
                ReleaseAllControl(settings, msg);
                TransitionTo(FsmState.PostCombat, msg, _host.UtcNow);
            }
            else
            {
                ReleaseAllControl(settings, msg);
                CurrentTarget = null;
                LastGateEvaluation = null;
                TransitionTo(FsmState.Idle, msg, _host.UtcNow);
            }
        }
    }

    public void Tick(OrchestratorSettings settings)
    {
        settings.EnsureDefaults();
        var now = _host.UtcNow;
        var player = _host.ObservePlayer();

        if (!player.IsLoggedIn || !player.IsReady)
        {
            if (State == FsmState.PrepTravel && CurrentTarget is not null && _travelIsCrossDc)
            {
                if ((now - StateEnteredUtc).TotalSeconds > settings.CrossDcTravelTimeoutSeconds)
                {
                    AbortToIdle(settings, $"跨大区传送超时（>{settings.CrossDcTravelTimeoutSeconds}s），放弃目标 {CurrentTarget.DisplayTitle}", now);
                    return;
                }

                var dcName = Parsing.CnWorldCatalog.ResolveDataCenter(CurrentTarget.WorldId, CurrentTarget.WorldName);
                if (_host.IsLifestreamBusy)
                {
                    ActiveControlOwner = ControlOwner.Lifestream;
                    StatusSummary = $"Lifestream 跨大区登出/选人/重连前往 [{dcName}] {CurrentTarget.WorldName} 中...";
                }
                else
                {
                    StatusSummary = $"跨大区切区加载中（等待角色进入 [{dcName}] {CurrentTarget.WorldName}）...";
                }
                return;
            }

            if (State != FsmState.Idle)
            {
                StatusSummary = "等待角色/地图加载完成...";
            }
            return;
        }

        switch (State)
        {
            case FsmState.Idle:
                TickIdle(now, player, settings);
                break;
            case FsmState.PrepTravel:
                TickPrepTravel(now, player, settings);
                break;
            case FsmState.PartyFinderJoin:
                TickPartyFinderJoin(now, player, settings);
                break;
            case FsmState.NavexTransit:
                TickNavexTransit(now, player, settings);
                break;
            case FsmState.HoverStandby:
                TickHoverStandby(now, player, settings);
                break;
            case FsmState.Combat:
                TickCombat(now, player, settings);
                break;
            case FsmState.PostCombat:
                TickPostCombat(now, player, settings);
                break;
        }
    }

    private void TickIdle(DateTime now, PlayerObservation player, OrchestratorSettings settings)
    {
        _queue.PruneExpired(now, settings);
        ActiveControlOwner = ControlOwner.None;

        if (settings.Mode == OperationMode.MonitorOnly)
        {
            StatusSummary = "仅监控模式（不自动执行调度）";
            return;
        }

        if (!settings.AutoDispatchEnabled)
        {
            StatusSummary = $"空闲待命（队列 {_queue.Count} 个目标，自动调度已暂停）";
            return;
        }

        HuntTarget? next;
        string? crossDcGraceSummary = null;

        if (settings.Mode == OperationMode.SRank &&
            settings.CrossDataCenterPolicy == CrossDataCenterPolicy.AfterCurrentDcExhausted)
        {
            if (_queue.HasCurrentDataCenterEligibleTarget(player.CurrentWorldId, now, settings))
            {
                _crossDcGraceStartedUtc = DateTime.MinValue;
                next = _queue.DequeueNext(now, settings, player.CurrentWorldId, player.CurrentTerritoryId, _lastCompletedTier, allowCrossDataCenterNow: false);
            }
            else
            {
                var crossCandidate = _queue.PeekNextCrossDataCenterCandidate(player.CurrentWorldId, now, settings);
                // S 车车头显式发出的跨区目标（TargetSource.ATrainChat）无需再等待吃完宽限，立刻执行跨区；后台 Sonar 目标则执行宽限确认
                var needsGrace = crossCandidate is not null &&
                                 crossCandidate.Source != TargetSource.ATrainChat &&
                                 settings.CrossDcExhaustionGraceSeconds > 0;
                if (needsGrace && crossCandidate is not null)
                {
                    if (_crossDcGraceStartedUtc == DateTime.MinValue)
                    {
                        _crossDcGraceStartedUtc = now;
                        var dcName = Parsing.CnWorldCatalog.ResolveDataCenter(crossCandidate.WorldId);
                        Log("INFO", $"本大区指定等级已吃完，进入 {settings.CrossDcExhaustionGraceSeconds}s 确认宽限，随后跨大区前往 [{dcName}] {crossCandidate.DisplayTitle}");
                    }

                    var elapsed = (now - _crossDcGraceStartedUtc).TotalSeconds;
                    if (elapsed < settings.CrossDcExhaustionGraceSeconds)
                    {
                        var remain = Math.Max(0.1, settings.CrossDcExhaustionGraceSeconds - elapsed);
                        var dcName = Parsing.CnWorldCatalog.ResolveDataCenter(crossCandidate.WorldId);
                        crossDcGraceSummary = $"本大区指定等级已吃完，{remain:F1}s 后跨大区前往 [{dcName}] {crossCandidate.DisplayTitle}（期间有本区新刷将自动取消跨区）";
                        next = null;
                    }
                    else
                    {
                        _crossDcGraceStartedUtc = DateTime.MinValue;
                        next = _queue.DequeueNext(now, settings, player.CurrentWorldId, player.CurrentTerritoryId, _lastCompletedTier, allowCrossDataCenterNow: true);
                    }
                }
                else
                {
                    _crossDcGraceStartedUtc = DateTime.MinValue;
                    next = _queue.DequeueNext(now, settings, player.CurrentWorldId, player.CurrentTerritoryId, _lastCompletedTier, allowCrossDataCenterNow: true);
                }
            }
        }
        else
        {
            _crossDcGraceStartedUtc = DateTime.MinValue;
            next = _queue.DequeueNext(now, settings, player.CurrentWorldId, player.CurrentTerritoryId, _lastCompletedTier, allowCrossDataCenterNow: true);
        }

        if (next is null)
        {
            // 现场待命自动接战：玩家已身处存活恶名精英附近（例如手动飞到 A/S 怪旁等车头倒数），
            // 直接实时评估防抢开门控，倒数结束或门控放行立刻接战启动 AEAssist 4！
            if (settings.AutoEngageNearbyHuntInIdle && !player.IsDead && !player.IsBetweenAreas)
            {
                var nearby = _host.FindNearbyAliveHuntMob(65f, settings);
                if (nearby is not null)
                {
                    if (_idleObservedMobEntityId != nearby.EntityId)
                    {
                        _idleObservedMobEntityId = nearby.EntityId;
                        _idleObservedSinceUtc = now;
                        _chatGate.ResetPullWindow(now.AddSeconds(-settings.ChatPullPreHoverGraceSeconds));
                    }

                    var obs = _host.ObserveTarget(nearby);
                    var snap = new TargetCombatSnapshot(
                        obs.FoundInObjectTable, obs.IsDead, obs.EntityId,
                        obs.InCombat, obs.HasTarget, obs.HpPercent, obs.PartyMembersEngagingTarget);
                    var eval = _pullGate.Evaluate(now, _idleObservedSinceUtc, snap, settings);
                    LastGateEvaluation = eval;
                    StatusSummary = crossDcGraceSummary is not null
                        ? $"{crossDcGraceSummary} | 附近发现 {nearby.DisplayTitle}"
                        : $"附近发现 {nearby.DisplayTitle} | {eval.SummaryReason}";

                    if (eval.ShouldEngage)
                    {
                        _crossDcGraceStartedUtc = DateTime.MinValue;
                        CurrentTarget = nearby;
                        ResetPerTargetFlags();
                        _engageReason = eval.SummaryReason;
                        Log("INFO", $"空闲态附近目标门控放行，直接接战：{nearby.DisplayTitle}（{eval.SummaryReason}）");
                        TransitionTo(FsmState.Combat, $"附近目标门控放行：{eval.SummaryReason}", now);
                    }
                    return;
                }
            }

            _idleObservedMobEntityId = 0;
            LastGateEvaluation = null;
            StatusSummary = crossDcGraceSummary ?? "空闲待命（监听新狩猎目标中...）";
            return;
        }

        _idleObservedMobEntityId = 0;
        CurrentTarget = next;
        _chatGate.ResetPullWindow(now);
        ResetPerTargetFlags();
        Log("INFO", $"出队新目标：{next.DisplayTitle}（来源：{next.Source}）");

        if (settings.EnableAutoPartyFinder && settings.PartyFinderBeforeTravel && player.PartySize <= 1)
        {
            TransitionTo(FsmState.PartyFinderJoin, "传送前预检招募板", now);
        }
        else
        {
            TransitionTo(FsmState.PrepTravel, $"开始准备传送：{next.DisplayTitle}", now);
        }
    }

    private void TickPrepTravel(DateTime now, PlayerObservation player, OrchestratorSettings settings)
    {
        if (CurrentTarget is null)
        {
            TransitionTo(FsmState.Idle, "当前目标为空", now);
            return;
        }

        // 严格互斥：传送阶段禁止 Navex / AEAssist 4 活动
        EnsureCombatAndNavStopped(settings);

        var target = CurrentTarget;
        var alreadyOnTargetWorld =
            (target.WorldId != 0 && player.CurrentWorldId != 0 && target.WorldId == player.CurrentWorldId) ||
            (!string.IsNullOrWhiteSpace(target.WorldName) &&
             !string.IsNullOrWhiteSpace(player.CurrentWorldName) &&
             string.Equals(target.WorldName.Trim(), player.CurrentWorldName.Trim(), StringComparison.OrdinalIgnoreCase));

        // 1. 跨服 / 跨大区处理（车头显式跨区集结指令 IsTravelOnly 始终允许跨服/跨区；A车普通 <flag> 默认绑定本服）
        var allowWorldTravel = target.IsTravelOnly || settings.Mode != OperationMode.ATrain || settings.AllowWorldTravelInATrain;
        var needWorldTravel = allowWorldTravel &&
                              !alreadyOnTargetWorld &&
                              (target.WorldId != 0 || !string.IsNullOrWhiteSpace(target.WorldName)) &&
                              player.CurrentWorldId != 0;

        var isCrossDcNow = needWorldTravel &&
                           target.WorldId != 0 &&
                           player.CurrentWorldId != 0 &&
                           !Parsing.CnWorldCatalog.IsSameDataCenter(player.CurrentWorldId, target.WorldId, player.CurrentWorldName, target.WorldName);
        if (isCrossDcNow)
            _travelIsCrossDc = true;

        var effectiveTimeout = _travelIsCrossDc ? settings.CrossDcTravelTimeoutSeconds : settings.TravelTimeoutSeconds;
        if ((now - StateEnteredUtc).TotalSeconds > effectiveTimeout)
        {
            AbortToIdle(settings, _travelIsCrossDc
                ? $"跨大区传送超时（>{effectiveTimeout}s），放弃目标 {CurrentTarget.DisplayTitle}"
                : $"传送/跨服超时（>{effectiveTimeout}s），放弃目标 {CurrentTarget.DisplayTitle}", now);
            return;
        }

        if (player.IsBetweenAreas || player.IsCasting)
        {
            StatusSummary = _travelIsCrossDc ? "跨大区切区/读条过图中..." : "过图/读条传送中...";
            return;
        }

        if (needWorldTravel)
        {
            var allowCrossDcForThisTarget = target.IsTravelOnly
                ? (settings.AllowCrossDcForConductorRelocate || settings.AllowCrossDataCenterTravel)
                : settings.AllowCrossDataCenterTravel;

            if (isCrossDcNow)
            {
                if (!allowCrossDcForThisTarget)
                {
                    AbortToIdle(settings, $"已拦截跨大区目标 {target.DisplayTitle}（当前跨大区策略为禁止）", now);
                    return;
                }

                if (!Parsing.CnWorldCatalog.IsAllowedCrossDataCenterTarget(player.CurrentWorldId, target.WorldId, settings.AllowedCrossDataCenters, target.WorldName))
                {
                    var dcName = Parsing.CnWorldCatalog.ResolveDataCenter(target.WorldId, target.WorldName);
                    AbortToIdle(settings, $"已拦截跨大区目标 {target.DisplayTitle}（大区 [{dcName}] 不在白名单中）", now);
                    return;
                }

                if (player.InCombat)
                {
                    StatusSummary = "跨大区前等待脱离战斗...";
                    return;
                }
            }

            // 跨服/跨大区前自动退队（跨大区游戏机制强制要求单人，必须先退队）
            if (player.PartySize > 1 && (settings.AutoLeavePartyBeforeWorldTravel || isCrossDcNow))
            {
                if (now >= _nextLeavePartyAttemptUtc)
                {
                    Log("INFO", isCrossDcNow ? "跨大区前检测到处于小队中，强制执行退队" : "跨服前检测到处于小队中，执行自动退队");
                    _host.LeaveParty();
                    _nextLeavePartyAttemptUtc = now.AddSeconds(2.5);
                }
                StatusSummary = isCrossDcNow ? "跨大区前等待退出当前小队..." : "跨服前等待退出当前小队...";
                return;
            }

            if (_host.IsLifestreamBusy)
            {
                ActiveControlOwner = ControlOwner.Lifestream;
                StatusSummary = isCrossDcNow
                    ? $"Lifestream 跨大区前往 [{Parsing.CnWorldCatalog.ResolveDataCenter(target.WorldId, target.WorldName)}] {target.WorldName} 中..."
                    : $"Lifestream 跨服前往 {target.WorldName} 中...";
                return;
            }

            if (!_travelWorldRequested)
            {
                if (!_host.IsLifestreamAvailable)
                {
                    AbortToIdle(settings, "目标需要跨服，但 Lifestream IPC 未就绪", now);
                    return;
                }

                ActiveControlOwner = ControlOwner.Lifestream;
                if (!_host.TryStartWorldTravel(target.WorldId, target.WorldName, allowCrossDcForThisTarget, out var err))
                {
                    AbortToIdle(settings, $"Lifestream 跨服已拦截/失败：{err}", now);
                    return;
                }

                _travelWorldRequested = true;
                _nextWorldTravelAttemptUtc = now.AddSeconds(3.5);
                if (isCrossDcNow)
                {
                    var dcName = Parsing.CnWorldCatalog.ResolveDataCenter(target.WorldId, target.WorldName);
                    Log("INFO", $"已调用 Lifestream 跨大区至 [{dcName}] {target.WorldName}（超时上限 {settings.CrossDcTravelTimeoutSeconds}s，登出切区期间自动保持任务）");
                    StatusSummary = $"正在跨大区前往 [{dcName}] {target.WorldName}...";
                }
                else
                {
                    Log("INFO", $"已调用 Lifestream 跨服至 {target.WorldName}");
                    StatusSummary = $"正在跨服前往 {target.WorldName}...";
                }
                return;
            }

            // 给 Lifestream 留出 3.5s 启动/登出切换宽限，避免任务刚入队尚未置 IsBusy 时被重复下发
            if (now >= _nextWorldTravelAttemptUtc)
            {
                _travelWorldRequested = false;
            }
            return;
        }

        // 若刚刚完成跨服/跨大区落地目标服务器，刷新本阶段计时起点并留出 1.5s 落地稳定窗口，
        // 避免跨服抵达首帧因角色动作锁导致 Lifestream.Teleport 立即返回 false！
        if (_travelWorldRequested || _travelIsCrossDc)
        {
            Log("INFO", $"已抵达目标服务器 {player.CurrentWorldName}，等待 1.5s 落地稳定后衔接目标地图传送：{target.ZoneName}");
            _travelWorldRequested = false;
            _travelIsCrossDc = false;
            _travelZoneRequested = false;
            _zoneTeleportRetryCount = 0;
            StateEnteredUtc = now;
            _nextZoneTeleportAttemptUtc = now.AddSeconds(1.5);
        }

        // 2. 同服跨地图传送（保留小队，不退队；若刚击杀上一只怪仍处于战斗态，先等脱战+0.5s稳定再传送，绝不触发战斗中非法传送或卡死！）
        var needZoneTravel = (target.TerritoryId != 0 && player.CurrentTerritoryId != target.TerritoryId) ||
                             (target.IsTravelOnly && target.TerritoryId == 0 && !string.IsNullOrWhiteSpace(target.PreferredAetheryteName) && !_travelZoneRequested);
        if (needZoneTravel)
        {
            if (player.InCombat)
            {
                _prepSawInCombat = true;
                _prepOutOfCombatUtc = DateTime.MinValue;
                StatusSummary = $"当前仍处于战斗状态，等待脱战后再传送至 {target.ZoneName}...";
                return;
            }

            if (_prepSawInCombat)
            {
                if (_prepOutOfCombatUtc == DateTime.MinValue)
                    _prepOutOfCombatUtc = now;
                if ((now - _prepOutOfCombatUtc).TotalSeconds < 0.5)
                {
                    StatusSummary = $"已脱战，等待 0.5s 动作锁解除后传送至 {target.ZoneName}...";
                    return;
                }
                _prepSawInCombat = false;
            }

            if (_host.IsLifestreamBusy)
            {
                ActiveControlOwner = ControlOwner.Lifestream;
                StatusSummary = $"Lifestream 传送至 {target.ZoneName} 中...";
                return;
            }

            if (now < _nextZoneTeleportAttemptUtc)
            {
                StatusSummary = _travelZoneRequested
                    ? $"等待传送抵达 {target.ZoneName}..."
                    : $"等待跨服落地稳定后传送至 {target.ZoneName}...";
                return;
            }

            ActiveControlOwner = ControlOwner.Lifestream;
            if (!_host.TryTeleportToZoneNearestAetheryte(target.TerritoryId, target.MapCoords, out var err, target.PreferredAetheryteName))
            {
                if (err.Contains("未能找到", StringComparison.Ordinal))
                {
                    AbortToIdle(settings, $"无法传送至目标地图 {target.ZoneName}：{err}", now);
                    return;
                }

                _zoneTeleportRetryCount++;
                _nextZoneTeleportAttemptUtc = now.AddSeconds(1.5);
                if (_zoneTeleportRetryCount == 1 || _zoneTeleportRetryCount % 3 == 0)
                {
                    Log("WARN", $"传送至 {target.ZoneName} 暂未就绪（{err}），1.5s 后自动重试（第 {_zoneTeleportRetryCount} 次）");
                }
                StatusSummary = $"等待传送就绪并重试前往 {target.ZoneName}（第 {_zoneTeleportRetryCount} 次）...";
                return;
            }

            _travelZoneRequested = true;
            _zoneTeleportRetryCount = 0;
            _nextZoneTeleportAttemptUtc = now.AddSeconds(4.5);
            Log("INFO", $"已触发传送至 {target.ZoneName} 最近以太之光（保留当前小队）");
            StatusSummary = $"正在传送至 {target.ZoneName}...";
            return;
        }

        // 2.5 同地图远距离优化：若同图存在明显更近的以太之光，优先传送至最近水晶（保留小队；战斗中先等待脱战不提前跳过）
        if (!_sameZoneTeleportChecked)
        {
            if (settings.EnableSameZoneCloserAetheryteTeleport && player.InCombat)
            {
                StatusSummary = "等待脱战后检测同图最近以太之光...";
                return;
            }

            _sameZoneTeleportChecked = true;
            if (settings.EnableSameZoneCloserAetheryteTeleport &&
                !player.InCombat &&
                !_host.IsLifestreamBusy &&
                target.TerritoryId != 0 &&
                target.MapCoords != Vector2.Zero &&
                _host.TryTeleportToCloserAetheryteInSameZone(
                    target.TerritoryId,
                    player.Position,
                    target.MapCoords,
                    settings.SameZoneTeleportAdvantageCoords,
                    out var tpDetail))
            {
                ActiveControlOwner = ControlOwner.Lifestream;
                Log("INFO", $"同地图优化传送：{tpDetail}");
                StatusSummary = $"正在同图传送至更近以太之光：{tpDetail}";
                return;
            }
        }

        if (_host.IsLifestreamBusy)
        {
            ActiveControlOwner = ControlOwner.Lifestream;
            StatusSummary = "等待同图以太之光传送完成...";
            return;
        }

        // 3. 分线切换（含满员拥堵重试）
        var needInstanceChange = target.Instance > 0 && player.CurrentInstance != target.Instance;
        if (needInstanceChange)
        {
            if (_host.IsLifestreamBusy)
            {
                ActiveControlOwner = ControlOwner.Lifestream;
                StatusSummary = $"Lifestream 切换至 {target.Instance} 线中...";
                return;
            }

            if (_travelInstanceRequested && now < _nextInstanceRetryUtc)
            {
                StatusSummary = $"目标 {target.Instance} 线可能拥堵，等待重试（第 {_instanceRetryCount}/{settings.InstanceMaxRetries} 次）...";
                return;
            }

            if (_instanceRetryCount >= settings.InstanceMaxRetries)
            {
                AbortToIdle(settings, $"切换至 {target.Instance} 线重试已达上限（{settings.InstanceMaxRetries} 次），放弃目标", now);
                return;
            }

            ActiveControlOwner = ControlOwner.Lifestream;
            if (!_host.TryChangeInstance(target.Instance, out var err))
            {
                _instanceRetryCount++;
                _travelInstanceRequested = true;
                _nextInstanceRetryUtc = now.AddSeconds(settings.InstanceCongestionRetryIntervalSeconds);
                Log("WARN", $"切线至 {target.Instance} 线受阻（{err}），{settings.InstanceCongestionRetryIntervalSeconds}s 后重试 ({_instanceRetryCount}/{settings.InstanceMaxRetries})");
                return;
            }

            _instanceRetryCount++;
            _travelInstanceRequested = true;
            _nextInstanceRetryUtc = now.AddSeconds(settings.InstanceCongestionRetryIntervalSeconds);
            Log("INFO", $"已请求 Lifestream 切换至 {target.Instance} 线 (第 {_instanceRetryCount} 次)");
            StatusSummary = $"正在切换至 {target.Instance} 线...";
            return;
        }

        // 抵达目标服/地图/分线！释放 Lifestream 控制权
        ActiveControlOwner = ControlOwner.None;

        // 纯跨服/跨区集结指令：抵达目标服与集结水晶后直接完成任务返回 Idle，等待车头后续狩猎报点！
        if (target.IsTravelOnly)
        {
            var doneMsg = $"已完成车头跨区集结指令：{target.DisplayTitle}，返回待命等待车头后续报点";
            Log("INFO", doneMsg);
            CurrentTarget = null;
            LastGateEvaluation = null;
            TransitionTo(FsmState.Idle, doneMsg, now);
            return;
        }

        if (settings.EnableAutoPartyFinder && !_pfCompletedForCurrentTarget && player.PartySize <= 1)
        {
            TransitionTo(FsmState.PartyFinderJoin, "已抵达目标区域，开始检索狩猎招募板", now);
        }
        else
        {
            TransitionTo(FsmState.NavexTransit, "已抵达目标区域，进入三维飞行寻路", now);
        }
    }

    private void TickPartyFinderJoin(DateTime now, PlayerObservation player, OrchestratorSettings settings)
    {
        if (CurrentTarget is null)
        {
            TransitionTo(FsmState.Idle, "当前目标为空", now);
            return;
        }

        if (player.PartySize > 1)
        {
            _host.CancelPartyFinderJoin();
            _pfCompletedForCurrentTarget = true;
            Log("INFO", $"已在小队中（当前 {player.PartySize} 人），跳过招募板");
            AdvanceAfterPartyFinder(now, settings);
            return;
        }

        if (!_pfStarted)
        {
            _pfStarted = true;
            _host.BeginPartyFinderJoin(CurrentTarget, settings);
            Log("INFO", settings.DryRunPartyFinder
                ? $"开始招募板 Dry-Run 检索：{CurrentTarget.ZoneName}"
                : $"开始检索并加入狩猎招募板：{CurrentTarget.ZoneName}");
        }

        var status = _host.PollPartyFinderJoin(CurrentTarget, settings, out var detail);
        StatusSummary = string.IsNullOrWhiteSpace(detail) ? "正在检索狩猎招募..." : detail;

        if (status == PartyFinderJoinStatus.Joined)
        {
            _host.CancelPartyFinderJoin();
            _pfCompletedForCurrentTarget = true;
            Log("INFO", $"招募板加队成功：{detail}");
            AdvanceAfterPartyFinder(now, settings);
            return;
        }

        if (status == PartyFinderJoinStatus.DryRunCompleted)
        {
            _host.CancelPartyFinderJoin();
            _pfCompletedForCurrentTarget = true;
            Log("INFO", $"招募板 Dry-Run 完成：{detail}");
            AdvanceAfterPartyFinder(now, settings);
            return;
        }

        var timedOut = (now - StateEnteredUtc).TotalSeconds >= settings.PartyFinderSearchTimeoutSeconds;
        if (status == PartyFinderJoinStatus.FailedNoMatch || timedOut)
        {
            _host.CancelPartyFinderJoin();
            _pfCompletedForCurrentTarget = true;
            Log("WARN", timedOut
                ? $"招募板检索超时（{settings.PartyFinderSearchTimeoutSeconds}s），降级为单人模式继续"
                : $"未找到合适狩猎招募（{detail}），降级为单人模式继续");

            _host.ApplySoloFallbackPrep(settings);
            AdvanceAfterPartyFinder(now, settings);
        }
    }

    private void AdvanceAfterPartyFinder(DateTime now, OrchestratorSettings settings)
    {
        if (CurrentTarget is null)
        {
            TransitionTo(FsmState.Idle, "目标为空", now);
            return;
        }

        var player = _host.ObservePlayer();
        var alreadyOnTargetWorld =
            (CurrentTarget.WorldId != 0 && player.CurrentWorldId != 0 && CurrentTarget.WorldId == player.CurrentWorldId) ||
            (!string.IsNullOrWhiteSpace(CurrentTarget.WorldName) &&
             !string.IsNullOrWhiteSpace(player.CurrentWorldName) &&
             string.Equals(CurrentTarget.WorldName.Trim(), player.CurrentWorldName.Trim(), StringComparison.OrdinalIgnoreCase));
        var needTravel = ((CurrentTarget.WorldId != 0 || !string.IsNullOrWhiteSpace(CurrentTarget.WorldName)) && !alreadyOnTargetWorld)
            || (CurrentTarget.TerritoryId != 0 && player.CurrentTerritoryId != CurrentTarget.TerritoryId)
            || (CurrentTarget.Instance > 0 && player.CurrentInstance != CurrentTarget.Instance);

        if (needTravel)
        {
            TransitionTo(FsmState.PrepTravel, "招募预检完成，开始传送", now);
        }
        else
        {
            TransitionTo(FsmState.NavexTransit, "准备上坐骑并启动 Navex 寻路", now);
        }
    }

    private void TickNavexTransit(DateTime now, PlayerObservation player, OrchestratorSettings settings)
    {
        if (CurrentTarget is null)
        {
            TransitionTo(FsmState.Idle, "当前目标为空", now);
            return;
        }

        // 寻路前确保 AEAssist 4 停用
        if (_host.IsAEAssistActive)
        {
            _host.DisableAEAssist(settings, useNoCastingLock: true);
        }

        if (player.IsDead)
        {
            AbortToIdle(settings, "角色已死亡，中止寻路", now);
            return;
        }

        if ((now - StateEnteredUtc).TotalSeconds > settings.TransitTimeoutSeconds)
        {
            AbortToIdle(settings, $"Navex 寻路超时（>{settings.TransitTimeoutSeconds}s），中止任务", now);
            return;
        }

        var target = CurrentTarget;
        var observedMob = _host.ObserveTarget(target);
        if (observedMob.FoundInObjectTable)
        {
            // 仅当该实体确实靠近目标坐标（或目标无坐标时）才绑定与判定死亡，防止旧点位刚死掉的尸体（如泥人）误杀新点位任务！
            Vector2? targetAnchorXZ = target.ExactWorldXZ ?? (target.WorldPosition is { } wp0 ? new Vector2(wp0.X, wp0.Z) : null);
            var nearTargetAnchor = targetAnchorXZ is null ||
                                   Vector2.Distance(new Vector2(observedMob.Position.X, observedMob.Position.Z), targetAnchorXZ.Value) <= 120f;
            if (nearTargetAnchor)
            {
                target.EntityId = observedMob.EntityId;
                target.WorldPosition = observedMob.Position;
                if (string.IsNullOrWhiteSpace(target.Name) && !string.IsNullOrWhiteSpace(observedMob.Name))
                    target.Name = observedMob.Name;

                if (observedMob.IsDead)
                {
                    AbortToIdle(settings, $"目标 {target.DisplayTitle} 已死亡，中止寻路", now);
                    return;
                }
            }
            else
            {
                observedMob = default;
            }
        }

        if (!_host.IsNavexAvailable || !_host.IsNavexReady)
        {
            StatusSummary = "等待 Navex 导航网格就绪...";
            return;
        }

        // 0. 落地开模式与地面近旁快捷处理：
        //    - A 车落地开模式：检测到存活 A 怪且在近旁时直接落地开打，完全跳过悬停与防抢开门控！
        //    - 普通模式：若已在地面且就在渲染目标近旁，跳过上坐骑直接进入防抢开观测态。
        var instantPull = IsATrainInstantPull(settings);
        var wantFlight = _host.IsNavexFlightReady;
        var instantEngageThreshold = MathF.Max(10.0f, settings.LandingHorizontalDistance + 4.0f);
        var arriveHorizontalThreshold = instantPull
            ? instantEngageThreshold
            : (wantFlight ? 6.0f : MathF.Max(9.0f, settings.LandingHorizontalDistance + 3.0f));

        if (instantPull && observedMob.FoundInObjectTable && !observedMob.IsDead)
        {
            var directDist = HorizontalDistance(player.Position, observedMob.Position);
            if (directDist <= instantEngageThreshold)
            {
                _host.StopNavex();
                ActiveControlOwner = ControlOwner.None;
                _engageReason = "A车落地开模式（检测到A怪直接攻击）";
                Log("INFO", $"[A车落地开] 已检测到 {observedMob.Name}（水平距 {directDist:F1}m），跳过悬停门控直接落地攻击");
                TransitionTo(FsmState.Combat, $"A车落地开：直接攻击 {observedMob.Name}", now);
                return;
            }
        }

        if (!wantFlight && observedMob.FoundInObjectTable)
        {
            var directDist = HorizontalDistance(player.Position, observedMob.Position);
            if (directDist <= arriveHorizontalThreshold)
            {
                _host.StopNavex();
                ActiveControlOwner = ControlOwner.None;
                Log("INFO", $"已在目标近旁（水平距 {directDist:F1}m），跳过上坐骑直接进入防抢开观测态");
                TransitionTo(FsmState.HoverStandby, "悬停观测中（等待开怪门控满足）", now);
                return;
            }
        }

        // 1. 先上坐骑（战斗中不可上坐骑，先等待脱战；可飞行尚未起飞时触发起飞）
        if (!player.IsMounted)
        {
            if (player.InCombat)
            {
                StatusSummary = "等待脱战后召唤坐骑...";
                return;
            }
            if (!player.IsCasting && (now - _lastMountAttemptUtc).TotalSeconds >= 2.2)
            {
                _host.TryMount(settings.MountId);
                _lastMountAttemptUtc = now;
                Log("INFO", "召唤坐骑准备起飞");
            }
            StatusSummary = "正在召唤坐骑...";
            return;
        }

        if (wantFlight && !player.IsFlying && !_transitMoveIssued)
        {
            if ((now - _lastJumpAttemptUtc).TotalSeconds >= 1.2)
            {
                _host.TryJumpTakeOff();
                _lastJumpAttemptUtc = now;
            }
            // 允许直接交给 Navex Hybrid/Flight 起飞，但先轻触发一次跳跃提高起飞成功率
        }

        // 2. 计算目标点（A 车落地开模式一旦检测到真实 A 怪直接飞往地面落点；普通模式悬停在 Y + HoverOffset 安全高度）
        var altitudeOffset = (wantFlight && !(instantPull && observedMob.FoundInObjectTable))
            ? settings.HoverAltitudeOffset
            : 0f;
        Vector3 desiredHoverPoint;
        if (observedMob.FoundInObjectTable)
        {
            desiredHoverPoint = new Vector3(
                observedMob.Position.X,
                observedMob.Position.Y + altitudeOffset,
                observedMob.Position.Z);
        }
        else if (target.WorldPosition is { } knownPos)
        {
            desiredHoverPoint = new Vector3(
                knownPos.X,
                knownPos.Y + (wantFlight ? settings.HoverAltitudeOffset : 0f),
                knownPos.Z);
        }
        else
        {
            var resolved = _host.ResolveTargetToWorld(target);
            if (resolved is null)
            {
                AbortToIdle(settings, $"Navex 无法解析坐标 ({target.MapCoords.X:F1}, {target.MapCoords.Y:F1})", now);
                return;
            }
            desiredHoverPoint = new Vector3(
                resolved.Value.X,
                resolved.Value.Y + (wantFlight ? settings.HoverAltitudeOffset : 0f),
                resolved.Value.Z);
        }

        if (wantFlight && !(instantPull && observedMob.FoundInObjectTable))
        {
            desiredHoverPoint = _host.QueryNearestFlightPoint(desiredHoverPoint) ?? desiredHoverPoint;
        }
        else
        {
            desiredHoverPoint = _host.QueryNearestGroundPoint(desiredHoverPoint) ?? desiredHoverPoint;
        }

        // 判断是否已经到达目标位置
        var horizontalDist = HorizontalDistance(player.Position, desiredHoverPoint);
        var verticalDist = MathF.Abs(player.Position.Y - desiredHoverPoint.Y);
        if (horizontalDist <= arriveHorizontalThreshold && (!wantFlight || instantPull || verticalDist <= 8.0f))
        {
            _host.StopNavex();
            ActiveControlOwner = ControlOwner.None;
            if (instantPull && observedMob.FoundInObjectTable && !observedMob.IsDead)
            {
                _engageReason = "A车落地开模式（抵达目标直接攻击）";
                Log("INFO", $"[A车落地开] 已抵达 {observedMob.Name}（水平距 {horizontalDist:F1}m），直接落地攻击");
                TransitionTo(FsmState.Combat, $"A车落地开：直接攻击 {observedMob.Name}", now);
                return;
            }

            Log("INFO", $"已抵达目标位置（水平距 {horizontalDist:F1}m，高度差 {verticalDist:F1}m），进入防抢开悬停观测");
            TransitionTo(FsmState.HoverStandby, "悬停观测中（等待开怪门控满足）", now);
            return;
        }

        // 若刚进入渲染范围且已拿到精确三维坐标，重新微调一次落点到真实怪上方
        var needRefine = observedMob.FoundInObjectTable && !_transitRefinedToEntity &&
            Vector3.Distance(_transitDestination, desiredHoverPoint) > 3.5f;

        if (!_transitMoveIssued || needRefine)
        {
            ActiveControlOwner = ControlOwner.Navex;
            if (!_host.TryNavexMoveTo(desiredHoverPoint, wantFlight, 2.5f, out var err))
            {
                // 如果目标已在渲染内且距离不超过 18m（例如住宅区木人台座等无法贴近中心点），直接进入观测态而非中止！
                if (observedMob.FoundInObjectTable && horizontalDist <= 18.0f)
                {
                    ActiveControlOwner = ControlOwner.None;
                    Log("INFO", $"目标已近在咫尺（{horizontalDist:F1}m），跳过进一步移动直接进入观测态");
                    TransitionTo(FsmState.HoverStandby, "已在目标近旁，等待开怪门控满足", now);
                    return;
                }
                AbortToIdle(settings, $"Navex 启动寻路失败：{err}", now);
                return;
            }

            _transitMoveIssued = true;
            _transitMoveIssuedUtc = now;
            _transitDestination = desiredHoverPoint;
            if (observedMob.FoundInObjectTable)
                _transitRefinedToEntity = true;
            _stuckAnchorPos = player.Position;
            _stuckAnchorUtc = now;
            Log("INFO", needRefine
                ? $"已读取目标真实 3D 坐标，调整悬停点至 ({desiredHoverPoint.X:F1}, {desiredHoverPoint.Y:F1}, {desiredHoverPoint.Z:F1})"
                : $"已调用 Navex 寻路至 ({desiredHoverPoint.X:F1}, {desiredHoverPoint.Y:F1}, {desiredHoverPoint.Z:F1}) [飞行={wantFlight}]");
            StatusSummary = $"Navex 寻路赶路中（距目标 {horizontalDist:F1}m）...";
            return;
        }

        // 3. 卡住检测
        if ((now - _stuckAnchorUtc).TotalSeconds >= settings.StuckDetectionSeconds)
        {
            var moved = Vector3.Distance(player.Position, _stuckAnchorPos);
            _stuckAnchorPos = player.Position;
            _stuckAnchorUtc = now;

            if (moved < settings.StuckMinDisplacement)
            {
                _transitRetryCount++;
                _host.StopNavex();
                if (observedMob.FoundInObjectTable && horizontalDist <= 16.0f)
                {
                    ActiveControlOwner = ControlOwner.None;
                    Log("INFO", $"已在目标近旁（{horizontalDist:F1}m），停止贴近并进入悬停观测态");
                    TransitionTo(FsmState.HoverStandby, "已在目标近旁，等待开怪门控满足", now);
                    return;
                }

                if (_transitRetryCount > settings.MaxTransitRetries)
                {
                    AbortToIdle(settings, $"Navex 寻路连续卡住（位移 {moved:F2}m），已中止任务", now);
                    return;
                }

                Log("WARN", $"检测到寻路卡住（{settings.StuckDetectionSeconds:F1}s 仅移动 {moved:F2}m），触发第 {_transitRetryCount} 次重新寻路");
                _transitMoveIssued = false;
                return;
            }
        }

        // Navex 异步路径规划需要时间（给 2.5s 启动宽限），避免规划尚未完成即被误判为提前停止！
        var sinceIssuedSec = (now - _transitMoveIssuedUtc).TotalSeconds;
        if (sinceIssuedSec >= 2.5 && !_host.IsNavexMoving && horizontalDist > arriveHorizontalThreshold)
        {
            if (observedMob.FoundInObjectTable && horizontalDist <= 16.0f)
            {
                ActiveControlOwner = ControlOwner.None;
                Log("INFO", $"Navex 已停在目标近旁（{horizontalDist:F1}m），直接进入防抢开观测态");
                TransitionTo(FsmState.HoverStandby, "已在目标近旁，等待开怪门控满足", now);
                return;
            }

            _transitRetryCount++;
            if (_transitRetryCount > settings.MaxTransitRetries)
            {
                AbortToIdle(settings, $"Navex 提前停止移动且距目标仍有 {horizontalDist:F1}m，中止任务", now);
                return;
            }
            Log("WARN", $"Navex 暂停/结束但距目标仍有 {horizontalDist:F1}m，触发第 {_transitRetryCount} 次重规划");
            _transitMoveIssued = false;
        }

        StatusSummary = $"Navex 寻路赶路中（距目标 {horizontalDist:F1}m）...";
    }

    private void TickHoverStandby(DateTime now, PlayerObservation player, OrchestratorSettings settings)
    {
        if (CurrentTarget is null)
        {
            TransitionTo(FsmState.Idle, "目标为空", now);
            return;
        }

        // 悬停态严格保持 Navex & AEAssist 4 均处于关闭状态
        EnsureCombatAndNavStopped(settings);

        if (player.IsDead)
        {
            AbortToIdle(settings, "角色死亡，退出悬停", now);
            return;
        }

        if ((now - StateEnteredUtc).TotalSeconds > settings.HoverTimeoutSeconds)
        {
            AbortToIdle(settings, $"悬停等待开怪超时（>{settings.HoverTimeoutSeconds}s），返回空闲态", now);
            return;
        }

        var observed = _host.ObserveTarget(CurrentTarget);
        if (observed.FoundInObjectTable)
        {
            CurrentTarget.EntityId = observed.EntityId;
            CurrentTarget.WorldPosition = observed.Position;
            if (observed.IsDead)
            {
                AbortToIdle(settings, $"目标 {CurrentTarget.DisplayTitle} 在悬停期间已死亡", now);
                return;
            }

            // A 车落地开模式：若在抵达坐标时目标尚未渲染而暂进 HoverStandby，一旦检测到存活 A 怪立刻直接开打！
            if (IsATrainInstantPull(settings))
            {
                _engageReason = "A车落地开模式（检测到A怪直接攻击）";
                Log("INFO", $"[A车落地开] 已检测到 {observed.Name}，不做任何等待直接落地接战");
                TransitionTo(FsmState.Combat, $"A车落地开：直接攻击 {observed.Name}", now);
                return;
            }
        }
        else
        {
            // 空点防卡死保护：抵达目标坐标却未渲染到存活怪（例如怪被提前打死、车头点错或已换新位置）
            var hoverElapsed = (now - StateEnteredUtc).TotalSeconds;
            if (_queue.Count > 0 && hoverElapsed >= 2.0)
            {
                AbortToIdle(settings, $"抵达 {CurrentTarget.DisplayTitle} 后未发现目标怪物，且队列已有后续新点位，立即放弃空点衔接下一站", now);
                return;
            }

            var emptySpotLimit = IsATrainInstantPull(settings)
                ? 8.0
                : (settings.Mode == OperationMode.ATrain ? 12.0 : 0.0);
            if (emptySpotLimit > 0.0)
            {
                if (hoverElapsed >= emptySpotLimit)
                {
                    AbortToIdle(settings, $"抵达 {CurrentTarget.DisplayTitle} 后超过 {emptySpotLimit:F0}s 仍未发现存活目标，自动取消无效悬停返回待命", now);
                    return;
                }

                var remain = Math.Max(0.1, emptySpotLimit - hoverElapsed);
                StatusSummary = $"抵达坐标但未检测到目标怪物，等待渲染（{remain:F1}s 后自动放弃无效悬停）...";
                return;
            }
        }

        var combatSnapshot = new TargetCombatSnapshot(
            observed.FoundInObjectTable,
            observed.IsDead,
            observed.EntityId,
            observed.InCombat,
            observed.HasTarget,
            observed.HpPercent,
            observed.PartyMembersEngagingTarget);

        var eval = _pullGate.Evaluate(now, StateEnteredUtc, combatSnapshot, settings);
        LastGateEvaluation = eval;
        StatusSummary = eval.SummaryReason;

        if (eval.ShouldEngage)
        {
            _engageReason = eval.SummaryReason;
            Log("INFO", $"开怪门控放行：{eval.SummaryReason}");
            TransitionTo(FsmState.Combat, $"门控放行，开始落地接战：{eval.SummaryReason}", now);
        }
    }

    private void TickCombat(DateTime now, PlayerObservation player, OrchestratorSettings settings)
    {
        if (CurrentTarget is null)
        {
            TransitionTo(FsmState.PostCombat, "目标为空，退出战斗", now);
            return;
        }

        if (player.IsDead)
        {
            Log("WARN", "角色死亡，立即关闭 AEAssist 4 托管");
            _host.DisableAEAssist(settings, useNoCastingLock: true);
            ActiveControlOwner = ControlOwner.None;
            TransitionTo(FsmState.PostCombat, "角色死亡，退出战斗", now);
            return;
        }

        var observed = _host.ObserveTarget(CurrentTarget);
        if (observed.FoundInObjectTable)
        {
            _combatTargetMissingSinceUtc = DateTime.MinValue;
            CurrentTarget.EntityId = observed.EntityId;
            CurrentTarget.WorldPosition = observed.Position;
            if (string.IsNullOrWhiteSpace(CurrentTarget.Name) && !string.IsNullOrWhiteSpace(observed.Name))
                CurrentTarget.Name = observed.Name;

            if (observed.IsDead)
            {
                Log("INFO", "目标狩猎怪已死亡，立即关闭 AEAssist 4 托管");
                _host.DisableAEAssist(settings, useNoCastingLock: true);
                ActiveControlOwner = ControlOwner.None;
                TransitionTo(FsmState.PostCombat, "目标狩猎怪已死亡", now);
                return;
            }
        }
        else
        {
            // 若在战斗/落地瞬间因同屏实体裁剪短暂未读到目标，给予 2.5s 宽限而非立刻退战
            if (_combatTargetMissingSinceUtc == DateTime.MinValue)
                _combatTargetMissingSinceUtc = now;

            if ((now - _combatTargetMissingSinceUtc).TotalSeconds >= 2.5)
            {
                Log("INFO", "目标已从对象表中消失，立即关闭 AEAssist 4 托管");
                _host.DisableAEAssist(settings, useNoCastingLock: true);
                ActiveControlOwner = ControlOwner.None;
                TransitionTo(FsmState.PostCombat, "目标已从对象表中消失", now);
                return;
            }

            StatusSummary = "等待目标在对象表中稳定渲染...";
            return;
        }

        // 子步骤 1：若仍在空中飞行或远离目标地面，先使用 Navex 降落至地面安全距离，再彻底停用 Navex
        if (!_combatAEAssistStarted)
        {
            var groundPos = _host.QueryNearestGroundPoint(observed.Position) ?? observed.Position;
            var distToGround = Vector3.Distance(player.Position, groundPos);
            var groundSkipDist = MathF.Max(10.0f, settings.LandingHorizontalDistance + 4.0f);
            var needDescend = player.IsFlying || distToGround > groundSkipDist;

            if (needDescend)
            {
                if (!_combatLandingIssued)
                {
                    if (_host.IsNavexAvailable && _host.IsNavexReady)
                    {
                        ActiveControlOwner = ControlOwner.Navex;
                        if (_host.TryNavexMoveTo(groundPos, fly: player.IsFlying, settings.LandingHorizontalDistance, out var err))
                        {
                            _combatLandingIssued = true;
                            Log("INFO", $"正在下降至目标地面安全距离 ({groundPos.X:F1}, {groundPos.Y:F1}, {groundPos.Z:F1})");
                        }
                        else
                        {
                            Log("WARN", $"下降寻路失败（{err}），尝试直接下坐骑接战");
                            _combatLandingIssued = true;
                        }
                    }
                    else
                    {
                        _combatLandingIssued = true;
                    }
                }

                if (_host.IsNavexMoving && distToGround > settings.LandingHorizontalDistance + 2.0f)
                {
                    StatusSummary = $"下降落地中（距地面落点 {distToGround:F1}m）...";
                    return;
                }

                _host.StopNavex();
                ActiveControlOwner = ControlOwner.None;
            }

            // 子步骤 2：确保已停止 Navex 并自动下坐骑
            if (_host.IsNavexMoving)
            {
                _host.StopNavex();
                return;
            }

            if (player.IsMounted)
            {
                if ((now - _lastDismountAttemptUtc).TotalSeconds >= 0.8)
                {
                    Log("INFO", "已抵达接战位置，执行下坐骑操作");
                    _host.TryDismount();
                    _lastDismountAttemptUtc = now;
                }
                StatusSummary = "落地完成，正在下坐骑...";
                return;
            }

            // 子步骤 3：锁定目标并触发自动攻击（确保进战并面向目标，防止 ACR 等待进战不放技能）
            _host.TryTargetEntity(observed.EntityId);
            _host.TryStartAutoAttack();

            if (settings.DryRunCombat)
            {
                _combatAEAssistStarted = true;
                StatusSummary = "[Dry-Run] 已落地锁定目标（未激活 AEAssist 4）";
                Log("INFO", "战斗 Dry-Run 模式：已完成落地、下坐骑与目标锁定，跳过激活 AEAssist 4");
                return;
            }

            // 子步骤 4：移交控制权给 AEAssist 4
            ActiveControlOwner = ControlOwner.AEAssist4;
            if (!_host.TryEnableAEAssist(settings, out var aeErr))
            {
                Log("ERROR", $"激活 AEAssist 4 失败：{aeErr}");
                ActiveControlOwner = ControlOwner.None;
                TransitionTo(FsmState.PostCombat, $"AEAssist 4 不可用：{aeErr}", now);
                return;
            }

            _combatAEAssistStarted = true;
            _combatEnableAttempts = 1;
            _nextCombatEnableAttemptUtc = now.AddSeconds(1.2);
            _outOfCombatSinceUtc = DateTime.MinValue;
            Log("INFO", $"已锁定 {observed.Name} 并触发自动攻击 + 激活 AEAssist 4 (/ae start)");
            StatusSummary = $"AEAssist 4 战斗托管中（目标 HP {observed.HpPercent:F1}%）";
            return;
        }

        // 持续锁定当前狩猎怪，防止目标被旁边的 FATE 怪或路边小怪切走
        if (settings.LockHuntTargetDuringCombat &&
            observed.EntityId != 0 &&
            player.CurrentTargetEntityId != observed.EntityId &&
            now >= _nextTargetRelockUtc)
        {
            _nextTargetRelockUtc = now.AddMilliseconds(350);
            _host.TryTargetEntity(observed.EntityId);
        }

        // 若下坐骑动作锁导致首帧未生效，自动重试锁定目标 + 自动攻击 + /ae start（最多 4 次）
        if (!settings.DryRunCombat &&
            !_host.IsAEAssistActive &&
            _combatEnableAttempts < 4 &&
            now >= _nextCombatEnableAttemptUtc)
        {
            _combatEnableAttempts++;
            _nextCombatEnableAttemptUtc = now.AddSeconds(1.2);
            _host.TryTargetEntity(observed.EntityId);
            _host.TryStartAutoAttack();
            _host.TryEnableAEAssist(settings, out _);
            Log("INFO", $"检测到 AEAssist 4 循环尚未处于活跃态，执行第 {_combatEnableAttempts} 次激活重试");
        }

        // 持续监控战斗状态与脱战宽限时间
        if (player.InCombat)
        {
            _combatSawInCombat = true;
            _outOfCombatSinceUtc = DateTime.MinValue;
        }
        else if (_combatSawInCombat)
        {
            if (_outOfCombatSinceUtc == DateTime.MinValue)
                _outOfCombatSinceUtc = now;

            if ((now - _outOfCombatSinceUtc).TotalSeconds >= settings.OutOfCombatGraceSeconds)
            {
                Log("INFO", $"角色已脱战超过 {settings.OutOfCombatGraceSeconds:F1}s，关闭 AEAssist 4 并结束战斗");
                _host.DisableAEAssist(settings, useNoCastingLock: true);
                ActiveControlOwner = ControlOwner.None;
                TransitionTo(FsmState.PostCombat, "脱战超时，结束战斗", now);
                return;
            }
        }

        StatusSummary = settings.DryRunCombat
            ? $"[Dry-Run] 监视目标战斗中（目标 HP {observed.HpPercent:F1}%）"
            : $"AEAssist 4 战斗托管中（目标 HP {observed.HpPercent:F1}%）";
    }

    private void TickPostCombat(DateTime now, PlayerObservation player, OrchestratorSettings settings)
    {
        // 确认彻底释放所有战斗与移动控制权
        _host.DisableAEAssist(settings, useNoCastingLock: false);
        _host.StopNavex();
        ActiveControlOwner = ControlOwner.None;

        if (CurrentTarget is not null && !_postCombatKillRecorded)
        {
            _postCombatKillRecorded = true;
            _lastCompletedTier = CurrentTarget.ExpansionTier;
            lock (_logLock)
            {
                if (_kills.Count >= MaxKillCount)
                    _kills.RemoveAt(0);
                _kills.Add(new KillRecord(
                    now,
                    CurrentTarget.Name,
                    CurrentTarget.Rank,
                    CurrentTarget.ExpansionTier,
                    CurrentTarget.WorldName,
                    CurrentTarget.ZoneName,
                    CurrentTarget.Instance,
                    string.IsNullOrWhiteSpace(_engageReason) ? "自动战斗" : _engageReason));
            }

            Log("INFO", $"已完成狩猎收尾并记录日志：{CurrentTarget.DisplayTitle}");
        }

        // 击杀瞬间脱战防碰撞保护：A 车车头常在上一只怪残血时已播报下一只坐标；
        // 若角色在怪死瞬间仍未彻底脱战或正在技能读条，先等待脱战 + 0.6s 动作锁缓冲（最长 10s 兜底绝不卡死），
        // 避免立即对下一只怪发起“战斗中不可传送”的无效调用！
        if (player.InCombat || player.IsCasting)
        {
            _postCombatSawInCombat = true;
            _postCombatOutOfCombatUtc = DateTime.MinValue;
            if ((now - StateEnteredUtc).TotalSeconds < 10.0)
            {
                StatusSummary = "狩猎怪已击杀，等待角色彻底脱战后再衔接下一目标...";
                return;
            }
            Log("WARN", "击杀后等待脱战超过 10s（可能被周边小怪牵连），继续安全收尾（后续传送阶段仍会持续校验脱战状态）");
        }
        else if (_postCombatSawInCombat)
        {
            if (_postCombatOutOfCombatUtc == DateTime.MinValue)
                _postCombatOutOfCombatUtc = now;

            if ((now - _postCombatOutOfCombatUtc).TotalSeconds < 0.6)
            {
                StatusSummary = "已脱战，等待 0.6s 动作锁稳定后衔接下一目标...";
                return;
            }
        }

        // 检查同服队列中是否还存在其他区域（或本区）的恶名精英：若存在，绝不退队，立即继续传送与寻路！
        if (settings.KeepPartyWhenSameWorldHasMoreTargets &&
            _queue.HasSameWorldRemainingTarget(player.CurrentWorldId, CurrentTarget, now, settings, out var nextSameWorld) &&
            nextSameWorld is not null)
        {
            Log("INFO", $"检测到本服队列中仍有其他恶名精英 {nextSameWorld.DisplayTitle}，保留当前小队不退队，立即衔接下一目标");
            CurrentTarget = null;
            LastGateEvaluation = null;
            TransitionTo(FsmState.Idle, $"保留小队，准备传送至本服下一目标 {nextSameWorld.DisplayTitle}", now);
            return;
        }

        // S 怪模式下若需要自动退队且当前处于小队中，先等待短宽限窗口以接收车头/喊话刚发出的下一只坐标
        if (settings.Mode == OperationMode.SRank &&
            settings.AutoLeavePartyAfterSRankKill &&
            player.PartySize > 1)
        {
            var holdElapsed = (now - StateEnteredUtc).TotalSeconds;
            if (settings.KeepPartyWhenSameWorldHasMoreTargets && holdElapsed < settings.PostCombatHoldPartySeconds)
            {
                var remain = Math.Max(0.1, settings.PostCombatHoldPartySeconds - holdElapsed);
                StatusSummary = $"收尾保队观察中（{remain:F1}s 后若本服无新恶名精英或喊话坐标再退队）...";
                return;
            }

            Log("INFO", "本服队列暂无其他恶名精英，S 怪击杀后执行自动退队");
            _host.LeaveParty();
        }

        CurrentTarget = null;
        LastGateEvaluation = null;
        TransitionTo(FsmState.Idle, "收尾完成，恢复空闲待命", now);
    }

    private void EnsureCombatAndNavStopped(OrchestratorSettings settings)
    {
        if (_host.IsAEAssistActive)
            _host.DisableAEAssist(settings, useNoCastingLock: true);
        if (_host.IsNavexMoving)
            _host.StopNavex();
    }

    private void ReleaseAllControl(OrchestratorSettings settings, string reason)
    {
        try { _host.StopNavex(); } catch { /* 异常兜底 */ }
        try { _host.DisableAEAssist(settings, useNoCastingLock: true); } catch { /* 异常兜底 */ }
        try { _host.AbortLifestream(); } catch { /* 异常兜底 */ }
        try { _host.CancelPartyFinderJoin(); } catch { /* 异常兜底 */ }
        ActiveControlOwner = ControlOwner.None;
    }

    private void AbortToIdle(OrchestratorSettings settings, string reason, DateTime now)
    {
        Log("WARN", reason);
        ReleaseAllControl(settings, reason);
        CurrentTarget = null;
        LastGateEvaluation = null;
        TransitionTo(FsmState.Idle, reason, now);
    }

    private void TransitionTo(FsmState nextState, string summary, DateTime now)
    {
        var prev = State;
        State = nextState;
        StateEnteredUtc = now;
        StatusSummary = summary;
        if (prev != nextState)
        {
            Log("STATE", $"{prev} -> {nextState}: {summary}");
        }
    }

    private void ResetPerTargetFlags()
    {
        _travelWorldRequested = false;
        _nextWorldTravelAttemptUtc = DateTime.MinValue;
        _travelIsCrossDc = false;
        _travelZoneRequested = false;
        _zoneTeleportRetryCount = 0;
        _nextZoneTeleportAttemptUtc = DateTime.MinValue;
        _sameZoneTeleportChecked = false;
        _travelInstanceRequested = false;
        _instanceRetryCount = 0;
        _nextInstanceRetryUtc = DateTime.MinValue;
        _nextLeavePartyAttemptUtc = DateTime.MinValue;
        _crossDcGraceStartedUtc = DateTime.MinValue;

        _pfStarted = false;
        _pfCompletedForCurrentTarget = false;

        _transitMoveIssued = false;
        _transitMoveIssuedUtc = DateTime.MinValue;
        _transitRefinedToEntity = false;
        _transitDestination = Vector3.Zero;
        _transitRetryCount = 0;
        _lastMountAttemptUtc = DateTime.MinValue;
        _lastJumpAttemptUtc = DateTime.MinValue;
        _stuckAnchorPos = Vector3.Zero;
        _stuckAnchorUtc = DateTime.MinValue;

        _combatLandingIssued = false;
        _combatAEAssistStarted = false;
        _combatEnableAttempts = 0;
        _nextCombatEnableAttemptUtc = DateTime.MinValue;
        _nextTargetRelockUtc = DateTime.MinValue;
        _combatTargetMissingSinceUtc = DateTime.MinValue;
        _combatSawInCombat = false;
        _outOfCombatSinceUtc = DateTime.MinValue;
        _lastDismountAttemptUtc = DateTime.MinValue;
        _engageReason = string.Empty;
        _postCombatKillRecorded = false;
        _postCombatSawInCombat = false;
        _postCombatOutOfCombatUtc = DateTime.MinValue;
        _prepSawInCombat = false;
        _prepOutOfCombatUtc = DateTime.MinValue;
        LastGateEvaluation = null;
    }

    private static bool IsATrainInstantPull(OrchestratorSettings settings) =>
        settings.Mode == OperationMode.ATrain && settings.ATrainInstantPullOnArrival;

    private void Log(string level, string message)
    {
        lock (_logLock)
        {
            if (_logs.Count >= MaxLogCount)
                _logs.RemoveAt(0);
            _logs.Add(new FsmLogEntry(_host.UtcNow, level, State, message));
        }
    }

    private static float HorizontalDistance(Vector3 a, Vector3 b)
    {
        var dx = a.X - b.X;
        var dz = a.Z - b.Z;
        return MathF.Sqrt(dx * dx + dz * dz);
    }
}
