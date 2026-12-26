using System.Numerics;
using NavexBridge.Ipc;

namespace NavexBridge;

/// <summary>Thin shared wrapper over Navex's single managed move executor.</summary>
internal sealed class MoveService
{
    private const int StateReady = 2;
    private const int StateMoving = 3;
    private const int StatePaused = 4;
    private const int StatePlanning = 1;

    private readonly NavexIpc _navex;

    public MoveService(NavexIpc navex)
    {
        _navex = navex;
    }

    public ulong MoveTo(Vector3 destination, int mode, float tolerance) =>
        _navex.MoveTo(destination, mode, tolerance);

    public void Stop() => _navex.MoveStop();

    public void SetPaused(bool paused) => _navex.MoveSetPaused(paused);

    public ulong CurrentPlanId() => _navex.MoveCurrentPlanId();

    public NavexPlanSnapshot CurrentInfo()
    {
        var id = CurrentPlanId();
        return id == 0 ? NavexPlanSnapshot.Invalid : _navex.PlanGetInfo(id);
    }

    public NavexPlanSnapshot Info(ulong id) =>
        id == 0 ? NavexPlanSnapshot.Invalid : _navex.PlanGetInfo(id);

    public bool IsRunning()
    {
        var id = CurrentPlanId();
        if (id == 0)
            return false;

        var state = _navex.PlanGetInfo(id).State;
        // Move.To hands back a plan before Navex's move executor transitions it
        // from Planning to Moving. Consumers such as GatherBuddy ask
        // Path.IsRunning immediately after MoveTo; if Planning is reported as
        // "not running", they cancel and replace the same route every frame.
        return state is StatePlanning or StateReady or StateMoving or StatePaused;
    }
}
