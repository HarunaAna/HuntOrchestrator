using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Game.ClientState.Keys;
using Dalamud.Interface.Windowing;
using HuntOrchestrator.Core.Fsm;
using HuntOrchestrator.Core.Gates;
using HuntOrchestrator.Core.Models;
using HuntOrchestrator.Core.Parsing;
using HuntOrchestrator.Core.Queue;
using HuntOrchestrator.Ipc;
using HuntOrchestrator.Services;

namespace HuntOrchestrator.Ui;

public sealed class MainWindow : Window
{
    private static readonly (int Vk, string Label)[] HotkeyChoices =
    [
        ((int)VirtualKey.END, "End"),
        ((int)VirtualKey.PAUSE, "Pause"),
        ((int)VirtualKey.SCROLL, "ScrollLock"),
        ((int)VirtualKey.HOME, "Home"),
        ((int)VirtualKey.INSERT, "Insert"),
        ((int)VirtualKey.F9, "F9"),
        ((int)VirtualKey.F10, "F10"),
        ((int)VirtualKey.F11, "F11"),
        ((int)VirtualKey.F12, "F12"),
    ];

    private readonly PluginConfiguration _config;
    private readonly HuntOrchestratorFsm _fsm;
    private readonly TargetQueueManager _queue;
    private readonly ChatPullGateEvaluator _chatGate;
    private readonly ShoutCoordinateRelayEvaluator _shoutCoordEvaluator;
    private readonly NavexIpcAdapter _navex;
    private readonly AEAssistIpcAdapter _aeAssist;
    private readonly LifestreamIpcAdapter _lifestream;
    private readonly SonarAdapter _sonar;
    private readonly SSSpawnMonitorService _ssSpawnMonitor;
    private readonly ChatMonitorService _chatMonitor;
    private readonly GameActionService _gameActions;
    private readonly GameDataService _gameData;
    private readonly PartyFinderAutomationService _partyFinder;

    // UI 输入状态
    private string _newPullKeyword = string.Empty;
    private bool _newPullWholeWord;
    private bool _newPullRegex;
    private string _newExclusionKeyword = string.Empty;
    private string _newCoordKeyword = string.Empty;
    private bool _newCoordWholeWord;
    private bool _newCoordRegex;
    private string _newCoordExclusion = string.Empty;
    private string _simCoordSender = "同服探点";
    private string _simCoordText = "下一只 7S 遗产之地 2线 (18.5, 22.3)";
    private string _simShoutSender = "测试车头";
    private string _simShoutText = "开怪！";
    private string _chatSearchFilter = string.Empty;
    private string _manualMobName = "测试B怪";
    private float _manualCoordX = 20.0f;
    private float _manualCoordY = 20.0f;
    private string _newPfWhitelist = string.Empty;
    private string _newPfBlacklist = string.Empty;
    private string _newRelocateKeyword = string.Empty;
    private string _ipcPingFeedback = string.Empty;

    public MainWindow(
        PluginConfiguration config,
        HuntOrchestratorFsm fsm,
        TargetQueueManager queue,
        ChatPullGateEvaluator chatGate,
        ShoutCoordinateRelayEvaluator shoutCoordEvaluator,
        NavexIpcAdapter navex,
        AEAssistIpcAdapter aeAssist,
        LifestreamIpcAdapter lifestream,
        SonarAdapter sonar,
        SSSpawnMonitorService ssSpawnMonitor,
        ChatMonitorService chatMonitor,
        GameActionService gameActions,
        GameDataService gameData,
        PartyFinderAutomationService partyFinder)
        : base("HuntOrchestrator - A/S 级狩猎自动调度总控##HuntOrchestratorMain")
    {
        _config = config;
        _fsm = fsm;
        _queue = queue;
        _chatGate = chatGate;
        _shoutCoordEvaluator = shoutCoordEvaluator;
        _navex = navex;
        _aeAssist = aeAssist;
        _lifestream = lifestream;
        _sonar = sonar;
        _ssSpawnMonitor = ssSpawnMonitor;
        _chatMonitor = chatMonitor;
        _gameActions = gameActions;
        _gameData = gameData;
        _partyFinder = partyFinder;

        SizeConstraints = new WindowSizeConstraints
        {
            MinimumSize = new Vector2(780, 560),
            MaximumSize = new Vector2(1800, 1200),
        };
    }

    public override void Draw()
    {
        var settings = _config.Settings;
        var changed = false;

        DrawHeaderBanner(settings, ref changed);
        ImGui.Separator();

        if (ImGui.BeginTabBar("##HuntOrchestratorTabs"))
        {
            if (ImGui.BeginTabItem("调度控制台"))
            {
                DrawDashboardTab(settings, ref changed);
                ImGui.EndTabItem();
            }

            if (ImGui.BeginTabItem("核心门控与喊话词条"))
            {
                DrawChatPullGateTab(settings, ref changed);
                ImGui.EndTabItem();
            }

            if (ImGui.BeginTabItem("喊话坐标与7S策略"))
            {
                DrawShoutCoordAnd7STab(settings, ref changed);
                ImGui.EndTabItem();
            }

            if (ImGui.BeginTabItem("招募板与跨服传送"))
            {
                DrawPfAndTravelTab(settings, ref changed);
                ImGui.EndTabItem();
            }

            if (ImGui.BeginTabItem("寻路、战斗与全局设置"))
            {
                DrawTransitAndCombatTab(settings, ref changed);
                ImGui.EndTabItem();
            }

            if (ImGui.BeginTabItem("运行日志与击杀"))
            {
                DrawLogsTab();
                ImGui.EndTabItem();
            }

            ImGui.EndTabBar();
        }

        if (changed)
            _config.Save();
    }

    private void DrawHeaderBanner(OrchestratorSettings settings, ref bool changed)
    {
        var stateColor = _fsm.State switch
        {
            FsmState.Idle => new Vector4(0.65f, 0.72f, 0.80f, 1f),
            FsmState.Combat => new Vector4(0.95f, 0.35f, 0.30f, 1f),
            FsmState.HoverStandby => new Vector4(0.95f, 0.78f, 0.25f, 1f),
            _ => new Vector4(0.30f, 0.80f, 0.95f, 1f),
        };

        ImGui.TextColored(stateColor, $"[状态: {_fsm.State}]");
        ImGui.SameLine();
        ImGui.TextDisabled($"| 控制权: {_fsm.ActiveControlOwner}");
        ImGui.SameLine();
        ImGui.TextDisabled($"| 模式: {ModeLabel(settings.Mode)}");
        if (settings.Mode == OperationMode.ATrain && settings.ATrainInstantPullOnArrival)
        {
            ImGui.SameLine();
            ImGui.TextColored(new Vector4(1.0f, 0.45f, 0.25f, 1f), "[A车落地开]");
        }
        if (settings.Mode == OperationMode.SRank && settings.EnableSRankConductorMode)
        {
            ImGui.SameLine();
            ImGui.TextColored(new Vector4(0.35f, 0.88f, 0.98f, 1f), "[S车带车]");
        }
        if (settings.DebugTreatBRankAsSRank)
        {
            ImGui.SameLine();
            ImGui.TextColored(new Vector4(1.0f, 0.72f, 0.18f, 1f), "[调试: B怪视作S怪]");
        }
        ImGui.SameLine();

        var autoEnabled = settings.AutoDispatchEnabled;
        if (ImGui.Checkbox("启用自动调度", ref autoEnabled))
        {
            settings.AutoDispatchEnabled = autoEnabled;
            changed = true;
        }

        ImGui.SameLine();
        var quickPf = settings.EnableAutoPartyFinder;
        if (ImGui.Checkbox("自动进招募(仅本地狩猎)", ref quickPf))
        {
            settings.EnableAutoPartyFinder = quickPf;
            changed = true;
        }

        ImGui.SameLine();
        ImGui.PushStyleColor(ImGuiCol.Button, new Vector4(0.75f, 0.15f, 0.15f, 1f));
        ImGui.PushStyleColor(ImGuiCol.ButtonHovered, new Vector4(0.90f, 0.22f, 0.22f, 1f));
        if (ImGui.Button($"紧急停止 ({GetHotkeyLabel(settings.EmergencyStopVirtualKey)})"))
        {
            _fsm.EmergencyStop(settings, "用户点击界面紧急停止按钮");
            changed = true;
        }
        ImGui.PopStyleColor(2);

        if (_fsm.CurrentTarget is { } active)
        {
            ImGui.TextWrapped($"当前目标：{active.DisplayTitle}  |  {_fsm.StatusSummary}");
            ImGui.SameLine();
            if (ImGui.SmallButton("跳过当前目标"))
            {
                _fsm.SkipCurrentTarget(settings);
            }
        }
        else
        {
            ImGui.TextDisabled($"状态摘要：{_fsm.StatusSummary}");
        }
    }

    private void DrawDashboardTab(OrchestratorSettings settings, ref bool changed)
    {
        // 1. 外部插件 IPC 连通性状态面板（Phase 1）
        ImGui.TextUnformatted("外部插件 IPC 健康状态");
        if (ImGui.BeginTable("##IpcHealthTable", 3, ImGuiTableFlags.Borders | ImGuiTableFlags.RowBg | ImGuiTableFlags.SizingStretchProp))
        {
            ImGui.TableSetupColumn("插件", ImGuiTableColumnFlags.WidthFixed, 100);
            ImGui.TableSetupColumn("连通状态", ImGuiTableColumnFlags.WidthFixed, 75);
            ImGui.TableSetupColumn("实时详情", ImGuiTableColumnFlags.WidthStretch);
            ImGui.TableHeadersRow();

            DrawIpcRow("Navex", _navex.IsAvailable, _navex.RunHealthCheck());
            DrawIpcRow("AEAssist 4", _aeAssist.IsAvailable, _aeAssist.RunHealthCheck());
            DrawIpcRow("Lifestream", _lifestream.IsAvailable, _lifestream.RunHealthCheck());
            var sonarHealth = _sonar.RunHealthCheck();
            var sonarOk = _sonar.IsPluginLoaded && _sonar.RegionStatus != SonarRegionStatus.GlobalSuspected;
            DrawIpcRow("Sonar (国服)", sonarOk, sonarHealth);

            ImGui.EndTable();
        }

        var ssCol = _ssSpawnMonitor.IsReconActive
            ? new Vector4(0.95f, 0.78f, 0.25f, 1f)
            : new Vector4(0.68f, 0.80f, 0.90f, 1f);
        ImGui.TextColored(ssCol, $"SS 场景监测：{_ssSpawnMonitor.StatusSummary}");
        ImGui.TextDisabled($"车头报点监测：{_chatMonitor.LastConductorFeedback}");

        if (ImGui.SmallButton("测试停止 Navex"))
        {
            _navex.Stop();
            _ipcPingFeedback = "已发送 Navex.Move.Stop";
        }
        ImGui.SameLine();
        if (ImGui.SmallButton("测试启动 AEAssist 4"))
        {
            _ipcPingFeedback = _aeAssist.TryEnableCombat(settings, out var aeErr)
                ? "已发送 AEAssist4.EndNoCasting + /ae start"
                : $"启动失败：{aeErr}";
        }
        ImGui.SameLine();
        if (ImGui.SmallButton("测试 AEAssist 4 停手"))
        {
            _aeAssist.DisableCombat(settings, useNoCastingLock: true);
            _ipcPingFeedback = "已发送 AEAssist4.TriggerNoCasting(2s) + /ae stop";
        }
        ImGui.SameLine();
        if (ImGui.SmallButton("测试中止 Lifestream"))
        {
            _lifestream.AbortOwned();
            _ipcPingFeedback = "已执行 Lifestream.AbortOwned()";
        }
        if (!string.IsNullOrWhiteSpace(_ipcPingFeedback))
        {
            ImGui.SameLine();
            ImGui.TextColored(new Vector4(0.55f, 0.88f, 0.55f, 1f), _ipcPingFeedback);
        }

        ImGui.Spacing();
        ImGui.Separator();

        // 2. 实时复合防抢开门控面板（F5 + 喊话层）
        ImGui.TextUnformatted("防抢开核心门控实时评估（条件 A / B / C）");
        var eval = _fsm.LastGateEvaluation;
        if (eval is not null)
        {
            var gateCol = eval.ShouldEngage ? new Vector4(0.30f, 0.90f, 0.45f, 1f) : new Vector4(0.95f, 0.78f, 0.25f, 1f);
            ImGui.TextColored(gateCol, eval.ShouldEngage ? "放行开怪: YES" : "悬停拦截: WAIT");
            ImGui.SameLine();
            ImGui.TextWrapped(eval.SummaryReason);
            ImGui.BulletText($"条件 A（队内多人引战）: {(eval.ConditionAEnabled ? (eval.ConditionASatisfied ? "满足" : "未满足") : "已关闭")} | 队友 {eval.PartyAggroCount}/{eval.PartyAggroThreshold}");
            ImGui.BulletText($"条件 B（目标血量兜底）: {(eval.ConditionBEnabled ? (eval.ConditionBSatisfied ? "满足" : "未满足") : "已关闭")} | 渲染={eval.TargetRendered} 进战={eval.TargetInCombat} 血量={eval.TargetHpPercent:F1}% (阈值<={eval.TargetHpThresholdPercent:F1}%)");
            ImGui.BulletText($"条件 C（聊天喊话词条）: {(eval.ConditionCEnabled ? (eval.ConditionCSatisfied ? $"命中 [{eval.MatchedShoutKeyword}] ({eval.MatchedShoutChannel}/{eval.MatchedShoutSender})" : "等待喊话词条") : "已关闭")}");
        }
        else
        {
            ImGui.TextDisabled("当前未处于 HoverStandby 悬停门控态（可在「核心门控与喊话词条」页签中预先配置与模拟测试）。");
        }

        ImGui.Spacing();
        ImGui.Separator();

        // 3. Phase 2 低风险野外闭环测试（B 怪 / FATE / 手动坐标 / 调试 B 怪视作 S 怪）
        ImGui.TextUnformatted("低风险闭环测试与本地调试（B 怪 / FATE / 手动坐标）");
        var debugBAsS = settings.DebugTreatBRankAsSRank;
        if (ImGui.Checkbox("【调试】将地图 B 怪当作 S 怪处理（本地模拟 S 怪全流程）", ref debugBAsS))
        {
            settings.DebugTreatBRankAsSRank = debugBAsS;
            changed = true;
        }
        ImGui.SameLine();
        var debugAutoB = settings.DebugAutoEnqueueVisibleBRanks;
        if (ImGui.Checkbox("自动扫描视野内 B 怪并以 S 怪入队", ref debugAutoB))
        {
            settings.DebugAutoEnqueueVisibleBRanks = debugAutoB;
            changed = true;
        }
        ImGui.SameLine();
        if (ImGui.SmallButton("立即扫描当前图 B 怪作为 S 怪入队"))
        {
            var found = _gameActions.ScanVisibleBRanksAsSRankTargets();
            var curWorld = _gameActions.ObservePlayer().CurrentWorldId;
            var added = 0;
            foreach (var bTarget in found)
            {
                if (_queue.TryEnqueue(bTarget, DateTime.UtcNow, settings, out _, curWorld))
                    added++;
            }
            _ipcPingFeedback = found.Count > 0
                ? $"视野内发现 {found.Count} 只 B 怪，已映射为 S 怪入队 {added} 只（按当前图版本分层）"
                : "当前视野内未检测到存活的地图 B 怪（请靠近地图 B 怪刷新点后重试）";
        }

        if (ImGui.Button("锁定当前游戏选中目标立即测试"))
        {
            var target = _gameActions.CreateTargetFromCurrentSelection(settings.DebugTreatBRankAsSRank);
            if (target is not null)
            {
                _fsm.StartManualTarget(target, settings);
                _ipcPingFeedback = $"已启动手动目标：{target.DisplayTitle}";
            }
            else
            {
                _ipcPingFeedback = "请先在游戏内选中一只战斗 NPC（如野外 B 怪或 FATE 怪）";
            }
        }
        ImGui.SameLine();
        ImGui.SetNextItemWidth(130);
        ImGui.InputText("名称##ManualMob", ref _manualMobName, 64);
        ImGui.SameLine();
        ImGui.SetNextItemWidth(70);
        ImGui.InputFloat("X##ManualX", ref _manualCoordX, 0f, 0f, "%.1f");
        ImGui.SameLine();
        ImGui.SetNextItemWidth(70);
        ImGui.InputFloat("Y##ManualY", ref _manualCoordY, 0f, 0f, "%.1f");
        ImGui.SameLine();
        if (ImGui.Button("按当前地图坐标启动"))
        {
            var p = _gameActions.ObservePlayer();
            if (p.IsReady)
            {
                var manual = new HuntTarget
                {
                    Name = _manualMobName.Trim(),
                    Rank = HuntRank.B,
                    WorldId = p.CurrentWorldId,
                    WorldName = p.CurrentWorldName,
                    TerritoryId = p.CurrentTerritoryId,
                    MapId = p.CurrentMapId,
                    ZoneName = _gameData.GetZoneName(p.CurrentTerritoryId),
                    Instance = p.CurrentInstance,
                    MapCoords = new Vector2(_manualCoordX, _manualCoordY),
                    Source = TargetSource.Manual,
                    Reporter = "ManualInput",
                    DiscoveredUtc = DateTime.UtcNow,
                };
                _fsm.StartManualTarget(manual, settings);
            }
        }

        ImGui.Spacing();
        ImGui.Separator();

        // 4. 待处理目标队列
        var items = _queue.Snapshot();
        ImGui.TextUnformatted($"待处理狩猎目标队列 ({items.Count})");
        ImGui.SameLine();
        if (ImGui.SmallButton("清空队列"))
            _queue.Clear();

        if (ImGui.BeginTable("##TargetQueueTable", 6, ImGuiTableFlags.Borders | ImGuiTableFlags.RowBg | ImGuiTableFlags.ScrollY, new Vector2(0, 170)))
        {
            ImGui.TableSetupColumn("等级", ImGuiTableColumnFlags.WidthFixed, 45);
            ImGui.TableSetupColumn("目标 / 地区", ImGuiTableColumnFlags.WidthStretch);
            ImGui.TableSetupColumn("服务器/分线", ImGuiTableColumnFlags.WidthFixed, 120);
            ImGui.TableSetupColumn("坐标", ImGuiTableColumnFlags.WidthFixed, 85);
            ImGui.TableSetupColumn("来源", ImGuiTableColumnFlags.WidthFixed, 95);
            ImGui.TableSetupColumn("操作", ImGuiTableColumnFlags.WidthFixed, 105);
            ImGui.TableHeadersRow();

            foreach (var t in items)
            {
                ImGui.TableNextRow();
                ImGui.TableNextColumn();
                var badge = HuntExpansionCatalog.GetTierBadge(t);
                var badgeCol = HuntExpansionCatalog.Is7S(t)
                    ? new Vector4(1.0f, 0.72f, 0.20f, 1f)
                    : t.Rank is HuntRank.S or HuntRank.SS
                        ? new Vector4(0.35f, 0.85f, 1.0f, 1f)
                        : new Vector4(0.55f, 0.90f, 0.55f, 1f);
                ImGui.TextColored(badgeCol, badge);
                ImGui.TableNextColumn();
                ImGui.TextUnformatted($"{t.Name} ({t.ZoneName})");
                ImGui.TableNextColumn();
                ImGui.TextUnformatted($"{t.WorldName}{(t.Instance > 0 ? $" #{t.Instance}" : "")}");
                ImGui.TableNextColumn();
                ImGui.TextUnformatted($"{t.MapCoords.X:F1}, {t.MapCoords.Y:F1}");
                ImGui.TableNextColumn();
                ImGui.TextUnformatted(t.Source.ToString());
                ImGui.TableNextColumn();
                if (ImGui.SmallButton($"执行##run_{t.Id}"))
                {
                    _queue.RemoveById(t.Id);
                    _fsm.StartManualTarget(t, settings);
                }
                ImGui.SameLine();
                if (ImGui.SmallButton($"删##del_{t.Id}"))
                {
                    _queue.RemoveById(t.Id);
                }
            }

            ImGui.EndTable();
        }
    }

    private void DrawChatPullGateTab(OrchestratorSettings settings, ref bool changed)
    {
        // 门控组合模式与基础阈值
        var comboIdx = (int)settings.GateCombinationMode;
        string[] comboLabels =
        [
            "任意已启用条件满足即开怪（条件 A || 条件 B || 条件 C）",
            "喊话词条放行 + 队友或血量复核（条件 C && (条件 A || 条件 B)）",
            "仅由喊话开怪词条控制（纯条件 C）",
        ];
        ImGui.SetNextItemWidth(520);
        if (ImGui.Combo("核心门控组合策略", ref comboIdx, comboLabels, comboLabels.Length))
        {
            settings.GateCombinationMode = (PullGateCombinationMode)comboIdx;
            changed = true;
        }

        // 条件 A / B 快捷设置
        var condA = settings.EnablePartyAggroGate;
        if (ImGui.Checkbox("条件 A：队内多人引战", ref condA)) { settings.EnablePartyAggroGate = condA; changed = true; }
        ImGui.SameLine();
        ImGui.SetNextItemWidth(120);
        var partyN = settings.PartyAggroThreshold;
        if (ImGui.SliderInt("引战队友数 N", ref partyN, 1, 7)) { settings.PartyAggroThreshold = partyN; changed = true; }

        ImGui.SameLine();
        var condB = settings.EnableTargetHpGate;
        if (ImGui.Checkbox("条件 B：目标血量兜底", ref condB)) { settings.EnableTargetHpGate = condB; changed = true; }
        ImGui.SameLine();
        ImGui.SetNextItemWidth(120);
        var hpPct = settings.TargetHpThresholdPercent;
        if (ImGui.SliderFloat("HP% <=", ref hpPct, 50f, 100f, "%.1f%%")) { settings.TargetHpThresholdPercent = hpPct; changed = true; }

        ImGui.Separator();

        // 条件 C：聊天窗口读取与可勾选开怪词条
        var condC = settings.EnableChatPullGate;
        if (ImGui.Checkbox("启用条件 C：聊天窗口读取与关键开怪词条控制（喊话层）", ref condC))
        {
            settings.EnableChatPullGate = condC;
            changed = true;
        }

        ImGui.TextUnformatted("监听聊天频道：");
        DrawChannelCheckbox(settings, ChatChannelFlags.Shout, "喊话(Shout)", ref changed, sameLine: true);
        DrawChannelCheckbox(settings, ChatChannelFlags.Yell, "呼喊(Yell)", ref changed, sameLine: true);
        DrawChannelCheckbox(settings, ChatChannelFlags.Say, "说话(Say)", ref changed, sameLine: true);
        DrawChannelCheckbox(settings, ChatChannelFlags.Party, "小队(Party)", ref changed, sameLine: true);
        DrawChannelCheckbox(settings, ChatChannelFlags.CrossLinkShell, "跨服贝(CWLS)", ref changed, sameLine: false);
        DrawChannelCheckbox(settings, ChatChannelFlags.LinkShell, "通讯贝(LS)", ref changed, sameLine: true);
        DrawChannelCheckbox(settings, ChatChannelFlags.FreeCompany, "部队(FC)", ref changed, sameLine: true);
        DrawChannelCheckbox(settings, ChatChannelFlags.Echo, "默语(Echo/本地测试)", ref changed, sameLine: true);
        DrawChannelCheckbox(settings, ChatChannelFlags.SystemCountdown, "系统倒计时(开始战斗)", ref changed, sameLine: true);

        ImGui.SetNextItemWidth(140);
        var freshness = settings.ChatPullFreshnessSeconds;
        if (ImGui.SliderInt("喊话有效时间窗(秒)", ref freshness, 3, 90)) { settings.ChatPullFreshnessSeconds = freshness; changed = true; }
        ImGui.SameLine();
        ImGui.SetNextItemWidth(130);
        var preGrace = settings.ChatPullPreHoverGraceSeconds;
        if (ImGui.SliderInt("悬停前宽限(秒)", ref preGrace, 0, 20)) { settings.ChatPullPreHoverGraceSeconds = preGrace; changed = true; }

        var reqRender = settings.ChatPullRequireTargetRendered;
        if (ImGui.Checkbox("要求目标已渲染", ref reqRender)) { settings.ChatPullRequireTargetRendered = reqRender; changed = true; }
        ImGui.SameLine();
        var reqCombat = settings.ChatPullRequireTargetInCombat;
        if (ImGui.Checkbox("要求目标已进战", ref reqCombat)) { settings.ChatPullRequireTargetInCombat = reqCombat; changed = true; }
        ImGui.SameLine();
        var onlyConductor = settings.ChatPullOnlyFromConductor;
        if (ImGui.Checkbox("仅接受指定车头喊话", ref onlyConductor)) { settings.ChatPullOnlyFromConductor = onlyConductor; changed = true; }

        ImGui.Separator();

        // 两列布局：左侧可勾选开怪词条 + 排除词，右侧实时聊天窗口读取器
        if (ImGui.BeginTable("##ChatGateSplitLayout", 2, ImGuiTableFlags.Resizable | ImGuiTableFlags.BordersInnerV))
        {
            ImGui.TableSetupColumn("可勾选开怪词条与排除词", ImGuiTableColumnFlags.WidthStretch, 0.50f);
            ImGui.TableSetupColumn("实时聊天窗口监视器", ImGuiTableColumnFlags.WidthStretch, 0.50f);
            ImGui.TableNextRow();

            // 左列：可勾选关键开怪词条
            ImGui.TableNextColumn();
            ImGui.TextUnformatted($"关键开怪词条（已勾选 {settings.ChatPullKeywords.Count(k => k.Enabled)}/{settings.ChatPullKeywords.Count}）");
            if (ImGui.SmallButton("全选中文"))
            {
                foreach (var r in settings.ChatPullKeywords)
                    if (r.Category.Contains("中文")) r.Enabled = true;
                changed = true;
            }
            ImGui.SameLine();
            if (ImGui.SmallButton("全选英文"))
            {
                foreach (var r in settings.ChatPullKeywords)
                    if (r.Category.Contains("英文")) r.Enabled = true;
                changed = true;
            }
            ImGui.SameLine();
            if (ImGui.SmallButton("全不选"))
            {
                foreach (var r in settings.ChatPullKeywords) r.Enabled = false;
                changed = true;
            }
            ImGui.SameLine();
            if (ImGui.SmallButton("恢复默认"))
            {
                settings.ChatPullKeywords = OrchestratorSettings.CreateDefaultPullKeywords();
                settings.ChatPullExclusionKeywords = OrchestratorSettings.CreateDefaultExclusionKeywords();
                changed = true;
            }

            // 添加自定义开怪词条
            ImGui.SetNextItemWidth(150);
            ImGui.InputText("##NewPullKw", ref _newPullKeyword, 64);
            ImGui.SameLine();
            ImGui.Checkbox("整词##NewWW", ref _newPullWholeWord);
            ImGui.SameLine();
            ImGui.Checkbox("正则##NewRx", ref _newPullRegex);
            ImGui.SameLine();
            if (ImGui.SmallButton("添加词条") && !string.IsNullOrWhiteSpace(_newPullKeyword))
            {
                settings.ChatPullKeywords.Add(new PullKeywordRule(_newPullKeyword.Trim(), true, "自定义", _newPullRegex, _newPullWholeWord));
                _newPullKeyword = string.Empty;
                changed = true;
            }

            if (ImGui.BeginTable("##PullKeywordTable", 5, ImGuiTableFlags.Borders | ImGuiTableFlags.RowBg | ImGuiTableFlags.ScrollY, new Vector2(0, 195)))
            {
                ImGui.TableSetupColumn("选", ImGuiTableColumnFlags.WidthFixed, 28);
                ImGui.TableSetupColumn("词条", ImGuiTableColumnFlags.WidthStretch);
                ImGui.TableSetupColumn("分组", ImGuiTableColumnFlags.WidthFixed, 72);
                ImGui.TableSetupColumn("模式", ImGuiTableColumnFlags.WidthFixed, 48);
                ImGui.TableSetupColumn("删", ImGuiTableColumnFlags.WidthFixed, 28);
                ImGui.TableHeadersRow();

                var deleteIdx = -1;
                for (var i = 0; i < settings.ChatPullKeywords.Count; i++)
                {
                    var rule = settings.ChatPullKeywords[i];
                    ImGui.TableNextRow();
                    ImGui.TableNextColumn();
                    var en = rule.Enabled;
                    if (ImGui.Checkbox($"##kw_{i}", ref en)) { rule.Enabled = en; changed = true; }
                    ImGui.TableNextColumn();
                    ImGui.TextUnformatted(rule.Keyword);
                    ImGui.TableNextColumn();
                    ImGui.TextDisabled(rule.Category);
                    ImGui.TableNextColumn();
                    ImGui.TextDisabled(rule.UseRegex ? "正则" : (rule.WholeWord ? "整词" : "包含"));
                    ImGui.TableNextColumn();
                    if (ImGui.SmallButton($"X##dkw_{i}")) deleteIdx = i;
                }
                if (deleteIdx >= 0)
                {
                    settings.ChatPullKeywords.RemoveAt(deleteIdx);
                    changed = true;
                }
                ImGui.EndTable();
            }

            ImGui.Spacing();
            ImGui.TextUnformatted($"防误触排除词（命中则拦截开怪，已勾选 {settings.ChatPullExclusionKeywords.Count(k => k.Enabled)}/{settings.ChatPullExclusionKeywords.Count}）");
            ImGui.SetNextItemWidth(180);
            ImGui.InputText("##NewExKw", ref _newExclusionKeyword, 64);
            ImGui.SameLine();
            if (ImGui.SmallButton("添加排除词") && !string.IsNullOrWhiteSpace(_newExclusionKeyword))
            {
                settings.ChatPullExclusionKeywords.Add(new PullKeywordRule(_newExclusionKeyword.Trim(), true, "防误触排除"));
                _newExclusionKeyword = string.Empty;
                changed = true;
            }

            if (ImGui.BeginChild("##ExclusionsScroll", new Vector2(0, 110), true))
            {
                var removeEx = -1;
                for (var i = 0; i < settings.ChatPullExclusionKeywords.Count; i++)
                {
                    var exRule = settings.ChatPullExclusionKeywords[i];
                    var en = exRule.Enabled;
                    if (ImGui.Checkbox($"{exRule.Keyword}##ex_{i}", ref en)) { exRule.Enabled = en; changed = true; }
                    ImGui.SameLine();
                    if (ImGui.SmallButton($"x##dex_{i}")) removeEx = i;
                }
                if (removeEx >= 0)
                {
                    settings.ChatPullExclusionKeywords.RemoveAt(removeEx);
                    changed = true;
                }
                ImGui.EndChild();
            }

            // 右列：实时聊天窗口读取器与模拟喊话测试
            ImGui.TableNextColumn();
            ImGui.TextUnformatted("实时聊天窗口读取（已过滤监听频道）");
            ImGui.SetNextItemWidth(160);
            ImGui.InputTextWithHint("##ChatFilter", "过滤消息内容...", ref _chatSearchFilter, 64);
            ImGui.SameLine();
            if (ImGui.SmallButton("重置开怪时间窗"))
                _chatGate.ResetPullWindow(DateTime.UtcNow);
            ImGui.SameLine();
            if (ImGui.SmallButton("清空"))
                _chatGate.ClearHistory();

            // 模拟喊话测试条
            ImGui.SetNextItemWidth(90);
            ImGui.InputText("##SimSender", ref _simShoutSender, 32);
            ImGui.SameLine();
            ImGui.SetNextItemWidth(140);
            ImGui.InputText("##SimText", ref _simShoutText, 128);
            ImGui.SameLine();
            if (ImGui.SmallButton("模拟喊话测试"))
            {
                _chatGate.IngestMessage(DateTime.UtcNow, ChatChannelFlags.Shout, "喊话(模拟)", _simShoutSender, _simShoutText, settings);
            }

            var recent = _chatGate.GetRecentMessagesSnapshot();
            if (ImGui.BeginTable("##LiveChatFeed", 4, ImGuiTableFlags.Borders | ImGuiTableFlags.RowBg | ImGuiTableFlags.ScrollY, new Vector2(0, 315)))
            {
                ImGui.TableSetupColumn("时间", ImGuiTableColumnFlags.WidthFixed, 58);
                ImGui.TableSetupColumn("频道/发送者", ImGuiTableColumnFlags.WidthFixed, 105);
                ImGui.TableSetupColumn("内容与命中结果", ImGuiTableColumnFlags.WidthStretch);
                ImGui.TableSetupColumn("操作", ImGuiTableColumnFlags.WidthFixed, 48);
                ImGui.TableHeadersRow();

                for (var i = recent.Count - 1; i >= 0; i--)
                {
                    var m = recent[i];
                    if (!string.IsNullOrWhiteSpace(_chatSearchFilter) &&
                        !m.Text.Contains(_chatSearchFilter, StringComparison.OrdinalIgnoreCase) &&
                        !m.Sender.Contains(_chatSearchFilter, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    ImGui.TableNextRow();
                    ImGui.TableNextColumn();
                    ImGui.TextDisabled(m.TimestampUtc.ToLocalTime().ToString("HH:mm:ss"));

                    ImGui.TableNextColumn();
                    ImGui.TextUnformatted($"[{m.ChannelLabel}] {m.Sender}");

                    ImGui.TableNextColumn();
                    if (m.IsPullSignal)
                    {
                        ImGui.TextColored(new Vector4(0.30f, 0.92f, 0.45f, 1f), $"{m.Text}  [命中: {m.MatchedPullKeyword}]");
                    }
                    else if (m.MatchedExclusionKeyword is not null || !string.IsNullOrWhiteSpace(m.IgnoredReason))
                    {
                        ImGui.TextColored(new Vector4(0.95f, 0.72f, 0.25f, 1f), $"{m.Text}  [{m.IgnoredReason}]");
                    }
                    else
                    {
                        ImGui.TextWrapped(m.Text);
                    }

                    ImGui.TableNextColumn();
                    if (ImGui.SmallButton($"+词条##add_{m.Sequence}"))
                    {
                        var candidate = m.Text.Trim();
                        if (candidate.Length > 0 && candidate.Length <= 24 &&
                            !settings.ChatPullKeywords.Any(k => k.Keyword.Equals(candidate, StringComparison.OrdinalIgnoreCase)))
                        {
                            settings.ChatPullKeywords.Add(new PullKeywordRule(candidate, true, "聊天提取"));
                            changed = true;
                        }
                    }
                }

                ImGui.EndTable();
            }

            ImGui.EndTable();
        }
    }

    private void DrawPfAndTravelTab(OrchestratorSettings settings, ref bool changed)
    {
        ImGui.TextUnformatted("F2 传送、跨服与分线调度（Lifestream）");
        var autoLeaveCross = settings.AutoLeavePartyBeforeWorldTravel;
        if (ImGui.Checkbox("跨服前自动退出当前小队（同服连打时绝不退队）", ref autoLeaveCross))
        { settings.AutoLeavePartyBeforeWorldTravel = autoLeaveCross; changed = true; }
        ImGui.SameLine();
        var sameZoneTp = settings.EnableSameZoneCloserAetheryteTeleport;
        if (ImGui.Checkbox("同地图存在更近以太之光时先传送", ref sameZoneTp))
        { settings.EnableSameZoneCloserAetheryteTeleport = sameZoneTp; changed = true; }

        var crossDcIdx = (int)settings.CrossDataCenterPolicy;
        string[] crossDcLabels =
        [
            "禁止跨大区（仅允许同大区跨服，防误跨大区）",
            "本区指定等级吃完后自动跨大区（推荐：先清完本大区，经宽限确认后再跨区）",
            "随时允许跨大区（仍按同服 > 同大区 > 跨大区排序）",
        ];
        ImGui.SetNextItemWidth(520);
        if (ImGui.Combo("跨大区策略（S 怪吃完对策）", ref crossDcIdx, crossDcLabels, crossDcLabels.Length))
        {
            settings.CrossDataCenterPolicy = (CrossDataCenterPolicy)crossDcIdx;
            changed = true;
        }

        if (settings.CrossDataCenterPolicy != CrossDataCenterPolicy.Disabled)
        {
            ImGui.TextUnformatted("允许跨入的大区白名单：");
            DrawDcCheckbox(settings, CnDataCenterFlags.LuXingNiao, "陆行鸟", ref changed, sameLine: true);
            DrawDcCheckbox(settings, CnDataCenterFlags.MoGuLi, "莫古力", ref changed, sameLine: true);
            DrawDcCheckbox(settings, CnDataCenterFlags.MaoXiaoPang, "猫小胖", ref changed, sameLine: true);
            DrawDcCheckbox(settings, CnDataCenterFlags.DouDouChai, "豆豆柴", ref changed, sameLine: true);

            ImGui.SetNextItemWidth(160);
            var graceSec = settings.CrossDcExhaustionGraceSeconds;
            if (ImGui.SliderInt("本区吃完确认宽限(秒)", ref graceSec, 0, 30))
            { settings.CrossDcExhaustionGraceSeconds = graceSec; changed = true; }
            ImGui.SameLine();
            ImGui.SetNextItemWidth(160);
            var crossDcTimeout = settings.CrossDcTravelTimeoutSeconds;
            if (ImGui.SliderInt("跨大区传送超时(秒)", ref crossDcTimeout, 45, 300))
            { settings.CrossDcTravelTimeoutSeconds = crossDcTimeout; changed = true; }
        }

        var allowATrainWorld = settings.AllowWorldTravelInATrain;
        if (ImGui.Checkbox("A 车模式允许普通 <flag> 跨服（默认关闭，普通坐标点绑定当前服务器）", ref allowATrainWorld))
        { settings.AllowWorldTravelInATrain = allowATrainWorld; changed = true; }

        var enableRelocateCmd = settings.EnableConductorWorldTransferCommands;
        if (ImGui.Checkbox("启用车头纯文本跨服/跨区集结指令（仅限已设定 A/S 车头后生效，如“即将前往下一片战场——伊修加德”）", ref enableRelocateCmd))
        { settings.EnableConductorWorldTransferCommands = enableRelocateCmd; changed = true; }

        if (settings.EnableConductorWorldTransferCommands)
        {
            var allowRelocateCrossDc = settings.AllowCrossDcForConductorRelocate;
            if (ImGui.Checkbox("车头跨区集结指令允许跨大区（受四大区白名单约束，A 车同样生效）", ref allowRelocateCrossDc))
            { settings.AllowCrossDcForConductorRelocate = allowRelocateCrossDc; changed = true; }

            var hasConductorNow = settings.Mode == OperationMode.SRank
                ? (settings.EnableSRankConductorMode && settings.EffectiveConductorNames.Count > 0)
                : settings.ParsedConductorNames.Count > 0;
            ImGui.TextColored(
                hasConductorNow ? new Vector4(0.35f, 0.90f, 0.50f, 1f) : new Vector4(0.95f, 0.72f, 0.25f, 1f),
                hasConductorNow
                    ? $"当前已设定车头（{string.Join(", ", settings.EffectiveConductorNames)}）：跨区集结指令已生效"
                    : "提示：当前尚未设定 A/S 车头角色名，跨区集结指令处于未激活状态（请先在「寻路、战斗与全局设置」中填写车头）");

            ImGui.TextUnformatted($"跨区集结触发词 ({settings.ConductorWorldTransferKeywords.Count(k => k.Enabled)}/{settings.ConductorWorldTransferKeywords.Count})：");
            ImGui.SameLine();
            ImGui.SetNextItemWidth(160);
            ImGui.InputText("##NewRelocateKw", ref _newRelocateKeyword, 48);
            ImGui.SameLine();
            if (ImGui.SmallButton("添加##AddRelocateKw") && !string.IsNullOrWhiteSpace(_newRelocateKeyword))
            {
                settings.ConductorWorldTransferKeywords.Add(new PullKeywordRule(_newRelocateKeyword.Trim(), true, "自定义"));
                _newRelocateKeyword = string.Empty;
                changed = true;
            }
            ImGui.SameLine();
            if (ImGui.SmallButton("恢复默认##ResetRelocateKw"))
            {
                settings.ConductorWorldTransferKeywords = OrchestratorSettings.CreateDefaultConductorWorldTransferKeywords();
                changed = true;
            }

            var removeRelIdx = -1;
            for (var i = 0; i < settings.ConductorWorldTransferKeywords.Count; i++)
            {
                if (i > 0 && i % 6 != 0) ImGui.SameLine();
                var r = settings.ConductorWorldTransferKeywords[i];
                var en = r.Enabled;
                if (ImGui.Checkbox($"{r.Keyword}##relkw_{i}", ref en)) { r.Enabled = en; changed = true; }
                ImGui.SameLine();
                if (ImGui.SmallButton($"x##drelkw_{i}")) removeRelIdx = i;
            }
            if (removeRelIdx >= 0)
            {
                settings.ConductorWorldTransferKeywords.RemoveAt(removeRelIdx);
                changed = true;
            }
        }

        ImGui.SetNextItemWidth(160);
        var travelTimeout = settings.TravelTimeoutSeconds;
        if (ImGui.SliderInt("传送/跨服超时(秒)", ref travelTimeout, 10, 120)) { settings.TravelTimeoutSeconds = travelTimeout; changed = true; }
        ImGui.SameLine();
        ImGui.SetNextItemWidth(140);
        var retryInterval = settings.InstanceCongestionRetryIntervalSeconds;
        if (ImGui.SliderInt("满员切线重试间隔(秒)", ref retryInterval, 2, 15)) { settings.InstanceCongestionRetryIntervalSeconds = retryInterval; changed = true; }
        ImGui.SameLine();
        ImGui.SetNextItemWidth(120);
        var maxRetries = settings.InstanceMaxRetries;
        if (ImGui.SliderInt("切线最大重试次数", ref maxRetries, 1, 15)) { settings.InstanceMaxRetries = maxRetries; changed = true; }

        ImGui.Spacing();
        ImGui.Separator();

        ImGui.TextUnformatted("F3 怪物狩猎招募板（PF）可选自动进招募 — 仅检索「本地招募 → 怪物狩猎」选项卡");
        var enablePf = settings.EnableAutoPartyFinder;
        if (ImGui.Checkbox("启用自动进招募（可选，仅选择本地招募中的怪物狩猎选项卡）", ref enablePf)) { settings.EnableAutoPartyFinder = enablePf; changed = true; }
        ImGui.SameLine();
        var dryRunPf = settings.DryRunPartyFinder;
        if (ImGui.Checkbox("Dry-Run 模式（仅日志筛选不点击加入）", ref dryRunPf)) { settings.DryRunPartyFinder = dryRunPf; changed = true; }
        ImGui.SameLine();
        var pfBeforeTravel = settings.PartyFinderBeforeTravel;
        if (ImGui.Checkbox("传送前预检招募板", ref pfBeforeTravel)) { settings.PartyFinderBeforeTravel = pfBeforeTravel; changed = true; }

        ImGui.SetNextItemWidth(160);
        var pfTimeout = settings.PartyFinderSearchTimeoutSeconds;
        if (ImGui.SliderInt("招募检索超时(秒)", ref pfTimeout, 3, 25)) { settings.PartyFinderSearchTimeoutSeconds = pfTimeout; changed = true; }

        var soloGear = settings.EnableSoloFallbackGearset;
        if (ImGui.Checkbox("单人降级时自动切换套装", ref soloGear)) { settings.EnableSoloFallbackGearset = soloGear; changed = true; }
        ImGui.SameLine();
        ImGui.SetNextItemWidth(140);
        var gearName = settings.SoloFallbackGearsetName;
        if (ImGui.InputText("套装名/编号##Gearset", ref gearName, 48)) { settings.SoloFallbackGearsetName = gearName; changed = true; }
        ImGui.SameLine();
        var soloTank = settings.EnableSoloFallbackTankStance;
        if (ImGui.Checkbox("单人降级时自动开启盾姿", ref soloTank)) { settings.EnableSoloFallbackTankStance = soloTank; changed = true; }

        // 白名单/黑名单关键词
        DrawKeywordListEditor("PF 白名单加分关键词", settings.PartyFinderWhitelistKeywords, ref _newPfWhitelist, ref changed);
        DrawKeywordListEditor("PF 黑名单排除关键词", settings.PartyFinderBlacklistKeywords, ref _newPfBlacklist, ref changed);

        ImGui.Spacing();
        var candidates = _partyFinder.LastEvaluatedCandidates;
        ImGui.TextUnformatted($"最近招募板筛选结果（已缓存 {_partyFinder.CachedListingCount} 条，展示 {candidates.Count} 条）");
        if (ImGui.BeginTable("##PfPreviewTable", 6, ImGuiTableFlags.Borders | ImGuiTableFlags.RowBg | ImGuiTableFlags.ScrollY, new Vector2(0, 175)))
        {
            ImGui.TableSetupColumn("结果", ImGuiTableColumnFlags.WidthFixed, 48);
            ImGui.TableSetupColumn("范围", ImGuiTableColumnFlags.WidthFixed, 48);
            ImGui.TableSetupColumn("队长", ImGuiTableColumnFlags.WidthFixed, 105);
            ImGui.TableSetupColumn("人数", ImGuiTableColumnFlags.WidthFixed, 44);
            ImGui.TableSetupColumn("招募说明", ImGuiTableColumnFlags.WidthStretch);
            ImGui.TableSetupColumn("筛选判定", ImGuiTableColumnFlags.WidthFixed, 175);
            ImGui.TableHeadersRow();

            foreach (var c in candidates)
            {
                ImGui.TableNextRow();
                ImGui.TableNextColumn();
                ImGui.TextColored(c.Accepted ? new Vector4(0.3f, 0.9f, 0.45f, 1f) : new Vector4(0.75f, 0.55f, 0.55f, 1f), c.Accepted ? "通过" : "排除");
                ImGui.TableNextColumn();
                ImGui.TextColored(c.Listing.IsLocalWorld ? new Vector4(0.35f, 0.88f, 0.98f, 1f) : new Vector4(0.65f, 0.65f, 0.65f, 1f), c.Listing.IsLocalWorld ? "本地" : "跨服");
                ImGui.TableNextColumn();
                ImGui.TextUnformatted(c.Listing.LeaderName);
                ImGui.TableNextColumn();
                ImGui.TextUnformatted($"{c.Listing.SlotsFilled}/8");
                ImGui.TableNextColumn();
                ImGui.TextUnformatted(c.Listing.Description);
                ImGui.TableNextColumn();
                ImGui.TextUnformatted(c.Reason);
            }

            ImGui.EndTable();
        }
    }

    private void DrawTransitAndCombatTab(OrchestratorSettings settings, ref bool changed)
    {
        ImGui.TextUnformatted("全局与情报监听（F1）");
        var modeIdx = (int)settings.Mode;
        string[] modeNames = ["A 车模式（车头聊天 <flag> 驱动）", "S 怪模式（Sonar 刷新与跨服驱动）", "仅监控模式（只收情报不自动执行）"];
        ImGui.SetNextItemWidth(340);
        if (ImGui.Combo("运行模式", ref modeIdx, modeNames, modeNames.Length))
        { settings.Mode = (OperationMode)modeIdx; changed = true; }

        ImGui.SameLine();
        var hkIdx = Array.FindIndex(HotkeyChoices, h => h.Vk == settings.EmergencyStopVirtualKey);
        if (hkIdx < 0) hkIdx = 0;
        var hkLabels = HotkeyChoices.Select(h => h.Label).ToArray();
        ImGui.SetNextItemWidth(130);
        if (ImGui.Combo("紧急停止热键", ref hkIdx, hkLabels, hkLabels.Length))
        { settings.EmergencyStopVirtualKey = HotkeyChoices[hkIdx].Vk; changed = true; }

        var conductors = settings.ATrainConductorNames;
        ImGui.SetNextItemWidth(340);
        if (ImGui.InputTextWithHint("A 车车头角色名（逗号分隔，留空不限，自动忽略跨服图标）", "例如：车头A, 车头B", ref conductors, 256))
        { settings.ATrainConductorNames = conductors; changed = true; }

        ImGui.TextUnformatted("A 车车头报点监听频道：");
        DrawATrainChannelCheckbox(settings, ChatChannelFlags.Shout, "喊话", ref changed, sameLine: true);
        DrawATrainChannelCheckbox(settings, ChatChannelFlags.Yell, "呼喊", ref changed, sameLine: true);
        DrawATrainChannelCheckbox(settings, ChatChannelFlags.Say, "说话", ref changed, sameLine: true);
        DrawATrainChannelCheckbox(settings, ChatChannelFlags.Party, "小队", ref changed, sameLine: true);
        DrawATrainChannelCheckbox(settings, ChatChannelFlags.CrossLinkShell, "跨服贝", ref changed, sameLine: true);
        DrawATrainChannelCheckbox(settings, ChatChannelFlags.LinkShell, "通讯贝", ref changed, sameLine: true);
        DrawATrainChannelCheckbox(settings, ChatChannelFlags.FreeCompany, "部队", ref changed, sameLine: true);
        DrawATrainChannelCheckbox(settings, ChatChannelFlags.Echo, "默语", ref changed, sameLine: true);

        var instantPull = settings.ATrainInstantPullOnArrival;
        if (ImGui.Checkbox("启用 A 车落地开模式（收到车头坐标直接飞往，检测到 A 怪立刻落地攻击，跳过悬停与防抢开门控）", ref instantPull))
        { settings.ATrainInstantPullOnArrival = instantPull; changed = true; }
        if (settings.ATrainInstantPullOnArrival)
        {
            ImGui.TextColored(new Vector4(1.0f, 0.65f, 0.25f, 1f), "提示：落地开模式会在飞抵并检测到 A 怪后立刻下坐骑开打（不等待倒数/喊话），请确认当前 A 车允许落地开。");
        }

        ImGui.Spacing();
        var sConductorMode = settings.EnableSRankConductorMode;
        if (ImGui.Checkbox("启用 S 车车头带车与倒数模式（S 狩猎侧支持有人带车、报点与倒数开怪）", ref sConductorMode))
        { settings.EnableSRankConductorMode = sConductorMode; changed = true; }

        if (settings.EnableSRankConductorMode)
        {
            var sConductors = settings.SRankConductorNames;
            ImGui.SetNextItemWidth(340);
            if (ImGui.InputTextWithHint("S 车车头角色名（逗号分隔，留空自动沿用 A 车车头）", "例如：S车车头A, S车车头B", ref sConductors, 256))
            { settings.SRankConductorNames = sConductors; changed = true; }
            ImGui.SameLine();
            var suppressSonar = settings.SRankConductorSuppressSonarEnqueue;
            if (ImGui.Checkbox("跟 S 车车头时屏蔽后台 Sonar 自动入队（保留击杀同步）", ref suppressSonar))
            { settings.SRankConductorSuppressSonarEnqueue = suppressSonar; changed = true; }

            ImGui.TextUnformatted("S 车车头报点监听频道：");
            DrawSRankChannelCheckbox(settings, ChatChannelFlags.Shout, "喊话", ref changed, sameLine: true);
            DrawSRankChannelCheckbox(settings, ChatChannelFlags.Yell, "呼喊", ref changed, sameLine: true);
            DrawSRankChannelCheckbox(settings, ChatChannelFlags.Say, "说话", ref changed, sameLine: true);
            DrawSRankChannelCheckbox(settings, ChatChannelFlags.Party, "小队", ref changed, sameLine: true);
            DrawSRankChannelCheckbox(settings, ChatChannelFlags.CrossLinkShell, "跨服贝", ref changed, sameLine: true);
            DrawSRankChannelCheckbox(settings, ChatChannelFlags.LinkShell, "通讯贝", ref changed, sameLine: true);
            DrawSRankChannelCheckbox(settings, ChatChannelFlags.FreeCompany, "部队", ref changed, sameLine: true);
            DrawSRankChannelCheckbox(settings, ChatChannelFlags.Echo, "默语", ref changed, sameLine: true);
        }

        var autoEngageIdle = settings.AutoEngageNearbyHuntInIdle;
        if (ImGui.Checkbox("在怪旁空闲待命时，车头倒数结束或门控放行直接接战", ref autoEngageIdle))
        { settings.AutoEngageNearbyHuntInIdle = autoEngageIdle; changed = true; }

        var sonarChat = settings.EnableSonarChatListener;
        if (ImGui.Checkbox("监听国服 Sonar 聊天播报", ref sonarChat)) { settings.EnableSonarChatListener = sonarChat; changed = true; }
        ImGui.SameLine();
        var sonarLive = settings.EnableSonarLiveTracker;
        if (ImGui.Checkbox("S怪模式轮询本地国服 Sonar 追踪器", ref sonarLive)) { settings.EnableSonarLiveTracker = sonarLive; changed = true; }
        ImGui.SameLine();
        var cancelKill = settings.CancelCurrentOnKillReport;
        if (ImGui.Checkbox("赶路收到击杀播报立即取消", ref cancelKill)) { settings.CancelCurrentOnKillReport = cancelKill; changed = true; }

        var enforceCn = settings.EnforceCnSonarNodeOnly;
        if (ImGui.Checkbox("强制仅接收国服 Sonar 节点与国服 28 服数据（拦截国际服节点）", ref enforceCn))
        { settings.EnforceCnSonarNodeOnly = enforceCn; changed = true; }

        var ignoreMinions = settings.IgnoreSSMinions;
        if (ImGui.Checkbox("忽略 SS 前置随从（13407/10616/8916 不执行任何操作）", ref ignoreMinions))
        { settings.IgnoreSSMinions = ignoreMinions; changed = true; }
        ImGui.SameLine();
        var requireBossSpawn = settings.RequireSSBossConfirmedSpawned;
        if (ImGui.Checkbox("仅当 SS 本体确认从场景生成后再前往", ref requireBossSpawn))
        { settings.RequireSSBossConfirmedSpawned = requireBossSpawn; changed = true; }

        ImGui.SetNextItemWidth(150);
        var dedupe = settings.DedupeWindowSeconds;
        if (ImGui.SliderInt("目标去重窗口(秒)", ref dedupe, 10, 180)) { settings.DedupeWindowSeconds = dedupe; changed = true; }
        ImGui.SameLine();
        ImGui.SetNextItemWidth(150);
        var expiry = settings.TargetExpirySeconds;
        if (ImGui.SliderInt("队列目标过期(秒)", ref expiry, 60, 900)) { settings.TargetExpirySeconds = expiry; changed = true; }

        ImGui.Spacing();
        ImGui.Separator();

        ImGui.TextUnformatted("F4 三维飞行寻路与悬停参数（Navex）");
        ImGui.SetNextItemWidth(160);
        var hoverAlt = settings.HoverAltitudeOffset;
        if (ImGui.SliderFloat("悬停安全高度偏移(m)", ref hoverAlt, 12f, 24f, "+%.1f m")) { settings.HoverAltitudeOffset = hoverAlt; changed = true; }
        ImGui.SameLine();
        ImGui.SetNextItemWidth(160);
        var landDist = settings.LandingHorizontalDistance;
        if (ImGui.SliderFloat("落地安全水平距离(m)", ref landDist, 3f, 15f, "%.1f m")) { settings.LandingHorizontalDistance = landDist; changed = true; }

        ImGui.SetNextItemWidth(150);
        var transitTimeout = settings.TransitTimeoutSeconds;
        if (ImGui.SliderInt("寻路超时(秒)", ref transitTimeout, 20, 180)) { settings.TransitTimeoutSeconds = transitTimeout; changed = true; }
        ImGui.SameLine();
        ImGui.SetNextItemWidth(150);
        var hoverTimeout = settings.HoverTimeoutSeconds;
        if (ImGui.SliderInt("悬停等待超时(秒)", ref hoverTimeout, 30, 360)) { settings.HoverTimeoutSeconds = hoverTimeout; changed = true; }

        ImGui.SetNextItemWidth(150);
        var stuckSec = settings.StuckDetectionSeconds;
        if (ImGui.SliderFloat("卡住检测周期(秒)", ref stuckSec, 3f, 15f, "%.1f s")) { settings.StuckDetectionSeconds = stuckSec; changed = true; }
        ImGui.SameLine();
        ImGui.SetNextItemWidth(150);
        var stuckDist = settings.StuckMinDisplacement;
        if (ImGui.SliderFloat("卡住最小位移(m)", ref stuckDist, 0.5f, 5f, "%.1f m")) { settings.StuckMinDisplacement = stuckDist; changed = true; }

        ImGui.Spacing();
        ImGui.Separator();

        ImGui.TextUnformatted("F6 战斗托管与安全退场（AEAssist 4）");
        var dryCombat = settings.DryRunCombat;
        if (ImGui.Checkbox("战斗 Dry-Run（仅落地锁定目标，不启动 AEAssist 4）", ref dryCombat)) { settings.DryRunCombat = dryCombat; changed = true; }
        var lockTarget = settings.LockHuntTargetDuringCombat;
        if (ImGui.Checkbox("战斗中持续锁定当前狩猎怪（防旁边 FATE / 小怪切走目标）", ref lockTarget)) { settings.LockHuntTargetDuringCombat = lockTarget; changed = true; }
        var aeTarget = settings.EnableAEAssistAutoTarget;
        if (ImGui.Checkbox("接战时开启 AEAssist 4 自动选敌（野外狩猎建议关闭！关闭时自动发 /ae target off）", ref aeTarget)) { settings.EnableAEAssistAutoTarget = aeTarget; changed = true; }
        var aeAvoid = settings.EnableAEAssistMechanicsAvoidance;
        if (ImGui.Checkbox("接战时联动开启 AEAssist 4 机制避险 (/ae trust on/off)", ref aeAvoid)) { settings.EnableAEAssistMechanicsAvoidance = aeAvoid; changed = true; }
        var leaveAfterS = settings.AutoLeavePartyAfterSRankKill;
        if (ImGui.Checkbox("S 怪击杀后自动退队", ref leaveAfterS)) { settings.AutoLeavePartyAfterSRankKill = leaveAfterS; changed = true; }

        ImGui.SetNextItemWidth(160);
        var oocGrace = settings.OutOfCombatGraceSeconds;
        if (ImGui.SliderFloat("脱战退出宽限(秒)", ref oocGrace, 1f, 15f, "%.1f s")) { settings.OutOfCombatGraceSeconds = oocGrace; changed = true; }
    }

    private void DrawLogsTab()
    {
        var logs = _fsm.GetLogsSnapshot();
        var kills = _fsm.GetKillsSnapshot();

        ImGui.TextUnformatted($"状态机与事件日志 ({logs.Count})");
        ImGui.SameLine();
        if (ImGui.SmallButton("清空日志"))
            _fsm.ClearLogs();

        if (ImGui.BeginTable("##FsmLogsTable", 4, ImGuiTableFlags.Borders | ImGuiTableFlags.RowBg | ImGuiTableFlags.ScrollY, new Vector2(0, 260)))
        {
            ImGui.TableSetupColumn("时间", ImGuiTableColumnFlags.WidthFixed, 68);
            ImGui.TableSetupColumn("级别", ImGuiTableColumnFlags.WidthFixed, 55);
            ImGui.TableSetupColumn("状态", ImGuiTableColumnFlags.WidthFixed, 115);
            ImGui.TableSetupColumn("内容", ImGuiTableColumnFlags.WidthStretch);
            ImGui.TableHeadersRow();

            for (var i = logs.Count - 1; i >= 0; i--)
            {
                var e = logs[i];
                ImGui.TableNextRow();
                ImGui.TableNextColumn();
                ImGui.TextDisabled(e.TimestampUtc.ToLocalTime().ToString("HH:mm:ss"));
                ImGui.TableNextColumn();
                var col = e.Level switch
                {
                    "ERROR" => new Vector4(0.95f, 0.32f, 0.30f, 1f),
                    "WARN" => new Vector4(0.95f, 0.78f, 0.25f, 1f),
                    "STATE" => new Vector4(0.35f, 0.82f, 0.98f, 1f),
                    _ => new Vector4(0.85f, 0.88f, 0.92f, 1f),
                };
                ImGui.TextColored(col, e.Level);
                ImGui.TableNextColumn();
                ImGui.TextUnformatted(e.State.ToString());
                ImGui.TableNextColumn();
                ImGui.TextWrapped(e.Message);
            }

            ImGui.EndTable();
        }

        ImGui.Spacing();
        ImGui.TextUnformatted($"击杀记录 ({kills.Count})");
        if (ImGui.BeginTable("##KillHistoryTable", 5, ImGuiTableFlags.Borders | ImGuiTableFlags.RowBg | ImGuiTableFlags.ScrollY, new Vector2(0, 150)))
        {
            ImGui.TableSetupColumn("时间", ImGuiTableColumnFlags.WidthFixed, 68);
            ImGui.TableSetupColumn("目标", ImGuiTableColumnFlags.WidthFixed, 140);
            ImGui.TableSetupColumn("服务器/地区", ImGuiTableColumnFlags.WidthFixed, 150);
            ImGui.TableSetupColumn("分线", ImGuiTableColumnFlags.WidthFixed, 45);
            ImGui.TableSetupColumn("开怪放行原因", ImGuiTableColumnFlags.WidthStretch);
            ImGui.TableHeadersRow();

            for (var i = kills.Count - 1; i >= 0; i--)
            {
                var k = kills[i];
                ImGui.TableNextRow();
                ImGui.TableNextColumn();
                ImGui.TextDisabled(k.TimestampUtc.ToLocalTime().ToString("HH:mm:ss"));
                ImGui.TableNextColumn();
                var kBadge = k.Rank is HuntRank.S or HuntRank.SS && k.ExpansionTier == HuntExpansionTier.Dawntrail7S
                    ? (k.Rank == HuntRank.SS ? "7SS" : "7S")
                    : k.Rank.ToString();
                ImGui.TextUnformatted($"[{kBadge}] {k.TargetName}");
                ImGui.TableNextColumn();
                ImGui.TextUnformatted($"{k.WorldName} / {k.ZoneName}");
                ImGui.TableNextColumn();
                ImGui.TextUnformatted(k.Instance > 0 ? $"{k.Instance}线" : "-");
                ImGui.TableNextColumn();
                ImGui.TextUnformatted(k.EngageReason);
            }

            ImGui.EndTable();
        }
    }

    private static void DrawIpcRow(string name, bool online, string detail)
    {
        ImGui.TableNextRow();
        ImGui.TableNextColumn();
        ImGui.TextUnformatted(name);
        ImGui.TableNextColumn();
        ImGui.TextColored(online ? new Vector4(0.30f, 0.90f, 0.45f, 1f) : new Vector4(0.95f, 0.35f, 0.32f, 1f), online ? "在线" : "离线");
        ImGui.TableNextColumn();
        ImGui.TextWrapped(detail);
    }

    private static void DrawChannelCheckbox(OrchestratorSettings settings, ChatChannelFlags flag, string label, ref bool changed, bool sameLine)
    {
        if (sameLine) ImGui.SameLine();
        var active = (settings.ChatPullChannels & flag) != 0;
        if (ImGui.Checkbox($"{label}##ch_{(int)flag}", ref active))
        {
            if (active) settings.ChatPullChannels |= flag;
            else settings.ChatPullChannels &= ~flag;
            changed = true;
        }
    }

    private static void DrawATrainChannelCheckbox(OrchestratorSettings settings, ChatChannelFlags flag, string label, ref bool changed, bool sameLine)
    {
        if (sameLine) ImGui.SameLine();
        var active = (settings.ATrainListenChannels & flag) != 0;
        if (ImGui.Checkbox($"{label}##at_ch_{(int)flag}", ref active))
        {
            if (active) settings.ATrainListenChannels |= flag;
            else settings.ATrainListenChannels &= ~flag;
            changed = true;
        }
    }

    private static void DrawSRankChannelCheckbox(OrchestratorSettings settings, ChatChannelFlags flag, string label, ref bool changed, bool sameLine)
    {
        if (sameLine) ImGui.SameLine();
        var active = (settings.SRankListenChannels & flag) != 0;
        if (ImGui.Checkbox($"{label}##sr_ch_{(int)flag}", ref active))
        {
            if (active) settings.SRankListenChannels |= flag;
            else settings.SRankListenChannels &= ~flag;
            changed = true;
        }
    }

    private static void DrawDcCheckbox(OrchestratorSettings settings, CnDataCenterFlags flag, string label, ref bool changed, bool sameLine)
    {
        if (sameLine) ImGui.SameLine();
        var active = (settings.AllowedCrossDataCenters & flag) != 0;
        if (ImGui.Checkbox($"{label}##dc_{(int)flag}", ref active))
        {
            if (active) settings.AllowedCrossDataCenters |= flag;
            else settings.AllowedCrossDataCenters &= ~flag;
            changed = true;
        }
    }

    private static void DrawCoordChannelCheckbox(OrchestratorSettings settings, ChatChannelFlags flag, string label, ref bool changed, bool sameLine)
    {
        if (sameLine) ImGui.SameLine();
        var active = (settings.ShoutCoordinateChannels & flag) != 0;
        if (ImGui.Checkbox($"{label}##coord_ch_{(int)flag}", ref active))
        {
            if (active) settings.ShoutCoordinateChannels |= flag;
            else settings.ShoutCoordinateChannels &= ~flag;
            changed = true;
        }
    }

    private void DrawShoutCoordAnd7STab(OrchestratorSettings settings, ref bool changed)
    {
        // 1. 7S 与其他 S 怪区分及同服连打不退队逻辑
        ImGui.TextUnformatted("7S（7.0 黄金的遗产）与其他 S 怪分流及同服保队传送策略");
        var acc7 = settings.Accept7SRank;
        if (ImGui.Checkbox("接收 7S（7.0 S/SS 怪）", ref acc7)) { settings.Accept7SRank = acc7; changed = true; }
        ImGui.SameLine();
        var accOther = settings.AcceptOtherSRank;
        if (ImGui.Checkbox("接收其他版本 S 怪（2.0–6.0）", ref accOther)) { settings.AcceptOtherSRank = accOther; changed = true; }
        ImGui.SameLine();
        var prio7 = settings.Prioritize7SOverOtherS;
        if (ImGui.Checkbox("队列中优先 7S", ref prio7)) { settings.Prioritize7SOverOtherS = prio7; changed = true; }
        ImGui.SameLine();
        var prioSameWorld = settings.PrioritizeSameWorldBeforeCrossWorld;
        if (ImGui.Checkbox("本服连打优先于跨服", ref prioSameWorld)) { settings.PrioritizeSameWorldBeforeCrossWorld = prioSameWorld; changed = true; }

        var keepParty = settings.KeepPartyWhenSameWorldHasMoreTargets;
        if (ImGui.Checkbox("同服队列中仍有其他地区恶名精英时不执行退队操作", ref keepParty))
        { settings.KeepPartyWhenSameWorldHasMoreTargets = keepParty; changed = true; }

        var policyIdx = (int)settings.SameWorldKeepPartyPolicy;
        string[] policyNames =
        [
            "同服任意恶名精英均不退队（推荐）",
            "仅同分层连打时不退队（7S→7S 或 其他S→其他S）",
            "仅 7S 连打时不退队",
        ];
        ImGui.SetNextItemWidth(340);
        if (ImGui.Combo("同服保队判定范围", ref policyIdx, policyNames, policyNames.Length))
        { settings.SameWorldKeepPartyPolicy = (SameWorldKeepPartyPolicy)policyIdx; changed = true; }

        ImGui.SameLine();
        ImGui.SetNextItemWidth(140);
        var holdSec = settings.PostCombatHoldPartySeconds;
        if (ImGui.SliderInt("击杀后等喊话宽限(秒)", ref holdSec, 0, 15))
        { settings.PostCombatHoldPartySeconds = holdSec; changed = true; }

        ImGui.SetNextItemWidth(150);
        var advCoords = settings.SameZoneTeleportAdvantageCoords;
        if (ImGui.SliderFloat("同图传送距离优势阈值", ref advCoords, 3f, 20f, "%.1f 格"))
        { settings.SameZoneTeleportAdvantageCoords = advCoords; changed = true; }

        ImGui.Separator();

        // 2. 喊话坐标自动传送与寻路控制（可设置关键词列表）
        var enableRelay = settings.EnableShoutCoordinateRelay;
        if (ImGui.Checkbox("启用喊话坐标自动传送与寻路（根据喊话提及的坐标自动入队、传送与寻路）", ref enableRelay))
        { settings.EnableShoutCoordinateRelay = enableRelay; changed = true; }

        var reqKw = settings.ShoutCoordinateRequireKeyword;
        if (ImGui.Checkbox("要求命中下方已勾选关键词才自动入队", ref reqKw)) { settings.ShoutCoordinateRequireKeyword = reqKw; changed = true; }
        ImGui.SameLine();
        var allowPlain = settings.ShoutCoordinateAllowPlainTextCoords;
        if (ImGui.Checkbox("支持无 <flag> 的纯文本「地区 + 坐标」解析", ref allowPlain)) { settings.ShoutCoordinateAllowPlainTextCoords = allowPlain; changed = true; }

        ImGui.TextUnformatted("监听喊话坐标频道：");
        DrawCoordChannelCheckbox(settings, ChatChannelFlags.Shout, "喊话", ref changed, sameLine: true);
        DrawCoordChannelCheckbox(settings, ChatChannelFlags.Yell, "呼喊", ref changed, sameLine: true);
        DrawCoordChannelCheckbox(settings, ChatChannelFlags.Say, "说话", ref changed, sameLine: true);
        DrawCoordChannelCheckbox(settings, ChatChannelFlags.Party, "小队", ref changed, sameLine: true);
        DrawCoordChannelCheckbox(settings, ChatChannelFlags.CrossLinkShell, "跨服贝", ref changed, sameLine: true);
        DrawCoordChannelCheckbox(settings, ChatChannelFlags.LinkShell, "通讯贝", ref changed, sameLine: true);
        DrawCoordChannelCheckbox(settings, ChatChannelFlags.FreeCompany, "部队", ref changed, sameLine: true);
        DrawCoordChannelCheckbox(settings, ChatChannelFlags.Echo, "默语", ref changed, sameLine: true);

        ImGui.Separator();

        if (ImGui.BeginTable("##ShoutCoordSplitLayout", 2, ImGuiTableFlags.Resizable | ImGuiTableFlags.BordersInnerV))
        {
            ImGui.TableSetupColumn("喊话坐标关键词与排除词", ImGuiTableColumnFlags.WidthStretch, 0.50f);
            ImGui.TableSetupColumn("实时喊话坐标捕获日志", ImGuiTableColumnFlags.WidthStretch, 0.50f);
            ImGui.TableNextRow();

            // 左列：可勾选喊话坐标关键词 + 排除词
            ImGui.TableNextColumn();
            ImGui.TextUnformatted($"喊话坐标关键词（已勾选 {settings.ShoutCoordinateKeywords.Count(k => k.Enabled)}/{settings.ShoutCoordinateKeywords.Count}）");
            if (ImGui.SmallButton("全选中文##cc_cn"))
            {
                foreach (var r in settings.ShoutCoordinateKeywords)
                    if (!r.Category.Contains("英文")) r.Enabled = true;
                changed = true;
            }
            ImGui.SameLine();
            if (ImGui.SmallButton("全选英文##cc_en"))
            {
                foreach (var r in settings.ShoutCoordinateKeywords)
                    if (r.Category.Contains("英文")) r.Enabled = true;
                changed = true;
            }
            ImGui.SameLine();
            if (ImGui.SmallButton("全不选##cc_none"))
            {
                foreach (var r in settings.ShoutCoordinateKeywords) r.Enabled = false;
                changed = true;
            }
            ImGui.SameLine();
            if (ImGui.SmallButton("恢复默认##cc_reset"))
            {
                settings.ShoutCoordinateKeywords = OrchestratorSettings.CreateDefaultShoutCoordinateKeywords();
                settings.ShoutCoordinateExclusionKeywords = OrchestratorSettings.CreateDefaultShoutCoordinateExclusionKeywords();
                changed = true;
            }

            ImGui.SetNextItemWidth(145);
            ImGui.InputText("##NewCoordKw", ref _newCoordKeyword, 64);
            ImGui.SameLine();
            ImGui.Checkbox("整词##NewCoordWW", ref _newCoordWholeWord);
            ImGui.SameLine();
            ImGui.Checkbox("正则##NewCoordRx", ref _newCoordRegex);
            ImGui.SameLine();
            if (ImGui.SmallButton("添加##AddCoordKw") && !string.IsNullOrWhiteSpace(_newCoordKeyword))
            {
                settings.ShoutCoordinateKeywords.Add(new PullKeywordRule(_newCoordKeyword.Trim(), true, "自定义", _newCoordRegex, _newCoordWholeWord));
                _newCoordKeyword = string.Empty;
                changed = true;
            }

            if (ImGui.BeginTable("##CoordKeywordTable", 5, ImGuiTableFlags.Borders | ImGuiTableFlags.RowBg | ImGuiTableFlags.ScrollY, new Vector2(0, 175)))
            {
                ImGui.TableSetupColumn("选", ImGuiTableColumnFlags.WidthFixed, 28);
                ImGui.TableSetupColumn("关键词", ImGuiTableColumnFlags.WidthStretch);
                ImGui.TableSetupColumn("分组", ImGuiTableColumnFlags.WidthFixed, 72);
                ImGui.TableSetupColumn("模式", ImGuiTableColumnFlags.WidthFixed, 46);
                ImGui.TableSetupColumn("删", ImGuiTableColumnFlags.WidthFixed, 28);
                ImGui.TableHeadersRow();

                var delIdx = -1;
                for (var i = 0; i < settings.ShoutCoordinateKeywords.Count; i++)
                {
                    var r = settings.ShoutCoordinateKeywords[i];
                    ImGui.TableNextRow();
                    ImGui.TableNextColumn();
                    var en = r.Enabled;
                    if (ImGui.Checkbox($"##ckw_{i}", ref en)) { r.Enabled = en; changed = true; }
                    ImGui.TableNextColumn();
                    ImGui.TextUnformatted(r.Keyword);
                    ImGui.TableNextColumn();
                    ImGui.TextDisabled(r.Category);
                    ImGui.TableNextColumn();
                    ImGui.TextDisabled(r.UseRegex ? "正则" : (r.WholeWord ? "整词" : "包含"));
                    ImGui.TableNextColumn();
                    if (ImGui.SmallButton($"X##dckw_{i}")) delIdx = i;
                }
                if (delIdx >= 0)
                {
                    settings.ShoutCoordinateKeywords.RemoveAt(delIdx);
                    changed = true;
                }
                ImGui.EndTable();
            }

            ImGui.Spacing();
            ImGui.TextUnformatted($"坐标喊话排除词（已勾选 {settings.ShoutCoordinateExclusionKeywords.Count(k => k.Enabled)}/{settings.ShoutCoordinateExclusionKeywords.Count}）");
            ImGui.SetNextItemWidth(175);
            ImGui.InputText("##NewCoordEx", ref _newCoordExclusion, 64);
            ImGui.SameLine();
            if (ImGui.SmallButton("添加排除词##AddCoordEx") && !string.IsNullOrWhiteSpace(_newCoordExclusion))
            {
                settings.ShoutCoordinateExclusionKeywords.Add(new PullKeywordRule(_newCoordExclusion.Trim(), true, "击杀/收工排除"));
                _newCoordExclusion = string.Empty;
                changed = true;
            }

            if (ImGui.BeginChild("##CoordExScroll", new Vector2(0, 95), true))
            {
                var delEx = -1;
                for (var i = 0; i < settings.ShoutCoordinateExclusionKeywords.Count; i++)
                {
                    var ex = settings.ShoutCoordinateExclusionKeywords[i];
                    var en = ex.Enabled;
                    if (ImGui.Checkbox($"{ex.Keyword}##cex_{i}", ref en)) { ex.Enabled = en; changed = true; }
                    ImGui.SameLine();
                    if (ImGui.SmallButton($"x##dcex_{i}")) delEx = i;
                }
                if (delEx >= 0)
                {
                    settings.ShoutCoordinateExclusionKeywords.RemoveAt(delEx);
                    changed = true;
                }
                ImGui.EndChild();
            }

            // 右列：实时捕获日志与模拟坐标喊话测试
            ImGui.TableNextColumn();
            ImGui.TextUnformatted("喊话坐标解析记录");
            ImGui.SameLine();
            if (ImGui.SmallButton("清空记录##ClearCoordRec"))
                _shoutCoordEvaluator.ClearHistory();

            ImGui.SetNextItemWidth(80);
            ImGui.InputText("##SimCoordSender", ref _simCoordSender, 32);
            ImGui.SameLine();
            ImGui.SetNextItemWidth(185);
            ImGui.InputText("##SimCoordText", ref _simCoordText, 128);
            ImGui.SameLine();
            if (ImGui.SmallButton("模拟坐标喊话"))
            {
                var p = _gameActions.ObservePlayer();
                if (_shoutCoordEvaluator.TryEvaluate(
                    DateTime.UtcNow,
                    ChatChannelFlags.Shout,
                    "喊话(模拟)",
                    _simCoordSender,
                    _simCoordText,
                    hasMapLink: false,
                    linkTerritoryId: 0,
                    linkMapId: 0,
                    linkZoneName: string.Empty,
                    linkCoords: default,
                    beforeLinkText: _simCoordText,
                    afterLinkText: string.Empty,
                    currentWorldId: p.CurrentWorldId,
                    currentWorldName: p.CurrentWorldName,
                    worldNameToId: _gameData.WorldNameToId,
                    resolveMapId: _gameData.GetMapId,
                    settings: settings,
                    out var parsedTarget,
                    out _) && parsedTarget is not null)
                {
                    _queue.TryEnqueue(parsedTarget, DateTime.UtcNow, settings, out _);
                }
            }

            var records = _shoutCoordEvaluator.GetRecentRecordsSnapshot();
            if (ImGui.BeginTable("##ShoutCoordLogTable", 3, ImGuiTableFlags.Borders | ImGuiTableFlags.RowBg | ImGuiTableFlags.ScrollY, new Vector2(0, 290)))
            {
                ImGui.TableSetupColumn("时间", ImGuiTableColumnFlags.WidthFixed, 56);
                ImGui.TableSetupColumn("频道/发送者", ImGuiTableColumnFlags.WidthFixed, 100);
                ImGui.TableSetupColumn("解析与入队结果", ImGuiTableColumnFlags.WidthStretch);
                ImGui.TableHeadersRow();

                for (var i = records.Count - 1; i >= 0; i--)
                {
                    var rec = records[i];
                    ImGui.TableNextRow();
                    ImGui.TableNextColumn();
                    ImGui.TextDisabled(rec.TimestampUtc.ToLocalTime().ToString("HH:mm:ss"));
                    ImGui.TableNextColumn();
                    ImGui.TextUnformatted($"[{rec.ChannelLabel}] {rec.Sender}");
                    ImGui.TableNextColumn();
                    var col = rec.Accepted
                        ? new Vector4(0.30f, 0.92f, 0.48f, 1f)
                        : new Vector4(0.95f, 0.72f, 0.25f, 1f);
                    ImGui.TextColored(col, $"{rec.StatusReason}");
                    ImGui.TextDisabled(rec.Text);
                }

                ImGui.EndTable();
            }

            ImGui.EndTable();
        }
    }

    private static void DrawKeywordListEditor(string label, List<string> list, ref string input, ref bool changed)
    {
        ImGui.TextUnformatted($"{label} ({list.Count})：");
        ImGui.SameLine();
        ImGui.SetNextItemWidth(160);
        ImGui.InputText($"##in_{label}", ref input, 64);
        ImGui.SameLine();
        if (ImGui.SmallButton($"添加##add_{label}") && !string.IsNullOrWhiteSpace(input))
        {
            var trimmed = input.Trim();
            if (!list.Contains(trimmed, StringComparer.OrdinalIgnoreCase))
            {
                list.Add(trimmed);
                changed = true;
            }
            input = string.Empty;
        }

        var removeIdx = -1;
        for (var i = 0; i < list.Count; i++)
        {
            if (i > 0) ImGui.SameLine();
            if (ImGui.SmallButton($"{list[i]} ×##rm_{label}_{i}"))
                removeIdx = i;
        }
        if (removeIdx >= 0)
        {
            list.RemoveAt(removeIdx);
            changed = true;
        }
    }

    private static string ModeLabel(OperationMode mode) => mode switch
    {
        OperationMode.ATrain => "A车模式",
        OperationMode.SRank => "S怪模式",
        _ => "仅监控",
    };

    private static string GetHotkeyLabel(int vk)
    {
        foreach (var (code, label) in HotkeyChoices)
            if (code == vk) return label;
        return $"VK 0x{vk:X2}";
    }
}
