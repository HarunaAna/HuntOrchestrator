using System.Text.RegularExpressions;
using HuntOrchestrator.Core.Models;
using HuntOrchestrator.Core.Parsing;

namespace HuntOrchestrator.Core.Gates;

/// <summary>
/// 聊天窗口实时读取与可勾选开怪词条门控评估器（喊话层开怪控制）。
/// 支持频道过滤、车头纯净名过滤、游戏原生倒计时捕获（开始战斗/Battle commencing）、
/// 车头文字倒数计时（如“5秒后开怪”到点自动放行）、防误触排除词优先拦截与实时消息回放缓冲。
/// </summary>
public sealed class ChatPullGateEvaluator
{
    private const int MaxBufferSize = 200;

    // 匹配车头文字倒数：例如 “5秒后开怪”、“10s后开”、“倒数5秒”、“开怪倒计时 5”、“pull in 5s”
    private static readonly Regex TextCountdownRegex = new(
        @"(?:(?<sec1>[1-9]\d?)\s*(?:秒|s|sec)\s*(?:后|後)?\s*(?:开|打|pull|go)|(?:倒数|倒计时|pull\s+in)\s*(?<sec2>[1-9]\d?)\s*(?:秒|s|sec)?)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private readonly object _lock = new();
    private readonly List<ChatMessageRecord> _recentMessages = new(MaxBufferSize);
    private long _sequence;
    private DateTime _windowResetUtc = DateTime.MinValue;

    // 车头文字倒数定时状态（例如车头喊“10秒后开怪”：倒数期间拦截，倒数归零后自动放行！）
    private DateTime? _pendingCountdownTargetUtc;
    private string? _pendingCountdownSender;
    private string? _pendingCountdownChannel;
    private string? _pendingCountdownText;

    public IReadOnlyList<ChatMessageRecord> GetRecentMessagesSnapshot()
    {
        lock (_lock)
        {
            return _recentMessages.ToArray();
        }
    }

    public void ClearHistory()
    {
        lock (_lock)
        {
            _recentMessages.Clear();
            _windowResetUtc = DateTime.UtcNow;
            ClearPendingCountdownLocked();
        }
    }

    /// <summary>切换到新目标或重置状态机时调用，避免上一只怪的喊话/倒数误触发新目标。</summary>
    public void ResetPullWindow(DateTime utcNow)
    {
        lock (_lock)
        {
            _windowResetUtc = utcNow;
            ClearPendingCountdownLocked();
        }
    }

    public ChatMessageRecord? IngestMessage(
        DateTime utcNow,
        ChatChannelFlags channel,
        string channelLabel,
        string sender,
        string text,
        OrchestratorSettings settings)
    {
        if (channel == ChatChannelFlags.None || string.IsNullOrWhiteSpace(text))
            return null;

        if ((settings.ChatPullChannels & channel) == 0)
            return null;

        var cleanSender = HuntChatParser.CleanPlayerName(sender);
        var cleanText = text.Trim();

        // 过滤插件自身或 AEAssist / Sonar 输出的默语状态通知，避免“自动选择敌人：已开启”等误触发“已开”词条！
        if (channel == ChatChannelFlags.Echo && IsPluginEchoNoise(cleanSender, cleanText))
            return null;

        var isSystemCountdown = channel == ChatChannelFlags.SystemCountdown;
        var isLocalEchoTest = channel == ChatChannelFlags.Echo && cleanSender.Length == 0;
        var senderAllowed = isSystemCountdown ||
                            isLocalEchoTest ||
                            !settings.ChatPullOnlyFromConductor ||
                            HuntChatParser.MatchesConductor(cleanSender, settings.EffectiveConductorNames);

        // 先检查是否包含车头倒数秒数（如“5秒后开怪”“倒数10秒”）
        var countdownSec = TryParseCountdownSeconds(cleanText);
        var matchedExclusion = FindFirstMatch(cleanText, settings.ChatPullExclusionKeywords);
        string? matchedPull = null;
        string? ignoredReason = null;
        var isPullSignal = false;

        if (countdownSec is > 0 and <= 90)
        {
            // 若消息同时含“别开/勿开/停手”等明确禁令，则不启动倒计时自动开怪，直接拦截
            var hasHardStop = cleanText.Contains("别开", StringComparison.OrdinalIgnoreCase)
                || cleanText.Contains("勿开", StringComparison.OrdinalIgnoreCase)
                || cleanText.Contains("不要开", StringComparison.OrdinalIgnoreCase)
                || cleanText.Contains("停手", StringComparison.OrdinalIgnoreCase)
                || cleanText.Contains("don't pull", StringComparison.OrdinalIgnoreCase)
                || cleanText.Contains("no pull", StringComparison.OrdinalIgnoreCase);

            if (!hasHardStop && senderAllowed)
            {
                lock (_lock)
                {
                    _pendingCountdownTargetUtc = utcNow.AddSeconds(countdownSec.Value);
                    _pendingCountdownSender = cleanSender;
                    _pendingCountdownChannel = channelLabel;
                    _pendingCountdownText = cleanText;
                }
                ignoredReason = $"已登记倒数开怪 ({countdownSec.Value}s 后自动放行)";
            }
            else
            {
                ignoredReason = matchedExclusion is not null
                    ? $"命中防误触排除词 [{matchedExclusion}]"
                    : $"非指定车头倒数（发送者：{cleanSender}）";
            }
        }
        else if (matchedExclusion is not null)
        {
            // 收到明确的“别开/停手/等一下”等禁令，取消尚未到点的文字倒数
            if (senderAllowed)
            {
                lock (_lock) ClearPendingCountdownLocked();
            }
            ignoredReason = $"命中防误触排除词 [{matchedExclusion}]";
        }
        else
        {
            matchedPull = FindFirstMatch(cleanText, settings.ChatPullKeywords);
            if (matchedPull is not null)
            {
                if (!senderAllowed)
                {
                    ignoredReason = $"仅接受指定车头喊话（发送者：{cleanSender}）";
                }
                else
                {
                    isPullSignal = true;
                }
            }
        }

        var record = new ChatMessageRecord(
            Interlocked.Increment(ref _sequence),
            utcNow,
            channel,
            channelLabel,
            cleanSender,
            cleanText,
            matchedPull,
            matchedExclusion,
            isPullSignal,
            ignoredReason);

        lock (_lock)
        {
            if (_recentMessages.Count >= MaxBufferSize)
                _recentMessages.RemoveAt(0);
            _recentMessages.Add(record);
        }

        return record;
    }

    public ChatPullMatchResult Evaluate(
        DateTime utcNow,
        DateTime hoverEnteredUtc,
        bool targetRendered,
        bool targetInCombat,
        OrchestratorSettings settings)
    {
        if (!settings.EnableChatPullGate)
            return new ChatPullMatchResult(false, null, null, null, null, null, "喊话开怪门控未启用");

        if (settings.ChatPullRequireTargetRendered && !targetRendered)
            return new ChatPullMatchResult(false, null, null, null, null, null, "目标尚未进入渲染距离");

        if (settings.ChatPullRequireTargetInCombat && !targetInCombat)
            return new ChatPullMatchResult(false, null, null, null, null, null, "已启用目标进战联动，等待目标进战");

        var earliestHoverCutoff = hoverEnteredUtc == DateTime.MinValue
            ? DateTime.MinValue
            : hoverEnteredUtc - TimeSpan.FromSeconds(settings.ChatPullPreHoverGraceSeconds);
        var freshnessCutoff = utcNow - TimeSpan.FromSeconds(settings.ChatPullFreshnessSeconds);
        var effectiveCutoff = MaxDateTime(_windowResetUtc, MaxDateTime(earliestHoverCutoff, freshnessCutoff));

        // 1) 检查是否有已到点的文字倒数计时器
        lock (_lock)
        {
            if (_pendingCountdownTargetUtc is { } targetUtc)
            {
                if (utcNow >= targetUtc && (utcNow - targetUtc).TotalSeconds <= settings.ChatPullFreshnessSeconds)
                {
                    var age = Math.Max(0d, (utcNow - targetUtc).TotalSeconds);
                    return new ChatPullMatchResult(
                        true,
                        "倒数结束",
                        _pendingCountdownSender,
                        _pendingCountdownChannel,
                        _pendingCountdownText,
                        age,
                        $"车头文字倒数已归零放行 ({_pendingCountdownChannel}/{_pendingCountdownSender}: {_pendingCountdownText})");
                }
                if (utcNow < targetUtc)
                {
                    var remain = Math.Max(0.1, (targetUtc - utcNow).TotalSeconds);
                    // 倒数未归零期间仍允许后续提前喊出的明确“开怪/开始战斗”放行，下面继续查实时消息
                    var earlyDirect = FindLatestDirectSignalLocked(utcNow, effectiveCutoff, settings);
                    if (earlyDirect is not null)
                    {
                        var directAge = Math.Max(0d, (utcNow - earlyDirect.TimestampUtc).TotalSeconds);
                        return new ChatPullMatchResult(
                            true,
                            earlyDirect.MatchedPullKeyword,
                            earlyDirect.Sender,
                            earlyDirect.ChannelLabel,
                            earlyDirect.Text,
                            directAge,
                            $"命中喊话词条 [{earlyDirect.MatchedPullKeyword}] ({earlyDirect.ChannelLabel}/{earlyDirect.Sender}, {directAge:F1}s前)");
                    }

                    return new ChatPullMatchResult(
                        false,
                        null,
                        _pendingCountdownSender,
                        _pendingCountdownChannel,
                        _pendingCountdownText,
                        null,
                        $"车头倒数开怪中（剩余 {remain:F1}s）");
                }
            }
        }

        // 2) 检查实时喊话/系统倒计时结束消息
        ChatMessageRecord? matched;
        lock (_lock)
        {
            matched = FindLatestDirectSignalLocked(utcNow, effectiveCutoff, settings);
        }

        if (matched is null)
            return new ChatPullMatchResult(false, null, null, null, null, null, "等待有效喊话开怪词条或倒数结束");

        var ageSeconds = Math.Max(0d, (utcNow - matched.TimestampUtc).TotalSeconds);
        return new ChatPullMatchResult(
            true,
            matched.MatchedPullKeyword,
            matched.Sender,
            matched.ChannelLabel,
            matched.Text,
            ageSeconds,
            $"命中喊话词条 [{matched.MatchedPullKeyword}] ({matched.ChannelLabel}/{matched.Sender}, {ageSeconds:F1}s前)");
    }

    private ChatMessageRecord? FindLatestDirectSignalLocked(DateTime utcNow, DateTime effectiveCutoff, OrchestratorSettings settings)
    {
        for (var i = _recentMessages.Count - 1; i >= 0; i--)
        {
            var msg = _recentMessages[i];
            if (msg.TimestampUtc < effectiveCutoff)
                break;
            if (!msg.IsPullSignal)
                continue;
            if ((settings.ChatPullChannels & msg.Channel) == 0)
                continue;
            if (msg.Channel != ChatChannelFlags.SystemCountdown &&
                !(msg.Channel == ChatChannelFlags.Echo && string.IsNullOrWhiteSpace(msg.Sender)) &&
                settings.ChatPullOnlyFromConductor &&
                !HuntChatParser.MatchesConductor(msg.Sender, settings.EffectiveConductorNames))
                continue;

            if (FindFirstMatch(msg.Text, settings.ChatPullExclusionKeywords) is not null)
                continue;
            var liveKeyword = FindFirstMatch(msg.Text, settings.ChatPullKeywords);
            if (liveKeyword is null)
                continue;

            return msg with { MatchedPullKeyword = liveKeyword };
        }

        return null;
    }

    public static int? TryParseCountdownSeconds(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;

        var m = TextCountdownRegex.Match(text);
        if (!m.Success)
            return null;

        var raw = m.Groups["sec1"].Success ? m.Groups["sec1"].Value : m.Groups["sec2"].Value;
        return int.TryParse(raw, out var sec) ? sec : null;
    }

    public static string? FindFirstMatch(string text, IReadOnlyList<PullKeywordRule> rules)
    {
        if (string.IsNullOrWhiteSpace(text) || rules.Count == 0)
            return null;

        for (var i = 0; i < rules.Count; i++)
        {
            var rule = rules[i];
            if (!rule.Enabled || string.IsNullOrWhiteSpace(rule.Keyword))
                continue;

            if (MatchesRule(text, rule))
                return rule.Keyword;
        }

        return null;
    }

    public static bool MatchesRule(string text, PullKeywordRule rule)
    {
        var kw = rule.Keyword.Trim();
        if (kw.Length == 0)
            return false;

        if (rule.UseRegex)
        {
            try
            {
                return Regex.IsMatch(text, kw, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(50));
            }
            catch (ArgumentException)
            {
                return false;
            }
            catch (RegexMatchTimeoutException)
            {
                return false;
            }
        }

        if (rule.WholeWord)
        {
            try
            {
                var pattern = $@"(?<![\p{{L}}\p{{N}}_]){Regex.Escape(kw)}(?![\p{{L}}\p{{N}}_])";
                return Regex.IsMatch(text, pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(50));
            }
            catch (RegexMatchTimeoutException)
            {
                return false;
            }
        }

        return text.Contains(kw, StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsPluginEchoNoise(string cleanSender, string cleanText)
    {
        if (cleanSender.Equals("Sonar", StringComparison.OrdinalIgnoreCase) ||
            cleanSender.Equals("AE", StringComparison.OrdinalIgnoreCase) ||
            cleanSender.StartsWith("AEAssist", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        // 剥离游戏私有区方框字母图标（例如 AEAssist 4 的 [A][E] 图标 \uE071\uE075）后再判定
        var stripped = HuntChatParser.CleanPlayerName(cleanText);
        return stripped.StartsWith("[HuntOrchestrator]", StringComparison.OrdinalIgnoreCase)
            || stripped.StartsWith("[AE", StringComparison.OrdinalIgnoreCase)
            || stripped.StartsWith("AE ", StringComparison.OrdinalIgnoreCase)
            || stripped.Contains("自动选择敌人：", StringComparison.Ordinal)
            || stripped.Contains("亲信战友与自动避险：", StringComparison.Ordinal)
            || stripped.StartsWith("Rank S:", StringComparison.OrdinalIgnoreCase)
            || stripped.StartsWith("Rank A:", StringComparison.OrdinalIgnoreCase);
    }

    private void ClearPendingCountdownLocked()
    {
        _pendingCountdownTargetUtc = null;
        _pendingCountdownSender = null;
        _pendingCountdownChannel = null;
        _pendingCountdownText = null;
    }

    private static DateTime MaxDateTime(DateTime a, DateTime b) => a >= b ? a : b;
}

public sealed record ChatPullMatchResult(
    bool Satisfied,
    string? MatchedKeyword,
    string? Sender,
    string? ChannelLabel,
    string? Text,
    double? AgeSeconds,
    string Reason);
