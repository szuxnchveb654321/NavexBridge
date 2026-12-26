using System.Numerics;
using Dalamud.Plugin;
using Dalamud.Plugin.Ipc;
using Dalamud.Plugin.Services;

namespace NavexBridge.Ipc;

// NavigationMode in Navex.Core.Navigation.Enums
public static class NavModes
{
    public const int Hybrid = 0;
    public const int Ground = 1;
    public const int Flight = 2;

    // Walk requests must stay on the ground mesh; flying/hybrid requests let Navex pick.
    public static int ForFly(bool fly) => fly ? Hybrid : Ground;
}

public readonly record struct NavexPlanSnapshot(
    int State,
    int PathStatus,
    int CurrentStep,
    int TotalSteps,
    int CurrentAction,
    Vector3? Destination,
    List<Vector3>? Waypoints)
{
    public static readonly NavexPlanSnapshot Invalid =
        new(0, -1, 0, 0, -1, null, null);

    public IReadOnlyList<Vector3> Points => Waypoints ?? [];
}

/// <summary>
/// Typed, exception-safe client for Navex's own IPC. Every call returns a safe
/// default when Navex is missing, unloaded, or an IPC call misbehaves, so a
/// consumer plugin never receives an exception thrown out of our facade.
/// </summary>
internal sealed class NavexIpc
{
    private readonly IPluginLog _log;
    private readonly ICallGateSubscriber<bool> _isReady;
    private readonly ICallGateSubscriber<bool> _isGroundReady;
    private readonly ICallGateSubscriber<bool> _isFlightReady;
    private readonly ICallGateSubscriber<bool> _isFlightSupported;
    private readonly ICallGateSubscriber<bool> _isBuilding;
    private readonly ICallGateSubscriber<float> _groundProgress;
    private readonly ICallGateSubscriber<float> _flightProgress;
    private readonly ICallGateSubscriber<bool> _reload;
    private readonly ICallGateSubscriber<bool> _rebuild;
    private readonly ICallGateSubscriber<Vector3, Vector3, Vector3?> _groundNearest;
    private readonly ICallGateSubscriber<Vector3, float, bool> _groundContains;
    private readonly ICallGateSubscriber<Vector3, Vector3, bool> _groundConnected;
    private readonly ICallGateSubscriber<Vector3, Vector3, Vector3?> _flightNearest;
    private readonly ICallGateSubscriber<Vector3?> _resolveFlag;
    private readonly ICallGateSubscriber<long> _sessionEpoch;

    private readonly ICallGateSubscriber<Vector3, Vector3, int, float, ulong> _planCreate;
    private readonly ICallGateSubscriber<ulong, bool> _planCancel;
    private readonly ICallGateSubscriber<ulong, (int State, int PathStatus, int CurrentStep, int TotalSteps, int CurrentAction, Vector3? Destination, List<Vector3>? Waypoints)> _planGetInfo;
    private readonly ICallGateSubscriber<ulong, object> _planRelease;

    private readonly ICallGateSubscriber<Vector3, int, float, ulong> _moveTo;
    private readonly ICallGateSubscriber<ulong> _moveCurrentPlanId;
    private readonly ICallGateSubscriber<object> _moveStop;
    private readonly ICallGateSubscriber<bool, object> _moveSetPaused;
    private readonly ICallGateSubscriber<ulong, bool> _moveExecute;

    private long _lastWarnTicks;
    private volatile bool _wasUnavailable;

    public NavexIpc(IDalamudPluginInterface pi, IPluginLog log)
    {
        _log = log;

        _isReady            = pi.GetIpcSubscriber<bool>("Navex.Nav.IsReady");
        _isGroundReady      = pi.GetIpcSubscriber<bool>("Navex.Nav.IsGroundReady");
        _isFlightReady      = pi.GetIpcSubscriber<bool>("Navex.Nav.IsFlightReady");
        _isFlightSupported  = pi.GetIpcSubscriber<bool>("Navex.Nav.IsFlightSupported");
        _isBuilding         = pi.GetIpcSubscriber<bool>("Navex.Nav.IsBuilding");
        _groundProgress     = pi.GetIpcSubscriber<float>("Navex.Nav.GroundProgress");
        _flightProgress     = pi.GetIpcSubscriber<float>("Navex.Nav.FlightProgress");
        _reload             = pi.GetIpcSubscriber<bool>("Navex.Nav.Reload");
        _rebuild            = pi.GetIpcSubscriber<bool>("Navex.Nav.Rebuild");
        _groundNearest      = pi.GetIpcSubscriber<Vector3, Vector3, Vector3?>("Navex.Query.Ground.NearestPoint");
        _groundContains     = pi.GetIpcSubscriber<Vector3, float, bool>("Navex.Query.Ground.Contains");
        _groundConnected    = pi.GetIpcSubscriber<Vector3, Vector3, bool>("Navex.Query.Ground.IsConnected");
        _flightNearest      = pi.GetIpcSubscriber<Vector3, Vector3, Vector3?>("Navex.Query.Flight.NearestPoint");
        _resolveFlag        = pi.GetIpcSubscriber<Vector3?>("Navex.Query.ResolveFlag");
        _sessionEpoch       = pi.GetIpcSubscriber<long>("Navex.Nav.SessionEpoch");

        _planCreate         = pi.GetIpcSubscriber<Vector3, Vector3, int, float, ulong>("Navex.Plan.Create");
        _planCancel         = pi.GetIpcSubscriber<ulong, bool>("Navex.Plan.Cancel");
        _planGetInfo        = pi.GetIpcSubscriber<ulong, (int State, int PathStatus, int CurrentStep, int TotalSteps, int CurrentAction, Vector3? Destination, List<Vector3>? Waypoints)>("Navex.Plan.GetInfo");
        _planRelease        = pi.GetIpcSubscriber<ulong, object>("Navex.Plan.Release");

        _moveTo             = pi.GetIpcSubscriber<Vector3, int, float, ulong>("Navex.Move.To");
        _moveCurrentPlanId  = pi.GetIpcSubscriber<ulong>("Navex.Move.CurrentPlanID");
        _moveStop           = pi.GetIpcSubscriber<object>("Navex.Move.Stop");
        _moveSetPaused      = pi.GetIpcSubscriber<bool, object>("Navex.Move.SetPaused");
        _moveExecute        = pi.GetIpcSubscriber<ulong, bool>("Navex.Move.Execute");
    }

    private void OnFailure(string name, Exception ex)
    {
        var now = Environment.TickCount64;
        var shouldLog = now - Interlocked.Read(ref _lastWarnTicks) > 5000 || !_wasUnavailable;
        if (shouldLog)
        {
            Interlocked.Exchange(ref _lastWarnTicks, now);
            _log.Warning($"[NavexBridge] Navex IPC '{name}' unavailable: {ex.GetType().Name}: {ex.Message}");
        }
        _wasUnavailable = true;
    }

    private void OnSuccess() => _wasUnavailable = false;

    public bool IsAvailable()
    {
        try
        {
            _ = _isReady.InvokeFunc();
            OnSuccess();
            return true;
        }
        catch (Exception ex)
        {
            OnFailure("Nav.IsReady", ex);
            return false;
        }
    }

    public bool IsReady() => Read("Nav.IsReady", () => _isReady.InvokeFunc());
    public bool IsGroundReady() => Read("Nav.IsGroundReady", () => _isGroundReady.InvokeFunc());
    public bool IsFlightReady() => Read("Nav.IsFlightReady", () => _isFlightReady.InvokeFunc());
    public bool IsFlightSupported() => Read("Nav.IsFlightSupported", () => _isFlightSupported.InvokeFunc());
    public bool IsBuilding() => Read("Nav.IsBuilding", () => _isBuilding.InvokeFunc());
    public float GroundProgress() => Read("Nav.GroundProgress", () => _groundProgress.InvokeFunc());
    public float FlightProgress() => Read("Nav.FlightProgress", () => _flightProgress.InvokeFunc());
    public long SessionEpoch() => Read("Nav.SessionEpoch", () => _sessionEpoch.InvokeFunc());

    public bool Reload() => Read("Nav.Reload", () => _reload.InvokeFunc());
    public bool Rebuild() => Read("Nav.Rebuild", () => _rebuild.InvokeFunc());

    public Vector3? GroundNearest(Vector3 p, Vector3 halfExtents) =>
        Read<Vector3?>("Query.Ground.NearestPoint", () => _groundNearest.InvokeFunc(p, halfExtents));

    public bool GroundContains(Vector3 p, float halfExtentY) =>
        Read("Query.Ground.Contains", () => _groundContains.InvokeFunc(p, halfExtentY));

    public bool GroundConnected(Vector3 from, Vector3 to) =>
        Read("Query.Ground.IsConnected", () => _groundConnected.InvokeFunc(from, to));

    public Vector3? FlightNearest(Vector3 p, Vector3 halfExtents) =>
        Read<Vector3?>("Query.Flight.NearestPoint", () => _flightNearest.InvokeFunc(p, halfExtents));

    public Vector3? ResolveFlag() =>
        Read<Vector3?>("Query.ResolveFlag", () => _resolveFlag.InvokeFunc());

    public ulong PlanCreate(Vector3 from, Vector3 to, int mode, float tolerance) =>
        Read("Plan.Create", () => _planCreate.InvokeFunc(from, to, mode, tolerance));

    public bool PlanCancel(ulong id) => Read("Plan.Cancel", () => _planCancel.InvokeFunc(id));

    public void PlanRelease(ulong id) => Write("Plan.Release", () => _planRelease.InvokeAction(id));

    public ulong MoveTo(Vector3 dest, int mode, float tolerance) =>
        Read("Move.To", () => _moveTo.InvokeFunc(dest, mode, tolerance));

    public ulong MoveCurrentPlanId() => Read("Move.CurrentPlanID", () => _moveCurrentPlanId.InvokeFunc());
    public void MoveStop() => Write("Move.Stop", () => _moveStop.InvokeAction());
    public void MoveSetPaused(bool paused) => Write("Move.SetPaused", () => _moveSetPaused.InvokeAction(paused));
    public bool MoveExecute(ulong id) => Read("Move.Execute", () => _moveExecute.InvokeFunc(id));

    public NavexPlanSnapshot PlanGetInfo(ulong id)
    {
        try
        {
            var t = _planGetInfo.InvokeFunc(id);
            OnSuccess();
            return new(t.State, t.PathStatus, t.CurrentStep, t.TotalSteps, t.CurrentAction, t.Destination, t.Waypoints);
        }
        catch (Exception ex)
        {
            OnFailure("Plan.GetInfo", ex);
            return NavexPlanSnapshot.Invalid;
        }
    }

    private T Read<T>(string name, Func<T> call)
    {
        try
        {
            var value = call();
            OnSuccess();
            return value;
        }
        catch (Exception ex)
        {
            OnFailure(name, ex);
            return default!;
        }
    }

    private void Write(string name, Action call)
    {
        try
        {
            call();
            OnSuccess();
        }
        catch (Exception ex)
        {
            OnFailure(name, ex);
        }
    }
}
