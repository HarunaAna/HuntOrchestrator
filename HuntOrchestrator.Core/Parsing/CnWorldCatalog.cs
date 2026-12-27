using HuntOrchestrator.Core.Models;

namespace HuntOrchestrator.Core.Parsing;

/// <summary>
/// 国服 28 个服务器与 4 大区（陆行鸟 / 莫古力 / 猫小胖 / 豆豆柴）权威目录，
/// 用于严格区分国服 Sonar 节点数据与国际服 Sonar 节点数据。
/// </summary>
public static class CnWorldCatalog
{
    public readonly record struct CnWorldEntry(uint WorldId, string WorldName, string DataCenter);

    public static readonly IReadOnlyList<CnWorldEntry> Entries =
    [
        // 豆豆柴
        new(1180, "太阳海岸", "豆豆柴"),
        new(1192, "水晶塔", "豆豆柴"),
        new(1186, "伊修加德", "豆豆柴"),
        new(1200, "银泪湖", "豆豆柴"),
        new(1201, "红茶川", "豆豆柴"),
        // 猫小胖
        new(1043, "紫水栈桥", "猫小胖"),
        new(1169, "延夏", "猫小胖"),
        new(1106, "静语庄园", "猫小胖"),
        new(1045, "摩杜纳", "猫小胖"),
        new(1177, "海猫茶屋", "猫小胖"),
        new(1178, "柔风海湾", "猫小胖"),
        new(1179, "琥珀原", "猫小胖"),
        // 陆行鸟
        new(1167, "红玉海", "陆行鸟"),
        new(1081, "神意之地", "陆行鸟"),
        new(1042, "拉诺西亚", "陆行鸟"),
        new(1044, "幻影群岛", "陆行鸟"),
        new(1060, "萌芽池", "陆行鸟"),
        new(1173, "宇宙和音", "陆行鸟"),
        new(1174, "沃仙曦染", "陆行鸟"),
        new(1175, "晨曦王座", "陆行鸟"),
        // 莫古力
        new(1172, "白银乡", "莫古力"),
        new(1076, "白金幻象", "莫古力"),
        new(1171, "神拳痕", "莫古力"),
        new(1170, "潮风亭", "莫古力"),
        new(1113, "旅人栈桥", "莫古力"),
        new(1121, "拂晓之间", "莫古力"),
        new(1166, "龙巢神殿", "莫古力"),
        new(1176, "梦羽宝境", "莫古力"),
    ];

    private static readonly object SyncLock = new();
    private static readonly Dictionary<uint, CnWorldEntry> ById = Entries.ToDictionary(e => e.WorldId);
    private static readonly Dictionary<string, CnWorldEntry> ByName = Entries.ToDictionary(e => e.WorldName, StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// 插件启动时由 Lumina 实时 World/WorldDCGroupType 表同步国服所有公有服务器真实 RowId 与所属大区，
    /// 彻底杜绝任何硬编码 WorldId 偏差或国服新服遗漏。
    /// </summary>
    public static void RegisterRuntimeWorld(uint worldId, string worldName, string dataCenter)
    {
        if (worldId == 0 || string.IsNullOrWhiteSpace(worldName) || string.IsNullOrWhiteSpace(dataCenter))
            return;

        if (ToDataCenterFlag(dataCenter) == CnDataCenterFlags.None)
            return;

        var entry = new CnWorldEntry(worldId, worldName.Trim(), dataCenter.Trim());
        lock (SyncLock)
        {
            ById[worldId] = entry;
            ByName[entry.WorldName] = entry;
        }
    }

    public static bool IsCnWorldId(uint worldId)
    {
        if (worldId == 0) return false;
        lock (SyncLock) return ById.ContainsKey(worldId);
    }

    public static bool IsCnWorldName(string? worldName)
    {
        if (string.IsNullOrWhiteSpace(worldName)) return false;
        lock (SyncLock) return ByName.ContainsKey(worldName.Trim());
    }

    public static bool TryGetById(uint worldId, out CnWorldEntry entry)
    {
        lock (SyncLock) return ById.TryGetValue(worldId, out entry);
    }

    public static bool TryGetByName(string? worldName, out CnWorldEntry entry)
    {
        if (string.IsNullOrWhiteSpace(worldName))
        {
            entry = default;
            return false;
        }
        lock (SyncLock) return ByName.TryGetValue(worldName.Trim(), out entry);
    }

    public static string ResolveDataCenter(uint worldId, string? worldName = null)
    {
        lock (SyncLock)
        {
            if (worldId != 0 && ById.TryGetValue(worldId, out var byId))
                return byId.DataCenter;
            if (!string.IsNullOrWhiteSpace(worldName) && ByName.TryGetValue(worldName.Trim(), out var byName))
                return byName.DataCenter;
            return "非国服/未知";
        }
    }

    /// <summary>判断两个国服服务器是否属于同一逻辑大区（陆行鸟/莫古力/猫小胖/豆豆柴）。</summary>
    public static bool IsSameDataCenter(uint worldIdA, uint worldIdB, string? worldNameA = null, string? worldNameB = null)
    {
        if (worldIdA == 0 || worldIdB == 0)
            return true;
        if (worldIdA == worldIdB)
            return true;

        var dcA = ResolveDataCenter(worldIdA, worldNameA);
        var dcB = ResolveDataCenter(worldIdB, worldNameB);
        return dcA != "非国服/未知" && string.Equals(dcA, dcB, StringComparison.Ordinal);
    }

    public static CnDataCenterFlags GetDataCenterFlag(uint worldId, string? worldName = null) =>
        ToDataCenterFlag(ResolveDataCenter(worldId, worldName));

    public static CnDataCenterFlags ToDataCenterFlag(string? dataCenter) => (dataCenter ?? string.Empty).Trim() switch
    {
        "陆行鸟" => CnDataCenterFlags.LuXingNiao,
        "莫古力" => CnDataCenterFlags.MoGuLi,
        "猫小胖" => CnDataCenterFlags.MaoXiaoPang,
        "豆豆柴" => CnDataCenterFlags.DouDouChai,
        _ => CnDataCenterFlags.None,
    };

    public static bool IsAllowedCrossDataCenterTarget(uint currentWorldId, uint targetWorldId, CnDataCenterFlags allowedFlags, string? targetWorldName = null)
    {
        if (IsSameDataCenter(currentWorldId, targetWorldId, null, targetWorldName))
            return true;
        var dcFlag = GetDataCenterFlag(targetWorldId, targetWorldName);
        return dcFlag != CnDataCenterFlags.None && (allowedFlags & dcFlag) != 0;
    }

    /// <summary>根据终端 Host/URL 判断 Sonar 节点是否为国际服已知公共节点。</summary>
    public static bool LooksLikeGlobalSonarEndpoint(string? endpoint)
    {
        if (string.IsNullOrWhiteSpace(endpoint))
            return false;

        var s = endpoint.Trim().ToLowerInvariant();
        // 国际服 Sonar 官方节点常含 sonar.xiv / ffxiv-sonar / global / apinorth / xivhunt 等；
        // 若显式包含 cn / otter / guofu / zh-cn / 国内中继标识则判定为国服
        if (s.Contains("cn") || s.Contains("otter") || s.Contains("china") || s.Contains("guofu") || s.Contains(".top") || s.Contains(".cn"))
            return false;

        return s.Contains("sonar") || s.Contains("ffxiv") || s.Contains("xiv") || s.Contains("global");
    }
}
