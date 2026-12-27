using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Text;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.ClientState.Objects.Enums;
using Dalamud.Game.ClientState.Objects.SubKinds;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.UI;
using FFXIVClientStructs.FFXIV.Client.System.String;
using FFXIVClientStructs.FFXIV.Client.UI;
using HuntOrchestrator.Core.Fsm;
using HuntOrchestrator.Core.Models;
using HuntOrchestrator.Core.Parsing;

namespace HuntOrchestrator.Services;

/// <summary>
/// 封装 Dalamud 原生服务与 FFXIVClientStructs 游戏操作（坐骑、起飞、退队、目标锁定、自动攻击、
/// 基于 Lumina NotoriousMonster 权威表的狩猎怪实体定位与队友引战统计）。
/// </summary>
public sealed unsafe class GameActionService
{
    private const uint GeneralActionAutoAttack = 1;
    private const uint GeneralActionJump = 2;
    private const uint GeneralActionMountRoulette = 9;
    private const uint GeneralActionDismount = 23;

    // 四个防护职业的盾姿技能 ID 与对应 Buff ID
    private static readonly Dictionary<uint, (uint ActionId, uint StatusId)> TankStances = new()
    {
        [19] = (28, 79),      // 骑士 PLD: 钢铁信念
        [1]  = (28, 79),      // 剑术师 GLA
        [21] = (48, 91),      // 战士 WAR: 守护
        [3]  = (48, 91),      // 斧术师 MRD
        [32] = (3629, 743),   // 暗黑骑士 DRK: 深恶痛绝
        [37] = (16142, 1833), // 绝枪战士 GNB: 王室卫士
    };

    private readonly IClientState _clientState;
    private readonly IPlayerState _playerState;
    private readonly IObjectTable _objectTable;
    private readonly IPartyList _partyList;
    private readonly ICondition _condition;
    private readonly ITargetManager _targetManager;
    private readonly GameDataService _gameData;
    private readonly IPluginLog _log;
    private bool _dismountToggleFallback;

    public GameActionService(
        IClientState clientState,
        IPlayerState playerState,
        IObjectTable objectTable,
        IPartyList partyList,
        ICondition condition,
        ITargetManager targetManager,
        GameDataService gameData,
        IPluginLog log)
    {
        _clientState = clientState;
        _playerState = playerState;
        _objectTable = objectTable;
        _partyList = partyList;
        _condition = condition;
        _targetManager = targetManager;
        _gameData = gameData;
        _log = log;
    }

    public uint GetCurrentInstance()
    {
        try
        {
            var uiState = UIState.Instance();
            return uiState != null ? uiState->PublicInstance.InstanceId : 0u;
        }
        catch
        {
            return 0u;
        }
    }

    public PlayerObservation ObservePlayer()
    {
        var lp = _objectTable.LocalPlayer;
        var loggedIn = _clientState.IsLoggedIn;
        var ready = loggedIn && _playerState.IsLoaded && lp is not null && _clientState.TerritoryType != 0;
        var lpWorldId = lp is not null ? lp.CurrentWorld.RowId : 0u;
        var worldId = ready
            ? (lpWorldId != 0 ? lpWorldId : _playerState.CurrentWorld.RowId)
            : 0u;
        var lpWorldName = lp?.CurrentWorld.ValueNullable?.Name.ToString();
        var worldName = !string.IsNullOrWhiteSpace(lpWorldName)
            ? lpWorldName
            : (worldId != 0 ? _gameData.GetWorldName(worldId) : string.Empty);

        return new PlayerObservation(
            IsLoggedIn: loggedIn,
            IsReady: ready,
            IsDead: lp is { IsDead: true },
            InCombat: _condition[ConditionFlag.InCombat],
            IsMounted: _condition[ConditionFlag.Mounted] || _condition[ConditionFlag.RidingPillion],
            IsFlying: _condition[ConditionFlag.InFlight],
            IsBetweenAreas: _condition[ConditionFlag.BetweenAreas] || _condition[ConditionFlag.BetweenAreas51],
            IsCasting: _condition[ConditionFlag.Casting] || _condition[ConditionFlag.Casting87],
            CurrentWorldId: worldId,
            CurrentWorldName: worldName,
            CurrentTerritoryId: _clientState.TerritoryType,
            CurrentMapId: _clientState.MapId,
            CurrentInstance: GetCurrentInstance(),
            PartySize: _partyList.Length,
            Position: lp?.Position ?? Vector3.Zero,
            CurrentTargetEntityId: _targetManager.Target?.EntityId ?? 0UL);
    }

    public TargetWorldObservation ObserveTarget(HuntTarget target, bool debugTreatBRankAsSRank = false)
    {
        var npc = FindHuntBattleNpc(target, debugTreatBRankAsSRank);
        if (npc is null)
            return default;

        var maxHp = Math.Max(1u, npc.MaxHp);
        var hpPct = (float)npc.CurrentHp / maxHp * 100f;
        var inCombat = npc.StatusFlags.HasFlag(StatusFlags.InCombat);
        var hasTarget = npc.TargetObjectId != 0 && npc.TargetObjectId != 0xE0000000;
        var engagingPartyCount = CountPartyMembersEngaging(npc.EntityId);

        return new TargetWorldObservation(
            FoundInObjectTable: true,
            EntityId: npc.EntityId,
            Name: npc.Name.TextValue,
            Position: npc.Position,
            IsDead: npc.IsDead || npc.CurrentHp == 0,
            InCombat: inCombat,
            HasTarget: hasTarget,
            HpPercent: hpPct,
            PartyMembersEngagingTarget: engagingPartyCount);
    }

    /// <summary>扫描本地已渲染的 IPartyList 队友实例，统计 InCombat 且 TargetObjectId == targetEntityId 的队友人数。</summary>
    public int CountPartyMembersEngaging(ulong targetEntityId)
    {
        if (targetEntityId == 0 || _partyList.Length == 0)
            return 0;

        var localEntityId = _objectTable.LocalPlayer?.EntityId ?? 0UL;
        var count = 0;

        foreach (var member in _partyList)
        {
            if (member.GameObject is not IBattleChara chara)
                continue;
            if (chara.EntityId == localEntityId)
                continue;
            if (chara.IsDead)
                continue;

            var inCombat = chara.StatusFlags.HasFlag(StatusFlags.InCombat);
            if (inCombat && chara.TargetObjectId == targetEntityId)
                count++;
        }

        return count;
    }

    /// <summary>
    /// 四级高精度狩猎怪实体定位（不依赖车头是否打出完整怪物名）：
    /// 1) 精确 EntityId / MobNameId；
    /// 2) Lumina NotoriousMonster 权威恶名精英表匹配（过滤 SS 前置，按与目标坐标/玩家距离最近优先）；
    /// 3) 明确怪物名称匹配；
    /// 4) 目标坐标 45m 内血量最高的敌对战斗 NPC 兜底（兼容 B 怪/FATE 测试）。
    /// </summary>
    public IBattleNpc? FindHuntBattleNpc(HuntTarget target, bool debugTreatBRankAsSRank = false)
    {
        var playerPos = _objectTable.LocalPlayer?.Position ?? Vector3.Zero;
        Vector2? targetXZ = target.ExactWorldXZ;
        if (targetXZ is null && target.WorldPosition is { } wp)
            targetXZ = new Vector2(wp.X, wp.Z);
        if (targetXZ is null && target.TerritoryId != 0 && target.MapCoords != Vector2.Zero)
            targetXZ = _gameData.MapCoordsToWorldXZ(target.TerritoryId, target.MapId, target.MapCoords);

        IBattleNpc? bestByMobId = null;
        var bestMobIdDist = float.MaxValue;

        IBattleNpc? bestNotorious = null;
        var bestNotoriousScore = float.MaxValue;

        IBattleNpc? bestByName = null;
        var bestNameDist = float.MaxValue;

        IBattleNpc? bestNearbyBoss = null;
        uint bestNearbyMaxHp = 0;

        foreach (var obj in _objectTable)
        {
            if (obj is not IBattleNpc npc || npc.ObjectKind != ObjectKind.BattleNpc)
                continue;

            // 1) 精确 EntityId（直接命中）
            if (target.EntityId != 0 && npc.EntityId == target.EntityId)
                return npc;

            // 跳过宠物、友方与 SS 前置随从
            if (npc.BattleNpcKind != BattleNpcSubKind.Combatant)
                continue;
            if (SSCatalog.IsSSMinionId(npc.NameId))
                continue;

            var distToAnchor = targetXZ is { } xz
                ? Vector2.Distance(new Vector2(npc.Position.X, npc.Position.Z), xz)
                : Vector3.Distance(playerPos, npc.Position);

            // 2) 精确 MobNameId（需位于目标坐标 120m 内，且优先活体而非死尸）
            if (target.MobNameId != 0 && npc.NameId == target.MobNameId && distToAnchor <= 120f)
            {
                var score = distToAnchor + (npc.IsDead ? 500f : 0f);
                if (score < bestMobIdDist)
                {
                    bestMobIdDist = score;
                    bestByMobId = npc;
                }
            }

            // 3) Lumina NotoriousMonster 权威恶名精英表（解决 A/S 车车头只发 <flag> 不写怪名的核心问题；调试模式可将 B 怪映射为 S 怪）
            if (_gameData.TryGetNotoriousMonster(npc.NameId, out var nmInfo))
            {
                var effectiveRank = debugTreatBRankAsSRank && nmInfo.Rank == HuntRank.B
                    ? HuntRank.S
                    : nmInfo.Rank;
                if (effectiveRank is HuntRank.A or HuntRank.S or HuntRank.SS)
                {
                    var rankMatches = target.Rank == HuntRank.Unknown
                        || target.Rank == effectiveRank
                        || (target.Rank is HuntRank.S or HuntRank.SS && effectiveRank is HuntRank.S or HuntRank.SS);

                    // 允许离 <flag> 坐标 120m 以内的匹配恶名精英（A/S 怪常在巡逻或被拉开几十米）
                    if (rankMatches && distToAnchor <= 120f)
                    {
                        var score = distToAnchor + (npc.IsDead ? 500f : 0f);
                        if (score < bestNotoriousScore)
                        {
                            bestNotoriousScore = score;
                            bestNotorious = npc;
                        }
                    }
                }
            }

            // 4) 明确名称匹配（严格限制在目标坐标 120m 内且活体优先，防止匹配到同图 500m 外刚死掉的上一只怪尸体！）
            if (!string.IsNullOrWhiteSpace(target.Name) && distToAnchor <= 120f)
            {
                var npcName = npc.Name.TextValue;
                if (npcName.Equals(target.Name, StringComparison.OrdinalIgnoreCase) ||
                    npcName.Contains(target.Name, StringComparison.OrdinalIgnoreCase))
                {
                    var score = distToAnchor + (npc.IsDead ? 500f : 0f);
                    if (score < bestNameDist)
                    {
                        bestNameDist = score;
                        bestByName = npc;
                    }
                }
            }

            // 5) 手动测试/B怪/FATE 兜底：坐标 40m 内最高 MaxHp 活体敌怪
            if (target.Source == TargetSource.Manual && !npc.IsDead && npc.CurrentHp > 0 && distToAnchor <= 40f && npc.MaxHp > bestNearbyMaxHp)
            {
                bestNearbyMaxHp = npc.MaxHp;
                bestNearbyBoss = npc;
            }
        }

        return bestByMobId ?? bestNotorious ?? bestByName ?? bestNearbyBoss;
    }

    /// <summary>
    /// 在玩家周围 maxDistanceMeters 米内查找活体 A/S/SS 恶名精英（用于空闲态在怪旁等车头倒数时直接接战）。
    /// </summary>
    public HuntTarget? FindNearbyAliveHuntMob(float maxDistanceMeters, OrchestratorSettings settings)
    {
        var player = ObservePlayer();
        if (!player.IsReady) return null;

        IBattleNpc? closest = null;
        NotoriousMonsterInfo? closestInfo = null;
        var closestDist = maxDistanceMeters;

        foreach (var obj in _objectTable)
        {
            if (obj is not IBattleNpc npc || npc.ObjectKind != ObjectKind.BattleNpc)
                continue;
            if (npc.BattleNpcKind != BattleNpcSubKind.Combatant || npc.IsDead || npc.CurrentHp == 0)
                continue;
            if (settings.IgnoreSSMinions && SSCatalog.IsSSMinionId(npc.NameId))
                continue;

            if (!_gameData.TryGetNotoriousMonster(npc.NameId, out var nmInfo))
                continue;
            var effectiveRank = settings.DebugTreatBRankAsSRank && nmInfo.Rank == HuntRank.B
                ? HuntRank.S
                : nmInfo.Rank;
            if (effectiveRank is not (HuntRank.A or HuntRank.S or HuntRank.SS))
                continue;

            var dist = Vector3.Distance(player.Position, npc.Position);
            if (dist <= closestDist)
            {
                closestDist = dist;
                closest = npc;
                closestInfo = nmInfo with { Rank = effectiveRank };
            }
        }

        if (closest is null || closestInfo is null)
            return null;

        var zoneName = _gameData.GetZoneName(player.CurrentTerritoryId);
        var mappedFromB = settings.DebugTreatBRankAsSRank &&
                          _gameData.TryGetNotoriousMonster(closest.NameId, out var origNm) &&
                          origNm.Rank == HuntRank.B;
        return new HuntTarget
        {
            MobNameId = closest.NameId,
            Name = closest.Name.TextValue,
            Rank = closestInfo.Rank,
            ExpansionTier = HuntExpansionCatalog.ResolveTier(player.CurrentTerritoryId, zoneName),
            SSEntityKind = SSCatalog.IsSSBossId(closest.NameId) ? SSEntityKind.SSBoss : SSEntityKind.NotSS,
            IsSSBossConfirmedSpawned = SSCatalog.IsSSBossId(closest.NameId),
            WorldId = player.CurrentWorldId,
            WorldName = player.CurrentWorldName,
            TerritoryId = player.CurrentTerritoryId,
            MapId = player.CurrentMapId,
            ZoneName = zoneName,
            Instance = player.CurrentInstance,
            MapCoords = _gameData.WorldToMapCoords(player.CurrentMapId, closest.Position),
            ExactWorldXZ = new Vector2(closest.Position.X, closest.Position.Z),
            WorldPosition = closest.Position,
            EntityId = closest.EntityId,
            Source = TargetSource.Manual,
            Reporter = mappedFromB ? "DebugBAsS" : "NearbyHunt",
            DiscoveredUtc = DateTime.UtcNow,
        };
    }

    /// <summary>
    /// 调试辅助：扫描当前视野内所有存活的地图 B 怪，并将其映射为当前地图对应版本的 S 怪目标（如 7.0 图映射为 7S），供本地测试 S 怪全流程。
    /// </summary>
    public List<HuntTarget> ScanVisibleBRanksAsSRankTargets()
    {
        var results = new List<HuntTarget>();
        var player = ObservePlayer();
        if (!player.IsReady)
            return results;

        var zoneName = _gameData.GetZoneName(player.CurrentTerritoryId);
        var tier = HuntExpansionCatalog.ResolveTier(player.CurrentTerritoryId, zoneName);
        var now = DateTime.UtcNow;

        foreach (var obj in _objectTable)
        {
            if (obj is not IBattleNpc npc || npc.ObjectKind != ObjectKind.BattleNpc)
                continue;
            if (npc.BattleNpcKind != BattleNpcSubKind.Combatant || npc.IsDead || npc.CurrentHp == 0)
                continue;
            if (!_gameData.TryGetNotoriousMonster(npc.NameId, out var nmInfo) || nmInfo.Rank != HuntRank.B)
                continue;

            results.Add(new HuntTarget
            {
                MobNameId = npc.NameId,
                Name = npc.Name.TextValue,
                Rank = HuntRank.S,
                ExpansionTier = tier,
                SSEntityKind = SSEntityKind.NotSS,
                IsSSBossConfirmedSpawned = false,
                WorldId = player.CurrentWorldId,
                WorldName = player.CurrentWorldName,
                TerritoryId = player.CurrentTerritoryId,
                MapId = player.CurrentMapId,
                ZoneName = zoneName,
                Instance = player.CurrentInstance,
                MapCoords = _gameData.WorldToMapCoords(player.CurrentMapId, npc.Position),
                ExactWorldXZ = new Vector2(npc.Position.X, npc.Position.Z),
                WorldPosition = npc.Position,
                EntityId = npc.EntityId,
                Source = TargetSource.ShoutCoordinate,
                Reporter = "DebugBAsS",
                DiscoveredUtc = now,
            });
        }

        return results;
    }

    public HuntTarget? CreateTargetFromCurrentSelection(bool debugTreatBRankAsSRank = false)
    {
        var selected = _targetManager.Target as IBattleNpc;
        var player = ObservePlayer();
        if (selected is null || !player.IsReady)
            return null;

        var isNotorious = _gameData.TryGetNotoriousMonster(selected.NameId, out var nm);
        var rank = isNotorious ? nm.Rank : HuntRank.B;
        var mappedFromB = debugTreatBRankAsSRank && rank == HuntRank.B;
        if (mappedFromB)
            rank = HuntRank.S;

        var mapCoords = _gameData.WorldToMapCoords(player.CurrentMapId, selected.Position);
        var zoneName = _gameData.GetZoneName(player.CurrentTerritoryId);
        return new HuntTarget
        {
            MobNameId = selected.NameId,
            Name = selected.Name.TextValue,
            Rank = rank,
            ExpansionTier = HuntExpansionCatalog.ResolveTier(player.CurrentTerritoryId, zoneName),
            WorldId = player.CurrentWorldId,
            WorldName = player.CurrentWorldName,
            TerritoryId = player.CurrentTerritoryId,
            MapId = player.CurrentMapId,
            ZoneName = zoneName,
            Instance = player.CurrentInstance,
            MapCoords = mapCoords,
            ExactWorldXZ = new Vector2(selected.Position.X, selected.Position.Z),
            WorldPosition = selected.Position,
            EntityId = selected.EntityId,
            Source = TargetSource.Manual,
            Reporter = mappedFromB ? "DebugBAsS" : "ManualTarget",
            DiscoveredUtc = DateTime.UtcNow,
        };
    }

    public void TryMount(uint mountId)
    {
        try
        {
            var am = ActionManager.Instance();
            if (am == null) return;
            if (mountId > 0)
                am->UseAction(ActionType.Mount, mountId);
            else
                am->UseAction(ActionType.GeneralAction, GeneralActionMountRoulette);
        }
        catch (Exception ex)
        {
            _log.Warning(ex, "召唤坐骑失败");
        }
    }

    public void TryDismount()
    {
        try
        {
            var am = ActionManager.Instance();
            if (am == null) return;
            // 优先使用通用技能 #23 (下坐骑)；若重试时仍未下坐骑则交替调用 Mount #0 兜底
            if (!_dismountToggleFallback)
                am->UseAction(ActionType.GeneralAction, GeneralActionDismount);
            else
                am->UseAction(ActionType.Mount, 0);
            _dismountToggleFallback = !_dismountToggleFallback;
        }
        catch (Exception ex)
        {
            _log.Warning(ex, "下坐骑失败");
        }
    }

    public void TryJumpTakeOff()
    {
        try
        {
            var am = ActionManager.Instance();
            if (am == null) return;
            am->UseAction(ActionType.GeneralAction, GeneralActionJump);
        }
        catch (Exception ex)
        {
            _log.Warning(ex, "尝试跳跃起飞失败");
        }
    }

    public bool TryTargetEntity(ulong entityId)
    {
        if (entityId == 0) return false;
        var obj = _objectTable.SearchByEntityId((uint)entityId);
        if (obj is null) return false;
        _targetManager.Target = obj;
        return true;
    }

    /// <summary>触发游戏原生「自动攻击」(GeneralAction #1)，确保面向锁定目标并立即进战，让 AEAssist 4 战斗循环稳定触发。</summary>
    public void TryStartAutoAttack()
    {
        try
        {
            var am = ActionManager.Instance();
            if (am != null)
                am->UseAction(ActionType.GeneralAction, GeneralActionAutoAttack);
        }
        catch (Exception ex)
        {
            _log.Debug(ex, "触发自动攻击失败");
        }
    }

    public void LeaveParty() => SendGameChatCommand("/leave");

    /// <summary>原生客户端 Telepo 传送兜底（当 Lifestream.Teleport 刚跨服落地短暂返回 false 时尝试直接调用客户端传送）。</summary>
    public bool TryNativeTeleportAetheryte(uint aetheryteId, byte subIndex)
    {
        try
        {
            var telepo = Telepo.Instance();
            return telepo != null && telepo->Teleport(aetheryteId, subIndex);
        }
        catch (Exception ex)
        {
            _log.Debug(ex, "原生 Telepo.Teleport({Id}) 调用异常", aetheryteId);
            return false;
        }
    }

    public void ApplySoloFallbackPrep(OrchestratorSettings settings)
    {
        try
        {
            if (settings.EnableSoloFallbackGearset && !string.IsNullOrWhiteSpace(settings.SoloFallbackGearsetName))
                SendGameChatCommand($"/gearset change \"{settings.SoloFallbackGearsetName.Trim()}\"");

            if (settings.EnableSoloFallbackTankStance)
                TryEnableTankStanceIfMissing();
        }
        catch (Exception ex)
        {
            _log.Warning(ex, "执行单人降级战备（切职业/开盾姿）时发生异常");
        }
    }

    public void TryEnableTankStanceIfMissing()
    {
        var lp = _objectTable.LocalPlayer;
        if (lp is null) return;

        var jobId = lp.ClassJob.RowId;
        if (!TankStances.TryGetValue(jobId, out var stance))
            return;

        if (lp.StatusList.Any(s => s.StatusId == stance.StatusId)) return;

        var am = ActionManager.Instance();
        if (am != null)
            am->UseAction(ActionType.Action, stance.ActionId);
    }

    public void SendGameChatCommand(string command)
    {
        if (string.IsNullOrWhiteSpace(command)) return;
        try
        {
            var uiModule = UIModule.Instance();
            if (uiModule == null) return;
            using var utf8 = new Utf8String();
            var bytes = Encoding.UTF8.GetBytes(command);
            fixed (byte* ptr = bytes)
            {
                utf8.SetString(ptr);
                uiModule->ProcessChatBoxEntry(&utf8, IntPtr.Zero, false);
            }
        }
        catch (Exception ex)
        {
            _log.Warning(ex, "发送游戏指令失败: {Command}", command);
        }
    }
}
