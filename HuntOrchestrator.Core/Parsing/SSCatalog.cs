using System.Numerics;
using HuntOrchestrator.Core.Models;

namespace HuntOrchestrator.Core.Parsing;

public enum SSEntityKind
{
    NotSS = 0,
    SSMinion = 1,
    SSBoss = 2,
    AmbiguousSS = 3,
}

public enum SSReconLogOutcome
{
    None = 0,
    ReconStarted = 1,
    ReconFailed = 2,
    BossSpawned = 3,
}

/// <summary>
/// 5.0 / 6.0 / 7.0 SS 级恶名精英「前置随从（Minion）」与「SS 本体（Boss）」权威区分表，
/// 包含精确 BNpcName ID、中英文名称、原生场景刷新日志 ID（9332 / 9334 / 9331）与各图固定本体坐标。
/// </summary>
public static class SSCatalog
{
    // 原生游戏系统日志 ID
    /// <summary>特殊恶名精英的手下开始了侦察活动……（4只前置小怪刷新）</summary>
    public const uint ReconStartedLogMessageId = 9332;
    /// <summary>特殊恶名精英的手下侦察结束回去了……（前置超时撤退，本体未刷）</summary>
    public const uint ReconFailedLogMessageId = 9334;
    /// <summary>感觉到了强大的恶名精英的气息……（前置全灭，SS本体已从场景生成！）</summary>
    public const uint BossSpawnedLogMessageId = 9331;

    // BNpcName IDs（与国服/国际服游戏客户端一致）
    public const uint SSForgivenRebellionId = 8915;   // 5.0 SS 本体：得到宽恕的叛乱
    public const uint SSForgivenGossipId = 8916;      // 5.0 SS 前置：得到宽恕的流言
    public const uint SSKerId = 10615;                // 6.0 SS 本体：克尔
    public const uint SSKerShroudId = 10616;          // 6.0 SS 前置：克尔的侍从
    public const uint SSArchAethereaterId = 13406;    // 7.0 SS 本体：水晶化身之王
    public const uint SSCrystalIncarnationId = 13407; // 7.0 SS 前置：水晶化身

    public sealed record SSZoneBossInfo(
        uint TerritoryId,
        HuntExpansionTier Tier,
        string ZoneName,
        uint MinionNameId,
        string MinionName,
        uint BossNameId,
        string BossName,
        Vector2 FixedBossCoords);

    public static readonly IReadOnlyList<SSZoneBossInfo> Zones =
    [
        // 7.0 黄金的遗产 (7SS) — 水晶化身 (13407) -> 水晶化身之王 (13406)
        new(1187, HuntExpansionTier.Dawntrail7S, "奥阔帕恰山", SSCrystalIncarnationId, "水晶化身", SSArchAethereaterId, "水晶化身之王", new(26.0f, 27.9f)),
        new(1188, HuntExpansionTier.Dawntrail7S, "克扎玛乌卡湿地", SSCrystalIncarnationId, "水晶化身", SSArchAethereaterId, "水晶化身之王", new(13.8f, 14.8f)),
        new(1189, HuntExpansionTier.Dawntrail7S, "亚克特尔树海", SSCrystalIncarnationId, "水晶化身", SSArchAethereaterId, "水晶化身之王", new(29.7f, 19.0f)),
        new(1190, HuntExpansionTier.Dawntrail7S, "夏劳尼荒野", SSCrystalIncarnationId, "水晶化身", SSArchAethereaterId, "水晶化身之王", new(13.3f, 13.3f)),
        new(1191, HuntExpansionTier.Dawntrail7S, "遗产之地", SSCrystalIncarnationId, "水晶化身", SSArchAethereaterId, "水晶化身之王", new(17.5f, 20.4f)),
        new(1192, HuntExpansionTier.Dawntrail7S, "活着的记忆", SSCrystalIncarnationId, "水晶化身", SSArchAethereaterId, "水晶化身之王", new(34.4f, 26.3f)),

        // 6.0 晓月之终途 (6SS) — 克尔的侍从 (10616) -> 克尔 (10615)
        new(956, HuntExpansionTier.Endwalker6S, "迷津", SSKerShroudId, "克尔的侍从", SSKerId, "克尔", new(25.0f, 16.0f)),
        new(957, HuntExpansionTier.Endwalker6S, "萨维奈岛", SSKerShroudId, "克尔的侍从", SSKerId, "克尔", new(24.3f, 16.8f)),
        new(958, HuntExpansionTier.Endwalker6S, "加雷马", SSKerShroudId, "克尔的侍从", SSKerId, "克尔", new(19.7f, 23.8f)),
        new(959, HuntExpansionTier.Endwalker6S, "叹息海", SSKerShroudId, "克尔的侍从", SSKerId, "克尔", new(18.7f, 30.4f)),
        new(960, HuntExpansionTier.Endwalker6S, "天外天垓", SSKerShroudId, "克尔的侍从", SSKerId, "克尔", new(15.0f, 29.0f)),
        new(961, HuntExpansionTier.Endwalker6S, "厄尔庇斯", SSKerShroudId, "克尔的侍从", SSKerId, "克尔", new(22.7f, 19.8f)),

        // 5.0 暗影之逆焰 (5SS) — 得到宽恕的流言 (8916) -> 得到宽恕的叛乱 (8915)
        new(813, HuntExpansionTier.Shadowbringers5S, "雷克兰德", SSForgivenGossipId, "得到宽恕的流言", SSForgivenRebellionId, "得到宽恕的叛乱", new(23.0f, 22.0f)),
        new(814, HuntExpansionTier.Shadowbringers5S, "珂露西亚岛", SSForgivenGossipId, "得到宽恕的流言", SSForgivenRebellionId, "得到宽恕的叛乱", new(35.0f, 10.0f)),
        new(815, HuntExpansionTier.Shadowbringers5S, "安穆·艾兰", SSForgivenGossipId, "得到宽恕的流言", SSForgivenRebellionId, "得到宽恕的叛乱", new(27.3f, 35.7f)),
        new(816, HuntExpansionTier.Shadowbringers5S, "伊尔美格", SSForgivenGossipId, "得到宽恕的流言", SSForgivenRebellionId, "得到宽恕的叛乱", new(13.0f, 23.0f)),
        new(817, HuntExpansionTier.Shadowbringers5S, "拉凯提卡大森林", SSForgivenGossipId, "得到宽恕的流言", SSForgivenRebellionId, "得到宽恕的叛乱", new(24.5f, 37.0f)),
        new(818, HuntExpansionTier.Shadowbringers5S, "黑风海", SSForgivenGossipId, "得到宽恕的流言", SSForgivenRebellionId, "得到宽恕的叛乱", new(13.0f, 22.0f)),
    ];

    private static readonly Dictionary<uint, SSZoneBossInfo> ByTerritory = Zones.ToDictionary(z => z.TerritoryId);

    private static readonly string[] MinionHintKeywords =
    [
        "前置", "随从", "手下", "侦察", "小怪", "1号", "2号", "3号", "4号",
        "minion", "minions", "recon", "forgiven gossip", "ker shroud", "crystal incarnation",
        "得到宽恕的流言", "克尔的侍从",
    ];

    public static bool IsSSBossId(uint nameId) => nameId is
        SSForgivenRebellionId or SSKerId or SSArchAethereaterId;

    public static bool IsSSMinionId(uint nameId) => nameId is
        SSForgivenGossipId or SSKerShroudId or SSCrystalIncarnationId;

    public static bool TryGetZone(uint territoryId, out SSZoneBossInfo info) =>
        ByTerritory.TryGetValue(territoryId, out info!);

    /// <summary>
    /// 严格区分 SS 前置随从 与 SS 本体：
    /// 注意「水晶化身之王」包含子串「水晶化身」、「克尔的侍从」包含子串「克尔」，
    /// 因此必须先精确判断具体名称与 ID，绝不误把本体当成前置，也绝不把前置当成本体！
    /// </summary>
    public static SSEntityKind Classify(uint nameId, string? mobName, string? rawText, HuntRank rankHint)
    {
        if (IsSSMinionId(nameId))
            return SSEntityKind.SSMinion;
        if (IsSSBossId(nameId))
            return SSEntityKind.SSBoss;

        var combined = $"{mobName} {rawText}";
        if (string.IsNullOrWhiteSpace(combined))
            return rankHint == HuntRank.SS ? SSEntityKind.AmbiguousSS : SSEntityKind.NotSS;

        // 1. 优先精确识别具体 SS 前置名称或前置提示词
        if (combined.Contains("得到宽恕的流言", StringComparison.OrdinalIgnoreCase) ||
            combined.Contains("Forgiven Gossip", StringComparison.OrdinalIgnoreCase) ||
            combined.Contains("克尔的侍从", StringComparison.OrdinalIgnoreCase) ||
            combined.Contains("Ker Shroud", StringComparison.OrdinalIgnoreCase) ||
            combined.Contains("Crystal Incarnation", StringComparison.OrdinalIgnoreCase))
        {
            return SSEntityKind.SSMinion;
        }

        // 2. 精确识别 SS 本体名称（必须在检查“水晶化身”之前检查“水晶化身之王”！）
        var mentionsBossName =
            combined.Contains("水晶化身之王", StringComparison.OrdinalIgnoreCase) ||
            combined.Contains("Arch Aethereater", StringComparison.OrdinalIgnoreCase) ||
            combined.Contains("得到宽恕的叛乱", StringComparison.OrdinalIgnoreCase) ||
            combined.Contains("Forgiven Rebellion", StringComparison.OrdinalIgnoreCase) ||
            combined.Contains("SS本体", StringComparison.OrdinalIgnoreCase) ||
            combined.Contains("本体已出", StringComparison.OrdinalIgnoreCase) ||
            combined.Contains("本体已刷", StringComparison.OrdinalIgnoreCase) ||
            combined.Contains("本体刷新", StringComparison.OrdinalIgnoreCase) ||
            combined.Contains("本体现身", StringComparison.OrdinalIgnoreCase);

        // 对“克尔”做排除“克尔的侍从”后的精确判定
        if (!mentionsBossName &&
            (combined.Contains("克尔", StringComparison.OrdinalIgnoreCase) && !combined.Contains("克尔的侍从", StringComparison.OrdinalIgnoreCase)))
        {
            mentionsBossName = true;
        }

        // 对“水晶化身”做排除“水晶化身之王”后的精确判定 -> 一定是前置！
        if (!mentionsBossName && combined.Contains("水晶化身", StringComparison.OrdinalIgnoreCase))
        {
            return SSEntityKind.SSMinion;
        }

        // 3. 检查通用前置提示词（例如 “SS前置”、“前置小怪”、“1号”、“侦察” 等）
        var mentionsMinionHint = MinionHintKeywords.Any(k => combined.Contains(k, StringComparison.OrdinalIgnoreCase));
        if (mentionsMinionHint && !mentionsBossName)
            return SSEntityKind.SSMinion;

        if (mentionsBossName)
            return SSEntityKind.SSBoss;

        if (rankHint == HuntRank.SS ||
            combined.Contains("[SS]", StringComparison.OrdinalIgnoreCase) ||
            combined.Contains("SS级", StringComparison.OrdinalIgnoreCase) ||
            combined.Contains("SS怪", StringComparison.OrdinalIgnoreCase) ||
            combined.Contains("7SS", StringComparison.OrdinalIgnoreCase))
        {
            return SSEntityKind.AmbiguousSS;
        }

        return SSEntityKind.NotSS;
    }
}

/// <summary>
/// 确定性 SS 前置侦察 -> SS 本体场景生成追踪器：
/// - 9332 / 场景目击前置小怪：仅进入静默观察态，不触发任何传送/移动/战斗；
/// - 9334 / 切图 / 超时：清空观察态，绝不触发前往；
/// - 9331（前置全灭且本图有效观察态）或 场景对象表直接刷出 SS 本体实体：确认本体生成，放行前往！
/// </summary>
public sealed class SSReconSessionTracker
{
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromMinutes(12);

    private readonly TimeSpan _timeout;
    private uint? _reconTerritoryId;
    private uint _reconWorldId;
    private DateTime _reconStartedUtc;

    public uint? ActiveReconTerritoryId => _reconTerritoryId;
    public uint ActiveReconWorldId => _reconWorldId;
    public DateTime ReconStartedUtc => _reconStartedUtc;

    public SSReconSessionTracker(TimeSpan? timeout = null)
    {
        _timeout = timeout ?? DefaultTimeout;
    }

    public bool IsReconActive(uint territoryId, uint worldId, DateTime utcNow) =>
        _reconTerritoryId == territoryId &&
        _reconWorldId == worldId &&
        utcNow >= _reconStartedUtc &&
        (utcNow - _reconStartedUtc) <= _timeout;

    public void ArmFromMinionSighting(uint territoryId, uint worldId, DateTime utcNow)
    {
        if (!SSCatalog.TryGetZone(territoryId, out _)) return;
        if (IsReconActive(territoryId, worldId, utcNow)) return;
        _reconTerritoryId = territoryId;
        _reconWorldId = worldId;
        _reconStartedUtc = utcNow;
    }

    public void OnTerritoryChanged(uint newTerritoryId)
    {
        if (_reconTerritoryId.HasValue && _reconTerritoryId.Value != newTerritoryId)
            Clear();
    }

    public void Clear()
    {
        _reconTerritoryId = null;
        _reconWorldId = 0;
        _reconStartedUtc = default;
    }

    public SSReconLogOutcome HandleLogMessage(uint logMessageId, uint territoryId, uint worldId, DateTime utcNow)
    {
        if (!SSCatalog.TryGetZone(territoryId, out _))
            return SSReconLogOutcome.None;

        if (logMessageId == SSCatalog.ReconStartedLogMessageId)
        {
            _reconTerritoryId = territoryId;
            _reconWorldId = worldId;
            _reconStartedUtc = utcNow;
            return SSReconLogOutcome.ReconStarted;
        }

        if (logMessageId == SSCatalog.ReconFailedLogMessageId)
        {
            if (_reconTerritoryId == territoryId)
                Clear();
            return SSReconLogOutcome.ReconFailed;
        }

        if (logMessageId == SSCatalog.BossSpawnedLogMessageId)
        {
            if (IsReconActive(territoryId, worldId, utcNow))
            {
                Clear();
                return SSReconLogOutcome.BossSpawned;
            }
            return SSReconLogOutcome.None;
        }

        return SSReconLogOutcome.None;
    }
}
