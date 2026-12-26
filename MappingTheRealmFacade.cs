using System.Numerics;
using Dalamud.Plugin;
using Dalamud.Plugin.Ipc;
using NavexBridge.Ipc;
using MappingOptions = MappingTheRealm.Ipc.MovementOptions;
using MappingPolicy = (bool UseMount, bool UseMountRoulette, uint MountId, bool UseFlight, bool UseSprint, uint MinMountDistance, uint MinRunDistance);
using Mender = (uint BaseId, string Name, uint TerritoryId, System.Numerics.Vector3 Position);
using PartialResult = (bool ReachedDestination, uint TerritoryId, System.Numerics.Vector3 Position);
using MeshStatus = (uint TerritoryId, bool GroundReady, bool FlightReady, bool JumpsReady, bool IsBuilding, float Progress);
using FailureInfo = (string Code, string Message, string Report);
using UnlockSpot = (byte Kind, uint DataId, uint UnlockId, System.Numerics.Vector3 Position, bool Unlocked, bool Available);

namespace NavexBridge;

/// <summary>
/// Presents the documented MappingTheRealm.* IPC surface (API version 9) while
/// delegating local pathing/movement to Navex and zone changes to Lifestream.
/// </summary>
internal sealed class MappingTheRealmFacade : IDisposable
{
    private const string Prefix = "MappingTheRealm.";
    private const int ApiVersion = 9;

    private readonly IDalamudPluginInterface _pi;
    private readonly TravelService _travel;
    private readonly List<Action> _register = [];
    private readonly List<Action> _unregister = [];
    private readonly ICallGateSubscriber<int> _ownershipProbe;
    private bool _probeHit;
    private bool _disposed;

    public MappingTheRealmFacade(IDalamudPluginInterface pi, TravelService travel)
    {
        _pi = pi;
        _travel = travel;
        _ownershipProbe = pi.GetIpcSubscriber<int>(Prefix + "ApiVersion");

        Reg("ApiVersion", () => { _probeHit = true; return ApiVersion; });
        // Status/version gates added after the original API-9 document. Questionable
        // treats a provider that lacks IsReady as an outdated MappingTheRealm.
        Reg("IsReady", () => _travel.IsReady);
        Reg("GetMeshStatus", () => _travel.GetMeshStatus());
        Reg("GetJumpsEnabled", () => true);
        Reg("IsMoving", () => _travel.IsMoving);
        Reg("IsPathfinding", () => _travel.IsPathfinding);
        Reg("IsPathing", () => _travel.IsPathing);
        Reg("IsPathingForCaller", () => _travel.IsPathing);
        Reg("GetNavigationStatus", () => _travel.GetNavigationStatus());
        Reg("GetLastRouteFailure", () => _travel.GetLastFailure());
        Reg("GetTravelSettings", () => "{\"provider\":\"NavexBridge\",\"pathfinding\":\"Navex\",\"teleport\":\"Lifestream\"}");
        Reg("PathToTerritory", (uint territory, MappingOptions? options) =>
            _travel.PathToTerritory(territory, options));
        Reg("PathTo", (uint territory, Vector3 position, MappingOptions? options) =>
            _travel.PathTo(territory, position, options));
        Reg("PathToAllowPartial", (uint territory, Vector3 position, MappingOptions? options) =>
            _travel.PathToAllowPartial(territory, position, options));
        Reg("PathToArea", (uint territory, Vector3 center, float radius, bool includeHeight, MappingOptions? options) =>
            _travel.PathToArea(territory, center, radius, includeHeight, options));
        Reg("GetMovementPolicy", () =>
        {
            var p = _travel.GetMovementPolicy();
            return new MappingPolicy(p.UseMount, p.UseMountRoulette, p.MountId, p.UseFlight, p.UseSprint, p.MinMountDistance, p.MinRunDistance);
        });
        Reg("PathToHousing", (uint territory, Vector3 position, int ward, MappingOptions? options) =>
            _travel.PathToHousing(territory, position, ward, options));
        Reg("PathToHousingPlot", (uint territory, int ward, int plot, MappingOptions? options) =>
            _travel.PathToHousingPlot(territory, ward, plot, options));
        Reg("PathToNearestInteractable", (uint[] dataIds, MappingOptions? options) =>
            _travel.PathToNearestInteractable(dataIds, options));
        Reg("PathToInteractable", (uint territory, Vector3 position, uint baseId, float range, MappingOptions? options) =>
            _travel.PathToInteractable(territory, position, baseId, range, options));
        Reg("PathToInteractableById", (uint territory, uint baseId, float range, MappingOptions? options) =>
            _travel.PathToInteractableById(territory, baseId, range, options));
        Reg("PathToAnyInteractable", (uint territory, Vector3 position, uint[] baseIds, MappingOptions? options) =>
            _travel.PathToAnyInteractable(territory, position, baseIds, options));
        Reg("PathToHousingInteractable", (uint territory, Vector3 position, uint baseId, int ward, MappingOptions? options) =>
            _travel.PathToHousingInteractable(territory, position, baseId, ward, options));
        Reg("PathToEnpc", (uint enpcId, MappingOptions? options) =>
            _travel.PathToEnpc(enpcId, options));
        Reg("GetMenders", (CancellationToken cancel) => _travel.GetMendersAsync(cancel));
        Reg("PathToNearestMender", (MappingOptions? options) =>
            _travel.PathToNearestMender(options));
        Reg("CanReach", (uint territory, Vector3 position, CancellationToken cancel, MappingOptions? options) =>
            _travel.CanReach(territory, position, cancel, options));
        Reg("PathToNearestEobj", (uint[] eobjIds, MappingOptions? options) =>
            _travel.PathToNearestEobj(eobjIds, options));
        Reg("TravelToVesperBay", (MappingOptions? options) => _travel.TravelToVesperBay(options));
        Reg("FollowObject", (ulong objectId, float min, float max, bool approach, MappingOptions? options) =>
            _travel.FollowObject(objectId, min, max, approach, options));
        Reg("GetObjectLocations", (uint dataId, CancellationToken cancel) =>
            _travel.GetObjectLocations(dataId, cancel));
        Reg("GetUnlocks", (uint territoryId) => Array.Empty<UnlockSpot>());
        Reg("FindClosestDestination", ((uint TerritoryId, Vector3 Position)[] destinations, CancellationToken cancel) =>
            _travel.FindClosestDestination(destinations, cancel));
        RegAction("Stop", _travel.Stop);
        Reg("StopAsync", () => { _travel.Stop(); return Task.CompletedTask; });
        RegisterAll();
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
        if (_disposed)
            return;
        _disposed = true;
        if (ProbeOwnership())
        {
            for (var i = _unregister.Count - 1; i >= 0; i--)
                _unregister[i]();
        }
        _unregister.Clear();
        _register.Clear();
    }
}
