using System;
using System.Collections.Generic;
using System.Numerics;
using Dalamud.Plugin;
using Dalamud.Plugin.Ipc;
using Dalamud.Plugin.Services;

namespace HuntOrchestrator.Ipc;

using NavexPlanInfoTuple = ValueTuple<int, int, int, int, int, Vector3?, List<Vector3>>;

/// <summary>
/// AtmoOmen/Navex IPC 适配层（完整对齐 src/Navex/Integration/PluginIPC.cs，统一使用 Navex.* 前缀）。
/// </summary>
public sealed class NavexIpcAdapter
{
    public const int ModeHybrid = 0;
    public const int ModeGround = 1;
    public const int ModeFlight = 2;

    public const int StateInvalid = 0;
    public const int StatePlanning = 1;
    public const int StateReady = 2;
    public const int StateMoving = 3;
    public const int StatePaused = 4;
    public const int StateArrived = 5;
    public const int StateFailed = 6;
    public const int StateUserCanceled = 7;

    private readonly IPluginLog _log;
    private readonly ICallGateSubscriber<long> _sessionEpoch;
    private readonly ICallGateSubscriber<bool> _isReady;
    private readonly ICallGateSubscriber<bool> _isGroundReady;
    private readonly ICallGateSubscriber<bool> _isFlightReady;
    private readonly ICallGateSubscriber<bool> _isFlightSupported;
    private readonly ICallGateSubscriber<bool> _isBuilding;
    private readonly ICallGateSubscriber<float> _groundProgress;
    private readonly ICallGateSubscriber<float> _flightProgress;
    private readonly ICallGateSubscriber<Vector3, Vector3, Vector3?> _groundNearest;
    private readonly ICallGateSubscriber<Vector3, Vector3, Vector3?> _flightNearest;
    private readonly ICallGateSubscriber<Vector2, Vector3?> _resolveWorldXZ;
    private readonly ICallGateSubscriber<Vector3?> _resolveFlag;
    private readonly ICallGateSubscriber<Vector3, Vector3, int, float, ulong> _planCreate;
    private readonly ICallGateSubscriber<ulong, bool> _planCancel;
    private readonly ICallGateSubscriber<ulong, NavexPlanInfoTuple> _planGetInfo;
    private readonly ICallGateSubscriber<ulong, object> _planRelease;
    private readonly ICallGateSubscriber<ulong, bool> _moveExecute;
    private readonly ICallGateSubscriber<Vector3, int, float, ulong> _moveTo;
    private readonly ICallGateSubscriber<ulong> _currentPlanId;
    private readonly ICallGateSubscriber<object> _moveStop;
    private readonly ICallGateSubscriber<bool, object> _moveSetPaused;

    private ulong _ownedPlanId;

    public string LastError { get; private set; } = string.Empty;

    public NavexIpcAdapter(IDalamudPluginInterface pluginInterface, IPluginLog log)
    {
        _log = log;
        _sessionEpoch = pluginInterface.GetIpcSubscriber<long>("Navex.Nav.SessionEpoch");
        _isReady = pluginInterface.GetIpcSubscriber<bool>("Navex.Nav.IsReady");
        _isGroundReady = pluginInterface.GetIpcSubscriber<bool>("Navex.Nav.IsGroundReady");
        _isFlightReady = pluginInterface.GetIpcSubscriber<bool>("Navex.Nav.IsFlightReady");
        _isFlightSupported = pluginInterface.GetIpcSubscriber<bool>("Navex.Nav.IsFlightSupported");
        _isBuilding = pluginInterface.GetIpcSubscriber<bool>("Navex.Nav.IsBuilding");
        _groundProgress = pluginInterface.GetIpcSubscriber<float>("Navex.Nav.GroundProgress");
        _flightProgress = pluginInterface.GetIpcSubscriber<float>("Navex.Nav.FlightProgress");

        _groundNearest = pluginInterface.GetIpcSubscriber<Vector3, Vector3, Vector3?>("Navex.Query.Ground.NearestPoint");
        _flightNearest = pluginInterface.GetIpcSubscriber<Vector3, Vector3, Vector3?>("Navex.Query.Flight.NearestPoint");
        _resolveWorldXZ = pluginInterface.GetIpcSubscriber<Vector2, Vector3?>("Navex.Query.ResolveWorldXZ");
        _resolveFlag = pluginInterface.GetIpcSubscriber<Vector3?>("Navex.Query.ResolveFlag");

        _planCreate = pluginInterface.GetIpcSubscriber<Vector3, Vector3, int, float, ulong>("Navex.Plan.Create");
        _planCancel = pluginInterface.GetIpcSubscriber<ulong, bool>("Navex.Plan.Cancel");
        _planGetInfo = pluginInterface.GetIpcSubscriber<ulong, NavexPlanInfoTuple>("Navex.Plan.GetInfo");
        _planRelease = pluginInterface.GetIpcSubscriber<ulong, object>("Navex.Plan.Release");

        _moveExecute = pluginInterface.GetIpcSubscriber<ulong, bool>("Navex.Move.Execute");
        _moveTo = pluginInterface.GetIpcSubscriber<Vector3, int, float, ulong>("Navex.Move.To");
        _currentPlanId = pluginInterface.GetIpcSubscriber<ulong>("Navex.Move.CurrentPlanID");
        _moveStop = pluginInterface.GetIpcSubscriber<object>("Navex.Move.Stop");
        _moveSetPaused = pluginInterface.GetIpcSubscriber<bool, object>("Navex.Move.SetPaused");
    }

    public bool IsAvailable =>
        _isReady.HasFunction && _moveTo.HasFunction && _moveStop.HasAction && _currentPlanId.HasFunction;

    public bool IsReady => SafeCall(_isReady, false);
    public bool IsGroundReady => SafeCall(_isGroundReady, false);
    public bool IsFlightReady => SafeCall(_isFlightReady, false);
    public bool IsFlightSupported => SafeCall(_isFlightSupported, false);
    public bool IsBuilding => SafeCall(_isBuilding, false);
    public float GroundProgress => SafeCall(_groundProgress, 0f);
    public float FlightProgress => SafeCall(_flightProgress, 0f);
    public long SessionEpoch => SafeCall(_sessionEpoch, 0L);
    public ulong CurrentPlanId => SafeCall(_currentPlanId, 0UL);

    public int OwnedPlanState
    {
        get
        {
            if (_ownedPlanId == 0UL || !_planGetInfo.HasFunction)
                return StateInvalid;
            try { return _planGetInfo.InvokeFunc(_ownedPlanId).Item1; }
            catch { return StateInvalid; }
        }
    }

    /// <summary>
    /// 只要 Navex 正在执行移动（CurrentPlanID != 0）或我们发起的异步规划仍处于 Planning / Ready / Moving 状态，均视为移动中，
    /// 防止 Navex.Move.To 异步计算路径的 100ms~500ms 期间被误判为“提前停止”。
    /// </summary>
    public bool IsMoving
    {
        get
        {
            if (CurrentPlanId != 0UL)
                return true;
            if (_ownedPlanId != 0UL)
            {
                var st = OwnedPlanState;
                if (st is StatePlanning or StateReady or StateMoving)
                    return true;
            }
            return false;
        }
    }

    public Vector3? ResolveWorldXZ(Vector2 xz)
    {
        if (!_resolveWorldXZ.HasFunction) return null;
        try
        {
            var pt = _resolveWorldXZ.InvokeFunc(xz);
            return pt is { } v && IsFinite(v) ? v : null;
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            return null;
        }
    }

    public Vector3? ResolveFlag()
    {
        if (!_resolveFlag.HasFunction) return null;
        try
        {
            var pt = _resolveFlag.InvokeFunc();
            return pt is { } v && IsFinite(v) ? v : null;
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            return null;
        }
    }

    public Vector3? NearestGroundPoint(Vector3 probe, Vector3 halfExtents)
    {
        if (!_groundNearest.HasFunction) return null;
        try
        {
            var pt = _groundNearest.InvokeFunc(probe, halfExtents);
            return pt is { } v && IsFinite(v) ? v : null;
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            return null;
        }
    }

    public Vector3? NearestFlightPoint(Vector3 probe, Vector3 halfExtents)
    {
        if (!_flightNearest.HasFunction) return null;
        try
        {
            var pt = _flightNearest.InvokeFunc(probe, halfExtents);
            return pt is { } v && IsFinite(v) ? v : null;
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            return null;
        }
    }

    public bool TryMoveTo(Vector3 destination, bool fly, float tolerance, out string error)
    {
        error = string.Empty;
        if (!IsAvailable)
        {
            error = "Navex 未安装或 IPC 未注册";
            return false;
        }

        if (!IsReady)
        {
            error = "Navex 导航网格尚未就绪";
            return false;
        }

        if (!IsFinite(destination))
        {
            error = "目标三维坐标无效";
            return false;
        }

        try
        {
            ReleaseOwnedPlanOnly();
            var mode = fly ? ModeHybrid : ModeGround;
            var planId = _moveTo.InvokeFunc(destination, mode, Math.Clamp(tolerance, 0.25f, 15f));
            if (planId == 0UL)
            {
                error = "Navex.Move.To 返回 0（未接受移动请求）";
                return false;
            }

            _ownedPlanId = planId;
            LastError = string.Empty;
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            LastError = ex.Message;
            _log.Warning(ex, "Navex.Move.To 调用失败");
            return false;
        }
    }

    public void Stop()
    {
        try
        {
            if (_moveStop.HasAction)
                _moveStop.InvokeAction();
            ReleaseOwnedPlanOnly();
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            _log.Warning(ex, "Navex.Move.Stop 调用失败");
        }
    }

    public void SetPaused(bool paused)
    {
        try
        {
            if (_moveSetPaused.HasAction)
                _moveSetPaused.InvokeAction(paused);
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
        }
    }

    public string RunHealthCheck()
    {
        if (!IsAvailable)
            return "离线：未检测到 Navex.* IPC 端点";

        return $"在线 | Ready={IsReady} Ground={IsGroundReady}({GroundProgress:P0}) Flight={IsFlightReady}({FlightProgress:P0}) Epoch={SessionEpoch} ActivePlan={CurrentPlanId}";
    }

    private void ReleaseOwnedPlanOnly()
    {
        var oldId = _ownedPlanId;
        _ownedPlanId = 0UL;
        if (oldId != 0UL && _planRelease.HasAction)
        {
            try { _planRelease.InvokeAction(oldId); } catch { /* ignore */ }
        }
    }

    private T SafeCall<T>(ICallGateSubscriber<T> subscriber, T fallback)
    {
        if (!subscriber.HasFunction) return fallback;
        try { return subscriber.InvokeFunc(); }
        catch { return fallback; }
    }

    private static bool IsFinite(Vector3 v) =>
        float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);
}
