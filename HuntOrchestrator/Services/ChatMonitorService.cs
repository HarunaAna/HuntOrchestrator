using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Dalamud.Game.Chat;
using Dalamud.Game.Text;
using Dalamud.Game.Text.SeStringHandling.Payloads;
using Dalamud.Plugin.Services;
using HuntOrchestrator.Core.Fsm;
using HuntOrchestrator.Core.Gates;
using HuntOrchestrator.Core.Models;
using HuntOrchestrator.Core.Parsing;
using HuntOrchestrator.Core.Queue;

namespace HuntOrchestrator.Services;

/// <summary>
/// 统一聊天窗口监听器：
/// 1) 喊话层开怪控制（含车头纯净名清理、系统原生 /countdown 倒计时结束捕获、车头文字倒数计时）；
/// 2) A 车模式车头 &lt;flag&gt;（优先直接读取 MapLinkPayload.RawX/RawY 精确世界坐标，严格绑定当前服不误跨大区）及车头纯文本坐标；
/// 3) 国服 Sonar 播报解析（强制国服 28 服与 SS 前置拦截）及喊话坐标关键词自动转发。
/// </summary>
public sealed class ChatMonitorService : IDisposable
{
    private readonly IChatGui _chatGui;
    private readonly IClientState _clientState;
    private readonly IPlayerState _playerState;
    private readonly GameDataService _gameData;
    private readonly ChatPullGateEvaluator _chatPullGate;
    private readonly ShoutCoordinateRelayEvaluator _shoutCoordEvaluator;
    private readonly TargetQueueManager _queue;
    private readonly HuntOrchestratorFsm _fsm;
    private readonly Func<OrchestratorSettings> _getSettings;
    private readonly IPluginLog _log;

    public string LastConductorFeedback { get; private set; } = "尚未收到车头报点消息";

    public ChatMonitorService(
        IChatGui chatGui,
        IClientState clientState,
        IPlayerState playerState,
        GameDataService gameData,
        ChatPullGateEvaluator chatPullGate,
        ShoutCoordinateRelayEvaluator shoutCoordEvaluator,
        TargetQueueManager queue,
        HuntOrchestratorFsm fsm,
        Func<OrchestratorSettings> getSettings,
        IPluginLog log)
    {
        _chatGui = chatGui;
        _clientState = clientState;
        _playerState = playerState;
        _gameData = gameData;
        _chatPullGate = chatPullGate;
        _shoutCoordEvaluator = shoutCoordEvaluator;
        _queue = queue;
        _fsm = fsm;
        _getSettings = getSettings;
        _log = log;

        _chatGui.ChatMessage += OnChatMessage;
    }

    private void OnChatMessage(IHandleableChatMessage message)
    {
        if (!_clientState.IsLoggedIn)
            return;

        try
        {
            var settings = _getSettings();
            var now = DateTime.UtcNow;
            var sender = ExtractCleanSender(message);
            var text = message.Message.TextValue;
            var (channelFlag, channelLabel) = MapChatType(message.LogKind, text);

            // 1) 核心门控：聊天窗口读取与喊话层开怪词条 / 倒计时结束匹配
            if (channelFlag != ChatChannelFlags.None)
            {
                _chatPullGate.IngestMessage(now, channelFlag, channelLabel, sender, text, settings);
            }

            // 2) 情报监听与喊话坐标自动传送解析（系统倒计时不走坐标解析）
            if (channelFlag != ChatChannelFlags.SystemCountdown)
            {
                ProcessHuntIntelligence(message, channelFlag, channelLabel, sender, text, settings, now);
            }
        }
        catch (Exception ex)
        {
            _log.Debug(ex, "处理聊天消息时发生异常");
        }
    }

    private void ProcessHuntIntelligence(
        IHandleableChatMessage message,
        ChatChannelFlags channelFlag,
        string channelLabel,
        string sender,
        string fullText,
        OrchestratorSettings settings,
        DateTime now)
    {
        var payloads = message.Message.Payloads;
        var mapLinks = payloads.OfType<MapLinkPayload>().ToList();
        var hasMapLink = mapLinks.Count > 0;
        var isSonar = string.Equals(sender, "Sonar", StringComparison.OrdinalIgnoreCase)
            || payloads.OfType<DalamudLinkPayload>().Any(p => p.Plugin.Contains("Sonar", StringComparison.OrdinalIgnoreCase))
            || fullText.Contains("[Sonar", StringComparison.OrdinalIgnoreCase);

        var currentWorldId = _playerState.IsLoaded ? _playerState.CurrentWorld.RowId : 0u;
        var currentWorldName = currentWorldId != 0 ? _gameData.GetWorldName(currentWorldId) : string.Empty;

        uint linkTerritoryId = 0;
        uint linkMapId = 0;
        string linkZoneName = string.Empty;
        Vector2 linkCoords = default;
        Vector2? exactWorldXZ = null;
        string beforeLink = fullText;
        string afterLink = string.Empty;

        if (hasMapLink)
        {
            var link = mapLinks[0];
            var linkIndex = payloads.IndexOf(link);
            beforeLink = string.Concat(payloads.Take(linkIndex).OfType<TextPayload>().Select(p => p.Text));
            afterLink = string.Concat(payloads.Skip(linkIndex + 1).OfType<TextPayload>().Select(p => p.Text));
            linkTerritoryId = link.TerritoryType.RowId;
            linkMapId = link.Map.RowId;
            linkZoneName = _gameData.GetZoneName(linkTerritoryId);
            linkCoords = new Vector2(link.XCoord, link.YCoord);
            // 直接取游戏内 MapLinkPayload 的精确世界平面坐标，零换算偏差！
            exactWorldXZ = new Vector2(link.RawX / 1000f, link.RawY / 1000f);
        }

        // A) 国服 Sonar 播报分支（刷新与击杀）
        if (isSonar)
        {
            if (!hasMapLink) return;
            var parsed = HuntChatParser.ParseMapLinkMessage(
                sender, fullText, beforeLink, afterLink,
                isSonarTagged: true,
                territoryId: linkTerritoryId,
                mapId: linkMapId,
                zoneName: linkZoneName,
                mapCoords: linkCoords,
                currentWorldId: currentWorldId,
                currentWorldName: currentWorldName,
                worldNameToId: _gameData.WorldNameToId,
                utcNow: now,
                exactWorldXZ: exactWorldXZ,
                bindToCurrentWorldOnly: false,
                knownZoneMobNames: _gameData.GetNotoriousMonsterNames(linkTerritoryId));

            if (parsed is null) return;

            if (parsed.IsKill)
            {
                if (settings.EnableSonarChatListener)
                {
                    _fsm.NotifyKillReport(
                        parsed.Target.WorldId,
                        parsed.Target.TerritoryId,
                        parsed.Target.Instance,
                        parsed.Target.Name,
                        settings);
                }
                return;
            }

            if (settings.EnableSonarChatListener &&
                settings.Mode is OperationMode.SRank or OperationMode.MonitorOnly &&
                parsed.Target.Rank is HuntRank.S or HuntRank.SS)
            {
                // 若开启了“S车跟车头时屏蔽后台Sonar自动入队”，则仅同步击杀，不自动入队后台Sonar刷新
                if (settings.Mode == OperationMode.SRank &&
                    settings.EnableSRankConductorMode &&
                    settings.SRankConductorSuppressSonarEnqueue)
                {
                    return;
                }

                if (settings.EnforceCnSonarNodeOnly &&
                    parsed.Target.WorldId != 0 &&
                    !CnWorldCatalog.IsCnWorldId(parsed.Target.WorldId))
                {
                    return;
                }

                if (settings.IgnoreSSMinions && parsed.Target.SSEntityKind == SSEntityKind.SSMinion)
                    return;
                if (settings.RequireSSBossConfirmedSpawned &&
                    parsed.Target.Rank == HuntRank.SS &&
                    parsed.Target.SSEntityKind != SSEntityKind.SSBoss)
                {
                    return;
                }

                _queue.TryEnqueue(parsed.Target, now, settings, out _, currentWorldId);
            }
            return;
        }

        // 忽略插件自身 / AEAssist 输出的默语状态通知，防止干扰情报解析；本地手打 /e 测试消息正常放行
        if (channelFlag == ChatChannelFlags.Echo && !isSonar && ChatPullGateEvaluator.IsPluginEchoNoise(sender, fullText))
            return;

        var isLocalEchoSelfTest = channelFlag == ChatChannelFlags.Echo && string.IsNullOrWhiteSpace(sender);

        // B) A 车模式：车头 <flag> 或车头纯文本坐标播报（严格绑定当前服，不触发误跨大区！）
        if (settings.Mode == OperationMode.ATrain && (settings.ATrainListenChannels & channelFlag) != 0)
        {
            var conductors = settings.ParsedConductorNames;
            var conductorOk = isLocalEchoSelfTest || HuntChatParser.MatchesConductor(sender, conductors);

            if (conductorOk)
            {
                if (hasMapLink)
                {
                    var parsed = HuntChatParser.ParseMapLinkMessage(
                        sender, fullText, beforeLink, afterLink,
                        isSonarTagged: false,
                        territoryId: linkTerritoryId,
                        mapId: linkMapId,
                        zoneName: linkZoneName,
                        mapCoords: linkCoords,
                        currentWorldId: currentWorldId,
                        currentWorldName: currentWorldName,
                        worldNameToId: _gameData.WorldNameToId,
                        utcNow: now,
                        exactWorldXZ: exactWorldXZ,
                        bindToCurrentWorldOnly: !settings.AllowWorldTravelInATrain,
                        knownZoneMobNames: _gameData.GetNotoriousMonsterNames(linkTerritoryId));

                    if (parsed is not null && !parsed.IsKill)
                    {
                        parsed.Target.Rank = HuntRank.A;
                        var enqueued = _fsm.HandleConductorAnnouncement(parsed.Target, now, settings, currentWorldId, out var reason);
                        LastConductorFeedback = $"[{DateTime.Now:HH:mm:ss}] 车头({(string.IsNullOrWhiteSpace(sender) ? "本地/e" : sender)}) <flag> -> {parsed.Target.ZoneName} ({parsed.Target.MapCoords.X:F1}, {parsed.Target.MapCoords.Y:F1}) {(parsed.Target.Instance > 0 ? $"{parsed.Target.Instance}线 " : "")}[{reason}]";
                        if (enqueued) _log.Information(LastConductorFeedback);
                        return;
                    }
                }
                else if (conductors.Count > 0 &&
                         !HuntChatParser.IsKillAnnouncement(fullText) &&
                         ShoutCoordinateRelayEvaluator.TryExtractPlainTextZoneAndCoords(fullText, out var ptTerr, out var ptZone, out var ptCoords))
                {
                    var ptMapId = _gameData.GetMapId(ptTerr);
                    var ptWorldXZ = _gameData.MapCoordsToWorldXZ(ptTerr, ptMapId, ptCoords);
                    var parsed = HuntChatParser.ParseMapLinkMessage(
                        sender, fullText, fullText, string.Empty,
                        isSonarTagged: false,
                        territoryId: ptTerr,
                        mapId: ptMapId,
                        zoneName: ptZone,
                        mapCoords: ptCoords,
                        currentWorldId: currentWorldId,
                        currentWorldName: currentWorldName,
                        worldNameToId: _gameData.WorldNameToId,
                        utcNow: now,
                        exactWorldXZ: ptWorldXZ,
                        bindToCurrentWorldOnly: !settings.AllowWorldTravelInATrain,
                        knownZoneMobNames: _gameData.GetNotoriousMonsterNames(ptTerr),
                        hasMapLink: false);

                    if (parsed is not null && !parsed.IsKill)
                    {
                        parsed.Target.Rank = HuntRank.A;
                        var enqueued = _fsm.HandleConductorAnnouncement(parsed.Target, now, settings, currentWorldId, out var reason);
                        LastConductorFeedback = $"[{DateTime.Now:HH:mm:ss}] 车头({(string.IsNullOrWhiteSpace(sender) ? "本地/e" : sender)}) 文本坐标 -> {parsed.Target.ZoneName} ({ptCoords.X:F1}, {ptCoords.Y:F1}) [{reason}]";
                        if (enqueued) _log.Information(LastConductorFeedback);
                        return;
                    }
                }
                else if (conductors.Count > 0 &&
                         HuntChatParser.TryParseConductorRelocateCommand(fullText, _gameData.WorldNameToId, settings, out var aRelocate) &&
                         aRelocate is not null)
                {
                    var relMapId = aRelocate.TerritoryId != 0 ? _gameData.GetMapId(aRelocate.TerritoryId) : 0u;
                    var handled = _fsm.HandleConductorRelocateCommand(aRelocate, now, settings, currentWorldId, currentWorldName, relMapId, out var reason);
                    LastConductorFeedback = $"[{DateTime.Now:HH:mm:ss}] A车车头({(string.IsNullOrWhiteSpace(sender) ? "本地/e" : sender)}) 跨区集结 -> {aRelocate.WorldName} {aRelocate.ZoneName} {aRelocate.PreferredAetheryteName} [{reason}]";
                    _fsm.LogExternal(handled ? "INFO" : "WARN", LastConductorFeedback);
                    if (handled) _log.Information(LastConductorFeedback);
                    return;
                }
            }
            else if (hasMapLink && conductors.Count > 0)
            {
                LastConductorFeedback = $"[{DateTime.Now:HH:mm:ss}] 跳过非指定车头({sender})的 <flag>";
                return; // A车模式已指定车头时，不要让路人的 <flag> 通过下面的喊话坐标通道混入队列！
            }
        }

        // B2) S 车带车模式：S 狩猎侧支持车头 <flag> 或纯文本坐标带车（支持显式/前缀服务器名跨服/跨大区，且自动拦截 SS 前置）
        if (settings.Mode == OperationMode.SRank &&
            settings.EnableSRankConductorMode &&
            (settings.SRankListenChannels & channelFlag) != 0)
        {
            var sConductors = settings.EffectiveConductorNames;
            var sConductorOk = isLocalEchoSelfTest || HuntChatParser.MatchesConductor(sender, sConductors);
            var displaySender = string.IsNullOrWhiteSpace(sender) ? "本地/e" : sender;

            if (sConductorOk)
            {
                if (hasMapLink)
                {
                    var parsed = HuntChatParser.ParseMapLinkMessage(
                        sender, fullText, beforeLink, afterLink,
                        isSonarTagged: false,
                        territoryId: linkTerritoryId,
                        mapId: linkMapId,
                        zoneName: linkZoneName,
                        mapCoords: linkCoords,
                        currentWorldId: currentWorldId,
                        currentWorldName: currentWorldName,
                        worldNameToId: _gameData.WorldNameToId,
                        utcNow: now,
                        exactWorldXZ: exactWorldXZ,
                        bindToCurrentWorldOnly: false,
                        knownZoneMobNames: _gameData.GetNotoriousMonsterNames(linkTerritoryId),
                        hasMapLink: true);

                    if (parsed is not null && !parsed.IsKill)
                    {
                        if (parsed.Target.Rank is HuntRank.Unknown or HuntRank.A)
                            parsed.Target.Rank = HuntRank.S;
                        var enqueued = _fsm.HandleConductorAnnouncement(parsed.Target, now, settings, currentWorldId, out var reason);
                        LastConductorFeedback = $"[{DateTime.Now:HH:mm:ss}] S车车头({displaySender}) <flag> -> {parsed.Target.DisplayTitle} [{reason}]";
                        _fsm.LogExternal(enqueued ? "INFO" : "WARN", LastConductorFeedback);
                        if (enqueued) _log.Information(LastConductorFeedback);
                        return;
                    }
                }
                else if ((isLocalEchoSelfTest || sConductors.Count > 0) &&
                         !HuntChatParser.IsKillAnnouncement(fullText) &&
                         ShoutCoordinateRelayEvaluator.TryExtractPlainTextZoneAndCoords(fullText, out var ptTerr, out var ptZone, out var ptCoords))
                {
                    var ptMapId = _gameData.GetMapId(ptTerr);
                    var ptWorldXZ = _gameData.MapCoordsToWorldXZ(ptTerr, ptMapId, ptCoords);
                    var parsed = HuntChatParser.ParseMapLinkMessage(
                        sender, fullText, fullText, string.Empty,
                        isSonarTagged: false,
                        territoryId: ptTerr,
                        mapId: ptMapId,
                        zoneName: ptZone,
                        mapCoords: ptCoords,
                        currentWorldId: currentWorldId,
                        currentWorldName: currentWorldName,
                        worldNameToId: _gameData.WorldNameToId,
                        utcNow: now,
                        exactWorldXZ: ptWorldXZ,
                        bindToCurrentWorldOnly: false,
                        knownZoneMobNames: _gameData.GetNotoriousMonsterNames(ptTerr),
                        hasMapLink: false);

                    if (parsed is not null && !parsed.IsKill)
                    {
                        if (parsed.Target.Rank is HuntRank.Unknown or HuntRank.A)
                            parsed.Target.Rank = HuntRank.S;
                        var enqueued = _fsm.HandleConductorAnnouncement(parsed.Target, now, settings, currentWorldId, out var reason);
                        LastConductorFeedback = $"[{DateTime.Now:HH:mm:ss}] S车车头({displaySender}) 文本坐标 -> {parsed.Target.DisplayTitle} [{reason}]";
                        _fsm.LogExternal(enqueued ? "INFO" : "WARN", LastConductorFeedback);
                        if (enqueued) _log.Information(LastConductorFeedback);
                        return;
                    }
                }
                else if (sConductors.Count > 0 &&
                         HuntChatParser.TryParseConductorRelocateCommand(fullText, _gameData.WorldNameToId, settings, out var sRelocate) &&
                         sRelocate is not null)
                {
                    var relMapId = sRelocate.TerritoryId != 0 ? _gameData.GetMapId(sRelocate.TerritoryId) : 0u;
                    var handled = _fsm.HandleConductorRelocateCommand(sRelocate, now, settings, currentWorldId, currentWorldName, relMapId, out var reason);
                    LastConductorFeedback = $"[{DateTime.Now:HH:mm:ss}] S车车头({displaySender}) 跨区集结 -> {sRelocate.WorldName} {sRelocate.ZoneName} {sRelocate.PreferredAetheryteName} [{reason}]";
                    _fsm.LogExternal(handled ? "INFO" : "WARN", LastConductorFeedback);
                    if (handled) _log.Information(LastConductorFeedback);
                    return;
                }
            }
            else if (hasMapLink && sConductors.Count > 0 && settings.SRankConductorSuppressSonarEnqueue)
            {
                LastConductorFeedback = $"[{DateTime.Now:HH:mm:ss}] 跳过非指定S车车头({displaySender})的 <flag>";
                return;
            }
        }

        // C) 喊话坐标自动传送与寻路识别（适用于 S 怪连打、同服其他区域恶名精英喊话转发及纯文本坐标）
        var allowRelaySender = settings.Mode switch
        {
            OperationMode.ATrain => settings.ParsedConductorNames.Count == 0 ||
                                    HuntChatParser.MatchesConductor(sender, settings.ParsedConductorNames),
            OperationMode.SRank when settings.EnableSRankConductorMode && settings.SRankConductorSuppressSonarEnqueue =>
                settings.EffectiveConductorNames.Count == 0 ||
                HuntChatParser.MatchesConductor(sender, settings.EffectiveConductorNames),
            _ => true,
        };
        if (allowRelaySender)
        {
            var knownNames = linkTerritoryId != 0 ? _gameData.GetNotoriousMonsterNames(linkTerritoryId) : null;
            if (_shoutCoordEvaluator.TryEvaluate(
                now,
                channelFlag,
                channelLabel,
                sender,
                fullText,
                hasMapLink,
                linkTerritoryId,
                linkMapId,
                linkZoneName,
                linkCoords,
                beforeLink,
                afterLink,
                currentWorldId,
                currentWorldName,
                _gameData.WorldNameToId,
                _gameData.GetMapId,
                settings,
                out var shoutTarget,
                out _,
                exactWorldXZ,
                knownNames) && shoutTarget is not null)
            {
                _queue.TryEnqueue(shoutTarget, now, settings, out _, currentWorldId);
            }
        }
    }

    private static string ExtractCleanSender(IHandleableChatMessage message)
    {
        var playerPayload = message.Sender.Payloads.OfType<PlayerPayload>().FirstOrDefault();
        if (playerPayload is not null && !string.IsNullOrWhiteSpace(playerPayload.PlayerName))
            return HuntChatParser.CleanPlayerName(playerPayload.PlayerName);

        return HuntChatParser.CleanPlayerName(message.Sender.TextValue);
    }

    public static (ChatChannelFlags Flag, string Label) MapChatType(XivChatType chatType, string messageText) => chatType switch
    {
        XivChatType.Shout => (ChatChannelFlags.Shout, "喊话"),
        XivChatType.Yell => (ChatChannelFlags.Yell, "呼喊"),
        XivChatType.Say => (ChatChannelFlags.Say, "说话"),
        XivChatType.Party or XivChatType.CrossParty => (ChatChannelFlags.Party, "小队"),
        XivChatType.CrossLinkShell1 or XivChatType.CrossLinkShell2 or XivChatType.CrossLinkShell3 or XivChatType.CrossLinkShell4
            or XivChatType.CrossLinkShell5 or XivChatType.CrossLinkShell6 or XivChatType.CrossLinkShell7 or XivChatType.CrossLinkShell8
            => (ChatChannelFlags.CrossLinkShell, "跨服贝"),
        XivChatType.Ls1 or XivChatType.Ls2 or XivChatType.Ls3 or XivChatType.Ls4
            or XivChatType.Ls5 or XivChatType.Ls6 or XivChatType.Ls7 or XivChatType.Ls8
            => (ChatChannelFlags.LinkShell, "通讯贝"),
        XivChatType.FreeCompany => (ChatChannelFlags.FreeCompany, "部队"),
        XivChatType.Echo => (ChatChannelFlags.Echo, "默语"),
        XivChatType.Notice or XivChatType.SystemMessage when IsCountdownSystemMessage(messageText)
            => (ChatChannelFlags.SystemCountdown, "系统倒计时"),
        _ => (ChatChannelFlags.None, chatType.ToString()),
    };

    private static bool IsCountdownSystemMessage(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        return text.Contains("开始战斗", StringComparison.OrdinalIgnoreCase)
            || text.Contains("战斗开始", StringComparison.OrdinalIgnoreCase)
            || text.Contains("倒计时", StringComparison.OrdinalIgnoreCase)
            || text.Contains("Battle commencing", StringComparison.OrdinalIgnoreCase)
            || text.Contains("Countdown", StringComparison.OrdinalIgnoreCase);
    }

    public void Dispose()
    {
        _chatGui.ChatMessage -= OnChatMessage;
    }
}
