using System.Numerics;
using System.Text;
using System.Text.RegularExpressions;
using HuntOrchestrator.Core.Models;
using HuntOrchestrator.Core.PartyFinder;

namespace HuntOrchestrator.Core.Parsing;

/// <summary>
/// 解析 Sonar 播报与 A 车车头聊天 &lt;flag&gt; 信息，提取等级、怪物名、服务器、分线、精确世界坐标与击杀状态。
/// </summary>
public static class HuntChatParser
{
    private static readonly Regex KillStatusRegex = new(
        @"(?:was just killed|DEAD|已被击杀|已击杀|已死亡|已被讨伐|已讨伐)[.!。！]?",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex RankPrefixRegex = new(
        @"\bRank\s*(SS|S|A|B)\s*[:：]?",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex RankBracketRegex = new(
        @"[\[\(【（]\s*(SS|S|A|B)\s*(?:级|怪|rank)?\s*[\]\)】）]",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex BracketWorldRegex = new(
        @"[\[【<《]([^\]】>》]{2,16})[\]】>》]",
        RegexOptions.CultureInvariant);

    private static readonly Regex ExplicitAtWorldRegex = new(
        @"[@＠]([\u4e00-\u9fa5A-Za-z]{2,16})",
        RegexOptions.CultureInvariant);

    private static readonly Regex ExplicitTravelToWorldRegex = new(
        @"(?:去|跨服去|跨区去|跨大区去|转战|前往|飞去)\s*([\u4e00-\u9fa5]{2,8})",
        RegexOptions.CultureInvariant);

    private static readonly Regex RouteArrowWorldRegex = new(
        @"(?:\uE06F|->|→|=>)\s*([\u4e00-\u9fa5]{2,8})",
        RegexOptions.CultureInvariant);

    // 匹配集结大水晶名称，如：“雷克兰德-奥斯塔尔严命城大水晶处等待” -> “奥斯塔尔严命城”
    private static readonly Regex RallyAetheryteRegex = new(
        @"(?:[-－—–·:：\s]|前往|到|在)(?<aeth>[\u4e00-\u9fa5]{2,12}?)(?:大?水晶|以太之光)",
        RegexOptions.CultureInvariant);

    // 匹配指向服务器名的常见分隔前缀，如：“即将前往下一片战场——伊修加德”、“下一服：红茶川”
    private static readonly Regex RelocateDashWorldRegex = new(
        @"(?:—+|-{2,}|[:：]|前往|跨服去|跨区去|跨大区去|转服(?:去|至|到)?|换服(?:去|至|到)?|下一服|下个服|下一个服)\s*([\u4e00-\u9fa5]{2,8})",
        RegexOptions.CultureInvariant);

    /// <summary>
    /// 清理游戏聊天发送者名称中的跨服图标（U+E000..U+F8FF，如 ）、导师/职业图标与 @服务器 后缀，
    /// 解决国服跨服贝/小队/喊话里因带服务器图标或后缀导致车头角色名无法匹配的问题。
    /// </summary>
    public static string CleanPlayerName(string? rawSender)
    {
        if (string.IsNullOrWhiteSpace(rawSender))
            return string.Empty;

        var trimmed = rawSender.Trim();
        // 截断跨服分隔符（\uE05D 跨服图标 或 @ / ＠ 后缀）
        var splitIdx = trimmed.IndexOfAny(['\uE05D', '@', '＠']);
        if (splitIdx > 0)
            trimmed = trimmed[..splitIdx];

        var sb = new StringBuilder(trimmed.Length);
        foreach (var ch in trimmed)
        {
            // 剥离游戏私有区图标字符
            if (ch is >= '\uE000' and <= '\uF8FF')
                continue;
            sb.Append(ch);
        }

        return sb.ToString().Trim();
    }

    public static bool MatchesConductor(string? rawSender, IReadOnlyList<string> configuredConductors)
    {
        if (configuredConductors.Count == 0)
            return true;

        var cleanSender = CleanPlayerName(rawSender);
        if (cleanSender.Length == 0)
            return false;

        foreach (var rawConductor in configuredConductors)
        {
            var cleanConductor = CleanPlayerName(rawConductor);
            if (cleanConductor.Length == 0) continue;
            if (cleanSender.Equals(cleanConductor, StringComparison.OrdinalIgnoreCase) ||
                cleanSender.Contains(cleanConductor, StringComparison.OrdinalIgnoreCase) ||
                cleanConductor.Contains(cleanSender, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    public static bool IsKillAnnouncement(string text) =>
        !string.IsNullOrWhiteSpace(text) && KillStatusRegex.IsMatch(text);

    public static HuntRank DetectRankHint(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return HuntRank.Unknown;

        if (text.Contains("[SS]", StringComparison.OrdinalIgnoreCase) || text.Contains("SS级", StringComparison.OrdinalIgnoreCase) || text.Contains("SS怪", StringComparison.OrdinalIgnoreCase))
            return HuntRank.SS;
        if (text.Contains("[S]", StringComparison.OrdinalIgnoreCase) || text.Contains("S级", StringComparison.OrdinalIgnoreCase) || text.Contains("S怪", StringComparison.OrdinalIgnoreCase) || text.Contains("(S)", StringComparison.OrdinalIgnoreCase))
            return HuntRank.S;
        if (text.Contains("[A]", StringComparison.OrdinalIgnoreCase) || text.Contains("A级", StringComparison.OrdinalIgnoreCase) || text.Contains("A怪", StringComparison.OrdinalIgnoreCase) || text.Contains("(A)", StringComparison.OrdinalIgnoreCase))
            return HuntRank.A;
        if (text.Contains("[B]", StringComparison.OrdinalIgnoreCase) || text.Contains("B级", StringComparison.OrdinalIgnoreCase) || text.Contains("B怪", StringComparison.OrdinalIgnoreCase))
            return HuntRank.B;

        var pm = RankPrefixRegex.Match(text);
        if (pm.Success)
        {
            return pm.Groups[1].Value.ToUpperInvariant() switch
            {
                "SS" => HuntRank.SS,
                "S" => HuntRank.S,
                "A" => HuntRank.A,
                "B" => HuntRank.B,
                _ => HuntRank.Unknown,
            };
        }

        var m = RankBracketRegex.Match(text);
        if (m.Success)
        {
            return m.Groups[1].Value.ToUpperInvariant() switch
            {
                "SS" => HuntRank.SS,
                "S" => HuntRank.S,
                "A" => HuntRank.A,
                "B" => HuntRank.B,
                _ => HuntRank.Unknown,
            };
        }

        return HuntRank.Unknown;
    }

    public static ParsedHuntChatEvent? ParseMapLinkMessage(
        string sender,
        string fullText,
        string beforeLinkText,
        string afterLinkText,
        bool isSonarTagged,
        uint territoryId,
        uint mapId,
        string zoneName,
        Vector2 mapCoords,
        uint currentWorldId,
        string currentWorldName,
        IReadOnlyDictionary<string, uint> worldNameToId,
        DateTime utcNow,
        Vector2? exactWorldXZ = null,
        bool bindToCurrentWorldOnly = false,
        IReadOnlyList<string>? knownZoneMobNames = null,
        bool hasMapLink = true)
    {
        var isKill = IsKillAnnouncement(afterLinkText) || IsKillAnnouncement(fullText);
        var rank = DetectRankHint(beforeLinkText);
        if (rank == HuntRank.Unknown)
            rank = DetectRankHint(fullText);

        var instance = PartyFinderFilter.TryParseInstanceFromText(afterLinkText);
        if (instance == 0)
            instance = PartyFinderFilter.TryParseInstanceFromText(fullText);

        // A 车模式或强制绑定本服时，绝不从正文子串反查外服（防止“红玉海/延夏/拉诺西亚/摩杜纳/伊修加德”等地图重名触发误跨服/跨大区！）
        var (worldId, worldName) = bindToCurrentWorldOnly
            ? (currentWorldId, currentWorldName)
            : ResolveWorld(beforeLinkText, afterLinkText, zoneName, isSonarTagged, hasMapLink, currentWorldId, currentWorldName, worldNameToId);

        // 优先从本图权威恶名精英名单匹配真实怪物名；A 车普通前缀（如“1/12 下一站”）绝不当作怪物名，以免影响 IObjectTable 实体查找
        var mobName = ResolveMobName(beforeLinkText, fullText, worldName, isSonarTagged, knownZoneMobNames);
        var tier = HuntExpansionCatalog.ResolveTier(territoryId, zoneName, fullText);
        if (rank == HuntRank.Unknown && (fullText.Contains("7S", StringComparison.OrdinalIgnoreCase) || fullText.Contains("7.0S", StringComparison.OrdinalIgnoreCase)))
            rank = HuntRank.S;

        var ssKind = SSCatalog.Classify(0, mobName, fullText, rank);
        var effectiveRank = ssKind is SSEntityKind.SSBoss or SSEntityKind.SSMinion
            ? HuntRank.SS
            : (rank != HuntRank.Unknown ? rank : (isSonarTagged ? HuntRank.S : HuntRank.A));

        uint mobNameId = 0;
        if (SSCatalog.TryGetZone(territoryId, out var ssZone))
        {
            if (ssKind == SSEntityKind.SSBoss) mobNameId = ssZone.BossNameId;
            else if (ssKind == SSEntityKind.SSMinion) mobNameId = ssZone.MinionNameId;
        }

        var target = new HuntTarget
        {
            MobNameId = mobNameId,
            Name = mobName,
            Rank = effectiveRank,
            ExpansionTier = tier,
            SSEntityKind = ssKind,
            IsSSBossConfirmedSpawned = ssKind == SSEntityKind.SSBoss,
            WorldId = worldId,
            WorldName = worldName,
            TerritoryId = territoryId,
            MapId = mapId,
            ZoneName = zoneName,
            Instance = instance,
            MapCoords = mapCoords,
            ExactWorldXZ = exactWorldXZ,
            Source = isSonarTagged ? TargetSource.Sonar : TargetSource.ATrainChat,
            Reporter = CleanPlayerName(sender),
            DiscoveredUtc = utcNow,
            IsKilled = isKill,
        };

        return new ParsedHuntChatEvent(target, isSonarTagged, isKill);
    }

    private static (uint WorldId, string WorldName) ResolveWorld(
        string beforeLink,
        string afterLink,
        string zoneName,
        bool isSonarTagged,
        bool hasMapLink,
        uint fallbackWorldId,
        string fallbackWorldName,
        IReadOnlyDictionary<string, uint> worldNameToId)
    {
        // 1. 先检查显式服务器标记：[紫水栈桥] / <红茶川> / @红玉海 / 去红玉海 /  银泪湖（路由箭头）
        foreach (var text in new[] { beforeLink, afterLink })
        {
            foreach (Match m in BracketWorldRegex.Matches(text))
            {
                var candidate = StripPrivateUseChars(m.Groups[1].Value).Trim();
                if (worldNameToId.TryGetValue(candidate, out var id))
                    return (id, candidate);
            }

            foreach (Match m in ExplicitAtWorldRegex.Matches(text))
            {
                var candidate = StripPrivateUseChars(m.Groups[1].Value).Trim();
                if (worldNameToId.TryGetValue(candidate, out var id))
                    return (id, candidate);
            }

            foreach (Match m in ExplicitTravelToWorldRegex.Matches(text))
            {
                var candidate = StripPrivateUseChars(m.Groups[1].Value).Trim();
                var sameAsZone = !string.IsNullOrWhiteSpace(zoneName) &&
                                 zoneName.Contains(candidate, StringComparison.OrdinalIgnoreCase);
                if (!sameAsZone && worldNameToId.TryGetValue(candidate, out var id))
                    return (id, candidate);
            }

            foreach (Match m in RouteArrowWorldRegex.Matches(text))
            {
                var candidate = StripPrivateUseChars(m.Groups[1].Value).Trim();
                var sameAsZone = !string.IsNullOrWhiteSpace(zoneName) &&
                                 zoneName.Contains(candidate, StringComparison.OrdinalIgnoreCase);
                if (!sameAsZone && worldNameToId.TryGetValue(candidate, out var id))
                    return (id, candidate);
            }
        }

        // 2. 允许跨服的场景（Sonar / S车车头 / S怪喊话坐标，A车已在入口 bindToCurrentWorldOnly 拦截）：
        //    - 有 <flag> 时 beforeLink 严格位于地图链接之前（不含地图链接自身文本），因此“下一站 银泪湖 <flag>”或“下一站 延夏 <flag(延夏)>”均能安全匹配服务器名；
        //    - 无 <flag> 纯文本时（beforeLink == fullText），跳过与 zoneName 重名的词，防止将地图名“延夏/红玉海”误认成跨服目标。
        var cleanBefore = StripPrivateUseChars(beforeLink);
        var cleanAfter = StripPrivateUseChars(afterLink);

        foreach (var kv in worldNameToId.OrderByDescending(k => k.Key.Length))
        {
            if (kv.Key.Length < 2) continue;
            var sameAsZone = !string.IsNullOrWhiteSpace(zoneName) &&
                             zoneName.Contains(kv.Key, StringComparison.OrdinalIgnoreCase);

            if ((isSonarTagged || hasMapLink || !sameAsZone) &&
                cleanBefore.Contains(kv.Key, StringComparison.OrdinalIgnoreCase))
            {
                return (kv.Value, kv.Key);
            }

            if (!sameAsZone && cleanAfter.Contains(kv.Key, StringComparison.OrdinalIgnoreCase))
            {
                return (kv.Value, kv.Key);
            }
        }

        return (fallbackWorldId, fallbackWorldName);
    }

    private static string ResolveMobName(
        string beforeLink,
        string fullText,
        string worldName,
        bool isSonarTagged,
        IReadOnlyList<string>? knownZoneMobNames)
    {
        // 非 Sonar 播报（如 A/S 车车头带梗喊话：“一刻也没有为泥人的离去哀悼，即将到达战场的是... <flag>”）：
        // 绝不能从整段玩梗文本里反查本图怪名，否则会把刚死掉的上一只怪名（如“泥人”）套到新坐标上！
        // 仅在命中明确 SS 本体/随从名时保留，其余留空交由目标坐标 120m 内实时 NotoriousMonster 实体表锁定。
        if (!isSonarTagged)
        {
            foreach (var z in SSCatalog.Zones)
            {
                if (!string.IsNullOrWhiteSpace(z.BossName) && fullText.Contains(z.BossName, StringComparison.OrdinalIgnoreCase))
                    return z.BossName;
                if (!string.IsNullOrWhiteSpace(z.MinionName) && fullText.Contains(z.MinionName, StringComparison.OrdinalIgnoreCase))
                    return z.MinionName;
            }
            return string.Empty;
        }

        if (knownZoneMobNames is { Count: > 0 })
        {
            foreach (var known in knownZoneMobNames.OrderByDescending(n => n.Length))
            {
                if (!string.IsNullOrWhiteSpace(known) &&
                    fullText.Contains(known, StringComparison.OrdinalIgnoreCase))
                {
                    return known;
                }
            }
        }

        if (string.IsNullOrWhiteSpace(beforeLink))
            return string.Empty;

        var cleaned = StripPrivateUseChars(beforeLink);
        cleaned = Regex.Replace(cleaned, @"\[Sonar[^\]]*\]", string.Empty, RegexOptions.IgnoreCase);
        cleaned = RankPrefixRegex.Replace(cleaned, string.Empty);
        cleaned = Regex.Replace(cleaned, @"[\[\(【（]\s*(?:SS|S|A|B)\s*(?:级|怪|rank)?\s*[\]\)】）]", string.Empty, RegexOptions.IgnoreCase);
        if (!string.IsNullOrWhiteSpace(worldName))
            cleaned = cleaned.Replace(worldName, string.Empty, StringComparison.OrdinalIgnoreCase);

        cleaned = Regex.Replace(cleaned, @"[\[\]<>【】（）()@:：\-—|]+", " ").Trim();
        var parts = cleaned.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length > 0 ? string.Join(" ", parts.Take(4)) : string.Empty;
    }

    /// <summary>
    /// 解析车头纯文本跨服/跨区集结指令（无 &lt;flag&gt;、无坐标），例如：
    /// - “即将前往下一片战场——伊修加德” -> World=伊修加德
    /// - “请自行跨服前往—— 雷克兰德-奥斯塔尔严命城大水晶处等待，预计等待2-3分钟。” -> Zone=雷克兰德, Aetheryte=奥斯塔尔严命城
    /// 仅在已配置 A/S 车头时由上层调用。
    /// </summary>
    public static bool TryParseConductorRelocateCommand(
        string fullText,
        IReadOnlyDictionary<string, uint> worldNameToId,
        OrchestratorSettings settings,
        out ConductorRelocateParseResult? result)
    {
        result = null;
        if (!settings.EnableConductorWorldTransferCommands || string.IsNullOrWhiteSpace(fullText))
            return false;

        var cleanText = StripPrivateUseChars(fullText).Trim();
        if (cleanText.Length == 0 || IsKillAnnouncement(cleanText))
            return false;

        var matchedKeyword = Gates.ChatPullGateEvaluator.FindFirstMatch(cleanText, settings.ConductorWorldTransferKeywords);
        if (matchedKeyword is null)
            return false;

        // 1) 提取集结大水晶名（如“奥斯塔尔严命城”）
        var aetheryteName = string.Empty;
        var aethMatch = RallyAetheryteRegex.Match(cleanText);
        if (aethMatch.Success)
        {
            var candidate = aethMatch.Groups["aeth"].Value.Trim();
            // 排除诸如“前往大水晶”这类动词前缀误匹配
            if (candidate.Length >= 2 && candidate is not ("前往" or "自行" or "跨服" or "跨区" or "这里" or "此处"))
                aetheryteName = candidate;
        }

        // 2) 提取集结地图名（如“雷克兰德”）
        uint territoryId = 0;
        string zoneName = string.Empty;
        var matchedZone = HuntExpansionCatalog.TryMatchZoneFromText(cleanText);
        if (matchedZone is not null)
        {
            territoryId = matchedZone.TerritoryId;
            zoneName = matchedZone.CanonicalName;
        }

        // 3) 提取目标国服服务器名（优先匹配“——伊修加德 / 下一服：红茶川”等显式分隔后的服务器，其次全文匹配国服 28 服）
        uint worldId = 0;
        string worldName = string.Empty;

        foreach (Match m in RelocateDashWorldRegex.Matches(cleanText))
        {
            var cand = m.Groups[1].Value.Trim();
            if (TryResolveCnWorld(cand, worldNameToId, out var id, out var canonical))
            {
                worldId = id;
                worldName = canonical;
                break;
            }
        }

        if (worldId == 0)
        {
            foreach (var entry in CnWorldCatalog.Entries.OrderByDescending(e => e.WorldName.Length))
            {
                if (!cleanText.Contains(entry.WorldName, StringComparison.OrdinalIgnoreCase))
                    continue;

                // 若该词恰好后接“-大水晶”或“大水晶”（例如“延夏-烈士庵大水晶处等待”），它是集结地图而非服务器名
                var usedAsZoneRally = !string.IsNullOrEmpty(aetheryteName) &&
                                      cleanText.Contains($"{entry.WorldName}-", StringComparison.OrdinalIgnoreCase);
                if (usedAsZoneRally)
                    continue;

                if (TryResolveCnWorld(entry.WorldName, worldNameToId, out var id, out var canonical))
                {
                    worldId = id;
                    worldName = canonical;
                    break;
                }
            }
        }

        // 若识别出的地图名与服务器名完全相同（如“即将前往下一片战场——伊修加德”或“下一片战场——延夏”）且没有指定水晶，
        // 避免误把服务器名同时当作地图传送目标
        if (worldId != 0 &&
            !string.IsNullOrEmpty(zoneName) &&
            string.Equals(zoneName, worldName, StringComparison.OrdinalIgnoreCase) &&
            string.IsNullOrEmpty(aetheryteName))
        {
            territoryId = 0;
            zoneName = string.Empty;
        }

        if (worldId == 0 && territoryId == 0 && string.IsNullOrWhiteSpace(aetheryteName))
            return false;

        result = new ConductorRelocateParseResult(worldId, worldName, territoryId, zoneName, aetheryteName, matchedKeyword);
        return true;
    }

    private static bool TryResolveCnWorld(
        string candidate,
        IReadOnlyDictionary<string, uint> worldNameToId,
        out uint worldId,
        out string worldName)
    {
        worldId = 0;
        worldName = string.Empty;
        if (string.IsNullOrWhiteSpace(candidate))
            return false;

        // 优先从匹配候选的前缀匹配国服 28 服（例如“伊修加德大水晶”前缀含“伊修加德”）
        foreach (var entry in CnWorldCatalog.Entries.OrderByDescending(e => e.WorldName.Length))
        {
            if (candidate.Equals(entry.WorldName, StringComparison.OrdinalIgnoreCase) ||
                candidate.StartsWith(entry.WorldName, StringComparison.OrdinalIgnoreCase))
            {
                worldName = entry.WorldName;
                worldId = worldNameToId.TryGetValue(entry.WorldName, out var liveId) ? liveId : entry.WorldId;
                return true;
            }
        }

        return false;
    }

    public static string StripPrivateUseChars(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return string.Empty;
        var sb = new StringBuilder(text.Length);
        foreach (var ch in text)
        {
            if (ch is >= '\uE000' and <= '\uF8FF')
                continue;
            sb.Append(ch);
        }
        return sb.ToString();
    }
}

public sealed record ParsedHuntChatEvent(
    HuntTarget Target,
    bool IsSonarTagged,
    bool IsKill);

public sealed record ConductorRelocateParseResult(
    uint WorldId,
    string WorldName,
    uint TerritoryId,
    string ZoneName,
    string PreferredAetheryteName,
    string MatchedKeyword);
