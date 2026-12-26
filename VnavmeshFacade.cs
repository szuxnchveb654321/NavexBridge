using System.Numerics;
using Dalamud.Plugin;
using Dalamud.Plugin.Ipc;
using NavexBridge.Ipc;

namespace NavexBridge;

/// <summary>
/// Serves the vnavmesh.* IPC surface on top of Navex. Existing plugins keep calling
/// vnavmesh.* unchanged; there is no need to load vnavmesh itself.
/// </summary>
internal sealed class VnavmeshFacade : IDisposable
{
    private const string Prefix = "vnavmesh.";
    private const int PlanStatePlanning = 1;

    private readonly IDalamudPluginInterface _pi;
    private readonly PlanService _plans;
    private readonly MoveService _moves;
    private readonly NavexIpc _navex;
    private readonly BridgeConfig _config;
    private readonly Action _save;
    private readonly List<Action> _register = [];
    private readonly List<Action> _unregister = [];
    private readonly ICallGateSubscriber<bool> _ownershipProbe;
    private bool _probeHit;

    private long _simpleMovePlanId;
    private volatile bool _movementAllowed = true;

    public VnavmeshFacade(
        IDalamudPluginInterface pi,
        PlanService plans,
        MoveService moves,
        NavexIpc navex,
        BridgeConfig config,
        Action save)
    {
        _pi = pi;
        _plans = plans;
        _moves = moves;
        _navex = navex;
        _config = config;
        _save = save;
        _ownershipProbe = pi.GetIpcSubscriber<bool>(Prefix + "Nav.IsAutoLoad");

        // ---- Nav: mesh status, planning ----
        Reg("Nav.IsReady", () => _navex.IsGroundReady());
        Reg("Nav.BuildProgress", () => _navex.GroundProgress());
        Reg("Nav.Reload", () => _navex.Reload());
        Reg("Nav.Rebuild", () => _navex.Rebuild());
        // vnavmesh's Nav.Pathfind* gates return Task<List<Vector3>>; consumers await them.
        Reg("Nav.Pathfind", (Vector3 from, Vector3 to, bool fly) =>
            _plans.PlanAsync(from, to, NavModes.ForFly(fly), 0f));
        Reg("Nav.PathfindWithTolerance", (Vector3 from, Vector3 to, bool fly, float range) =>
            _plans.PlanAsync(from, to, NavModes.ForFly(fly), range));
        Reg("Nav.PathfindAvoid", (Vector3 from, Vector3 to, bool fly, Vector3 avoidCenter, float avoidRadius) =>
            _plans.PlanAsync(from, to, NavModes.ForFly(fly), 0f)); // sphere avoidance is not in Navex IPC; ignored
        Reg("Nav.PathfindCancelable", (Vector3 from, Vector3 to, bool fly, CancellationToken cancel) =>
            _plans.PlanAsync(from, to, NavModes.ForFly(fly), 0f, cancel));
        RegAction("Nav.PathfindCancelAll", () => _plans.CancelAll());
        Reg("Nav.PathfindInProgress", () => _plans.PendingCount > 0);
        Reg("Nav.PathfindNumQueued", () => Math.Max(0, _plans.PendingCount - 1));
        Reg("Nav.IsAutoLoad", () => { _probeHit = true; return _config.AutoLoad; });
        RegAction("Nav.SetAutoLoad", (bool v) => { _config.AutoLoad = v; _save(); });
        Reg("Nav.BuildBitmap", (Vector3 startingPos, string filename, float pixelSize) => UnsupportedBitmap());
        Reg("Nav.BuildBitmapBounded", (Vector3 startingPos, string filename, float pixelSize, Vector3 minBounds, Vector3 maxBounds) => UnsupportedBitmap());
        Reg("Nav.BuildBitmapMulti", (List<Vector3> starting, string filename, float pixelSize) => UnsupportedBitmap());
        Reg("Nav.BuildBitmapMultiBounded", (List<Vector3> starting, string filename, float pixelSize, Vector3 minBounds, Vector3 maxBounds) => UnsupportedBitmap());

        // ---- Query.Mesh ----
        Reg("Query.Mesh.NearestPoint", (Vector3 p, float halfExtentXZ, float halfExtentY) =>
            _navex.GroundNearest(p, Extents(halfExtentXZ, halfExtentY)));
        Reg("Query.Mesh.IsPointOnMesh", (Vector3 p, float halfExtentY, bool allowUnreachable) =>
            _navex.GroundContains(p, MathF.Abs(halfExtentY)));
        Reg("Query.Mesh.NearestPointReachable", (Vector3 p, float halfExtentXZ, float halfExtentY) =>
            _navex.GroundNearest(p, Extents(halfExtentXZ, halfExtentY))); // reachability filter not exposed; box nearest only
        Reg("Query.Mesh.PointOnFloor", (Vector3 p, bool allowUnlandable, float halfExtentXZ) =>
        {
            var xz = MathF.Abs(halfExtentXZ);
            var onGround = _navex.GroundNearest(p, new Vector3(xz, 4f, xz));
            if (onGround is not null || !allowUnlandable)
                return onGround;
            return _navex.FlightNearest(p, new Vector3(xz, 4f, xz));
        });
        Reg("Query.Mesh.FlagToPoint", () => _navex.ResolveFlag());

        // ---- Path: follow movement owned by our facade ----
        RegAction("Path.MoveTo", (List<Vector3> waypoints, bool fly) =>
        {
            if (waypoints is not { Count: > 0 })
                return;
            var dest = waypoints[^1];
            if (!PlanService.IsFinite(dest))
                return;
            Interlocked.Exchange(ref _simpleMovePlanId, 0);
            _movementAllowed = true;
            _moves.MoveTo(dest, NavModes.ForFly(fly), DefaultTolerance());
        });
        RegAction("Path.Stop", () =>
        {
            Interlocked.Exchange(ref _simpleMovePlanId, 0);
            _moves.Stop();
        });
        Reg("Path.IsRunning", () => _moves.IsRunning());
        Reg("Path.NumWaypoints", () => _moves.CurrentInfo().Points.Count);
        Reg("Path.ListWaypoints", () =>
        {
            var points = _moves.CurrentInfo().Waypoints;
            return points is null ? new List<Vector3>() : points.ToList();
        });
        Reg("Path.GetMovementAllowed", () => _movementAllowed);
        RegAction("Path.SetMovementAllowed", (bool v) =>
        {
            _movementAllowed = v;
            _moves.SetPaused(!v);
        });
        Reg("Path.GetAlignCamera", () => _config.AlignCamera);
        RegAction("Path.SetAlignCamera", (bool v) => { _config.AlignCamera = v; _save(); });
        Reg("Path.GetTolerance", () => _config.Tolerance);
        RegAction("Path.SetTolerance", (float v) => { _config.Tolerance = v; _save(); });

        // ---- SimpleMove: one Navex managed plan (plan + auto-execute) ----
        Reg("SimpleMove.PathfindAndMoveTo", (Vector3 dest, bool fly) => StartSimpleMove(dest, fly, 0f));
        Reg("SimpleMove.PathfindAndMoveCloseTo", (Vector3 dest, bool fly, float range) =>
            StartSimpleMove(dest, fly, range > 0f ? range : 0f));
        Reg("SimpleMove.PathfindInProgress", () =>
        {
            var id = (ulong)Interlocked.Read(ref _simpleMovePlanId);
            return id != 0 && _moves.Info(id).State == PlanStatePlanning;
        });

        // ---- UI/DTR toggles owned by vnavmesh: local state, no Navex counterpart ----
        Reg("Window.IsOpen", () => _config.WindowOpen);
        RegAction("Window.SetOpen", (bool v) => { _config.WindowOpen = v; _save(); });
        Reg("DTR.IsShown", () => _config.DtrShown);
        RegAction("DTR.SetShown", (bool v) => { _config.DtrShown = v; _save(); });
        RegisterAll();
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

    // Navex has no waypoint-follow tolerance, so the vnavmesh-style tolerance is
    // adapted into the only corresponding knob Navex.Move.To does expose: goal range.
    private float DefaultTolerance() => _config.Tolerance > 0f ? _config.Tolerance : 0.25f;

    private static Vector3 Extents(float xz, float y) =>
        new(MathF.Abs(xz), MathF.Abs(y), MathF.Abs(xz));

    private static (Vector3 min, Vector3 max) UnsupportedBitmap() =>
        (new Vector3(float.NaN), new Vector3(float.NaN));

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

    /// <summary>
    /// Re-asserts our registrations when another provider overwrote or unregistered
    /// a slot. Dalamud IPC names are global: unloading the previous owner clears
    /// the slot even when our registration was the one currently winning.
    /// </summary>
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
        // Never clear a slot that another provider has re-registered since our
        // last audit; its Unregister would wipe the new owner's functions.
        if (ProbeOwnership())
        {
            for (var i = _unregister.Count - 1; i >= 0; i--)
                _unregister[i]();
        }
        _unregister.Clear();
        _register.Clear();
    }
}
