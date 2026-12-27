using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Reflection;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using HuntOrchestrator.Core.Models;
using HuntOrchestrator.Core.Parsing;

namespace HuntOrchestrator.Ipc;

public enum SonarRegionStatus
{
    Offline = 0,
    CnVerified = 1,
    CnClientPending = 2,
    GlobalSuspected = 3,
    Unknown = 4,
}

/// <summary>
/// 国服 Sonar 插件适配层：
/// 1) 自动检测本地加载的 Sonar 插件实例与中继节点，验证是否为国服节点而非国际服节点；
/// 2) 启用 EnforceCnSonarNodeOnly 时严格只接收国服 28 服（陆行鸟/莫古力/猫小胖/豆豆柴）数据；
/// 3) 严格区分 SS 前置随从（13407/10616/8916）与 SS 本体（13406/10615/8915），绝不将 SS 前置输出为目标。
/// </summary>
public sealed class SonarAdapter
{
    private const BindingFlags Flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;

    private readonly IDalamudPluginInterface _pluginInterface;
    private readonly ICommandManager _commandManager;
    private readonly IPlayerState _playerState;
    private readonly IPluginLog _log;

    public string LastStatus { get; private set; } = "未检测";
    public string DetectedPluginName { get; private set; } = "未加载";
    public string DetectedEndpoint { get; private set; } = string.Empty;
    public SonarRegionStatus RegionStatus { get; private set; } = SonarRegionStatus.Offline;
    public int LastCnEntryCount { get; private set; }
    public int LastRejectedNonCnCount { get; private set; }
    public int LastSkippedSSMinionCount { get; private set; }

    public SonarAdapter(
        IDalamudPluginInterface pluginInterface,
        ICommandManager commandManager,
        IPlayerState playerState,
        IPluginLog log)
    {
        _pluginInterface = pluginInterface;
        _commandManager = commandManager;
        _playerState = playerState;
        _log = log;
    }

    public bool IsPluginLoaded =>
        _commandManager.Commands.ContainsKey("/sonar") ||
        _pluginInterface.InstalledPlugins.Any(p =>
            p.IsLoaded && p.InternalName.Contains("Sonar", StringComparison.OrdinalIgnoreCase));

    public bool IsRelayConnected
    {
        get
        {
            var client = ResolveSonarClient(out _);
            if (client is null) return false;
            var conn = ReadMember(client, "Connection");
            return ReadMember(conn, "IsConnected") is true;
        }
    }

    /// <summary>检查当前 Sonar 插件加载来源、连接端点与服务器归属（国服 vs 国际服）。</summary>
    public SonarRegionStatus InspectNodeRegion()
    {
        if (!IsPluginLoaded)
        {
            DetectedPluginName = "未加载";
            DetectedEndpoint = string.Empty;
            RegionStatus = SonarRegionStatus.Offline;
            return RegionStatus;
        }

        var loadedPlugin = _pluginInterface.InstalledPlugins
            .FirstOrDefault(p => p.IsLoaded && p.InternalName.Contains("Sonar", StringComparison.OrdinalIgnoreCase));
        DetectedPluginName = loadedPlugin?.InternalName ?? "Sonar(/sonar)";

        var client = ResolveSonarClient(out _);
        if (client is null)
        {
            RegionStatus = IsCurrentPlayerOnCnWorld() ? SonarRegionStatus.CnClientPending : SonarRegionStatus.Unknown;
            return RegionStatus;
        }

        // 反射探测连接对象上的端点/地址信息（不修改任何内部状态）
        var conn = ReadMember(client, "Connection");
        DetectedEndpoint = TryExtractEndpointString(conn) ?? TryExtractEndpointString(client) ?? string.Empty;

        var cnCount = 0;
        var nonCnCount = 0;
        try
        {
            var values = ExtractHuntStateValues(client);
            if (values is not null)
            {
                foreach (var state in values)
                {
                    if (state is null) continue;
                    var relay = ReadDeclaredRelay(state);
                    if (ReadMember(relay, "WorldId") is uint wid && wid != 0)
                    {
                        if (CnWorldCatalog.IsCnWorldId(wid)) cnCount++;
                        else nonCnCount++;
                    }
                }
            }
        }
        catch { /* 忽略并发快照异常 */ }

        if (nonCnCount > 0 && cnCount == 0)
        {
            RegionStatus = SonarRegionStatus.GlobalSuspected;
        }
        else if (cnCount > 0)
        {
            RegionStatus = SonarRegionStatus.CnVerified;
        }
        else if (CnWorldCatalog.LooksLikeGlobalSonarEndpoint(DetectedEndpoint))
        {
            RegionStatus = SonarRegionStatus.GlobalSuspected;
        }
        else if (IsCurrentPlayerOnCnWorld())
        {
            RegionStatus = SonarRegionStatus.CnClientPending;
        }
        else
        {
            RegionStatus = SonarRegionStatus.Unknown;
        }

        return RegionStatus;
    }

    /// <summary>
    /// 只读轮询国服 Sonar 本地追踪器中当前存活的 S 怪与已生成 SS 本体（严格过滤国际服数据与 SS 前置随从）。
    /// </summary>
    public bool TryPollAliveSRanks(
        Func<uint, string> resolveWorldName,
        Func<uint, string> resolveZoneName,
        Func<uint, uint> resolveMapId,
        Func<uint, Vector3, Vector2> worldToMapCoords,
        OrchestratorSettings settings,
        out List<HuntTarget> targets)
    {
        targets = [];
        try
        {
            InspectNodeRegion();
            var client = ResolveSonarClient(out _);
            if (client is null)
                return false;

            var values = ExtractHuntStateValues(client);
            if (values is null)
                return false;

            var cnAccepted = 0;
            var nonCnRejected = 0;
            var ssMinionSkipped = 0;

            foreach (var state in values)
            {
                if (state is null) continue;
                var status = ReadMember(state, "Status")?.ToString();
                if (status is not ("Found" or "Updated")) continue;

                var relay = ReadDeclaredRelay(state);
                if (relay is null) continue;

                var info = ReadMember(relay, "Info");
                var rankStr = ReadMember(info, "Rank")?.ToString();
                if (rankStr is not ("S" or "SS")) continue;

                if (ReadMember(relay, "Id") is not uint mobId || mobId == 0) continue;
                if (ReadMember(relay, "WorldId") is not uint worldId || worldId == 0) continue;
                if (ReadMember(relay, "ZoneId") is not uint territoryId || territoryId == 0) continue;
                if (ReadMember(relay, "InstanceId") is not uint instance || instance > 9) continue;
                if (ReadMember(relay, "ActorId") is not uint actorId || actorId is 0 or 0xE0000000) continue;
                if (ReadMember(relay, "CurrentHp") is not uint hp || hp == 0) continue;
                if (ReadMember(relay, "MaxHp") is not uint maxHp || maxHp <= 1 || hp > maxHp) continue;
                if (ReadMember(relay, "Release")?.ToString() == "Hold") continue;

                // 1) 强制校验国服 28 服（拦截国际服 Sonar 节点数据）
                if (settings.EnforceCnSonarNodeOnly && !CnWorldCatalog.IsCnWorldId(worldId))
                {
                    nonCnRejected++;
                    continue;
                }

                // 1.5) 按跨大区策略与允许大区白名单过滤（禁止跨大区时跳过外区；允许吃完跨大区/随时跨大区时放行白名单大区）
                var playerWorldId = _playerState.IsLoaded ? _playerState.CurrentWorld.RowId : 0u;
                if (playerWorldId != 0 && !CnWorldCatalog.IsSameDataCenter(playerWorldId, worldId))
                {
                    if (settings.CrossDataCenterPolicy == CrossDataCenterPolicy.Disabled ||
                        !CnWorldCatalog.IsAllowedCrossDataCenterTarget(playerWorldId, worldId, settings.AllowedCrossDataCenters))
                    {
                        continue;
                    }
                }

                var rawName = ReadMember(info, "Name")?.ToString() ?? $"Sonar-{mobId}";

                // 2) 严格区分 SS 前置与 SS 本体：前置随从 (13407/10616/8916) 绝不输出为可执行目标！
                var ssKind = SSCatalog.Classify(mobId, rawName, null, rankStr == "SS" ? HuntRank.SS : HuntRank.S);
                if (settings.IgnoreSSMinions && ssKind == SSEntityKind.SSMinion)
                {
                    ssMinionSkipped++;
                    continue;
                }

                if (rankStr == "SS" && settings.RequireSSBossConfirmedSpawned && !SSCatalog.IsSSBossId(mobId))
                {
                    ssMinionSkipped++;
                    continue;
                }

                var coords = ReadMember(relay, "Coords");
                Vector3? worldPos = null;
                if (coords is not null &&
                    ReadMember(coords, "X") is float cx &&
                    ReadMember(coords, "Z") is float cy &&
                    ReadMember(coords, "Y") is float cz &&
                    float.IsFinite(cx) && float.IsFinite(cy) && float.IsFinite(cz) &&
                    !(cx == 0 && cy == 0 && cz == 0))
                {
                    worldPos = new Vector3(cx, cy, cz);
                }

                var foundMs = ReadMember(state, "LastFound") is double lf && double.IsFinite(lf) && lf > 0
                    ? DateTimeOffset.FromUnixTimeMilliseconds((long)lf).UtcDateTime
                    : DateTime.UtcNow;

                var mapId = resolveMapId(territoryId);
                var zoneName = resolveZoneName(territoryId);
                var mapCoords = worldPos is { } wp ? worldToMapCoords(mapId, wp) : new Vector2(21f, 21f);
                var isSSBoss = rankStr == "SS" && SSCatalog.IsSSBossId(mobId);

                targets.Add(new HuntTarget
                {
                    MobNameId = mobId,
                    Name = rawName,
                    Rank = isSSBoss ? HuntRank.SS : HuntRank.S,
                    ExpansionTier = HuntExpansionCatalog.ResolveTier(territoryId, zoneName),
                    SSEntityKind = isSSBoss ? SSEntityKind.SSBoss : SSEntityKind.NotSS,
                    IsSSBossConfirmedSpawned = isSSBoss,
                    WorldId = worldId,
                    WorldName = resolveWorldName(worldId),
                    TerritoryId = territoryId,
                    MapId = mapId,
                    ZoneName = zoneName,
                    Instance = instance,
                    MapCoords = mapCoords,
                    WorldPosition = worldPos,
                    Source = TargetSource.Sonar,
                    Reporter = "SonarCN",
                    DiscoveredUtc = foundMs,
                });
                cnAccepted++;
            }

            LastCnEntryCount = cnAccepted;
            LastRejectedNonCnCount = nonCnRejected;
            LastSkippedSSMinionCount = ssMinionSkipped;

            LastStatus = $"国服存活 S/SS 本体={cnAccepted}" +
                         (ssMinionSkipped > 0 ? $" | 已跳过 SS 前置={ssMinionSkipped}" : "") +
                         (nonCnRejected > 0 ? $" | 已拦截非国服={nonCnRejected}" : "");
            return true;
        }
        catch (Exception ex)
        {
            LastStatus = $"追踪器读取降级：{ex.Message}";
            _log.Debug(ex, "Sonar 本地追踪器读取降级，继续依赖聊天播报监听");
            return false;
        }
    }

    public string RunHealthCheck()
    {
        var region = InspectNodeRegion();
        if (!IsPluginLoaded)
            return "离线：未检测到本地 Sonar 插件（聊天窗口仍可监听国服 Sonar 转发消息）";

        var connected = IsRelayConnected;
        var regionLabel = region switch
        {
            SonarRegionStatus.CnVerified => "国服节点已验证 (CN 28服)",
            SonarRegionStatus.CnClientPending => "国服环境（直连本地国服 Sonar，无国际服硬编码节点）",
            SonarRegionStatus.GlobalSuspected => "警告：疑似国际服 Sonar 节点（已启用非国服拦截！）",
            _ => "节点区域待确认",
        };
        var ep = string.IsNullOrWhiteSpace(DetectedEndpoint) ? "" : $" | 端点={DetectedEndpoint}";
        return $"在线 [{DetectedPluginName}] | {regionLabel} | 连接={connected}{ep} | {LastStatus}";
    }

    private bool IsCurrentPlayerOnCnWorld() =>
        _playerState.IsLoaded && CnWorldCatalog.IsCnWorldId(_playerState.CurrentWorld.RowId);

    private object? ResolveSonarClient(out Type? commandType)
    {
        commandType = null;
        if (!_commandManager.Commands.TryGetValue("/sonar", out var cmd) || cmd.Handler.Target is not { } target)
            return null;

        var type = target.GetType();
        commandType = type;
        if (!type.Name.Contains("SonarCommand", StringComparison.OrdinalIgnoreCase) &&
            !(type.FullName?.Contains("SonarPlugin", StringComparison.OrdinalIgnoreCase) ?? false))
        {
            return null;
        }

        return type.GetProperty("Client", Flags)?.GetValue(target);
    }

    private static IEnumerable? ExtractHuntStateValues(object client)
    {
        var trackers = ReadMember(client, "Trackers");
        var hunts = ReadMember(trackers, "Hunts");
        var data = ReadMember(hunts, "Data");
        var states = ReadMember(data, "States");
        return ReadMember(states, "Values") as IEnumerable;
    }

    private static object? ReadDeclaredRelay(object state) =>
        state.GetType().GetProperty("Relay", BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)?.GetValue(state)
        ?? ReadMember(state, "Relay");

    private static string? TryExtractEndpointString(object? obj)
    {
        if (obj is null) return null;
        string[] candidateProps = ["Endpoint", "EndPoint", "ServerUrl", "RelayUrl", "Url", "Uri", "Host", "Server", "Address"];
        foreach (var name in candidateProps)
        {
            var val = ReadMember(obj, name);
            var text = val?.ToString();
            if (!string.IsNullOrWhiteSpace(text) && text.Length <= 128 && (text.Contains('.') || text.Contains("://") || text.Contains(':')))
                return text;
        }
        return null;
    }

    private static object? ReadMember(object? instance, string name)
    {
        if (instance is null) return null;
        var t = instance.GetType();
        var prop = t.GetProperty(name, Flags);
        if (prop is not null) return prop.GetValue(instance);
        var field = t.GetField(name, Flags);
        return field?.GetValue(instance);
    }
}
