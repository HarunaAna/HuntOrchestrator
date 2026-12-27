using System.Numerics;

namespace HuntOrchestrator.Core.Models;

public enum OperationMode
{
    ATrain = 0,
    SRank = 1,
    MonitorOnly = 2,
}

public enum FsmState
{
    Idle = 0,
    PrepTravel = 1,
    PartyFinderJoin = 2,
    NavexTransit = 3,
    HoverStandby = 4,
    Combat = 5,
    PostCombat = 6,
}

public enum HuntRank
{
    Unknown = 0,
    B = 1,
    A = 2,
    S = 3,
    SS = 4,
    Fate = 5,
}

public enum TargetSource
{
    Sonar = 0,
    ATrainChat = 1,
    Manual = 2,
    ShoutCoordinate = 3,
    SceneSSSpawn = 4,
    ConductorRelocate = 5,
}

public enum HuntExpansionTier
{
    Unknown = 0,
    Dawntrail7S = 1,
    Endwalker6S = 2,
    Shadowbringers5S = 3,
    Stormblood4S = 4,
    Heavensward3S = 5,
    Arr2S = 6,
}

public enum SameWorldKeepPartyPolicy
{
    /// <summary>同服队列中存在任意其他地区的恶名精英时均不退队。</summary>
    KeepForAnySameWorldMark = 0,

    /// <summary>仅同分层连打（7S→7S 或 其他S→其他S）时不退队。</summary>
    KeepForSameTierOnly = 1,

    /// <summary>仅 7S 连打时不退队。</summary>
    KeepFor7SOnly = 2,
}

public enum CrossDataCenterPolicy
{
    /// <summary>严禁跨大区传送（仅允许同大区跨服）。</summary>
    Disabled = 0,

    /// <summary>本大区指定等级（7S / 其他S）全部吃完并经过确认宽限后，自动跨大区继续。</summary>
    AfterCurrentDcExhausted = 1,

    /// <summary>随时允许跨大区传送。</summary>
    AlwaysAllowed = 2,
}

[Flags]
public enum CnDataCenterFlags
{
    None = 0,
    LuXingNiao = 1 << 0, // 陆行鸟
    MoGuLi = 1 << 1,     // 莫古力
    MaoXiaoPang = 1 << 2,// 猫小胖
    DouDouChai = 1 << 3, // 豆豆柴
    All = LuXingNiao | MoGuLi | MaoXiaoPang | DouDouChai,
}

public enum ControlOwner
{
    None = 0,
    Lifestream = 1,
    Navex = 2,
    AEAssist4 = 3,
}

[Flags]
public enum ChatChannelFlags
{
    None = 0,
    Shout = 1 << 0,
    Yell = 1 << 1,
    Say = 1 << 2,
    Party = 1 << 3,
    CrossLinkShell = 1 << 4,
    LinkShell = 1 << 5,
    FreeCompany = 1 << 6,
    Echo = 1 << 7,
    SystemCountdown = 1 << 8,
    DefaultPull = Shout | Yell | Say | Party | CrossLinkShell | LinkShell | Echo | SystemCountdown,
    DefaultATrain = Shout | Yell | Say | Party | CrossLinkShell | LinkShell | FreeCompany | Echo,
}

public enum PullGateCombinationMode
{
    /// <summary>任一已启用门控条件满足即开怪（条件 A || 条件 B || 条件 C）。</summary>
    AnyEnabled = 0,

    /// <summary>必须先命中喊话层开怪词条，且同时满足条件 A 或条件 B（条件 C && (条件 A || 条件 B)）。</summary>
    ShoutRequiredWithCombatOrHp = 1,

    /// <summary>仅由喊话层开怪词条直接触发开怪（仅条件 C）。</summary>
    ShoutOnly = 2,
}

public sealed class PullKeywordRule
{
    public string Keyword { get; set; } = string.Empty;
    public bool Enabled { get; set; } = true;
    public string Category { get; set; } = "自定义";
    public bool UseRegex { get; set; }
    public bool WholeWord { get; set; }

    public PullKeywordRule() { }

    public PullKeywordRule(string keyword, bool enabled, string category, bool useRegex = false, bool wholeWord = false)
    {
        Keyword = keyword;
        Enabled = enabled;
        Category = category;
        UseRegex = useRegex;
        WholeWord = wholeWord;
    }
}

public sealed class HuntTarget
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N")[..8];
    public uint MobNameId { get; set; }
    public string Name { get; set; } = string.Empty;
    public HuntRank Rank { get; set; } = HuntRank.Unknown;
    public HuntExpansionTier ExpansionTier { get; set; } = HuntExpansionTier.Unknown;
    public Parsing.SSEntityKind SSEntityKind { get; set; } = Parsing.SSEntityKind.NotSS;
    public bool IsSSBossConfirmedSpawned { get; set; }
    public uint WorldId { get; set; }
    public string WorldName { get; set; } = string.Empty;
    public uint TerritoryId { get; set; }
    public uint MapId { get; set; }
    public string ZoneName { get; set; } = string.Empty;
    public uint Instance { get; set; }
    public Vector2 MapCoords { get; set; }
    /// <summary>直接来自游戏 MapLinkPayload (RawX/1000, RawY/1000) 的精确世界平面坐标 (X, Z)，优先于二次反算。</summary>
    public Vector2? ExactWorldXZ { get; set; }
    public Vector3? WorldPosition { get; set; }
    public TargetSource Source { get; set; }
    public string Reporter { get; set; } = string.Empty;
    public DateTime DiscoveredUtc { get; set; } = DateTime.UtcNow;
    public ulong EntityId { get; set; }
    public bool IsKilled { get; set; }
    /// <summary>纯跨服/跨区集结指令（例如车头喊“即将前往下一片战场——伊修加德”）：仅执行跨服/跨区与可选集结水晶传送，抵达后直接返回 Idle 待命。</summary>
    public bool IsTravelOnly { get; set; }
    /// <summary>车头指定的集结大水晶名称（例如“奥斯塔尔严命城”），用于跨区落地后精准传送到集合水晶。</summary>
    public string PreferredAetheryteName { get; set; } = string.Empty;

    public string DedupeKey => IsTravelOnly
        ? $"relocate:{WorldId}:{WorldName.Trim().ToLowerInvariant()}:{TerritoryId}:{PreferredAetheryteName.Trim().ToLowerInvariant()}"
        : $"{WorldId}:{TerritoryId}:{Instance}:{(string.IsNullOrWhiteSpace(Name) ? $"{MathF.Round(MapCoords.X)}:{MathF.Round(MapCoords.Y)}" : Name.Trim().ToLowerInvariant())}";

    public string DisplayTitle
    {
        get
        {
            if (IsTravelOnly)
            {
                var w = string.IsNullOrWhiteSpace(WorldName) ? (WorldId != 0 ? $"World#{WorldId}" : "当前服") : WorldName;
                var rally = !string.IsNullOrWhiteSpace(PreferredAetheryteName)
                    ? (!string.IsNullOrWhiteSpace(ZoneName) ? $" -> {ZoneName}({PreferredAetheryteName})" : $" -> {PreferredAetheryteName}")
                    : (!string.IsNullOrWhiteSpace(ZoneName) ? $" -> {ZoneName}" : string.Empty);
                return $"[跨区集结] {w}{rally}";
            }

            var rankTag = Rank switch
            {
                HuntRank.Unknown => string.Empty,
                HuntRank.S or HuntRank.SS when ExpansionTier == HuntExpansionTier.Dawntrail7S => Rank == HuntRank.SS ? "[7SS] " : "[7S] ",
                HuntRank.S or HuntRank.SS when ExpansionTier != HuntExpansionTier.Unknown => $"[{(int)ExpansionTier switch { 2 => "6S", 3 => "5S", 4 => "4S", 5 => "3S", 6 => "2S", _ => "其他S" }}] ",
                _ => $"[{Rank}] ",
            };
            var instTag = Instance > 0 ? $" ({Instance}线)" : string.Empty;
            var worldTag = string.IsNullOrWhiteSpace(WorldName) ? string.Empty : $"@{WorldName}";
            var label = string.IsNullOrWhiteSpace(Name) ? $"{ZoneName} ({MapCoords.X:F1}, {MapCoords.Y:F1})" : Name;
            return $"{rankTag}{label}{instTag}{worldTag}";
        }
    }
}

public sealed record ChatMessageRecord(
    long Sequence,
    DateTime TimestampUtc,
    ChatChannelFlags Channel,
    string ChannelLabel,
    string Sender,
    string Text,
    string? MatchedPullKeyword,
    string? MatchedExclusionKeyword,
    bool IsPullSignal,
    string? IgnoredReason);

public sealed record PullGateEvaluation(
    bool ShouldEngage,
    bool ConditionAEnabled,
    bool ConditionASatisfied,
    int PartyAggroCount,
    int PartyAggroThreshold,
    bool ConditionBEnabled,
    bool ConditionBSatisfied,
    bool TargetRendered,
    bool TargetInCombat,
    bool TargetHasTarget,
    float TargetHpPercent,
    float TargetHpThresholdPercent,
    bool ConditionCEnabled,
    bool ConditionCSatisfied,
    string? MatchedShoutKeyword,
    string? MatchedShoutSender,
    string? MatchedShoutChannel,
    string? MatchedShoutText,
    double? MatchedShoutAgeSeconds,
    string SummaryReason);

public sealed record PartyFinderListingSnapshot(
    ulong ListingId,
    string LeaderName,
    string Description,
    string CategoryName,
    bool IsHuntCategory,
    bool IsPasswordProtected,
    int SlotsFilled,
    int SlotsAvailable,
    uint SecondsRemaining,
    uint HomeWorldId,
    bool IsLocalWorld = true,
    uint CurrentWorldId = 0);

public sealed record PartyFinderCandidateResult(
    PartyFinderListingSnapshot Listing,
    bool Accepted,
    int Score,
    bool MatchesInstance,
    string Reason);

public sealed record FsmLogEntry(
    DateTime TimestampUtc,
    string Level,
    FsmState State,
    string Message);

public sealed record ShoutCoordinateRecord(
    long Sequence,
    DateTime TimestampUtc,
    ChatChannelFlags Channel,
    string ChannelLabel,
    string Sender,
    string Text,
    string? MatchedKeyword,
    string? MatchedExclusionKeyword,
    bool Accepted,
    string? TargetSummary,
    string StatusReason);

public sealed record KillRecord(
    DateTime TimestampUtc,
    string TargetName,
    HuntRank Rank,
    HuntExpansionTier ExpansionTier,
    string WorldName,
    string ZoneName,
    uint Instance,
    string EngageReason);

public sealed class OrchestratorSettings
{
    // 全局控制
    public OperationMode Mode { get; set; } = OperationMode.ATrain;
    public bool AutoDispatchEnabled { get; set; }
    public int EmergencyStopVirtualKey { get; set; } = 0x23; // VK_END
    public bool DryRunPartyFinder { get; set; } = true;
    public bool DryRunCombat { get; set; }

    // F1 情报监听与队列
    public bool EnableSonarChatListener { get; set; } = true;
    public bool EnableSonarLiveTracker { get; set; } = true;
    public bool EnforceCnSonarNodeOnly { get; set; } = true;
    public bool IgnoreSSMinions { get; set; } = true;
    public bool RequireSSBossConfirmedSpawned { get; set; } = true;
    public string ATrainConductorNames { get; set; } = string.Empty;
    public ChatChannelFlags ATrainListenChannels { get; set; } = ChatChannelFlags.DefaultATrain;
    /// <summary>A 车落地开模式：收到车头坐标后直接飞向目标点，检测到存活 A 怪后跳过悬停与防抢开门控直接落地接战。</summary>
    public bool ATrainInstantPullOnArrival { get; set; }

    // S 车带车与倒数支持（S 狩猎侧）
    public bool EnableSRankConductorMode { get; set; }
    public string SRankConductorNames { get; set; } = string.Empty;
    public ChatChannelFlags SRankListenChannels { get; set; } = ChatChannelFlags.DefaultATrain;
    /// <summary>S 车跟车头时可选屏蔽后台 Sonar 自动入队（仅按车头报点前进，仍保留 Sonar 击杀同步）。</summary>
    public bool SRankConductorSuppressSonarEnqueue { get; set; }

    // 调试选项：将地图 B 怪视作 S 怪处理，用于本地低风险测试 S 怪全流程
    public bool DebugTreatBRankAsSRank { get; set; }
    public bool DebugAutoEnqueueVisibleBRanks { get; set; }

    public int DedupeWindowSeconds { get; set; } = 45;
    public int TargetExpirySeconds { get; set; } = 300;
    public bool CancelCurrentOnKillReport { get; set; } = true;

    // F2 传送、跨服、7S/其他S 分流与同服保队调度 (Lifestream)
    public bool AutoLeavePartyBeforeWorldTravel { get; set; } = true;
    /// <summary>跨大区策略：默认禁止；支持「本大区指定等级吃完后自动跨大区」对策。</summary>
    public CrossDataCenterPolicy CrossDataCenterPolicy { get; set; } = CrossDataCenterPolicy.Disabled;
    /// <summary>兼容旧布尔字段：与 CrossDataCenterPolicy 联动。</summary>
    public bool AllowCrossDataCenterTravel
    {
        get => CrossDataCenterPolicy != CrossDataCenterPolicy.Disabled;
        set
        {
            if (value && CrossDataCenterPolicy == CrossDataCenterPolicy.Disabled)
                CrossDataCenterPolicy = CrossDataCenterPolicy.AfterCurrentDcExhausted;
            else if (!value)
                CrossDataCenterPolicy = CrossDataCenterPolicy.Disabled;
        }
    }
    /// <summary>允许跨入的目标大区白名单（陆行鸟/莫古力/猫小胖/豆豆柴）。</summary>
    public CnDataCenterFlags AllowedCrossDataCenters { get; set; } = CnDataCenterFlags.All;
    /// <summary>本大区指定等级吃完后、触发跨大区前的确认等待宽限（秒），防止本区刚刷出新怪却已开始登出跨区。</summary>
    public int CrossDcExhaustionGraceSeconds { get; set; } = 8;
    /// <summary>跨大区传送专用超时（秒，需容纳登出至选人界面、跨区排队与重新登录）。</summary>
    public int CrossDcTravelTimeoutSeconds { get; set; } = 120;
    /// <summary>A 车模式默认严格禁止跨服（A 车车头坐标始终绑定当前所在服务器）。</summary>
    public bool AllowWorldTravelInATrain { get; set; }
    /// <summary>启用车头纯文本跨服/跨区集结指令（如“即将前往下一片战场——伊修加德”“请自行跨服前往——雷克兰德-奥斯塔尔严命城大水晶处等待”）；仅在已设定 A/S 车头时生效。</summary>
    public bool EnableConductorWorldTransferCommands { get; set; } = true;
    /// <summary>车头显式发出的跨服/跨区集结指令允许自动跨大区（仍受 AllowedCrossDataCenters 大区白名单约束）。</summary>
    public bool AllowCrossDcForConductorRelocate { get; set; } = true;
    /// <summary>识别车头跨服/跨区集结指令的触发关键词列表。</summary>
    public List<PullKeywordRule> ConductorWorldTransferKeywords { get; set; } = [];
    /// <summary>空闲态下若玩家已身处存活恶名精英 60m 内，命中开怪门控/车头倒数结束后直接落地接战。</summary>
    public bool AutoEngageNearbyHuntInIdle { get; set; } = true;
    public int TravelTimeoutSeconds { get; set; } = 25;
    public int InstanceCongestionRetryIntervalSeconds { get; set; } = 4;
    public int InstanceMaxRetries { get; set; } = 5;

    // 7S 与其他版本 S 怪区分及同服连打保队逻辑
    public bool Accept7SRank { get; set; } = true;
    public bool AcceptOtherSRank { get; set; } = true;
    public bool Prioritize7SOverOtherS { get; set; } = true;
    public bool PrioritizeSameWorldBeforeCrossWorld { get; set; } = true;
    public bool KeepPartyWhenSameWorldHasMoreTargets { get; set; } = true;
    public SameWorldKeepPartyPolicy SameWorldKeepPartyPolicy { get; set; } = SameWorldKeepPartyPolicy.KeepForAnySameWorldMark;
    public int PostCombatHoldPartySeconds { get; set; } = 4;
    public bool EnableSameZoneCloserAetheryteTeleport { get; set; } = true;
    public float SameZoneTeleportAdvantageCoords { get; set; } = 8.0f;

    // 喊话坐标自动传送与寻路控制（可配置关键词列表）
    public bool EnableShoutCoordinateRelay { get; set; } = true;
    public bool ShoutCoordinateRequireKeyword { get; set; } = true;
    public bool ShoutCoordinateAllowPlainTextCoords { get; set; } = true;
    public ChatChannelFlags ShoutCoordinateChannels { get; set; } = ChatChannelFlags.DefaultPull | ChatChannelFlags.LinkShell;
    public List<PullKeywordRule> ShoutCoordinateKeywords { get; set; } = [];
    public List<PullKeywordRule> ShoutCoordinateExclusionKeywords { get; set; } = [];

    // F3 招募板 (PF) — 可选开关，默认关闭；开启后仅检索「本地招募 → 怪物狩猎」选项卡
    public bool EnableAutoPartyFinder { get; set; }
    public bool PartyFinderBeforeTravel { get; set; }
    public int PartyFinderSearchTimeoutSeconds { get; set; } = 8;
    public List<string> PartyFinderWhitelistKeywords { get; set; } = [];
    public List<string> PartyFinderBlacklistKeywords { get; set; } = [];
    public bool EnableSoloFallbackGearset { get; set; }
    public string SoloFallbackGearsetName { get; set; } = string.Empty;
    public bool EnableSoloFallbackTankStance { get; set; }

    // F4 寻路与悬停 (Navex)
    public float HoverAltitudeOffset { get; set; } = 16.0f;
    public float LandingHorizontalDistance { get; set; } = 6.0f;
    public int TransitTimeoutSeconds { get; set; } = 60;
    public float StuckDetectionSeconds { get; set; } = 6.0f;
    public float StuckMinDisplacement { get; set; } = 1.5f;
    public int MaxTransitRetries { get; set; } = 2;
    public uint MountId { get; set; } // 0 = Mount Roulette

    // F5 防抢开核心门控（条件 A / B / C）
    public int HoverTimeoutSeconds { get; set; } = 180;
    public PullGateCombinationMode GateCombinationMode { get; set; } = PullGateCombinationMode.AnyEnabled;

    // 条件 A：队内多人引战
    public bool EnablePartyAggroGate { get; set; } = true;
    public int PartyAggroThreshold { get; set; } = 2;

    // 条件 B：目标血量 / 进战兜底
    public bool EnableTargetHpGate { get; set; } = true;
    public float TargetHpThresholdPercent { get; set; } = 98.0f;
    public bool RequireTargetInCombatForHpGate { get; set; } = true;

    // 条件 C：聊天窗口读取与可选开怪词条（喊话层开怪控制）
    public bool EnableChatPullGate { get; set; } = true;
    public ChatChannelFlags ChatPullChannels { get; set; } = ChatChannelFlags.DefaultPull;
    public List<PullKeywordRule> ChatPullKeywords { get; set; } = [];
    public List<PullKeywordRule> ChatPullExclusionKeywords { get; set; } = [];
    public bool ChatPullOnlyFromConductor { get; set; }
    public int ChatPullFreshnessSeconds { get; set; } = 15;
    public int ChatPullPreHoverGraceSeconds { get; set; } = 4;
    public bool ChatPullRequireTargetRendered { get; set; } = true;
    public bool ChatPullRequireTargetInCombat { get; set; }

    // F6 战斗托管与退场 (AEAssist 4)
    public float OutOfCombatGraceSeconds { get; set; } = 4.0f;
    public bool AutoLeavePartyAfterSRankKill { get; set; } = true;
    /// <summary>默认关闭：野外狩猎开启 AEAssist 4 自动选敌会导致目标被旁边 FATE/小怪抢走；关闭时接战前会自动发送 /ae target off。</summary>
    public bool EnableAEAssistAutoTarget { get; set; }
    /// <summary>战斗期间持续锁定当前狩猎怪，防止被 FATE 或误点切走目标。</summary>
    public bool LockHuntTargetDuringCombat { get; set; } = true;
    public bool EnableAEAssistMechanicsAvoidance { get; set; }

    public IReadOnlyList<string> ParsedConductorNames =>
        SplitNames(ATrainConductorNames);

    public IReadOnlyList<string> ParsedSRankConductorNames =>
        !string.IsNullOrWhiteSpace(SRankConductorNames)
            ? SplitNames(SRankConductorNames)
            : SplitNames(ATrainConductorNames);

    /// <summary>按当前运行模式返回生效的车头名单（A 车用 A 车车头，S 怪/S 车优先用 S 车车头并回退 A 车车头）。</summary>
    public IReadOnlyList<string> EffectiveConductorNames =>
        Mode == OperationMode.SRank ? ParsedSRankConductorNames : ParsedConductorNames;

    private static IReadOnlyList<string> SplitNames(string raw) =>
        (raw ?? string.Empty)
            .Split([',', '，', ';', '；', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

    public void EnsureDefaults()
    {
        PartyAggroThreshold = Math.Clamp(PartyAggroThreshold, 1, 7);
        TargetHpThresholdPercent = Math.Clamp(TargetHpThresholdPercent, 10f, 100f);
        HoverAltitudeOffset = Math.Clamp(HoverAltitudeOffset, 6f, 40f);
        LandingHorizontalDistance = Math.Clamp(LandingHorizontalDistance, 2f, 20f);
        TravelTimeoutSeconds = Math.Clamp(TravelTimeoutSeconds, 10, 180);
        CrossDcTravelTimeoutSeconds = Math.Clamp(CrossDcTravelTimeoutSeconds, 45, 300);
        CrossDcExhaustionGraceSeconds = Math.Clamp(CrossDcExhaustionGraceSeconds, 0, 30);
        TransitTimeoutSeconds = Math.Clamp(TransitTimeoutSeconds, 15, 300);
        HoverTimeoutSeconds = Math.Clamp(HoverTimeoutSeconds, 15, 600);
        PartyFinderSearchTimeoutSeconds = Math.Clamp(PartyFinderSearchTimeoutSeconds, 3, 30);
        ChatPullFreshnessSeconds = Math.Clamp(ChatPullFreshnessSeconds, 3, 120);
        ChatPullPreHoverGraceSeconds = Math.Clamp(ChatPullPreHoverGraceSeconds, 0, 30);
        PostCombatHoldPartySeconds = Math.Clamp(PostCombatHoldPartySeconds, 0, 20);
        SameZoneTeleportAdvantageCoords = Math.Clamp(SameZoneTeleportAdvantageCoords, 3f, 25f);
        ChatPullKeywords = NormalizeRuleList(ChatPullKeywords, CreateDefaultPullKeywords);
        ChatPullExclusionKeywords = NormalizeRuleList(ChatPullExclusionKeywords, CreateDefaultExclusionKeywords);
        ShoutCoordinateKeywords = NormalizeRuleList(ShoutCoordinateKeywords, CreateDefaultShoutCoordinateKeywords);
        ShoutCoordinateExclusionKeywords = NormalizeRuleList(ShoutCoordinateExclusionKeywords, CreateDefaultShoutCoordinateExclusionKeywords);
        ConductorWorldTransferKeywords = NormalizeRuleList(ConductorWorldTransferKeywords, CreateDefaultConductorWorldTransferKeywords);
        PartyFinderWhitelistKeywords = NormalizeStringList(PartyFinderWhitelistKeywords, ["狩猎", "A车", "S怪", "hunt", "train"]);
        PartyFinderBlacklistKeywords = NormalizeStringList(PartyFinderBlacklistKeywords, ["已结束", "满", "代打", "收", "卖", "挂机", "done", "ended", "full", "clear"]);
    }

    private static List<PullKeywordRule> NormalizeRuleList(List<PullKeywordRule>? raw, Func<List<PullKeywordRule>> defaultsFactory)
    {
        if (raw is null || raw.Count == 0)
            return defaultsFactory();

        // 去重修复：清理旧版本 Newtonsoft.Json 反序列化追加导致的重复词条，同时保留用户自定义词条与勾选状态
        var deduped = new List<PullKeywordRule>(raw.Count);
        var indexByKey = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in raw)
        {
            if (item is null || string.IsNullOrWhiteSpace(item.Keyword))
                continue;
            var kw = item.Keyword.Trim();
            var key = $"{kw}|{item.UseRegex}|{item.WholeWord}";
            if (indexByKey.TryGetValue(key, out var existingIdx))
            {
                // 若有重复项，以较后面的用户状态为准（Newtonsoft 追加时用户保存项在后）
                deduped[existingIdx].Enabled = item.Enabled;
            }
            else
            {
                indexByKey[key] = deduped.Count;
                deduped.Add(new PullKeywordRule(kw, item.Enabled, string.IsNullOrWhiteSpace(item.Category) ? "自定义" : item.Category, item.UseRegex, item.WholeWord));
            }
        }

        return deduped.Count > 0 ? deduped : defaultsFactory();
    }

    private static List<string> NormalizeStringList(List<string>? raw, string[] defaults)
    {
        if (raw is null || raw.Count == 0)
            return [.. defaults];

        return raw
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Select(s => s.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public static List<PullKeywordRule> CreateDefaultPullKeywords() =>
    [
        new("开始战斗", true, "系统倒计时"),
        new("战斗开始", true, "系统倒计时"),
        new("Battle commencing", true, "系统倒计时"),
        new("开怪", true, "中文开怪"),
        new("开打", true, "中文开怪"),
        new("开了", true, "中文开怪"),
        new("可打", true, "中文开怪"),
        new("可以打了", true, "中文开怪"),
        new("已开", true, "中文开怪"),
        new("动手", true, "中文开怪"),
        new("拉怪", true, "中文开怪"),
        new("已拉", true, "中文开怪"),
        new("全员开火", true, "中文开怪"),
        new("开！", true, "中文开怪"),
        new("打！", true, "中文开怪"),
        new("冲！", true, "中文开怪"),
        new("输出", false, "中文开怪"),
        new("pull", true, "英文开怪", useRegex: false, wholeWord: true),
        new("pulling", true, "英文开怪", useRegex: false, wholeWord: true),
        new("engage", true, "英文开怪", useRegex: false, wholeWord: true),
        new("go", true, "英文开怪", useRegex: false, wholeWord: true),
        new("go!", true, "英文开怪", useRegex: false, wholeWord: false),
        new("ffa", false, "英文开怪", useRegex: false, wholeWord: true),
        new(@"^(?:开|打|上|冲|go|0)[!！。.~～\s]*$", true, "倒数结束单字", useRegex: true, wholeWord: false),
    ];

    public static List<PullKeywordRule> CreateDefaultExclusionKeywords() =>
    [
        new("别开", true, "防误触排除"),
        new("勿开", true, "防误触排除"),
        new("不要开", true, "防误触排除"),
        new("还没开", true, "防误触排除"),
        new("未开", true, "防误触排除"),
        new("等一下", true, "防误触排除"),
        new("稍等", true, "防误触排除"),
        new("秒后开", true, "防误触排除"),
        new("分后开", true, "防误触排除"),
        new("后开怪", true, "防误触排除"),
        new("停手", true, "防误触排除"),
        new("don't pull", true, "防误触排除"),
        new("dont pull", true, "防误触排除"),
        new("no pull", true, "防误触排除"),
        new("wait", true, "防误触排除", useRegex: false, wholeWord: true),
    ];

    public static List<PullKeywordRule> CreateDefaultShoutCoordinateKeywords() =>
    [
        new("下一只", true, "中文连打"),
        new("下一个", true, "中文连打"),
        new("下只", true, "中文连打"),
        new("转战", true, "中文连打"),
        new("连打", true, "中文连打"),
        new("还有", true, "中文连打"),
        new("7S", true, "7S标识"),
        new("7.0S", true, "7S标识"),
        new("S怪", true, "S怪标识"),
        new("SS", true, "S怪标识"),
        new("恶名精英", true, "S怪标识"),
        new("刷新", true, "刷新播报"),
        new("传送", true, "传送引导"),
        new("切线", true, "传送引导"),
        new("飞", false, "传送引导"),
        new("next", true, "英文连打", useRegex: false, wholeWord: true),
        new("tp", true, "英文连打", useRegex: false, wholeWord: true),
        new("teleport", true, "英文连打", useRegex: false, wholeWord: true),
        new("s rank", true, "英文连打"),
    ];

    public static List<PullKeywordRule> CreateDefaultShoutCoordinateExclusionKeywords() =>
    [
        new("已死", true, "击杀/收工排除"),
        new("死了", true, "击杀/收工排除"),
        new("已击杀", true, "击杀/收工排除"),
        new("已被击杀", true, "击杀/收工排除"),
        new("已讨伐", true, "击杀/收工排除"),
        new("没了", true, "击杀/收工排除"),
        new("已结束", true, "击杀/收工排除"),
        new("散队", true, "击杀/收工排除"),
        new("收工", true, "击杀/收工排除"),
        new("dead", true, "击杀/收工排除", useRegex: false, wholeWord: true),
        new("killed", true, "击杀/收工排除", useRegex: false, wholeWord: true),
        new("done", true, "击杀/收工排除", useRegex: false, wholeWord: true),
    ];

    public static List<PullKeywordRule> CreateDefaultConductorWorldTransferKeywords() =>
    [
        new("下一片战场", true, "车头跨区"),
        new("即将前往", true, "车头跨区"),
        new("跨服前往", true, "车头跨区"),
        new("跨区前往", true, "车头跨区"),
        new("跨大区前往", true, "车头跨区"),
        new("跨服去", true, "车头跨区"),
        new("跨区去", true, "车头跨区"),
        new("跨大区去", true, "车头跨区"),
        new("转服", true, "车头跨区"),
        new("换服", true, "车头跨区"),
        new("下一服", true, "车头跨区"),
        new("下个服", true, "车头跨区"),
        new("下一个服", true, "车头跨区"),
        new("大水晶处等待", true, "集结水晶"),
        new("水晶处等待", true, "集结水晶"),
        new("水晶等待", true, "集结水晶"),
        new("大水晶集合", true, "集结水晶"),
        new("水晶集合", true, "集结水晶"),
    ];
}
