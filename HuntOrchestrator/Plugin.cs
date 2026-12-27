using System;
using Dalamud.Game.ClientState.Keys;
using Dalamud.Game.Command;
using Dalamud.Interface.Windowing;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using HuntOrchestrator.Core.Fsm;
using HuntOrchestrator.Core.Gates;
using HuntOrchestrator.Core.Models;
using HuntOrchestrator.Core.Queue;
using HuntOrchestrator.Ipc;
using HuntOrchestrator.Services;
using HuntOrchestrator.Ui;

namespace HuntOrchestrator;

/// <summary>
/// FFXIV 卫月（Dalamud）A/S 级狩猎自动调度总控插件入口。
/// </summary>
public sealed class Plugin : IDalamudPlugin
{
    private const string PrimaryCommand = "/ho";
    private const string AliasCommand = "/huntorchestrator";

    private readonly IDalamudPluginInterface _pluginInterface;
    private readonly ICommandManager _commandManager;
    private readonly IFramework _framework;
    private readonly IKeyState _keyState;
    private readonly IChatGui _chatGui;
    private readonly IPluginLog _log;

    private readonly PluginConfiguration _configuration;
    private readonly WindowSystem _windowSystem = new("HuntOrchestrator");
    private readonly MainWindow _mainWindow;

    private readonly GameDataService _gameData;
    private readonly GameActionService _gameActions;
    private readonly NavexIpcAdapter _navex;
    private readonly AEAssistIpcAdapter _aeAssist;
    private readonly LifestreamIpcAdapter _lifestream;
    private readonly SonarAdapter _sonar;
    private readonly PartyFinderAutomationService _partyFinder;
    private readonly ChatPullGateEvaluator _chatPullGate;
    private readonly ShoutCoordinateRelayEvaluator _shoutCoordEvaluator;
    private readonly PullGateController _pullGateController;
    private readonly TargetQueueManager _targetQueue;
    private readonly HuntOrchestratorFsm _fsm;
    private readonly ChatMonitorService _chatMonitor;
    private readonly SSSpawnMonitorService _ssSpawnMonitor;

    private bool _hotkeyPreviouslyDown;
    private DateTime _nextFsmTickUtc = DateTime.MinValue;
    private DateTime _nextSonarPollUtc = DateTime.MinValue;
    private DateTime _nextDebugBScanUtc = DateTime.MinValue;

    public Plugin(
        IDalamudPluginInterface pluginInterface,
        ICommandManager commandManager,
        IFramework framework,
        IClientState clientState,
        IPlayerState playerState,
        IDataManager dataManager,
        IAetheryteList aetheryteList,
        IObjectTable objectTable,
        IPartyList partyList,
        IPartyFinderGui partyFinderGui,
        ICondition condition,
        ITargetManager targetManager,
        IChatGui chatGui,
        IGameGui gameGui,
        IKeyState keyState,
        IPluginLog log)
    {
        _pluginInterface = pluginInterface;
        _commandManager = commandManager;
        _framework = framework;
        _keyState = keyState;
        _chatGui = chatGui;
        _log = log;

        _configuration = pluginInterface.GetPluginConfig() as PluginConfiguration ?? new PluginConfiguration();
        _configuration.Initialize(pluginInterface);

        _gameData = new GameDataService(dataManager, aetheryteList, log);
        _gameActions = new GameActionService(clientState, playerState, objectTable, partyList, condition, targetManager, _gameData, log);
        _navex = new NavexIpcAdapter(pluginInterface, log);
        _aeAssist = new AEAssistIpcAdapter(pluginInterface, commandManager, log);
        _lifestream = new LifestreamIpcAdapter(pluginInterface, log);
        _sonar = new SonarAdapter(pluginInterface, commandManager, playerState, log);
        _partyFinder = new PartyFinderAutomationService(partyFinderGui, playerState, gameGui, log);

        _chatPullGate = new ChatPullGateEvaluator();
        _shoutCoordEvaluator = new ShoutCoordinateRelayEvaluator();
        _pullGateController = new PullGateController(_chatPullGate);
        _targetQueue = new TargetQueueManager();

        var host = new DalamudOrchestratorHost(_gameData, _gameActions, _partyFinder, _navex, _aeAssist, _lifestream, () => _configuration.Settings);
        _fsm = new HuntOrchestratorFsm(host, _targetQueue, _chatPullGate, _pullGateController);
        _chatMonitor = new ChatMonitorService(
            chatGui, clientState, playerState, _gameData,
            _chatPullGate, _shoutCoordEvaluator, _targetQueue, _fsm, () => _configuration.Settings, log);
        _ssSpawnMonitor = new SSSpawnMonitorService(
            chatGui, clientState, playerState, objectTable,
            _gameData, _gameActions, _targetQueue, () => _configuration.Settings, log);

        _mainWindow = new MainWindow(
            _configuration, _fsm, _targetQueue, _chatPullGate, _shoutCoordEvaluator,
            _navex, _aeAssist, _lifestream, _sonar, _ssSpawnMonitor, _chatMonitor,
            _gameActions, _gameData, _partyFinder);
        _windowSystem.AddWindow(_mainWindow);

        RegisterCommands();
        _pluginInterface.UiBuilder.Draw += DrawUi;
        _pluginInterface.UiBuilder.OpenConfigUi += ToggleMainWindow;
        _pluginInterface.UiBuilder.OpenMainUi += ToggleMainWindow;
        _framework.Update += OnFrameworkUpdate;

        _log.Information("HuntOrchestrator 初始化完成。输入 /ho 打开调度控制台。");
    }

    private void RegisterCommands()
    {
        var info = new CommandInfo(OnCommand)
        {
            HelpMessage = "打开狩猎自动调度面板；支持子命令：/ho start | /ho stop | /ho status",
        };
        _commandManager.AddHandler(PrimaryCommand, info);
        _commandManager.AddHandler(AliasCommand, info);
    }

    private void OnCommand(string command, string args)
    {
        var sub = (args ?? string.Empty).Trim().ToLowerInvariant();
        switch (sub)
        {
            case "stop":
            case "estop":
                _fsm.EmergencyStop(_configuration.Settings, "通过 /ho stop 命令紧急停止");
                _configuration.Save();
                _chatGui.Print("[HuntOrchestrator] 已执行全局紧急停止，释放所有控制权并复位至 Idle。");
                break;

            case "start":
            case "on":
                _configuration.Settings.AutoDispatchEnabled = true;
                _configuration.Save();
                _chatGui.Print($"[HuntOrchestrator] 已启用自动调度（模式：{_configuration.Settings.Mode}）。");
                break;

            case "pause":
            case "off":
                _configuration.Settings.AutoDispatchEnabled = false;
                _configuration.Save();
                _chatGui.Print("[HuntOrchestrator] 已暂停自动出队调度。");
                break;

            case "status":
                _chatGui.Print($"[HuntOrchestrator] 状态={_fsm.State} | 控制权={_fsm.ActiveControlOwner} | 队列={_targetQueue.Count} | {_fsm.StatusSummary}");
                break;

            default:
                ToggleMainWindow();
                break;
        }
    }

    private void OnFrameworkUpdate(IFramework framework)
    {
        try
        {
            var settings = _configuration.Settings;

            // 全局紧急停止热键边沿检测（每帧实时响应）
            var vk = (VirtualKey)settings.EmergencyStopVirtualKey;
            var isDown = vk != VirtualKey.NO_KEY && _keyState[vk];
            if (isDown && !_hotkeyPreviouslyDown)
            {
                _fsm.EmergencyStop(settings, $"触发紧急停止热键 ({vk})");
                _configuration.Save();
                _chatGui.Print($"[HuntOrchestrator] 已触发紧急停止热键 ({vk})，所有子插件控制权已释放。");
            }
            _hotkeyPreviouslyDown = isDown;

            var now = DateTime.UtcNow;

            // 场景 SS 前置/本体生成实时监测（前置静默不操作，本体生成立即入队）
            _ssSpawnMonitor.Tick();

            // 周期轮询国服 Sonar 本地追踪器（仅 S 怪或仅监控模式，间隔 15s；若 S 车跟车头屏蔽后台 Sonar 则跳过入队）
            var suppressSonarForSTrain = settings.Mode == OperationMode.SRank &&
                                         settings.EnableSRankConductorMode &&
                                         settings.SRankConductorSuppressSonarEnqueue;
            if (settings.EnableSonarLiveTracker &&
                !suppressSonarForSTrain &&
                settings.Mode is OperationMode.SRank or OperationMode.MonitorOnly &&
                now >= _nextSonarPollUtc)
            {
                _nextSonarPollUtc = now.AddSeconds(15);
                if (_sonar.TryPollAliveSRanks(_gameData.GetWorldName, _gameData.GetZoneName, _gameData.GetMapId, _gameData.WorldToMapCoords, settings, out var aliveS))
                {
                    var curWorld = _gameActions.ObservePlayer().CurrentWorldId;
                    foreach (var s in aliveS)
                        _targetQueue.TryEnqueue(s, now, settings, out _, curWorld);
                }
            }

            // 调试选项：自动扫描视野内地图 B 怪并以 S 怪身份入队，方便在本地安全测试 S 怪完整流程
            if (settings.DebugTreatBRankAsSRank &&
                settings.DebugAutoEnqueueVisibleBRanks &&
                settings.Mode is OperationMode.SRank or OperationMode.MonitorOnly &&
                now >= _nextDebugBScanUtc)
            {
                _nextDebugBScanUtc = now.AddSeconds(2);
                var curWorld = _gameActions.ObservePlayer().CurrentWorldId;
                foreach (var bAsS in _gameActions.ScanVisibleBRanksAsSRankTargets())
                    _targetQueue.TryEnqueue(bAsS, now, settings, out _, curWorld);
            }

            // 以 10Hz 节奏驱动状态机 Tick，兼顾响应速度与极低 CPU 开销
            if (now >= _nextFsmTickUtc)
            {
                _nextFsmTickUtc = now.AddMilliseconds(100);
                _fsm.Tick(settings);
            }
        }
        catch (Exception ex)
        {
            _log.Error(ex, "HuntOrchestrator 主循环发生未预期异常，触发安全复位");
            _fsm.EmergencyStop(_configuration.Settings, $"主循环异常保护：{ex.Message}");
        }
    }

    private void DrawUi() => _windowSystem.Draw();

    private void ToggleMainWindow() => _mainWindow.Toggle();

    public void Dispose()
    {
        _framework.Update -= OnFrameworkUpdate;
        _pluginInterface.UiBuilder.Draw -= DrawUi;
        _pluginInterface.UiBuilder.OpenConfigUi -= ToggleMainWindow;
        _pluginInterface.UiBuilder.OpenMainUi -= ToggleMainWindow;

        _commandManager.RemoveHandler(PrimaryCommand);
        _commandManager.RemoveHandler(AliasCommand);

        // 卸载时强制释放所有外部插件控制权
        _fsm.EmergencyStop(_configuration.Settings, "插件卸载清理");

        _ssSpawnMonitor.Dispose();
        _chatMonitor.Dispose();
        _partyFinder.Dispose();
        _windowSystem.RemoveAllWindows();
    }
}
