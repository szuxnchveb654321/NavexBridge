using System.Numerics;
using Dalamud.Plugin;
using Dalamud.Plugin.Ipc;
using NavexBridge.Ipc;

namespace NavexBridge;

/// <summary>
/// Optional Ariadne.* surface for consumers written against Ariadne rather than
/// vnavmesh. Covers the pathfinding / basic movement gates; the Ariadne-specific
/// extras (steering, interact-until-arrive, teleport legs, reachable-cell maps,
/// avoidance) are intentionally not advertised. Never load this next to Ariadne.
/// </summary>
internal sealed class AriadneFacade : IDisposable
{
    private const string Prefix = "Ariadne.";
    private const int PlanStatePlanning = 1;

    private readonly IDalamudPluginInterface _pi;
    private readonly PlanService _plans;
    private readonly MoveService _moves;
    private readonly NavexIpc _navex;
    private readonly BridgeConfig _config;
    private readonly Action _save;
    private readonly Func<bool> _vnavmeshActive;
    private readonly List<Action> _register = [];
    private readonly List<Action> _unregister = [];
    private readonly ICallGateSubscriber<bool> _ownershipProbe;
    private bool _probeHit;

    private long _simpleMovePlanId;
    private volatile bool _movementAllowed = true;

    public AriadneFacade(
        IDalamudPluginInterface pi,
        PlanService plans,
        MoveService moves,
        NavexIpc navex,
        BridgeConfig config,
        Action save,
        Func<bool> vnavmeshActive)
    {
        _pi = pi;
        _plans = plans;
        _moves = moves;
        _navex = navex;
        _config = config;
        _save = save;
        _vnavmeshActive = vnavmeshActive;
        _ownershipProbe = pi.GetIpcSubscriber<bool>(Prefix + "ServesVnavmesh");

        Reg("IsConnected", () => _navex.IsAvailable());
        Reg("ServesVnavmesh", () => { _probeHit = true; return _vnavmeshActive(); });
        Reg("CurrentCacheKey", () =>
        {
            var epoch = _navex.SessionEpoch();
            return epoch == 0 ? "" : epoch.ToString();
        });
        Reg("ZoneStatus", () => _navex.IsGroundReady() ? 2 : 0); // 2 = LocalCurrent equivalent (mesh in hand)
        Reg("RequestMesh", () => Task.FromResult(""));
        Reg("SeedVnavCache", () => Task.FromResult(false));
        Reg("CaptureZone", () => Task.FromResult(_navex.Rebuild()));
        Reg("FindPath", (Vector3 from, Vector3 to, bool fly) =>
            _plans.PlanAsync(from, to, NavModes.ForFly(fly), 0f));
        Reg("ReportTraversal", (Vector3 from, Vector3 to, string mode, bool success) => Task.FromResult(false));

        Reg("Nav.IsReady", () => _navex.IsGroundReady());
        Reg("Nav.BuildProgress", () => _navex.GroundProgress());
        Reg("Nav.Pathfind", (Vector3 from, Vector3 to, bool fly) =>
            _plans.PlanAsync(from, to, NavModes.ForFly(fly), 0f));
        Reg("Nav.PathfindWithTolerance", (Vector3 from, Vector3 to, bool fly, float tolerance) =>
            _plans.PlanAsync(from, to, NavModes.ForFly(fly), tolerance));
        Reg("Nav.PathfindAvoid", (Vector3 from, Vector3 to, bool fly, Vector3 avoidCenter, float avoidRadius) =>
            _plans.PlanAsync(from, to, NavModes.ForFly(fly), 0f)); // avoid sphere ignored
        Reg("Nav.PathfindDetailed", (Vector3 from, Vector3 to, bool fly) => DetailedAsync(from, to, fly));
        Reg("Nav.PathfindInProgress", () => _plans.PendingCount > 0);
        Reg("Nav.PathfindNumQueued", () => Math.Max(0, _plans.PendingCount - 1));
        Reg("Nav.BuildBitmap", (List<Vector3> starts, string filename, float pixelSize) => Task.FromResult(""));
        Reg("Nav.BuildBitmapBounded", (List<Vector3> starts, string filename, float pixelSize, Vector3[] bounds) => Task.FromResult(""));

        // Ariadne's own Query.Mesh argument order is (p, xz, y).
        Reg("Query.Mesh.NearestPoint", (Vector3 p, float halfExtentXZ, float halfExtentY) =>
            Task.FromResult(_navex.GroundNearest(p, Extents(halfExtentXZ, halfExtentY))));
        Reg("Query.Mesh.NearestPointReachable", (Vector3 p, float halfExtentXZ, float halfExtentY) =>
            Task.FromResult(_navex.GroundNearest(p, Extents(halfExtentXZ, halfExtentY))));
        Reg("Query.Mesh.IsPointOnMesh", (Vector3 p, float halfExtentY, bool allowUnreachable) =>
            Task.FromResult(_navex.GroundContains(p, MathF.Abs(halfExtentY))));
        Reg("Query.Mesh.PointOnFloor", (Vector3 p, float halfExtentXZ, bool allowUnreachable) =>
            Task.FromResult(PointOnFloor(p, halfExtentXZ, allowUnreachable)));
        Reg("Query.Mesh.FlagToPoint", () => _navex.ResolveFlag());

        RegAction("Path.MoveTo", (List<Vector3> waypoints, bool fly) => StartWaypointMove(waypoints, fly, 0f));
        RegAction("Path.MoveToWithTolerance", (List<Vector3> waypoints, bool fly, float tolerance) =>
            StartWaypointMove(waypoints, fly, tolerance));
        RegAction("Path.Stop", () =>
        {
            Interlocked.Exchange(ref _simpleMovePlanId, 0);
            _moves.Stop();
        });
        Reg("Path.IsRunning", () => _moves.IsRunning());
        Reg("Path.NumWaypoints", () => _moves.CurrentInfo().Points.Count);
        Reg("Path.GetTolerance", () => _config.Tolerance);
        RegAction("Path.SetTolerance", (float v) => { _config.Tolerance = v; _save(); });
        Reg("Path.GetMovementAllowed", () => _movementAllowed);
        RegAction("Path.SetMovementAllowed", (bool v) =>
        {
            _movementAllowed = v;
            _moves.SetPaused(!v);
        });
        Reg("Path.StallCount", () => 0); // Navex handles stalls internally; no public counter

        Reg("SimpleMove.PathfindAndMoveTo", (Vector3 dest, bool fly) => StartSimpleMove(dest, fly, 0f));
        Reg("SimpleMove.PathfindAndMoveCloseTo", (Vector3 dest, bool fly, float range) =>
            StartSimpleMove(dest, fly, range > 0f ? range : 0f));
        Reg("SimpleMove.PathfindInProgress", () =>
        {
            var id = (ulong)Interlocked.Read(ref _simpleMovePlanId);
            return id != 0 && _moves.Info(id).State == PlanStatePlanning;
        });
        RegisterAll();
    }

    private void StartWaypointMove(List<Vector3> waypoints, bool fly, float tolerance)
    {
        if (waypoints is not { Count: > 0 })
            return;
        var dest = waypoints[^1];
        if (!PlanService.IsFinite(dest))
            return;
        Interlocked.Exchange(ref _simpleMovePlanId, 0);
        _movementAllowed = true;
        _moves.MoveTo(dest, NavModes.ForFly(fly), tolerance > 0f ? tolerance : DefaultTolerance());
    }

    private bool StartSimpleMove(Vector3 dest, bool fly, float tolerance)
    {
        if (!PlanService.IsFinite(dest))
            return false;
        Interlocked.Exchange(ref _simpleMovePlanId, 0);
        _movementAllowed = true;
        var id = _moves.MoveTo(dest, NavModes.ForFly(fly), tolerance > 0f ? tolerance : DefaultTolerance());
        if (id == 0)
            return false;
        Interlocked.Exchange(ref _simpleMovePlanId, (long)id);
        return true;
    }

    private float DefaultTolerance() => _config.Tolerance > 0f ? _config.Tolerance : 0.25f;

    private Vector3? PointOnFloor(Vector3 p, float halfExtentXZ, bool allowUnlandable)
    {
        var xz = MathF.Abs(halfExtentXZ);
        var onGround = _navex.GroundNearest(p, new Vector3(xz, 4f, xz));
        if (onGround is not null || !allowUnlandable)
            return onGround;
        return _navex.FlightNearest(p, new Vector3(xz, 4f, xz));
    }

    private static Vector3 Extents(float xz, float y) =>
        new(MathF.Abs(xz), MathF.Abs(y), MathF.Abs(xz));

    private async Task<(string Result, List<Vector3> Waypoints, Vector3? Nearest, bool Partial)> DetailedAsync(
        Vector3 from, Vector3 to, bool fly)
    {
        List<Vector3> waypoints;
        try
        {
            waypoints = await _plans.PlanAsync(from, to, NavModes.ForFly(fly), 0f).ConfigureAwait(false);
        }
        catch
        {
            waypoints = [];
        }

        if (waypoints.Count == 0)
            return ("no path", waypoints, (Vector3?)null, false);

        var last = waypoints[^1];
        var partial = Vector3.Distance(last, to) > 0.5f;
        return (partial ? "partial" : "ok", waypoints, (Vector3?)last, partial);
    }

    private void Reg<TRet>(string name, Func<TRet> func)
    {
        var p = _pi.GetIpcProvider<TRet>(Prefix + name);
        _register.Add(() => p.RegisterFunc(func));
        _unregister.Add(p.UnregisterFunc);
    }

    private void Reg<TRet, T1>(string name, Func<T1, TRet> func)
    {
        var p = _pi.GetIpcProvider<T1, TRet>(Prefix + name);
        _register.Add(() => p.RegisterFunc(func));
        _unregister.Add(p.UnregisterFunc);
    }

    private void Reg<TRet, T1, T2>(string name, Func<T1, T2, TRet> func)
    {
        var p = _pi.GetIpcProvider<T1, T2, TRet>(Prefix + name);
        _register.Add(() => p.RegisterFunc(func));
        _unregister.Add(p.UnregisterFunc);
    }

    private void Reg<TRet, T1, T2, T3>(string name, Func<T1, T2, T3, TRet> func)
    {
        var p = _pi.GetIpcProvider<T1, T2, T3, TRet>(Prefix + name);
        _register.Add(() => p.RegisterFunc(func));
        _unregister.Add(p.UnregisterFunc);
    }

    private void Reg<TRet, T1, T2, T3, T4>(string name, Func<T1, T2, T3, T4, TRet> func)
    {
        var p = _pi.GetIpcProvider<T1, T2, T3, T4, TRet>(Prefix + name);
        _register.Add(() => p.RegisterFunc(func));
        _unregister.Add(p.UnregisterFunc);
    }

    private void Reg<TRet, T1, T2, T3, T4, T5>(string name, Func<T1, T2, T3, T4, T5, TRet> func)
    {
        var p = _pi.GetIpcProvider<T1, T2, T3, T4, T5, TRet>(Prefix + name);
        _register.Add(() => p.RegisterFunc(func));
        _unregister.Add(p.UnregisterFunc);
    }

    private void RegAction(string name, Action func)
    {
        var p = _pi.GetIpcProvider<object>(Prefix + name);
        _register.Add(() => p.RegisterAction(func));
        _unregister.Add(p.UnregisterAction);
    }

    private void RegAction<T1>(string name, Action<T1> func)
    {
        var p = _pi.GetIpcProvider<T1, object>(Prefix + name);
        _register.Add(() => p.RegisterAction(func));
        _unregister.Add(p.UnregisterAction);
    }

    private void RegAction<T1, T2>(string name, Action<T1, T2> func)
    {
        var p = _pi.GetIpcProvider<T1, T2, object>(Prefix + name);
        _register.Add(() => p.RegisterAction(func));
        _unregister.Add(p.UnregisterAction);
    }

    private void RegAction<T1, T2, T3>(string name, Action<T1, T2, T3> func)
    {
        var p = _pi.GetIpcProvider<T1, T2, T3, object>(Prefix + name);
        _register.Add(() => p.RegisterAction(func));
        _unregister.Add(p.UnregisterAction);
    }

    /// <summary>Re-asserts our registrations after another provider cleared or overwrote a slot.</summary>
    public bool EnsureOwned()
    {
        if (ProbeOwnership())
            return false;
        RegisterAll();
        return true;
    }

    private void RegisterAll()
    {
        foreach (var register in _register)
            register();
    }

    private bool ProbeOwnership()
    {
        _probeHit = false;
        try { _ownershipProbe.InvokeFunc(); }
        catch { }
        return _probeHit;
    }

    public void Dispose()
    {
        if (ProbeOwnership())
        {
            for (var i = _unregister.Count - 1; i >= 0; i--)
                _unregister[i]();
        }
        _unregister.Clear();
        _register.Clear();
    }
}
