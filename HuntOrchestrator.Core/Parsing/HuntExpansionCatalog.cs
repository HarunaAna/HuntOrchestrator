using HuntOrchestrator.Core.Models;

namespace HuntOrchestrator.Core.Parsing;

/// <summary>
/// 地区版本分类与简称目录：精确区分 7.0 黄金的遗产 S 怪（7S）与 2.0–6.0 其他版本 S 怪，
/// 并支持从纯文本喊话中反查 TerritoryId 与标准地区名。
/// </summary>
public static class HuntExpansionCatalog
{
    public sealed record ZoneDescriptor(
        uint TerritoryId,
        string CanonicalName,
        HuntExpansionTier Tier,
        string[] Aliases);

    private static readonly ZoneDescriptor[] Zones =
    [
        // 7.0 黄金的遗产 (7S)
        new(1187, "奥阔帕恰山", HuntExpansionTier.Dawntrail7S, ["奥阔帕恰山", "奥阔", "Urqopacha", "Urqo"]),
        new(1188, "克扎玛乌卡湿地", HuntExpansionTier.Dawntrail7S, ["克扎玛乌卡湿地", "湿地", "克扎", "Kozama'uka", "Kozama"]),
        new(1189, "亚克特尔树海", HuntExpansionTier.Dawntrail7S, ["亚克特尔树海", "树海", "亚克", "Yak T'el", "Yak"]),
        new(1190, "夏劳尼荒野", HuntExpansionTier.Dawntrail7S, ["夏劳尼荒野", "荒野", "夏劳尼", "Shaaloani", "Shaa"]),
        new(1191, "遗产之地", HuntExpansionTier.Dawntrail7S, ["遗产之地", "遗产", "Heritage Found", "Heritage"]),
        new(1192, "活着的记忆", HuntExpansionTier.Dawntrail7S, ["活着的记忆", "记忆", "活记忆", "Living Memory"]),

        // 6.0 晓月之终途 (6S)
        new(956, "迷津", HuntExpansionTier.Endwalker6S, ["迷津", "Labyrinthos", "Laby"]),
        new(957, "萨维奈岛", HuntExpansionTier.Endwalker6S, ["萨维奈岛", "萨维奈", "Thavnair", "Thav"]),
        new(958, "加雷马", HuntExpansionTier.Endwalker6S, ["加雷马", "Garlemald", "Garl"]),
        new(959, "叹息海", HuntExpansionTier.Endwalker6S, ["叹息海", "叹息", "月球", "Mare Lamentorum", "Mare"]),
        new(960, "天外天垓", HuntExpansionTier.Endwalker6S, ["天外天垓", "天外", "天垓", "Ultima Thule"]),
        new(961, "厄尔庇斯", HuntExpansionTier.Endwalker6S, ["厄尔庇斯", "厄尔", "Elpis"]),

        // 5.0 暗影之逆焰 (5S)
        new(813, "雷克兰德", HuntExpansionTier.Shadowbringers5S, ["雷克兰德", "雷克", "Lakeland"]),
        new(814, "珂露西亚岛", HuntExpansionTier.Shadowbringers5S, ["珂露西亚岛", "珂露西亚", "珂岛", "Kholusia"]),
        new(815, "安穆·艾兰", HuntExpansionTier.Shadowbringers5S, ["安穆·艾兰", "安穆艾兰", "安穆", "Amh Araeng"]),
        new(816, "伊尔美格", HuntExpansionTier.Shadowbringers5S, ["伊尔美格", "妖精乡", "Il Mheg"]),
        new(817, "拉凯提卡大森林", HuntExpansionTier.Shadowbringers5S, ["拉凯提卡大森林", "拉凯提卡", "大森林", "Rak'tika"]),
        new(818, "黑风海", HuntExpansionTier.Shadowbringers5S, ["黑风海", "黑风", "Tempest"]),

        // 4.0 红莲之狂潮 (4S)
        new(612, "基拉巴尼亚边区", HuntExpansionTier.Stormblood4S, ["基拉巴尼亚边区", "边区", "Fringes"]),
        new(613, "红玉海", HuntExpansionTier.Stormblood4S, ["红玉海", "Ruby Sea"]),
        new(614, "延夏", HuntExpansionTier.Stormblood4S, ["延夏", "Yanxia"]),
        new(620, "基拉巴尼亚山区", HuntExpansionTier.Stormblood4S, ["基拉巴尼亚山区", "山区", "Peaks"]),
        new(621, "基拉巴尼亚湖区", HuntExpansionTier.Stormblood4S, ["基拉巴尼亚湖区", "湖区", "Lochs"]),
        new(622, "太阳神草原", HuntExpansionTier.Stormblood4S, ["太阳神草原", "草原", "Azim"]),

        // 3.0 苍穹之禁城 (3S)
        new(397, "库尔札斯西部高地", HuntExpansionTier.Heavensward3S, ["库尔札斯西部高地", "库西", "西部高地", "Coerthas Western"]),
        new(398, "龙堡参天高地", HuntExpansionTier.Heavensward3S, ["龙堡参天高地", "参天高地", "Dravanian Forelands"]),
        new(399, "龙堡内陆低地", HuntExpansionTier.Heavensward3S, ["龙堡内陆低地", "内陆低地", "Dravanian Hinterlands"]),
        new(400, "翻云雾海", HuntExpansionTier.Heavensward3S, ["翻云雾海", "翻云", "Churning Mists"]),
        new(401, "阿巴拉提亚云海", HuntExpansionTier.Heavensward3S, ["阿巴拉提亚云海", "云海", "Sea of Clouds"]),
        new(402, "魔大陆阿济兹拉", HuntExpansionTier.Heavensward3S, ["魔大陆阿济兹拉", "魔大陆", "Azys Lla"]),

        // 2.0 重生之境 (2S)
        new(134, "中拉诺西亚", HuntExpansionTier.Arr2S, ["中拉诺西亚", "中拉", "Middle La Noscea"]),
        new(135, "拉诺西亚低地", HuntExpansionTier.Arr2S, ["拉诺西亚低地", "拉低", "Lower La Noscea"]),
        new(137, "东拉诺西亚", HuntExpansionTier.Arr2S, ["东拉诺西亚", "东拉", "Eastern La Noscea"]),
        new(138, "西拉诺西亚", HuntExpansionTier.Arr2S, ["西拉诺西亚", "西拉", "Western La Noscea"]),
        new(139, "拉诺西亚高地", HuntExpansionTier.Arr2S, ["拉诺西亚高地", "拉高", "Upper La Noscea"]),
        new(180, "拉诺西亚外地", HuntExpansionTier.Arr2S, ["拉诺西亚外地", "外地", "Outer La Noscea"]),
        new(148, "黑衣森林中央林区", HuntExpansionTier.Arr2S, ["黑衣森林中央林区", "中森", "Central Shroud"]),
        new(152, "黑衣森林东部林区", HuntExpansionTier.Arr2S, ["黑衣森林东部林区", "东森", "East Shroud"]),
        new(153, "黑衣森林南部林区", HuntExpansionTier.Arr2S, ["黑衣森林南部林区", "南森", "South Shroud"]),
        new(154, "黑衣森林北部林区", HuntExpansionTier.Arr2S, ["黑衣森林北部林区", "北森", "North Shroud"]),
        new(140, "西萨纳兰", HuntExpansionTier.Arr2S, ["西萨纳兰", "西萨", "Western Thanalan"]),
        new(141, "中萨纳兰", HuntExpansionTier.Arr2S, ["中萨纳兰", "中萨", "Central Thanalan"]),
        new(145, "东萨纳兰", HuntExpansionTier.Arr2S, ["东萨纳兰", "东萨", "Eastern Thanalan"]),
        new(146, "南萨纳兰", HuntExpansionTier.Arr2S, ["南萨纳兰", "南萨", "Southern Thanalan"]),
        new(147, "北萨纳兰", HuntExpansionTier.Arr2S, ["北萨纳兰", "北萨", "Northern Thanalan"]),
        new(155, "库尔札斯中央高地", HuntExpansionTier.Arr2S, ["库尔札斯中央高地", "库中", "Coerthas Central"]),
        new(156, "摩杜纳", HuntExpansionTier.Arr2S, ["摩杜纳", "Mor Dhona"]),
    ];

    private static readonly Dictionary<uint, ZoneDescriptor> ByTerritoryId =
        Zones.ToDictionary(z => z.TerritoryId);

    private static readonly (string Alias, ZoneDescriptor Zone)[] SortedAliases =
        Zones.SelectMany(z => z.Aliases.Select(a => (Alias: a, Zone: z)))
             .OrderByDescending(x => x.Alias.Length)
             .ToArray();

    public static HuntExpansionTier ResolveTier(uint territoryId, string? zoneName = null, string? rawText = null)
    {
        if (territoryId != 0 && ByTerritoryId.TryGetValue(territoryId, out var desc))
            return desc.Tier;

        if (!string.IsNullOrWhiteSpace(zoneName))
        {
            var matched = TryMatchZoneFromText(zoneName);
            if (matched is not null)
                return matched.Tier;
        }

        if (!string.IsNullOrWhiteSpace(rawText))
        {
            if (rawText.Contains("7S", StringComparison.OrdinalIgnoreCase) ||
                rawText.Contains("7.0S", StringComparison.OrdinalIgnoreCase) ||
                rawText.Contains("7.0 S", StringComparison.OrdinalIgnoreCase))
            {
                return HuntExpansionTier.Dawntrail7S;
            }

            var matched = TryMatchZoneFromText(rawText);
            if (matched is not null)
                return matched.Tier;
        }

        return HuntExpansionTier.Unknown;
    }

    public static ZoneDescriptor? TryMatchZoneFromText(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;

        foreach (var (alias, zone) in SortedAliases)
        {
            if (text.Contains(alias, StringComparison.OrdinalIgnoreCase))
                return zone;
        }

        return null;
    }

    public static ZoneDescriptor? GetByTerritoryId(uint territoryId) =>
        ByTerritoryId.TryGetValue(territoryId, out var desc) ? desc : null;

    public static bool Is7S(HuntTarget target) =>
        target.Rank is HuntRank.S or HuntRank.SS &&
        (target.ExpansionTier == HuntExpansionTier.Dawntrail7S ||
         ResolveTier(target.TerritoryId, target.ZoneName) == HuntExpansionTier.Dawntrail7S);

    public static bool IsOtherS(HuntTarget target) =>
        target.Rank is HuntRank.S or HuntRank.SS && !Is7S(target);

    public static string GetTierBadge(HuntTarget target)
    {
        if (target.Rank is HuntRank.S or HuntRank.SS)
        {
            var tier = target.ExpansionTier != HuntExpansionTier.Unknown
                ? target.ExpansionTier
                : ResolveTier(target.TerritoryId, target.ZoneName);

            return tier switch
            {
                HuntExpansionTier.Dawntrail7S => target.Rank == HuntRank.SS ? "7SS" : "7S",
                HuntExpansionTier.Endwalker6S => "6S",
                HuntExpansionTier.Shadowbringers5S => "5S",
                HuntExpansionTier.Stormblood4S => "4S",
                HuntExpansionTier.Heavensward3S => "3S",
                HuntExpansionTier.Arr2S => "2S",
                _ => "其他S",
            };
        }

        return target.Rank.ToString();
    }
}
