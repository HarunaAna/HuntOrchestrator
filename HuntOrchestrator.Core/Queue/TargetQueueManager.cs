using HuntOrchestrator.Core.Models;
using HuntOrchestrator.Core.Parsing;

namespace HuntOrchestrator.Core.Queue;

/// <summary>
/// F1 狩猎目标队列管理：
/// - 支持去重窗口、过期清理与击杀播报即时失效；
/// - 区分 7S（7.0 黄金的遗产 S 怪）与其他版本 S 怪（2.0–6.0）；
/// - 支持同服多区域恶名精英优先连打与“同服有后续目标时不退队”检测。
/// </summary>
public sealed class TargetQueueManager
{
    private readonly object _lock = new();
    private readonly List<HuntTarget> _queue = [];
    private readonly Dictionary<string, DateTime> _recentSeenKeys = new(StringComparer.OrdinalIgnoreCase);

    public IReadOnlyList<HuntTarget> Snapshot()
    {
        lock (_lock)
        {
            return _queue.ToArray();
        }
    }

    public int Count
    {
        get
        {
            lock (_lock) return _queue.Count;
        }
    }

    public bool TryEnqueue(HuntTarget target, DateTime utcNow, OrchestratorSettings settings, out string reason, uint currentWorldId = 0)
    {
        if (target.ExpansionTier == HuntExpansionTier.Unknown)
            target.ExpansionTier = HuntExpansionCatalog.ResolveTier(target.TerritoryId, target.ZoneName);

        // 严格区分 SS 前置与 SS 本体：前置绝不入队，未确认生成的模糊 SS 也不提前入队
        var ssKind = target.SSEntityKind != SSEntityKind.NotSS
            ? target.SSEntityKind
            : SSCatalog.Classify(target.MobNameId, target.Name, null, target.Rank);
        target.SSEntityKind = ssKind;

        if (settings.IgnoreSSMinions && ssKind == SSEntityKind.SSMinion)
        {
            reason = "已拦截：目标为 SS 前置随从，不执行任何操作，等待 SS 本体生成";
            return false;
        }

        if (settings.RequireSSBossConfirmedSpawned &&
            target.Source != TargetSource.Manual &&
            target.Rank == HuntRank.SS &&
            (!target.IsSSBossConfirmedSpawned || ssKind == SSEntityKind.AmbiguousSS))
        {
            reason = "已拦截：SS 本体尚未确认从场景中生成，暂不前往";
            return false;
        }

        // 强制国服 Sonar 节点校验：拦截来自国际服 Sonar 的非国服 28 服目标
        if (settings.EnforceCnSonarNodeOnly &&
            target.Source == TargetSource.Sonar &&
            target.WorldId != 0 &&
            !CnWorldCatalog.IsCnWorldId(target.WorldId))
        {
            reason = $"已拦截：非国服服务器 ID ({target.WorldId} / {target.WorldName})，已拒绝国际服 Sonar 数据";
            return false;
        }

        // 跨大区入队策略校验：
        // - 车头显式跨区集结指令（IsTravelOnly && AllowCrossDcForConductorRelocate）仅受大区白名单约束；
        // - 普通狩猎目标按 CrossDataCenterPolicy + AllowedCrossDataCenters 大区白名单控制。
        if (target.Source != TargetSource.Manual &&
            currentWorldId != 0 &&
            target.WorldId != 0 &&
            !CnWorldCatalog.IsSameDataCenter(currentWorldId, target.WorldId, null, target.WorldName))
        {
            var bypassDisabledPolicy = target.IsTravelOnly && settings.AllowCrossDcForConductorRelocate;
            if (!bypassDisabledPolicy && settings.CrossDataCenterPolicy == CrossDataCenterPolicy.Disabled)
            {
                reason = $"已忽略外大区目标 ({target.WorldName}，与当前大区不同且未开启允许跨大区传送)";
                return false;
            }

            if (!CnWorldCatalog.IsAllowedCrossDataCenterTarget(currentWorldId, target.WorldId, settings.AllowedCrossDataCenters, target.WorldName))
            {
                var dcName = CnWorldCatalog.ResolveDataCenter(target.WorldId, target.WorldName);
                reason = $"已拦截：目标所在大区 ({dcName}/{target.WorldName}) 未在允许跨大区白名单中";
                return false;
            }
        }

        // S 怪模式下按 7S / 其他 S 开关过滤（手动目标与跨区集结指令除外）
        if (!target.IsTravelOnly && target.Source != TargetSource.Manual && target.Rank is HuntRank.S or HuntRank.SS)
        {
            var is7S = HuntExpansionCatalog.Is7S(target);
            if (is7S && !settings.Accept7SRank)
            {
                reason = "当前已关闭接收 7S 目标";
                return false;
            }
            if (!is7S && !settings.AcceptOtherSRank)
            {
                reason = "当前已关闭接收其他版本 S 怪目标";
                return false;
            }
        }

        lock (_lock)
        {
            PruneExpiredLocked(utcNow, settings);

            var key = target.DedupeKey;
            var existing = _queue.FirstOrDefault(x =>
                string.Equals(x.DedupeKey, key, StringComparison.OrdinalIgnoreCase) ||
                IsSameLocationTarget(x, target));
            if (existing is not null)
            {
                existing.MapCoords = target.MapCoords;
                existing.ExactWorldXZ = target.ExactWorldXZ ?? existing.ExactWorldXZ;
                existing.WorldPosition = target.WorldPosition ?? existing.WorldPosition;
                existing.DiscoveredUtc = utcNow;
                if (existing.Instance == 0 && target.Instance > 0) existing.Instance = target.Instance;
                if (target.Source == TargetSource.ShoutCoordinate) existing.Source = TargetSource.ShoutCoordinate;
                _recentSeenKeys[key] = utcNow;
                reason = "同点位重复报点，已合并去重";
                return false;
            }

            if (_recentSeenKeys.TryGetValue(key, out var lastSeen) &&
                (utcNow - lastSeen).TotalSeconds < settings.DedupeWindowSeconds)
            {
                reason = "短时间内重复播报，已自动去重";
                return false;
            }

            _queue.Add(target);
            _recentSeenKeys[key] = utcNow;
            reason = "已入队";
            return true;
        }
    }

    /// <summary>检测队列中是否仍有同大区（含本服）未过期、未击杀的有效目标。</summary>
    public bool HasCurrentDataCenterEligibleTarget(uint currentWorldId, DateTime utcNow, OrchestratorSettings settings)
    {
        lock (_lock)
        {
            PruneExpiredLocked(utcNow, settings);
            for (var i = 0; i < _queue.Count; i++)
            {
                var item = _queue[i];
                if (item.IsKilled) continue;
                if (currentWorldId == 0 || item.WorldId == 0 || CnWorldCatalog.IsSameDataCenter(currentWorldId, item.WorldId))
                    return true;
            }
            return false;
        }
    }

    /// <summary>预览队列中下一个符合大区白名单的跨大区候选目标（用于“本区吃完宽限倒计时”提示）。</summary>
    public HuntTarget? PeekNextCrossDataCenterCandidate(uint currentWorldId, DateTime utcNow, OrchestratorSettings settings)
    {
        if (currentWorldId == 0 || settings.CrossDataCenterPolicy == CrossDataCenterPolicy.Disabled)
            return null;

        lock (_lock)
        {
            PruneExpiredLocked(utcNow, settings);
            HuntTarget? best = null;
            var bestScore = int.MinValue;
            for (var i = 0; i < _queue.Count; i++)
            {
                var item = _queue[i];
                if (item.IsKilled || item.WorldId == 0) continue;
                if (CnWorldCatalog.IsSameDataCenter(currentWorldId, item.WorldId, null, item.WorldName)) continue;
                if (!CnWorldCatalog.IsAllowedCrossDataCenterTarget(currentWorldId, item.WorldId, settings.AllowedCrossDataCenters, item.WorldName))
                    continue;

                var score = 0;
                if (settings.Prioritize7SOverOtherS && HuntExpansionCatalog.Is7S(item))
                    score += 300;
                if (item.Source is TargetSource.ShoutCoordinate or TargetSource.ATrainChat)
                    score += 200;
                score -= i;
                if (score > bestScore)
                {
                    bestScore = score;
                    best = item;
                }
            }
            return best;
        }
    }

    public HuntTarget? DequeueNext(
        DateTime utcNow,
        OrchestratorSettings settings,
        uint currentWorldId = 0,
        uint currentTerritoryId = 0,
        HuntExpansionTier currentTier = HuntExpansionTier.Unknown,
        bool allowCrossDataCenterNow = true)
    {
        lock (_lock)
        {
            PruneExpiredLocked(utcNow, settings);
            if (_queue.Count == 0)
                return null;

            // A 车模式严格按车头播报先后顺序（FIFO）执行，不打乱车序
            if (settings.Mode == OperationMode.ATrain)
            {
                while (_queue.Count > 0)
                {
                    var fifo = _queue[0];
                    _queue.RemoveAt(0);
                    if (!fifo.IsKilled)
                        return fifo;
                }
                return null;
            }

            // 预扫描是否存在同大区存活目标，确保「本区吃完再跨大区」策略绝不提前切区
            var hasAnySameDc = false;
            if (currentWorldId != 0)
            {
                for (var i = 0; i < _queue.Count; i++)
                {
                    var item = _queue[i];
                    if (item.IsKilled) continue;
                    if (item.WorldId == 0 || CnWorldCatalog.IsSameDataCenter(currentWorldId, item.WorldId))
                    {
                        hasAnySameDc = true;
                        break;
                    }
                }
            }

            // S 怪 / 混合模式：智能排序
            // 1) 同服优先（+2000） > 同大区跨服（+1000） > 跨大区（+0）
            // 2) 7S 优先于其他 S 怪（+300）
            // 3) S 车车头/喊话坐标显式指引优先于后台 Sonar 轮询（+200）
            // 4) 同服同地区优先（+80）
            // 5) 先进先出
            var bestIndex = -1;
            var bestScore = int.MinValue;
            for (var i = 0; i < _queue.Count; i++)
            {
                var item = _queue[i];
                if (item.IsKilled) continue;

                var isSameWorld = currentWorldId != 0 && (item.WorldId == 0 || item.WorldId == currentWorldId);
                var isSameDc = currentWorldId == 0 || item.WorldId == 0 || CnWorldCatalog.IsSameDataCenter(currentWorldId, item.WorldId, null, item.WorldName);

                if (!isSameDc && !(item.IsTravelOnly && settings.AllowCrossDcForConductorRelocate))
                {
                    if (settings.CrossDataCenterPolicy == CrossDataCenterPolicy.AfterCurrentDcExhausted)
                    {
                        if (hasAnySameDc || !allowCrossDataCenterNow)
                            continue;
                        if (!CnWorldCatalog.IsAllowedCrossDataCenterTarget(currentWorldId, item.WorldId, settings.AllowedCrossDataCenters, item.WorldName))
                            continue;
                    }
                    else if (settings.CrossDataCenterPolicy == CrossDataCenterPolicy.AlwaysAllowed)
                    {
                        if (!CnWorldCatalog.IsAllowedCrossDataCenterTarget(currentWorldId, item.WorldId, settings.AllowedCrossDataCenters, item.WorldName))
                            continue;
                    }
                }

                var score = 0;
                if (settings.PrioritizeSameWorldBeforeCrossWorld && isSameWorld)
                    score += 2000;
                if (isSameDc)
                    score += 1000;

                if (settings.Prioritize7SOverOtherS && HuntExpansionCatalog.Is7S(item))
                    score += 300;
                else if (currentTier != HuntExpansionTier.Unknown && item.ExpansionTier == currentTier)
                    score += 120;

                if (item.Source is TargetSource.ShoutCoordinate or TargetSource.ATrainChat)
                    score += 200;

                if (isSameWorld && currentTerritoryId != 0 && item.TerritoryId == currentTerritoryId)
                    score += 80;

                // 保证同分时先进先出
                score -= i;

                if (score > bestScore)
                {
                    bestScore = score;
                    bestIndex = i;
                }
            }

            if (bestIndex < 0)
                return null;

            var chosen = _queue[bestIndex];
            _queue.RemoveAt(bestIndex);
            return chosen;
        }
    }

    /// <summary>
    /// 检测当前服务器队列中是否仍存在符合保队条件的其他地区（或本区）恶名精英，
    /// 用于在击杀后决定是否跳过退队直接继续传送寻路。
    /// </summary>
    public bool HasSameWorldRemainingTarget(
        uint currentWorldId,
        HuntTarget? completedTarget,
        DateTime utcNow,
        OrchestratorSettings settings,
        out HuntTarget? nextSameWorld)
    {
        nextSameWorld = null;
        if (currentWorldId == 0)
            return false;

        lock (_lock)
        {
            PruneExpiredLocked(utcNow, settings);

            var completedIs7S = completedTarget is not null && HuntExpansionCatalog.Is7S(completedTarget);
            foreach (var item in _queue)
            {
                if (item.IsKilled) continue;
                var sameWorld = item.WorldId == 0 || item.WorldId == currentWorldId;
                if (!sameWorld) continue;

                var candidateIs7S = HuntExpansionCatalog.Is7S(item);
                var policyAllows = settings.SameWorldKeepPartyPolicy switch
                {
                    SameWorldKeepPartyPolicy.KeepForAnySameWorldMark => true,
                    SameWorldKeepPartyPolicy.KeepForSameTierOnly => completedTarget is null || (completedIs7S == candidateIs7S),
                    SameWorldKeepPartyPolicy.KeepFor7SOnly => candidateIs7S,
                    _ => true,
                };

                if (policyAllows)
                {
                    nextSameWorld = item;
                    return true;
                }
            }

            return false;
        }
    }

    /// <summary>判断两个目标是否指向同一服务器、同一地图、同一分线的近似同一点位（防喊话+呼喊双发或坐标小数微差重复入队）。</summary>
    public static bool IsSameLocationTarget(HuntTarget a, HuntTarget b, float coordTolerance = 2.5f)
    {
        var sameWorld = (a.WorldId == 0 || b.WorldId == 0 || a.WorldId == b.WorldId) ||
                        (!string.IsNullOrWhiteSpace(a.WorldName) && !string.IsNullOrWhiteSpace(b.WorldName) &&
                         string.Equals(a.WorldName.Trim(), b.WorldName.Trim(), StringComparison.OrdinalIgnoreCase));
        if (!sameWorld)
            return false;
        if (a.TerritoryId == 0 || b.TerritoryId == 0 || a.TerritoryId != b.TerritoryId)
            return false;
        if (a.Instance != 0 && b.Instance != 0 && a.Instance != b.Instance)
            return false;
        if (a.MapCoords == default || b.MapCoords == default)
            return false;

        return System.Numerics.Vector2.Distance(a.MapCoords, b.MapCoords) <= coordTolerance;
    }

    /// <summary>
    /// 若队列中已有尚未执行的车头跨服/跨区集结任务，将第二句补发的集结地图与大水晶名合并到该任务上。
    /// </summary>
    public bool TryAttachRallyPointToQueuedRelocate(uint territoryId, string zoneName, string preferredAetheryteName, out HuntTarget? merged)
    {
        merged = null;
        lock (_lock)
        {
            for (var i = _queue.Count - 1; i >= 0; i--)
            {
                var item = _queue[i];
                if (!item.IsTravelOnly || item.IsKilled) continue;
                if (territoryId != 0) item.TerritoryId = territoryId;
                if (!string.IsNullOrWhiteSpace(zoneName)) item.ZoneName = zoneName;
                if (!string.IsNullOrWhiteSpace(preferredAetheryteName)) item.PreferredAetheryteName = preferredAetheryteName;
                merged = item;
                return true;
            }
            return false;
        }
    }

    public bool RemoveById(string id)
    {
        lock (_lock)
        {
            var idx = _queue.FindIndex(t => t.Id == id);
            if (idx < 0) return false;
            _queue.RemoveAt(idx);
            return true;
        }
    }

    public void Clear()
    {
        lock (_lock)
        {
            _queue.Clear();
            _recentSeenKeys.Clear();
        }
    }

    public int MarkKilled(uint worldId, uint territoryId, uint instance, string? mobName, out bool matchedAny)
    {
        lock (_lock)
        {
            var removed = 0;
            for (var i = _queue.Count - 1; i >= 0; i--)
            {
                if (MatchesTarget(_queue[i], worldId, territoryId, instance, mobName))
                {
                    _queue[i].IsKilled = true;
                    _queue.RemoveAt(i);
                    removed++;
                }
            }

            matchedAny = removed > 0;
            return removed;
        }
    }

    public static bool MatchesTarget(HuntTarget target, uint worldId, uint territoryId, uint instance, string? mobName)
    {
        if (worldId != 0 && target.WorldId != 0 && target.WorldId != worldId)
            return false;
        if (territoryId != 0 && target.TerritoryId != 0 && target.TerritoryId != territoryId)
            return false;
        if (instance != 0 && target.Instance != 0 && target.Instance != instance)
            return false;

        if (!string.IsNullOrWhiteSpace(mobName) && !string.IsNullOrWhiteSpace(target.Name))
        {
            return target.Name.Equals(mobName.Trim(), StringComparison.OrdinalIgnoreCase)
                || target.Name.Contains(mobName.Trim(), StringComparison.OrdinalIgnoreCase)
                || mobName.Trim().Contains(target.Name, StringComparison.OrdinalIgnoreCase);
        }

        return territoryId != 0 && target.TerritoryId == territoryId;
    }

    public int PruneExpired(DateTime utcNow, OrchestratorSettings settings)
    {
        lock (_lock)
        {
            return PruneExpiredLocked(utcNow, settings);
        }
    }

    private int PruneExpiredLocked(DateTime utcNow, OrchestratorSettings settings)
    {
        var expiry = TimeSpan.FromSeconds(Math.Max(30, settings.TargetExpirySeconds));
        var removed = _queue.RemoveAll(t => t.IsKilled || (utcNow - t.DiscoveredUtc) > expiry);

        var dedupeExpiry = TimeSpan.FromSeconds(Math.Max(10, settings.DedupeWindowSeconds * 2));
        var staleKeys = _recentSeenKeys.Where(kv => (utcNow - kv.Value) > dedupeExpiry).Select(kv => kv.Key).ToArray();
        foreach (var k in staleKeys)
            _recentSeenKeys.Remove(k);

        return removed;
    }
}
