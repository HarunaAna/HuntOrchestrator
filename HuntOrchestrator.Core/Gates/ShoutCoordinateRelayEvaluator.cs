using System.Globalization;
using System.Numerics;
using System.Text.RegularExpressions;
using HuntOrchestrator.Core.Models;
using HuntOrchestrator.Core.Parsing;
using HuntOrchestrator.Core.PartyFinder;

namespace HuntOrchestrator.Core.Gates;

/// <summary>
/// 喊话坐标自动传送与寻路识别器：
/// 根据可勾选关键词列表与排除词列表，从聊天喊话中提取坐标（优先 &lt;flag&gt; 地图链接，也支持纯文本地区+坐标），
/// 自动标注 7S / 其他 S 分层并生成可入队的 HuntTarget。
/// </summary>
public sealed class ShoutCoordinateRelayEvaluator
{
    private const int MaxBufferSize = 120;

    // 匹配 (12.3, 24.5) / （12.3，24.5） / X:12.3 Y:24.5 / 12.3, 24.5 等常见坐标格式
    private static readonly Regex PlainCoordRegex = new(
        @"(?:[\(（]\s*|X\s*[:：]?\s*)?(?<x>[1-4]?\d(?:\.\d{1,2})?)\s*(?:[,，/]\s*|\s+Y\s*[:：]?\s*|\s+)(?<y>[1-4]?\d(?:\.\d{1,2})?)\s*[\)）]?",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private readonly object _lock = new();
    private readonly List<ShoutCoordinateRecord> _recentRecords = new(MaxBufferSize);
    private long _sequence;

    public IReadOnlyList<ShoutCoordinateRecord> GetRecentRecordsSnapshot()
    {
        lock (_lock) return _recentRecords.ToArray();
    }

    public void ClearHistory()
    {
        lock (_lock) _recentRecords.Clear();
    }

    public bool TryEvaluate(
        DateTime utcNow,
        ChatChannelFlags channel,
        string channelLabel,
        string sender,
        string fullText,
        bool hasMapLink,
        uint linkTerritoryId,
        uint linkMapId,
        string linkZoneName,
        Vector2 linkCoords,
        string beforeLinkText,
        string afterLinkText,
        uint currentWorldId,
        string currentWorldName,
        IReadOnlyDictionary<string, uint> worldNameToId,
        Func<uint, uint> resolveMapId,
        OrchestratorSettings settings,
        out HuntTarget? target,
        out ShoutCoordinateRecord? record,
        Vector2? exactWorldXZ = null,
        IReadOnlyList<string>? knownZoneMobNames = null)
    {
        target = null;
        record = null;

        if (!settings.EnableShoutCoordinateRelay)
            return false;

        if (channel == ChatChannelFlags.None || (settings.ShoutCoordinateChannels & channel) == 0)
            return false;

        if (string.IsNullOrWhiteSpace(fullText))
            return false;

        var cleanSender = HuntChatParser.CleanPlayerName(sender);
        var cleanText = fullText.Trim();

        // 若没有 <flag> 链接，只有在开启纯文本坐标解析且文本中确实含地区+坐标时才处理
        uint territoryId = linkTerritoryId;
        uint mapId = linkMapId;
        string zoneName = linkZoneName;
        Vector2 coords = linkCoords;

        if (!hasMapLink)
        {
            if (!settings.ShoutCoordinateAllowPlainTextCoords)
                return false;

            if (!TryExtractPlainTextZoneAndCoords(cleanText, out territoryId, out zoneName, out coords))
                return false;

            mapId = resolveMapId(territoryId);
        }

        // 先校验防误触排除词（例如“已死”“已击杀”“散队”等）
        var matchedEx = ChatPullGateEvaluator.FindFirstMatch(cleanText, settings.ShoutCoordinateExclusionKeywords);
        if (matchedEx is not null || HuntChatParser.IsKillAnnouncement(cleanText))
        {
            record = AppendRecord(new ShoutCoordinateRecord(
                Interlocked.Increment(ref _sequence),
                utcNow,
                channel,
                channelLabel,
                cleanSender,
                cleanText,
                null,
                matchedEx ?? "击杀/收工词",
                false,
                null,
                $"已排除：命中排除词 [{matchedEx ?? "击杀播报"}]"));
            return false;
        }

        var matchedKw = ChatPullGateEvaluator.FindFirstMatch(cleanText, settings.ShoutCoordinateKeywords);
        if (settings.ShoutCoordinateRequireKeyword && matchedKw is null)
        {
            record = AppendRecord(new ShoutCoordinateRecord(
                Interlocked.Increment(ref _sequence),
                utcNow,
                channel,
                channelLabel,
                cleanSender,
                cleanText,
                null,
                null,
                false,
                $"{zoneName} ({coords.X:F1}, {coords.Y:F1})",
                "未命中已勾选的喊话坐标关键词"));
            return false;
        }

        var parsed = HuntChatParser.ParseMapLinkMessage(
            cleanSender,
            cleanText,
            hasMapLink ? beforeLinkText : cleanText,
            hasMapLink ? afterLinkText : cleanText,
            isSonarTagged: false,
            territoryId: territoryId,
            mapId: mapId,
            zoneName: zoneName,
            mapCoords: coords,
            currentWorldId: currentWorldId,
            currentWorldName: currentWorldName,
            worldNameToId: worldNameToId,
            utcNow: utcNow,
            exactWorldXZ: exactWorldXZ,
            bindToCurrentWorldOnly: settings.Mode == OperationMode.ATrain && !settings.AllowWorldTravelInATrain,
            knownZoneMobNames: knownZoneMobNames,
            hasMapLink: hasMapLink);

        if (parsed is null)
            return false;

        var candidate = parsed.Target;
        candidate.Source = TargetSource.ShoutCoordinate;
        candidate.ExpansionTier = HuntExpansionCatalog.ResolveTier(candidate.TerritoryId, candidate.ZoneName, cleanText);

        // SS 前置随从绝对拦截：不执行任何操作，静默等待 SS 本体从场景生成！
        var ssKind = SSCatalog.Classify(candidate.MobNameId, candidate.Name, cleanText, candidate.Rank);
        candidate.SSEntityKind = ssKind;
        if (settings.IgnoreSSMinions && ssKind == SSEntityKind.SSMinion)
        {
            record = AppendRecord(new ShoutCoordinateRecord(
                Interlocked.Increment(ref _sequence),
                utcNow, channel, channelLabel, cleanSender, cleanText,
                matchedKw, "SS前置随从", false, null, "已拦截：检测到 SS 前置小怪，不执行任何操作，等待 SS 本体生成"));
            return false;
        }
        if (settings.RequireSSBossConfirmedSpawned && ssKind == SSEntityKind.AmbiguousSS)
        {
            record = AppendRecord(new ShoutCoordinateRecord(
                Interlocked.Increment(ref _sequence),
                utcNow, channel, channelLabel, cleanSender, cleanText,
                matchedKw, "未确认SS本体", false, null, "已暂缓：仅提及 SS 但未明确 SS 本体已生成，等待场景生成确认"));
            return false;
        }
        if (ssKind == SSEntityKind.SSBoss)
        {
            candidate.Rank = HuntRank.SS;
            candidate.IsSSBossConfirmedSpawned = true;
        }

        // 若文本或当前处于 S 怪模式且未显式标为 A/B 怪，默认按 S 怪（含 7S / 其他 S 分层）处理
        if (candidate.Rank == HuntRank.Unknown ||
            (settings.Mode == OperationMode.SRank && candidate.Rank == HuntRank.A && !cleanText.Contains("A怪", StringComparison.OrdinalIgnoreCase) && !cleanText.Contains("A车", StringComparison.OrdinalIgnoreCase)))
        {
            candidate.Rank = ssKind == SSEntityKind.SSBoss ? HuntRank.SS : HuntRank.S;
        }

        // 若用户屏蔽了 7S 或 其他S，记录原因并拦截
        if (candidate.Rank is HuntRank.S or HuntRank.SS)
        {
            var is7S = HuntExpansionCatalog.Is7S(candidate);
            if (is7S && !settings.Accept7SRank)
            {
                record = AppendRecord(new ShoutCoordinateRecord(
                    Interlocked.Increment(ref _sequence),
                    utcNow, channel, channelLabel, cleanSender, cleanText,
                    matchedKw, null, false, candidate.DisplayTitle, "已忽略：当前未勾选接收 7S"));
                return false;
            }
            if (!is7S && !settings.AcceptOtherSRank)
            {
                record = AppendRecord(new ShoutCoordinateRecord(
                    Interlocked.Increment(ref _sequence),
                    utcNow, channel, channelLabel, cleanSender, cleanText,
                    matchedKw, null, false, candidate.DisplayTitle, "已忽略：当前未勾选接收其他版本 S 怪"));
                return false;
            }
        }

        target = candidate;
        var badge = HuntExpansionCatalog.GetTierBadge(candidate);
        var kwDesc = matchedKw is not null ? $"命中关键词 [{matchedKw}]" : "免关键词放行";
        record = AppendRecord(new ShoutCoordinateRecord(
            Interlocked.Increment(ref _sequence),
            utcNow,
            channel,
            channelLabel,
            cleanSender,
            cleanText,
            matchedKw,
            null,
            true,
            candidate.DisplayTitle,
            $"{kwDesc} -> [{badge}] {candidate.ZoneName} ({candidate.MapCoords.X:F1}, {candidate.MapCoords.Y:F1})"));

        return true;
    }

    public static bool TryExtractPlainTextZoneAndCoords(
        string text,
        out uint territoryId,
        out string zoneName,
        out Vector2 coords)
    {
        territoryId = 0;
        zoneName = string.Empty;
        coords = default;

        var zone = HuntExpansionCatalog.TryMatchZoneFromText(text);
        if (zone is null)
            return false;

        foreach (Match m in PlainCoordRegex.Matches(text))
        {
            if (float.TryParse(m.Groups["x"].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var x) &&
                float.TryParse(m.Groups["y"].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var y) &&
                x is >= 1f and <= 42.5f &&
                y is >= 1f and <= 42.5f)
            {
                territoryId = zone.TerritoryId;
                zoneName = zone.CanonicalName;
                coords = new Vector2(x, y);
                return true;
            }
        }

        return false;
    }

    private ShoutCoordinateRecord AppendRecord(ShoutCoordinateRecord item)
    {
        lock (_lock)
        {
            if (_recentRecords.Count >= MaxBufferSize)
                _recentRecords.RemoveAt(0);
            _recentRecords.Add(item);
        }
        return item;
    }
}
