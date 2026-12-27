using System;
using System.Numerics;
using HuntOrchestrator.Core.Fsm;
using HuntOrchestrator.Core.Models;
using HuntOrchestrator.Ipc;

namespace HuntOrchestrator.Services;

/// <summary>
/// 将核心纯逻辑状态机（HuntOrchestratorFsm）桥接到 Dalamud 原生服务与四个外部插件 IPC 适配层。
/// </summary>
public sealed class DalamudOrchestratorHost : IOrchestratorHost
{
    private readonly GameDataService _gameData;
    private readonly GameActionService _gameActions;
    private readonly PartyFinderAutomationService _partyFinder;
    private readonly NavexIpcAdapter _navex;
    private readonly AEAssistIpcAdapter _aeAssist;
    private readonly LifestreamIpcAdapter _lifestream;
    private readonly Func<OrchestratorSettings> _getSettings;

    public DalamudOrchestratorHost(
        GameDataService gameData,
        GameActionService gameActions,
        PartyFinderAutomationService partyFinder,
        NavexIpcAdapter navex,
        AEAssistIpcAdapter aeAssist,
        LifestreamIpcAdapter lifestream,
        Func<OrchestratorSettings> getSettings)
    {
        _gameData = gameData;
        _gameActions = gameActions;
        _partyFinder = partyFinder;
        _navex = navex;
        _aeAssist = aeAssist;
        _lifestream = lifestream;
        _getSettings = getSettings;
    }

    public DateTime UtcNow => DateTime.UtcNow;

    public PlayerObservation ObservePlayer() => _gameActions.ObservePlayer();

    public TargetWorldObservation ObserveTarget(HuntTarget target) =>
        _gameActions.ObserveTarget(target, _getSettings().DebugTreatBRankAsSRank);

    public HuntTarget? FindNearbyAliveHuntMob(float maxDistanceMeters, OrchestratorSettings settings) =>
        _gameActions.FindNearbyAliveHuntMob(maxDistanceMeters, settings);

    // Lifestream
    public bool IsLifestreamAvailable => _lifestream.IsAvailable;
    public bool IsLifestreamBusy => _lifestream.IsBusy;

    public bool TryStartWorldTravel(uint worldId, string worldName, bool allowCrossDataCenter, out string error)
    {
        var cur = _gameActions.ObservePlayer();
        if ((worldId != 0 && cur.CurrentWorldId == worldId) ||
            (!string.IsNullOrWhiteSpace(worldName) &&
             !string.IsNullOrWhiteSpace(cur.CurrentWorldName) &&
             string.Equals(cur.CurrentWorldName.Trim(), worldName.Trim(), StringComparison.OrdinalIgnoreCase)))
        {
            error = string.Empty;
            return true;
        }

        return _lifestream.TryChangeWorld(worldId, worldName, allowCrossDataCenter, out error);
    }

    public bool TryTeleportToZoneNearestAetheryte(uint territoryId, Vector2 mapCoords, out string error, string? preferredAetheryteName = null)
    {
        var aetheryte = _gameData.FindAetheryteByNameOrNearest(territoryId, mapCoords, preferredAetheryteName);
        if (aetheryte is null)
        {
            error = !string.IsNullOrWhiteSpace(preferredAetheryteName)
                ? $"未能找到指定集结水晶 [{preferredAetheryteName}] 或地区 {territoryId} 的可用以太之光"
                : $"未能找到地区 {territoryId} 的可用以太之光";
            return false;
        }

        if (_lifestream.TryTeleportAetheryte(aetheryte.AetheryteId, aetheryte.SubIndex, out error))
            return true;

        // Lifestream.Teleport 短暂返回 false 时，尝试客户端原生 Telepo.Teleport 兜底
        if (_gameActions.TryNativeTeleportAetheryte(aetheryte.AetheryteId, aetheryte.SubIndex))
        {
            error = string.Empty;
            return true;
        }

        return false;
    }

    public bool TryTeleportToCloserAetheryteInSameZone(
        uint territoryId,
        Vector3 playerWorldPos,
        Vector2 targetMapCoords,
        float minAdvantageCoords,
        out string detail)
    {
        detail = string.Empty;
        var closer = _gameData.FindCloserAetheryteInSameZone(territoryId, playerWorldPos, targetMapCoords, minAdvantageCoords);
        if (closer is null)
            return false;

        if (_lifestream.TryTeleportAetheryte(closer.AetheryteId, closer.SubIndex, out var err))
        {
            detail = $"{closer.Name} (#{closer.AetheryteId})";
            return true;
        }

        detail = err;
        return false;
    }

    public bool TryChangeInstance(uint instance, out string error) =>
        _lifestream.TryChangeInstance(instance, out error);

    public void AbortLifestream() => _lifestream.AbortOwned();

    // Party & Character Actions
    public void LeaveParty() => _gameActions.LeaveParty();
    public void TryMount(uint mountId) => _gameActions.TryMount(mountId);
    public void TryDismount() => _gameActions.TryDismount();
    public void TryJumpTakeOff() => _gameActions.TryJumpTakeOff();
    public bool TryTargetEntity(ulong entityId) => _gameActions.TryTargetEntity(entityId);
    public void TryStartAutoAttack() => _gameActions.TryStartAutoAttack();
    public void ApplySoloFallbackPrep(OrchestratorSettings settings) => _gameActions.ApplySoloFallbackPrep(settings);

    // Party Finder
    public void BeginPartyFinderJoin(HuntTarget target, OrchestratorSettings settings) =>
        _partyFinder.BeginJoin(target, settings);

    public PartyFinderJoinStatus PollPartyFinderJoin(HuntTarget target, OrchestratorSettings settings, out string statusDetail) =>
        _partyFinder.Poll(target, settings, out statusDetail);

    public void CancelPartyFinderJoin() => _partyFinder.Cancel();

    // Navex
    public bool IsNavexAvailable => _navex.IsAvailable;
    public bool IsNavexReady => _navex.IsReady;
    public bool IsNavexFlightReady => _navex.IsFlightReady;
    public bool IsNavexMoving => _navex.IsMoving;

    public Vector3? ResolveTargetToWorld(HuntTarget target)
    {
        if (target.WorldPosition is { } wp)
            return wp;

        var xz = target.ExactWorldXZ ?? _gameData.MapCoordsToWorldXZ(target.TerritoryId, target.MapId, target.MapCoords);

        // 1) 首选 Navex.Query.ResolveWorldXZ（含微偏移多点探测，避免点位刚好压在山坡/水面边缘返回 null）
        foreach (var offset in ProbeOffsets)
        {
            var probe = new Vector2(xz.X + offset.X, xz.Y + offset.Y);
            var resolved = _navex.ResolveWorldXZ(probe);
            if (resolved is not null)
                return resolved;
        }

        // 2) 回退到地面/飞行大范围最近网格点
        var playerY = _gameActions.ObservePlayer().Position.Y;
        return _navex.NearestGroundPoint(new Vector3(xz.X, playerY, xz.Y), new Vector3(24f, 512f, 24f))
            ?? _navex.NearestFlightPoint(new Vector3(xz.X, playerY + 25f, xz.Y), new Vector3(60f, 512f, 60f))
            ?? new Vector3(xz.X, playerY + 20f, xz.Y);
    }

    private static readonly Vector2[] ProbeOffsets =
    [
        Vector2.Zero,
        new(3f, 0f), new(-3f, 0f), new(0f, 3f), new(0f, -3f),
        new(8f, 0f), new(-8f, 0f), new(0f, 8f), new(0f, -8f),
    ];

    public Vector3? QueryNearestFlightPoint(Vector3 point) =>
        _navex.NearestFlightPoint(point, new Vector3(32f, 96f, 32f));

    public Vector3? QueryNearestGroundPoint(Vector3 point) =>
        _navex.NearestGroundPoint(point, new Vector3(12f, 48f, 12f));

    public bool TryNavexMoveTo(Vector3 destination, bool fly, float tolerance, out string error) =>
        _navex.TryMoveTo(destination, fly, tolerance, out error);

    public void StopNavex() => _navex.Stop();

    // AEAssist 4
    public bool IsAEAssistAvailable => _aeAssist.IsAvailable;
    public bool IsAEAssistActive => _aeAssist.IsAutorotationActive;

    public bool TryEnableAEAssist(OrchestratorSettings settings, out string error) =>
        _aeAssist.TryEnableCombat(settings, out error);

    public void DisableAEAssist(OrchestratorSettings settings, bool useNoCastingLock) =>
        _aeAssist.DisableCombat(settings, useNoCastingLock);
}
