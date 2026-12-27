using System;
using Dalamud.Plugin;
using Dalamud.Plugin.Ipc;
using Dalamud.Plugin.Services;

namespace HuntOrchestrator.Ipc;

/// <summary>
/// NightmareXIV/Lifestream IPC 适配层（完整对齐 Lifestream/IPC/IPCProvider.cs）。
/// </summary>
public sealed class LifestreamIpcAdapter
{
    private readonly IPluginLog _log;
    private readonly ICallGateSubscriber<bool> _isBusy;
    private readonly ICallGateSubscriber<object> _abort;
    private readonly ICallGateSubscriber<uint, byte, bool> _teleport;
    private readonly ICallGateSubscriber<string, bool> _changeWorld;
    private readonly ICallGateSubscriber<uint, bool> _changeWorldById;
    private readonly ICallGateSubscriber<string, bool> _canVisitSameDc;
    private readonly ICallGateSubscriber<string, bool> _canVisitCrossDc;
    private readonly ICallGateSubscriber<bool> _canChangeInstance;
    private readonly ICallGateSubscriber<int> _getNumberOfInstances;
    private readonly ICallGateSubscriber<int, object> _changeInstance;
    private readonly ICallGateSubscriber<int> _getCurrentInstance;
    private readonly ICallGateSubscriber<string, object> _executeCommand;

    private bool _ownsBusyQueue;

    public string LastError { get; private set; } = string.Empty;

    public LifestreamIpcAdapter(IDalamudPluginInterface pluginInterface, IPluginLog log)
    {
        _log = log;
        _isBusy = pluginInterface.GetIpcSubscriber<bool>("Lifestream.IsBusy");
        _abort = pluginInterface.GetIpcSubscriber<object>("Lifestream.Abort");
        _teleport = pluginInterface.GetIpcSubscriber<uint, byte, bool>("Lifestream.Teleport");
        _changeWorld = pluginInterface.GetIpcSubscriber<string, bool>("Lifestream.ChangeWorld");
        _changeWorldById = pluginInterface.GetIpcSubscriber<uint, bool>("Lifestream.ChangeWorldById");
        _canVisitSameDc = pluginInterface.GetIpcSubscriber<string, bool>("Lifestream.CanVisitSameDC");
        _canVisitCrossDc = pluginInterface.GetIpcSubscriber<string, bool>("Lifestream.CanVisitCrossDC");
        _canChangeInstance = pluginInterface.GetIpcSubscriber<bool>("Lifestream.CanChangeInstance");
        _getNumberOfInstances = pluginInterface.GetIpcSubscriber<int>("Lifestream.GetNumberOfInstances");
        _changeInstance = pluginInterface.GetIpcSubscriber<int, object>("Lifestream.ChangeInstance");
        _getCurrentInstance = pluginInterface.GetIpcSubscriber<int>("Lifestream.GetCurrentInstance");
        _executeCommand = pluginInterface.GetIpcSubscriber<string, object>("Lifestream.ExecuteCommand");
    }

    public bool IsAvailable =>
        _isBusy.HasFunction && (_teleport.HasFunction || _changeWorld.HasFunction || _changeWorldById.HasFunction);

    public bool IsBusy
    {
        get
        {
            if (!_isBusy.HasFunction) return false;
            try
            {
                var busy = _isBusy.InvokeFunc();
                if (!busy) _ownsBusyQueue = false;
                return busy;
            }
            catch
            {
                return false;
            }
        }
    }

    public bool CanChangeInstance => SafeCall(_canChangeInstance, false);
    public int NumberOfInstances => SafeCall(_getNumberOfInstances, 0);
    public int CurrentInstance => SafeCall(_getCurrentInstance, 0);

    public bool TryChangeWorld(uint worldId, string worldName, bool allowCrossDataCenter, out string error)
    {
        error = string.Empty;
        if (!IsAvailable)
        {
            error = "Lifestream IPC 不可用";
            return false;
        }

        if (IsBusy)
        {
            error = "Lifestream 当前正忙";
            return false;
        }

        try
        {
            var resolvedName = worldName;
            if (string.IsNullOrWhiteSpace(resolvedName) && worldId != 0 &&
                Core.Parsing.CnWorldCatalog.TryGetById(worldId, out var cnWorld))
            {
                resolvedName = cnWorld.WorldName;
            }

            var canFallbackExecuteCommand = allowCrossDataCenter &&
                                            !string.IsNullOrWhiteSpace(resolvedName) &&
                                            (Core.Parsing.CnWorldCatalog.IsCnWorldId(worldId) || Core.Parsing.CnWorldCatalog.IsCnWorldName(resolvedName)) &&
                                            _executeCommand.HasAction;

            if (_canVisitSameDc.HasFunction && !string.IsNullOrWhiteSpace(resolvedName))
            {
                var sameDc = _canVisitSameDc.InvokeFunc(resolvedName);
                var crossDc = _canVisitCrossDc.HasFunction && _canVisitCrossDc.InvokeFunc(resolvedName);

                if (!sameDc && !allowCrossDataCenter)
                {
                    error = crossDc
                        ? $"已拦截跨大区传送请求 [{resolvedName}]（仅允许同大区跨服，可在设置中显式开启跨大区）"
                        : $"Lifestream 报告无法同大区访问 [{resolvedName}]";
                    LastError = error;
                    return false;
                }

                if (!sameDc && !crossDc && !canFallbackExecuteCommand)
                {
                    error = $"Lifestream 报告无法访问 [{resolvedName}]";
                    LastError = error;
                    return false;
                }
            }

            var accepted = false;
            if (worldId != 0 && _changeWorldById.HasFunction)
                accepted = _changeWorldById.InvokeFunc(worldId);

            if (!accepted && !string.IsNullOrWhiteSpace(resolvedName) && _changeWorld.HasFunction)
                accepted = _changeWorld.InvokeFunc(resolvedName);

            // 兼容国服部分 Lifestream 分支：若 ChangeWorldById/ChangeWorld 未识别跨大区，直接回退 ExecuteCommand("/li <服务器名>")
            if (!accepted && canFallbackExecuteCommand)
            {
                _executeCommand.InvokeAction(resolvedName);
                accepted = true;
            }

            if (!accepted)
            {
                error = $"Lifestream 未接受跨服/跨大区请求 [{resolvedName}]";
                LastError = error;
                return false;
            }

            _ownsBusyQueue = true;
            LastError = string.Empty;
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            LastError = ex.Message;
            _log.Warning(ex, "Lifestream 跨服调用异常");
            return false;
        }
    }

    public bool TryTeleportAetheryte(uint aetheryteId, byte subIndex, out string error)
    {
        error = string.Empty;
        if (!_teleport.HasFunction)
        {
            error = "Lifestream.Teleport IPC 不可用";
            return false;
        }

        if (IsBusy)
        {
            error = "Lifestream 当前正忙";
            return false;
        }

        try
        {
            var ok = _teleport.InvokeFunc(aetheryteId, subIndex);
            if (!ok)
            {
                error = $"Lifestream.Teleport({aetheryteId}) 返回 false";
                return false;
            }

            _ownsBusyQueue = IsBusy;
            LastError = string.Empty;
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            LastError = ex.Message;
            _log.Warning(ex, "Lifestream.Teleport 调用异常");
            return false;
        }
    }

    public bool TryChangeInstance(uint instance, out string error)
    {
        error = string.Empty;
        if (instance == 0)
        {
            error = "目标分线为 0";
            return false;
        }

        if (!_changeInstance.HasAction)
        {
            error = "Lifestream.ChangeInstance IPC 不可用";
            return false;
        }

        if (IsBusy)
        {
            error = "Lifestream 当前正忙";
            return false;
        }

        try
        {
            var total = NumberOfInstances;
            if (total > 0 && instance > total)
            {
                error = $"当前地图仅有 {total} 条分线，无法切换至 {instance} 线";
                return false;
            }

            _changeInstance.InvokeAction((int)instance);
            _ownsBusyQueue = true;
            LastError = string.Empty;
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            LastError = ex.Message;
            _log.Warning(ex, "Lifestream.ChangeInstance 调用异常");
            return false;
        }
    }

    public void ExecuteCommand(string arguments)
    {
        if (!_executeCommand.HasAction) return;
        try { _executeCommand.InvokeAction(arguments); }
        catch (Exception ex) { LastError = ex.Message; }
    }

    public void AbortOwned()
    {
        if (!_ownsBusyQueue) return;
        _ownsBusyQueue = false;
        try
        {
            if (_isBusy.HasFunction && _isBusy.InvokeFunc() && _abort.HasAction)
                _abort.InvokeAction();
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            _log.Warning(ex, "Lifestream.Abort 调用异常");
        }
    }

    public string RunHealthCheck()
    {
        if (!IsAvailable)
            return "离线：未检测到 Lifestream.* IPC 端点";

        return $"在线 | Busy={IsBusy} CanChangeInstance={CanChangeInstance} Instances={NumberOfInstances} CurrentInst={CurrentInstance}";
    }

    private T SafeCall<T>(ICallGateSubscriber<T> subscriber, T fallback)
    {
        if (!subscriber.HasFunction) return fallback;
        try { return subscriber.InvokeFunc(); }
        catch { return fallback; }
    }
}
