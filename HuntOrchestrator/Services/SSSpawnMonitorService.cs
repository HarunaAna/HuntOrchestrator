using System;
using System.Numerics;
using Dalamud.Game.Chat;
using Dalamud.Game.ClientState.Objects.Enums;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Plugin.Services;
using HuntOrchestrator.Core.Models;
using HuntOrchestrator.Core.Parsing;
using HuntOrchestrator.Core.Queue;

namespace HuntOrchestrator.Services;

/// <summary>
/// 游戏原生场景 SS 前置与 SS 本体生成监测器：
/// - 监听 IChatGui.LogMessage：
///   - 9332（前置侦察开始）-> 静默进入前置观察态，不执行任何传送/寻路/战斗操作；
///   - 9334（前置撤退失败）-> 清空观察态，绝不前往；
///   - 9331（前置全灭，SS本体已现身）-> 确认 SS 本体已从场景生成，自动入队对应区域的 SS 本体！
/// - 定时扫描 IObjectTable：
///   - 仅看到 SS 前置随从（13407/10616/8916）-> 仅记录静默观察态，绝不执行任何操作；
///   - 场景中直接刷出活体 SS 本体（13406/10615/8915）-> 立即确认并入队精确三维坐标与 EntityId！
/// </summary>
public sealed class SSSpawnMonitorService : IDisposable
{
    private readonly IChatGui _chatGui;
    private readonly IClientState _clientState;
    private readonly IPlayerState _playerState;
    private readonly IObjectTable _objectTable;
    private readonly GameDataService _gameData;
    private readonly GameActionService _gameActions;
    private readonly TargetQueueManager _queue;
    private readonly Func<OrchestratorSettings> _getSettings;
    private readonly IPluginLog _log;

    private readonly SSReconSessionTracker _tracker = new();
    private DateTime _nextSceneScanUtc = DateTime.MinValue;
    private ulong _lastSpawnedBossEntityId;
    private DateTime _lastBossLogEnqueuedUtc = DateTime.MinValue;

    public string StatusSummary { get; private set; } = "待命（未检测到 SS 前置侦察）";
    public bool IsReconActive =>
        _clientState.IsLoggedIn &&
        _playerState.IsLoaded &&
        _tracker.IsReconActive(_clientState.TerritoryType, _playerState.CurrentWorld.RowId, DateTime.UtcNow);

    public SSSpawnMonitorService(
        IChatGui chatGui,
        IClientState clientState,
        IPlayerState playerState,
        IObjectTable objectTable,
        GameDataService gameData,
        GameActionService gameActions,
        TargetQueueManager queue,
        Func<OrchestratorSettings> getSettings,
        IPluginLog log)
    {
        _chatGui = chatGui;
        _clientState = clientState;
        _playerState = playerState;
        _objectTable = objectTable;
        _gameData = gameData;
        _gameActions = gameActions;
        _queue = queue;
        _getSettings = getSettings;
        _log = log;

        _chatGui.LogMessage += OnLogMessage;
        _clientState.TerritoryChanged += OnTerritoryChanged;
    }

    private void OnTerritoryChanged(uint territoryId)
    {
        _tracker.OnTerritoryChanged(territoryId);
        _lastSpawnedBossEntityId = 0;
        if (!IsReconActive)
            StatusSummary = "待命（未检测到 SS 前置侦察）";
    }

    private void OnLogMessage(ILogMessage message)
    {
        if (!_clientState.IsLoggedIn || !_playerState.IsLoaded)
            return;

        try
        {
            var territoryId = _clientState.TerritoryType;
            if (!SSCatalog.TryGetZone(territoryId, out var zone))
                return;

            var worldId = _playerState.CurrentWorld.RowId;
            var now = DateTime.UtcNow;
            var outcome = _tracker.HandleLogMessage(message.LogMessageId, territoryId, worldId, now);

            if (outcome == SSReconLogOutcome.ReconStarted)
            {
                StatusSummary = $"检测到 {zone.ZoneName} SS 前置（{zone.MinionName}）侦察中：不执行任何操作，静默等待 SS 本体生成...";
                _log.Information(StatusSummary);
            }
            else if (outcome == SSReconLogOutcome.ReconFailed)
            {
                StatusSummary = $"{zone.ZoneName} SS 前置已撤退（本体未生成），保持空闲。";
                _log.Information(StatusSummary);
            }
            else if (outcome == SSReconLogOutcome.BossSpawned)
            {
                if ((now - _lastBossLogEnqueuedUtc).TotalSeconds < 10)
                    return;
                _lastBossLogEnqueuedUtc = now;

                EnqueueConfirmedSSBoss(zone, worldId, entityId: 0, worldPos: null, now);
                StatusSummary = $"场景已确认刷新 SS 本体：{zone.BossName} @ {zone.ZoneName} ({zone.FixedBossCoords.X:F1}, {zone.FixedBossCoords.Y:F1})！";
                _log.Information(StatusSummary);
            }
        }
        catch (Exception ex)
        {
            _log.Debug(ex, "处理 SS 场景日志消息异常");
        }
    }

    /// <summary>由主循环周期调用（2Hz）：扫描当前场景对象表，前置仅静默标记、本体生成立即入队。</summary>
    public void Tick()
    {
        if (!_clientState.IsLoggedIn || !_playerState.IsLoaded)
            return;

        var now = DateTime.UtcNow;
        if (now < _nextSceneScanUtc)
            return;
        _nextSceneScanUtc = now.AddMilliseconds(500);

        var territoryId = _clientState.TerritoryType;
        if (!SSCatalog.TryGetZone(territoryId, out var zone))
            return;

        var worldId = _playerState.CurrentWorld.RowId;
        var sawLivingMinion = false;

        foreach (var obj in _objectTable)
        {
            if (obj is not IBattleNpc npc || npc.ObjectKind != ObjectKind.BattleNpc)
                continue;
            if (npc.IsDead || npc.CurrentHp == 0)
                continue;

            if (npc.NameId == zone.MinionNameId)
            {
                sawLivingMinion = true;
                continue;
            }

            if (npc.NameId == zone.BossNameId)
            {
                if (_lastSpawnedBossEntityId != npc.EntityId)
                {
                    _lastSpawnedBossEntityId = npc.EntityId;
                    _tracker.Clear();
                    EnqueueConfirmedSSBoss(zone, worldId, npc.EntityId, npc.Position, now);
                    StatusSummary = $"场景对象表已捕获活体 SS 本体：{zone.BossName}（Entity={npc.EntityId:X}），已自动入队前往！";
                    _log.Information(StatusSummary);
                }
                return;
            }
        }

        if (sawLivingMinion)
        {
            _tracker.ArmFromMinionSighting(territoryId, worldId, now);
            StatusSummary = $"本图发现 SS 前置小怪（{zone.MinionName}），按策略不执行任何操作，静默等待 SS 本体生成...";
        }
    }

    private void EnqueueConfirmedSSBoss(
        SSCatalog.SSZoneBossInfo zone,
        uint worldId,
        ulong entityId,
        Vector3? worldPos,
        DateTime utcNow)
    {
        var settings = _getSettings();
        var mapId = _gameData.GetMapId(zone.TerritoryId);
        var mapCoords = worldPos is { } wp
            ? _gameData.WorldToMapCoords(mapId, wp)
            : zone.FixedBossCoords;

        var target = new HuntTarget
        {
            MobNameId = zone.BossNameId,
            Name = zone.BossName,
            Rank = HuntRank.SS,
            ExpansionTier = zone.Tier,
            SSEntityKind = SSEntityKind.SSBoss,
            IsSSBossConfirmedSpawned = true,
            WorldId = worldId,
            WorldName = _gameData.GetWorldName(worldId),
            TerritoryId = zone.TerritoryId,
            MapId = mapId,
            ZoneName = _gameData.GetZoneName(zone.TerritoryId),
            Instance = _gameActions.GetCurrentInstance(),
            MapCoords = mapCoords,
            WorldPosition = worldPos,
            EntityId = entityId,
            Source = TargetSource.SceneSSSpawn,
            Reporter = "SceneSSMonitor",
            DiscoveredUtc = utcNow,
        };

        _queue.TryEnqueue(target, utcNow, settings, out _);
    }

    public void Dispose()
    {
        _chatGui.LogMessage -= OnLogMessage;
        _clientState.TerritoryChanged -= OnTerritoryChanged;
    }
}
