using System.Text.RegularExpressions;
using HuntOrchestrator.Core.Models;

namespace HuntOrchestrator.Core.PartyFinder;

/// <summary>
/// F3 怪物狩猎招募板筛选器：支持地区名与中英文常用简称匹配、分线号优先、无密码与人数&lt;8、黑名单过滤与综合评分排序。
/// </summary>
public static class PartyFinderFilter
{
    private static readonly Dictionary<string, string[]> ZoneAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        // 7.0 黄金的遗产 (Dawntrail)
        ["奥阔帕恰山"] = ["奥阔帕恰山", "奥阔", "Urqopacha", "Urqo"],
        ["克扎玛乌卡湿地"] = ["克扎玛乌卡湿地", "湿地", "克扎", "Kozama'uka", "Kozama"],
        ["亚克特尔树海"] = ["亚克特尔树海", "树海", "亚克", "Yak T'el", "Yak"],
        ["夏劳尼荒野"] = ["夏劳尼荒野", "荒野", "夏劳尼", "Shaaloani", "Shaa"],
        ["遗产之地"] = ["遗产之地", "遗产", "Heritage Found", "Heritage", "HF"],
        ["活着的记忆"] = ["活着的记忆", "记忆", "活记忆", "Living Memory", "LM"],
        // 6.0 晓月之终途 (Endwalker)
        ["迷津"] = ["迷津", "Labyrinthos", "Laby"],
        ["萨维奈岛"] = ["萨维奈岛", "萨维奈", "Thavnair", "Thav"],
        ["加雷马"] = ["加雷马", "Garlemald", "Garl"],
        ["叹息海"] = ["叹息海", "叹息", "月球", "Mare Lamentorum", "Mare"],
        ["厄尔庇斯"] = ["厄尔庇斯", "厄尔", "Elpis"],
        ["天外天垓"] = ["天外天垓", "天外", "天垓", "Ultima Thule", "UT"],
        // 5.0 暗影之逆焰 (Shadowbringers)
        ["雷克兰德"] = ["雷克兰德", "雷克", "Lakeland"],
        ["珂露西亚岛"] = ["珂露西亚岛", "珂露西亚", "珂岛", "Kholusia"],
        ["安穆·艾兰"] = ["安穆·艾兰", "安穆艾兰", "安穆", "Amh Araeng"],
        ["伊尔美格"] = ["伊尔美格", "妖精乡", "Il Mheg"],
        ["拉凯提卡大森林"] = ["拉凯提卡大森林", "拉凯提卡", "大森林", "Rak'tika"],
        ["黑风海"] = ["黑风海", "黑风", "Tempest"],
        // 4.0 红莲之狂潮 (Stormblood)
        ["基拉巴尼亚边区"] = ["基拉巴尼亚边区", "边区", "Fringes"],
        ["基拉巴尼亚山区"] = ["基拉巴尼亚山区", "山区", "Peaks"],
        ["基拉巴尼亚湖区"] = ["基拉巴尼亚湖区", "湖区", "Lochs"],
        ["红玉海"] = ["红玉海", "Ruby Sea"],
        ["延夏"] = ["延夏", "Yanxia"],
        ["太阳神草原"] = ["太阳神草原", "草原", "Azim"],
    };

    private static readonly char[] InstanceGlyphs = ['\uE0B1', '\uE0B2', '\uE0B3', '\uE0B4', '\uE0B5', '\uE0B6', '\uE0B7', '\uE0B8', '\uE0B9'];

    public static IReadOnlyList<PartyFinderCandidateResult> EvaluateListings(
        IEnumerable<PartyFinderListingSnapshot> listings,
        HuntTarget target,
        OrchestratorSettings settings)
    {
        var results = new List<PartyFinderCandidateResult>();
        var aliases = ResolveZoneAliases(target.ZoneName);

        foreach (var listing in listings)
        {
            if (!listing.IsLocalWorld)
            {
                results.Add(new(listing, false, 0, false, "非本地招募（已忽略跨服招募）"));
                continue;
            }

            if (!listing.IsHuntCategory)
            {
                results.Add(new(listing, false, 0, false, "非怪物狩猎选项卡"));
                continue;
            }

            if (target.WorldId != 0 && listing.CurrentWorldId != 0 && listing.CurrentWorldId != target.WorldId)
            {
                results.Add(new(listing, false, 0, false, "非当前目标服务器的本地招募"));
                continue;
            }

            if (listing.IsPasswordProtected)
            {
                results.Add(new(listing, false, 0, false, "有密码保护"));
                continue;
            }

            if (listing.SlotsFilled >= 8 || listing.SlotsAvailable <= 0)
            {
                results.Add(new(listing, false, 0, false, "队伍已满"));
                continue;
            }

            var desc = listing.Description ?? string.Empty;
            var hitBlack = settings.PartyFinderBlacklistKeywords
                .FirstOrDefault(k => !string.IsNullOrWhiteSpace(k) && desc.Contains(k.Trim(), StringComparison.OrdinalIgnoreCase));
            if (hitBlack is not null)
            {
                results.Add(new(listing, false, 0, false, $"命中黑名单关键词 [{hitBlack}]"));
                continue;
            }

            var zoneMatched = aliases.Count == 0
                || aliases.Any(a => desc.Contains(a, StringComparison.OrdinalIgnoreCase))
                || (!string.IsNullOrWhiteSpace(target.Name) && desc.Contains(target.Name, StringComparison.OrdinalIgnoreCase));

            var isGenericTrain = target.Rank == HuntRank.A
                && (desc.Contains("A车", StringComparison.OrdinalIgnoreCase)
                    || desc.Contains("狩猎车", StringComparison.OrdinalIgnoreCase)
                    || desc.Contains("train", StringComparison.OrdinalIgnoreCase));

            if (!zoneMatched && !isGenericTrain)
            {
                results.Add(new(listing, false, 0, false, $"未匹配目标地区 [{target.ZoneName}]"));
                continue;
            }

            var parsedInstance = TryParseInstanceFromText(desc);
            var instanceConflict = target.Instance > 0 && parsedInstance > 0 && parsedInstance != target.Instance;
            if (instanceConflict)
            {
                results.Add(new(listing, false, 0, false, $"分线不符（招募 {parsedInstance}线 != 目标 {target.Instance}线）"));
                continue;
            }

            var matchesInstance = target.Instance > 0 && parsedInstance == target.Instance;
            var hitWhite = settings.PartyFinderWhitelistKeywords
                .Any(k => !string.IsNullOrWhiteSpace(k) && desc.Contains(k.Trim(), StringComparison.OrdinalIgnoreCase));

            // 综合评分：匹配地区 + 分线一致 + 白名单 + 最新发布（剩余时间越长越新）+ 人数越多越优
            var score = 0;
            if (zoneMatched) score += 200;
            if (matchesInstance) score += 150;
            if (hitWhite) score += 60;
            score += (int)Math.Min(120, listing.SecondsRemaining / 30); // 越新越高
            score += listing.SlotsFilled * 15; // 人数越多越优先（上限 7）

            var reason = matchesInstance
                ? $"匹配地区与 {target.Instance}线 (评分 {score})"
                : zoneMatched
                    ? $"匹配地区 (评分 {score})"
                    : $"通用狩猎车招募 (评分 {score})";

            results.Add(new(listing, true, score, matchesInstance, reason));
        }

        return results
            .OrderByDescending(r => r.Accepted)
            .ThenByDescending(r => r.Score)
            .ThenByDescending(r => r.Listing.SecondsRemaining)
            .ThenByDescending(r => r.Listing.SlotsFilled)
            .ToArray();
    }

    public static IReadOnlyList<string> ResolveZoneAliases(string? zoneName)
    {
        if (string.IsNullOrWhiteSpace(zoneName))
            return Array.Empty<string>();

        var trimmed = zoneName.Trim();
        if (ZoneAliases.TryGetValue(trimmed, out var known))
            return known;

        foreach (var kv in ZoneAliases)
        {
            if (kv.Value.Any(v => v.Equals(trimmed, StringComparison.OrdinalIgnoreCase)))
                return kv.Value;
        }

        return [trimmed];
    }

    public static uint TryParseInstanceFromText(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return 0;

        for (var i = 0; i < InstanceGlyphs.Length; i++)
        {
            if (text.Contains(InstanceGlyphs[i]))
                return (uint)(i + 1);
        }

        var cnMatch = Regex.Match(text, @"([1-9])\s*[线線]", RegexOptions.CultureInvariant);
        if (cnMatch.Success && uint.TryParse(cnMatch.Groups[1].Value, out var instCn))
            return instCn;

        var enMatch = Regex.Match(text, @"\b(?:i|inst|instance)\s*([1-9])\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        if (enMatch.Success && uint.TryParse(enMatch.Groups[1].Value, out var instEn))
            return instEn;

        return 0;
    }
}
