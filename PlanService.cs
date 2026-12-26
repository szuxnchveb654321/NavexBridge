using System.Collections.Concurrent;
using System.Diagnostics;
using System.Numerics;
using Dalamud.Plugin.Services;
using NavexBridge.Ipc;

namespace NavexBridge;

/// <summary>
/// Stateless-plan adapter: creates a plan through Navex.Plan.Create, polls its
/// state, returns its waypoints and always releases the plan. It never calls
/// Move.Execute, so a pure pathfinding request does not start movement.
/// </summary>
internal sealed class PlanService
{
    private const int StatePlanning = 1;
    private const int StateReady = 2;
    private const int StatePlanFailed = 8;

    private readonly NavexIpc _navex;
    private readonly BridgeConfig _config;
    private readonly IPluginLog _log;
    private readonly ConcurrentDictionary<ulong, byte> _inFlight = new();
    private int _pendingCount;

    public PlanService(NavexIpc navex, BridgeConfig config, IPluginLog log)
    {
        _navex = navex;
        _config = config;
        _log = log;
    }

    public int PendingCount => Volatile.Read(ref _pendingCount);

    public Task<List<Vector3>> PlanAsync(
        Vector3 from,
        Vector3 to,
        int mode,
        float tolerance,
        CancellationToken cancel = default)
        => PlanAsyncCore(from, to, mode, tolerance, cancel);

    public List<Vector3> PlanSync(
        Vector3 from,
        Vector3 to,
        int mode,
        float tolerance,
        CancellationToken cancel = default)
        => PlanAsyncCore(from, to, mode, tolerance, cancel).GetAwaiter().GetResult();

    private async Task<List<Vector3>> PlanAsyncCore(
        Vector3 from,
        Vector3 to,
        int mode,
        float tolerance,
        CancellationToken cancel)
    {
        if (cancel.IsCancellationRequested || !IsFinite(from) || !IsFinite(to))
            return [];

        ulong id;
        try
        {
            // Navex.Plan.Create starts its own planning task and returns immediately.
            id = _navex.PlanCreate(from, to, mode, tolerance);
        }
        catch (Exception ex)
        {
            _log.Warning($"[NavexBridge] Plan.Create threw: {ex}");
            return [];
        }

        if (id == 0)
            return [];

        _inFlight[id] = 0;
        Interlocked.Increment(ref _pendingCount);

        var started = Stopwatch.GetTimestamp();
        var timeoutMs = Math.Clamp(_config.PlanTimeoutMs, 500, 120000);

        try
        {
            while (true)
            {
                if (cancel.IsCancellationRequested)
                {
                    _navex.PlanCancel(id);
                    return [];
                }

                var info = _navex.PlanGetInfo(id);
                switch (info.State)
                {
                    case StatePlanning:
                        break;
                    case StateReady:
                        return info.Waypoints?.ToList() ?? [];
                    case StatePlanFailed:
                        // Navex keeps a partial route on failed plans; hand it over
                        // rather than claiming "no path at all".
                        return info.Waypoints?.ToList() ?? [];
                    default:
                        // 0 Invalid (Navex gone / plan evicted), 6/7 canceled, or an
                        // executing state we never asked for: no waypoints to give.
                        return [];
                }

                if (Stopwatch.GetElapsedTime(started).TotalMilliseconds > timeoutMs)
                {
                    _log.Warning($"[NavexBridge] plan {id} timed out after {timeoutMs} ms ({mode}, {from} -> {to})");
                    _navex.PlanCancel(id);
                    return [];
                }

                try
                {
                    await Task.Delay(2, cancel).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    _navex.PlanCancel(id);
                    return [];
                }
            }
        }
        finally
        {
            _inFlight.TryRemove(id, out _);
            Interlocked.Decrement(ref _pendingCount);
            _navex.PlanRelease(id);
        }
    }

    /// <summary>Cancel all facade-owned pathfinding requests (not user moves started in Navex UI).</summary>
    public void CancelAll()
    {
        foreach (var id in _inFlight.Keys)
        {
            try
            {
                _navex.PlanCancel(id);
            }
            catch (Exception ex)
            {
                _log.Warning($"[NavexBridge] Plan.Cancel threw: {ex}");
            }
        }
    }

    public static bool IsFinite(Vector3 v) =>
        float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);
}
