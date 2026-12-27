using System;
using System.Linq;
using Dalamud.Plugin;
using Dalamud.Plugin.Ipc;
using Dalamud.Plugin.Services;
using HuntOrchestrator.Core.Models;

namespace HuntOrchestrator.Ipc;

/// <summary>
/// AEAssist 4 适配层（完整对齐 AEAssistDev/AEAssist 源码中的 CombatRoutineIpcProvider.cs 与 HostCommandService.cs）：
/// - IPC 端点：AEAssist4.AutorotationActive / TriggerNoCasting / EndNoCasting / GetDesiredPositional / TriggerFaceAway / EndFaceAway
/// - 命令端点：/ae start、/ae stop、/ae target on|off、/ae trust on|off
/// </summary>
public sealed class AEAssistIpcAdapter
{
    private const string AutorotationActiveChannel = "AEAssist4.AutorotationActive";
    private const string GetDesiredPositionalChannel = "AEAssist4.GetDesiredPositional";
    private const string TriggerNoCastingChannel = "AEAssist4.TriggerNoCasting";
    private const string EndNoCastingChannel = "AEAssist4.EndNoCasting";
    private const string TriggerFaceAwayChannel = "AEAssist4.TriggerFaceAway";
    private const string EndFaceAwayChannel = "AEAssist4.EndFaceAway";

    private readonly IDalamudPluginInterface _pluginInterface;
    private readonly ICommandManager _commandManager;
    private readonly IPluginLog _log;

    private readonly ICallGateSubscriber<bool> _autorotationActive;
    private readonly ICallGateSubscriber<byte> _getDesiredPositional;
    private readonly ICallGateSubscriber<float, object?> _triggerNoCasting;
    private readonly ICallGateSubscriber<object?> _endNoCasting;
    private readonly ICallGateSubscriber<float, object?> _triggerFaceAway;
    private readonly ICallGateSubscriber<object?> _endFaceAway;

    public string LastError { get; private set; } = string.Empty;

    public AEAssistIpcAdapter(
        IDalamudPluginInterface pluginInterface,
        ICommandManager commandManager,
        IPluginLog log)
    {
        _pluginInterface = pluginInterface;
        _commandManager = commandManager;
        _log = log;

        _autorotationActive = pluginInterface.GetIpcSubscriber<bool>(AutorotationActiveChannel);
        _getDesiredPositional = pluginInterface.GetIpcSubscriber<byte>(GetDesiredPositionalChannel);
        _triggerNoCasting = pluginInterface.GetIpcSubscriber<float, object?>(TriggerNoCastingChannel);
        _endNoCasting = pluginInterface.GetIpcSubscriber<object?>(EndNoCastingChannel);
        _triggerFaceAway = pluginInterface.GetIpcSubscriber<float, object?>(TriggerFaceAwayChannel);
        _endFaceAway = pluginInterface.GetIpcSubscriber<object?>(EndFaceAwayChannel);
    }

    public bool HasIpcEndpoints =>
        _autorotationActive.HasFunction || _triggerNoCasting.HasAction || _endNoCasting.HasAction;

    public bool HasSlashCommand =>
        _commandManager.Commands.ContainsKey("/ae");

    public bool IsPluginLoaded =>
        _pluginInterface.InstalledPlugins.Any(p =>
            p.IsLoaded &&
            (p.InternalName.Equals("AEAssist4", StringComparison.OrdinalIgnoreCase) ||
             p.InternalName.Equals("AEAssist", StringComparison.OrdinalIgnoreCase)));

    public bool IsAvailable => HasIpcEndpoints || HasSlashCommand || IsPluginLoaded;

    public bool IsAutorotationActive
    {
        get
        {
            if (!_autorotationActive.HasFunction)
                return false;
            try { return _autorotationActive.InvokeFunc(); }
            catch { return false; }
        }
    }

    public byte DesiredPositional
    {
        get
        {
            if (!_getDesiredPositional.HasFunction)
                return 0;
            try { return _getDesiredPositional.InvokeFunc(); }
            catch { return 0; }
        }
    }

    /// <summary>
    /// 激活 AEAssist 4 自动战斗循环（先通过 IPC 解除停手锁，再执行 /ae start 与可选选项）。
    /// </summary>
    public bool TryEnableCombat(OrchestratorSettings settings, out string error)
    {
        error = string.Empty;
        if (!IsAvailable)
        {
            error = "未检测到 AEAssist 4 插件或其 /ae 命令与 IPC 接口";
            return false;
        }

        try
        {
            if (_endNoCasting.HasAction)
                _endNoCasting.InvokeAction();
            if (_endFaceAway.HasAction)
                _endFaceAway.InvokeAction();

            if (HasSlashCommand)
            {
                // 野外狩猎默认显式关闭 AEAssist 4 自动选敌，防止选敌器持续把目标切到旁边的 FATE 或最近小怪！
                _commandManager.ProcessCommand(settings.EnableAEAssistAutoTarget ? "/ae target on" : "/ae target off");

                if (settings.EnableAEAssistMechanicsAvoidance)
                    _commandManager.ProcessCommand("/ae trust on");

                _commandManager.ProcessCommand("/ae start");
            }
            else
            {
                error = "未找到 /ae 命令处理器，无法启动自动循环";
                return false;
            }

            LastError = string.Empty;
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            LastError = ex.Message;
            _log.Warning(ex, "启动 AEAssist 4 战斗托管失败");
            return false;
        }
    }

    /// <summary>
    /// 立即关闭 AEAssist 4 自动战斗与走位：先用 AEAssist4.TriggerNoCasting 零帧阻断读条/输出，再执行 /ae stop。
    /// </summary>
    public void DisableCombat(OrchestratorSettings settings, bool useNoCastingLock)
    {
        try
        {
            if (useNoCastingLock && _triggerNoCasting.HasAction)
                _triggerNoCasting.InvokeAction(2.0f);

            if (HasSlashCommand)
            {
                _commandManager.ProcessCommand("/ae stop");
                if (settings.EnableAEAssistMechanicsAvoidance)
                    _commandManager.ProcessCommand("/ae trust off");
            }
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            _log.Warning(ex, "关闭 AEAssist 4 战斗托管时发生异常");
        }
    }

    public void TriggerNoCasting(float seconds)
    {
        try
        {
            if (_triggerNoCasting.HasAction)
                _triggerNoCasting.InvokeAction(Math.Clamp(seconds, 0.1f, 30f));
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
        }
    }

    public void EndNoCasting()
    {
        try
        {
            if (_endNoCasting.HasAction)
                _endNoCasting.InvokeAction();
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
        }
    }

    public string RunHealthCheck()
    {
        if (!IsAvailable)
            return "离线：未检测到 AEAssist 4（IPC 与 /ae 命令均不可用）";

        return $"在线 | IPC={HasIpcEndpoints} /ae={HasSlashCommand} AutorotationActive={IsAutorotationActive} Positional={DesiredPositional}";
    }
}
