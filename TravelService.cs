using System.Numerics;
using Dalamud.Plugin.Services;
using NavexBridge.Ipc;
using MappingOptions = MappingTheRealm.Ipc.MovementOptions;
using NavexMode = NavexBridge.Ipc.NavModes;
using Mender = (uint BaseId, string Name, uint TerritoryId, System.Numerics.Vector3 Position);

namespace NavexBridge;

/// <summary>
/// Executes the high-level travel contract behind MappingTheRealm.* IPC.
/// Navex does local planning and movement; Lifestream does zone changes.
/// Route selection, wait/cancel logic and the game-facing fallbacks live here.
/// </summary>
internal sealed class TravelService
{
    private const float DefaultInteractRangeInYalms = 1.5f;
    // Static interactable points are frequently behind counters or props. Navex's
    // reachable Partial endpoint is the best validated position; accept it when it
    // is still within a plausible game interaction distance.
    private const float MinimumInteractionFallbackRangeInYalms = 3.0f;
    private const float NormalArrivalToleranceInYalms = 1.5f;
    private const int NavigationPlanFailed = 8;
    private const int NavigationPlanStuck = 9;
    private static readonly Vector3 GroundSearchHalfExtents = new(3f, 6f, 3f);

    private sealed class ActiveRoute
    {
        public string Name = string.Empty;
        public CancellationTokenSource Cancellation = null!;
        public Timer Timeout = null!;
        public volatile bool UserStopped;
        public volatile bool TimedOut;
        public volatile bool UsedLifestream;
        public Task Task = Task.CompletedTask;
    }

    private sealed class NavexNoPathException(string message, Vector3? partialEnd = null) : Exception(message)
    {
        // Navex may fail to reach the literal request but still return the prefix of
        // the route up to the closest reachable point. Interaction routes can use it.
        public Vector3? PartialEnd { get; } = partialEnd;
    }

    private readonly record struct PlanProbe(bool Ready, Vector3? PartialEnd);

    private readonly IClientState _clientState;
    private readonly IObjectTable _objects;
    private readonly IPluginLog _log;
    private readonly NavexIpc _navex;
    private readonly LifestreamIpc _lifestream;
    private readonly MountService _mount;
    private readonly BridgeConfig _config;
    private readonly Lazy<MtrPlaceIndex> _places = new(MtrPlaceIndex.Load, LazyThreadSafetyMode.ExecutionAndPublication);
    private readonly Lazy<MtrAetheryteIndex> _aetherytes = new(MtrAetheryteIndex.Load, LazyThreadSafetyMode.ExecutionAndPublication);
    private readonly object _gate = new();
    private ActiveRoute? _active;
    private volatile FailureInfo? _lastFailure;

    private sealed record FailureInfo(string Code, string Message, string Report);
    private sealed record AetheryteNode(uint Id, uint Territory, Vector3 Position, uint Group);
    private sealed record AethernetRoute(AetheryteNode Source, AetheryteNode Target);

    public TravelService(
        IClientState clientState,
        IObjectTable objects,
        IPluginLog log,
        NavexIpc navex,
        LifestreamIpc lifestream,
        MountService mount,
        BridgeConfig config)
    {
        _clientState = clientState;
        _objects = objects;
        _log = log;
        _navex = navex;
        _lifestream = lifestream;
        _mount = mount;
        _config = config;
        _log.Information($"[NavexBridge] MTR offline placement index ready: {_places.Value.IdCount} base ids.");
        _log.Information($"[NavexBridge] MTR offline aetheryte index ready: {_aetherytes.Value.Count} nodes.");
    }

    public bool IsPathing => _active is not null;
    public bool IsLifestreamAvailable() => _lifestream.IsAvailable();

    // ------------------------------------------------ state for consumers' status checks

    public bool IsReady =>
        _clientState.IsLoggedIn &&
        _clientState.TerritoryType != 0 &&
        _objects.LocalPlayer is not null &&
        _navex.IsGroundReady();

    public (uint TerritoryId, bool GroundReady, bool FlightReady, bool JumpsReady, bool IsBuilding, float Progress) GetMeshStatus()
    {
        var ground = _navex.IsGroundReady();
        var flight = _navex.IsFlightReady();
        var building = _navex.IsBuilding();
        var progress = ground ? 1f : 0f;
        if (building && !ground)
        {
            var groundProgress = _navex.GroundProgress();
            var flightProgress = _navex.FlightProgress();
            var best = MathF.Max(groundProgress, flightProgress);
            progress = float.IsFinite(best) ? Math.Clamp(best, 0f, 1f) : 0f;
        }

        return (_clientState.TerritoryType, ground, flight, true, building, progress);
    }

    public bool IsMoving => NavexState() is 2 or 3 or 4;
    public bool IsPathfinding => NavexState() == 1;

    public string GetNavigationStatus()
    {
        if (_active is null)
            return string.Empty;
        return NavexState() switch
        {
            1 => "Planning",
            2 or 3 or 4 => "Move",
            _ => "WaitingForMesh",
        };
    }

    public (string Code, string Message, string Report) GetLastFailure()
    {
        var failure = _lastFailure;
        return failure is null ? (string.Empty, string.Empty, string.Empty) : (failure.Code, failure.Message, failure.Report);
    }

    private int NavexState()
    {
        var id = _navex.MoveCurrentPlanId();
        return id == 0 ? 0 : _navex.PlanGetInfo(id).State;
    }

    private static T WithCode<T>(T exception, string code) where T : Exception
    {
        exception.Data["MappingTheRealm.Code"] = code;
        return exception;
    }

    public void Stop()
    {
        ActiveRoute? route;
        lock (_gate)
            route = _active;
        if (route is null)
            return;

        route.UserStopped = true;
        try
        {
            route.Cancellation.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // The route completed between our two reads.
        }

        if (route.UsedLifestream)
            _lifestream.Abort();
        _navex.MoveStop();
    }

    // ---------------------------------------------------------------- raw methods

    public Task PathToTerritory(uint territory, MappingOptions? options)
    {
        if (territory == 0)
            return Task.FromException(new ArgumentOutOfRangeException(nameof(territory)));
        return Run("PathToTerritory", ct => GoToAsync(territory, null, 0f, options, ct));
    }

    public Task PathTo(uint territory, Vector3 position, MappingOptions? options)
    {
        if (territory == 0 || !IsUsablePosition(position))
            return Task.FromException(new ArgumentException("territory and a finite, non-zero position are required"));
        return Run("PathTo", ct => GoToAsync(territory, position, NormalArrivalToleranceInYalms, options, ct));
    }

    public Task PathToArea(uint territory, Vector3 center, float radius, bool includeHeight, MappingOptions? options)
    {
        if (territory == 0 || !IsUsablePosition(center) || !float.IsFinite(radius) || radius < 0f)
            return Task.FromException(new ArgumentException("invalid territory, area center or radius"));
        return Run("PathToArea", ct => GoToAreaAsync(territory, center, radius, includeHeight, options, ct));
    }

    public Task PathToHousing(uint territory, Vector3 position, int ward, MappingOptions? options)
    {
        if (territory == 0 || !IsUsablePosition(position) || ward is < 1 or > 30)
            return Task.FromException(new ArgumentException("invalid territory, position or ward"));
        // The documented position is already unique in the territory. Navex routes
        // by world coordinate, so the ward argument is not needed for walking.
        return Run("PathToHousing", ct => GoToAsync(territory, position, NormalArrivalToleranceInYalms, options, ct));
    }

    public Task PathToHousingPlot(uint territory, int ward, int plot, MappingOptions? options)
        => Task.FromException(new NotSupportedException(
            "PathToHousingPlot is not implemented in this build: it needs the plot/ward entrance catalog and housing-ward routing."));

    public Task PathToInteractable(uint territory, Vector3 position, uint baseId, float range, MappingOptions? options)
    {
        if (territory == 0 || !float.IsFinite(range) || range < 0f || !IsFinite(position))
            return Task.FromException(new ArgumentException("invalid territory, position or interaction range"));

        return Run("PathToInteractable", async ct =>
        {
            var target = position;
            if (target == Vector3.Zero)
            {
                var live = await ResolveLiveObjectAsync(territory, baseId, null, options, ct)
                    .ConfigureAwait(false);
                target = live.Position;
            }

            await GoToInteractableAsync(territory, target, InteractionRange(range), options, ct)
                .ConfigureAwait(false);
        });
    }

    public Task PathToAnyInteractable(uint territory, Vector3 position, uint[] baseIds, MappingOptions? options)
    {
        if (territory == 0 || !IsUsablePosition(position))
            return Task.FromException(new ArgumentException("invalid territory or position"));

        return Run("PathToAnyInteractable", ct =>
        {
            // GoToAsync accepts an arbitrary point, so reaching the supplied spot
            // satisfies the "any of these interactables" destination requirement.
            _ = baseIds;
            return GoToInteractableAsync(territory, position, DefaultInteractRangeInYalms, options, ct);
        });
    }

    public Task PathToInteractableById(uint territory, uint baseId, float range, MappingOptions? options)
    {
        if (territory == 0 || baseId == 0 || !float.IsFinite(range) || range < 0f)
            return Task.FromException(new ArgumentException("invalid territory, baseId or interaction range"));

        return Run("PathToInteractableById", ct =>
        {
            if (!TryResolvePlacement(territory, baseId, out var target))
            {
                // Last chance for a transient actor that is already loaded here.
                if (CurrentTerritory() == territory && FindLiveObject(baseId, PlayerPosition()) is { } live)
                    target = live;
                else
                    throw WithCode(new InvalidOperationException(
                        $"BaseId={baseId} has no indexed ENPC/EOBJ or aetheryte placement in territory {territory}."), "UnknownLocation");
            }

            return GoToInteractableAsync(territory, target, InteractionRange(range), options, ct);
        });
    }

    public Task PathToEnpc(uint enpcId, MappingOptions? options)
    {
        if (enpcId == 0)
            return Task.FromException(new ArgumentException("enpcId must be non-zero"));

        return Run("PathToEnpc", async ct =>
        {
            var here = CurrentTerritory();
            var placements = _places.Value.Get(enpcId);
            Vector3? target = null;
            var targetTerritory = here;

            // MappingTheRealm prefers an ENPC placement in the current territory.
            if (_places.Value.TryGetFirstInTerritory(enpcId, here, out var inHere))
            {
                target = inHere;
            }
            else
            {
                foreach (var placement in placements)
                {
                    if (IsUsablePosition(placement.Position))
                    {
                        target = placement.Position;
                        targetTerritory = placement.TerritoryId;
                        break;
                    }
                }
            }

            if (target is null)
            {
                var live = await ResolveLiveObjectAsync(here, enpcId, null, options, ct).ConfigureAwait(false);
                target = live.Position;
            }

            await GoToInteractableAsync(targetTerritory, target.Value, DefaultInteractRangeInYalms, options, ct)
                .ConfigureAwait(false);
        });
    }

    public Task PathToNearestEobj(uint[] eobjIds, MappingOptions? options)
    {
        if (eobjIds is null || eobjIds.Length == 0)
            return Task.FromException(new ArgumentException("At least one EOBJ id is required"));

        return Run("PathToNearestEobj", async ct =>
        {
            var player = PlayerPosition();
            var here = CurrentTerritory();
            var candidates = new List<(uint Territory, Vector3 Position, double Score)>();
            foreach (var id in eobjIds.Distinct())
            {
                if (id == 0)
                    continue;
                foreach (var placement in _places.Value.Get(id))
                {
                    if (!IsUsablePosition(placement.Position))
                        continue;

                    double score;
                    if (placement.TerritoryId == here)
                    {
                        score = Vector3.DistanceSquared(player, placement.Position);
                    }
                    else
                    {
                        if (options?.UseAetherytes == false || !_lifestream.IsAvailable())
                            continue;
                        if (!IsReachableByLifestream(placement.TerritoryId, options, placement.Position))
                            continue;
                        // No offline travel-cost table here: same-territory placements
                        // win, other reachable territories follow in index order.
                        score = 1_000_000d + candidates.Count;
                    }
                    candidates.Add((placement.TerritoryId, placement.Position, score));
                }
            }

            candidates.Sort((a, b) => a.Score.CompareTo(b.Score));
            if (candidates.Count == 0)
                throw WithCode(new InvalidOperationException(
                    $"No indexed EOBJ placement for [{string.Join(",", eobjIds)}] is reachable from territory {here}."), "UnknownLocation");

            Exception? lastError = null;
            foreach (var candidate in candidates)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    await GoToInteractableAsync(candidate.Territory, candidate.Position, DefaultInteractRangeInYalms, options, ct)
                        .ConfigureAwait(false);
                    return;
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    lastError = ex;
                    _log.Warning($"[NavexBridge] EOBJ candidate {candidate.Position} in territory {candidate.Territory} failed: {ex.Message}");
                }
            }

            throw new InvalidOperationException(
                $"No reachable indexed EOBJ placement for [{string.Join(",", eobjIds)}].",
                lastError);
        });
    }

    public Task<Mender[]> GetMendersAsync(CancellationToken cancel)
    {
        // MappingTheRealm itself returns [] where no mender catalog is available.
        // Returning an empty list is preferable to inventing destinations; callers
        // handle it as "no mender found".
        if (cancel.IsCancellationRequested)
            return Task.FromCanceled<Mender[]>(cancel);
        return Task.FromResult(Array.Empty<Mender>());
    }

    public Task PathToNearestMender(MappingOptions? options)
        => Task.FromException(new NotSupportedException(
            "PathToNearestMender needs the offline mender catalog (GetMenders is empty in this build)."));

    public Task PathToHousingInteractable(uint territory, Vector3 position, uint baseId, int ward, MappingOptions? options)
    {
        if (territory == 0 || !float.IsFinite(position.X) || !float.IsFinite(position.Y) || !float.IsFinite(position.Z))
            return Task.FromException(new ArgumentException("invalid territory or housing position"));

        return Run("PathToHousingInteractable", async ct =>
        {
            var target = position;
            if (target == Vector3.Zero)
                target = (await ResolveLiveObjectAsync(territory, baseId, null, options, ct).ConfigureAwait(false)).Position;
            _ = ward; // entrance position alone determines the Navex destination
            await GoToInteractableAsync(territory, target, DefaultInteractRangeInYalms, options, ct)
                .ConfigureAwait(false);
        });
    }

    public Task<(bool ReachedDestination, uint TerritoryId, Vector3 Position)> PathToAllowPartial(uint territory, Vector3 position, MappingOptions? options)
    {
        if (territory == 0 || !IsUsablePosition(position))
            return Task.FromException<(bool ReachedDestination, uint TerritoryId, Vector3 Position)>(new ArgumentException("invalid territory or position"));

        return RunResult("PathToAllowPartial", async ct =>
        {
            try
            {
                await GoToAsync(territory, position, NormalArrivalToleranceInYalms, options, ct).ConfigureAwait(false);
                return (true, CurrentTerritory(), PlayerPosition());
            }
            catch (NavexNoPathException)
            {
                if (!ct.IsCancellationRequested && CurrentTerritory() == territory)
                {
                    await TryPartialWalkAsync(position, options, ct).ConfigureAwait(false);
                    var positionNow = PlayerPosition();
                    var reached = Vector3.Distance(positionNow, position) <= NormalArrivalToleranceInYalms;
                    return (reached, CurrentTerritory(), positionNow);
                }

                throw;
            }
        });
    }

    public Task<bool> CanReach(uint territory, Vector3 position, CancellationToken cancel, MappingOptions? options)
    {
        if (cancel.IsCancellationRequested)
            return Task.FromCanceled<bool>(cancel);
        try
        {
            return Task.FromResult(CanReachCore(territory, position, options));
        }
        catch (Exception ex)
        {
            return Task.FromException<bool>(ex);
        }
    }

    public Task<int> FindClosestDestination((uint TerritoryId, Vector3 Position)[] destinations, CancellationToken cancel)
    {
        if (cancel.IsCancellationRequested)
            return Task.FromCanceled<int>(cancel);
        try
        {
            return Task.FromResult(FindClosestDestinationCore(destinations));
        }
        catch (Exception ex)
        {
            return Task.FromException<int>(ex);
        }
    }

    public (bool UseMount, bool UseMountRoulette, uint MountId, bool UseFlight, bool UseSprint, uint MinMountDistance, uint MinRunDistance) GetMovementPolicy()
        => (true, true, 0, true, true, 0, 0);

    public Task PathToNearestInteractable(uint[] dataIds, MappingOptions? options)
    {
        if (dataIds is null || dataIds.Length == 0)
            return Task.FromException(new ArgumentException("At least one interactable id is required"));

        return Run("PathToNearestInteractable", async ct =>
        {
            var here = CurrentTerritory();
            var player = PlayerPosition();
            (uint Territory, Vector3 Position) best = default;
            var found = false;
            var bestScore = double.MaxValue;
            foreach (var id in dataIds.Distinct())
            {
                if (id == 0)
                    continue;
                foreach (var placement in _places.Value.Get(id))
                {
                    if (!IsUsablePosition(placement.Position))
                        continue;
                    double score;
                    if (placement.TerritoryId == here)
                        score = Vector3.DistanceSquared(player, placement.Position);
                    else if (options?.UseAetherytes != false && _lifestream.IsAvailable() &&
                             IsReachableByLifestream(placement.TerritoryId, options, placement.Position))
                        score = 1_000_000d + placement.TerritoryId;
                    else
                        continue;
                    if (score >= bestScore)
                        continue;
                    bestScore = score;
                    best = (placement.TerritoryId, placement.Position);
                    found = true;
                }
            }

            if (!found)
                throw WithCode(new InvalidOperationException(
                    $"No indexed placement for interactables [{string.Join(",", dataIds)}] is reachable from territory {here}."), "UnknownLocation");

            await GoToInteractableAsync(best.Territory, best.Position, DefaultInteractRangeInYalms, options, ct).ConfigureAwait(false);
        });
    }

    public Task TravelToVesperBay(MappingOptions? options)
        => Task.FromException(new NotSupportedException(
            "The Vesper Bay ticket shortcut is not emulated by NavexBridge; use normal travel/teleport instead."));

    public Task<(uint TerritoryId, Vector3 Position)[]> GetObjectLocations(uint dataId, CancellationToken cancel)
    {
        if (cancel.IsCancellationRequested)
            return Task.FromCanceled<(uint TerritoryId, Vector3 Position)[]>(cancel);
        try
        {
            var result = _places.Value.Get(dataId).Select(p => (p.TerritoryId, p.Position)).ToArray();
            return Task.FromResult(result);
        }
        catch (Exception ex)
        {
            return Task.FromException<(uint TerritoryId, Vector3 Position)[]>(ex);
        }
    }

    public Task FollowObject(ulong objectId, float min, float max, bool approach, MappingOptions? options)
    {
        if (objectId == 0 || !float.IsFinite(min) || !float.IsFinite(max) || min < 0f || max <= 0f || min > max)
            return Task.FromException(new ArgumentException("invalid object id or follow distances"));
        return Run("FollowObject", ct => FollowObjectAsync(objectId, min, max, approach, options, ct));
    }

    private async Task FollowObjectAsync(ulong objectId, float min, float max, bool approach, MappingOptions? options, CancellationToken ct)
    {
        var mode = ChooseMode(options);
        // Get on the mount while Navex is still building its mesh. Do not send a
        // Move command until the plan for the chosen mode is actually ready.
        mode = await PrepareMoveModeAsync("MappingTheRealm FollowObject", mode, ct).ConfigureAwait(false);
        ulong activePlan = 0;
        var lastTarget = Vector3.Zero;
        var reprobeDistance = Math.Clamp(max * 0.5f, 0.5f, 2f);
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            if (!TryFindLiveObject(objectId, out var target))
                throw WithCode(new InvalidOperationException($"Game object {objectId} is not loaded near the player."), "TargetNotLoaded");

            var distance = Vector3.Distance(PlayerPosition(), target);
            if (distance <= max)
            {
                if (activePlan != 0)
                    _navex.MoveStop();
                return;
            }

            var state = activePlan == 0 ? 0 : _navex.PlanGetInfo(activePlan).State;
            var running = state is 1 or 2 or 3 or 4;
            var targetMoved = Vector3.Distance(target, lastTarget) >= reprobeDistance;
            if (!running || targetMoved)
            {
                if (activePlan != 0)
                    _navex.MoveStop();
                var tolerance = Math.Clamp(max * 0.5f, 0.1f, max);
                activePlan = _navex.MoveTo(target, mode, tolerance);
                if (activePlan == 0)
                    throw new NavexNoPathException($"Navex.Move.To refused the follow target {target} (object {objectId}).");
                lastTarget = target;
            }

            _ = approach; // approaching and following both stop as soon as the target is in range
            await Task.Delay(100, ct).ConfigureAwait(false);
        }
    }

    private bool TryFindLiveObject(ulong objectId, out Vector3 position)
    {
        try
        {
            foreach (var obj in _objects)
            {
                if (obj is null || obj.GameObjectId != objectId)
                    continue;
                var pos = obj.Position;
                if (!IsUsablePosition(pos))
                    continue;
                position = pos;
                return true;
            }
        }
        catch (Exception ex)
        {
            _log.Debug($"[NavexBridge] live object lookup for objectId={objectId} failed: {ex.Message}");
        }
        position = default;
        return false;
    }

    // ---------------------------------------------------------------- route runner

    private Task Run(string name, Func<CancellationToken, Task> body)
    {
        var route = StartRoute(name, body);
        return route.Task;
    }

    private Task<T> RunResult<T>(string name, Func<CancellationToken, Task<T>> body)
    {
        var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var route = StartRoute(name, async ct =>
        {
            var result = await body(ct).ConfigureAwait(false);
            completion.TrySetResult(result);
        });
        _ = route.Task.ContinueWith(t =>
        {
            if (t.IsCanceled)
                completion.TrySetCanceled();
            else if (t.IsFaulted)
                completion.TrySetException(t.Exception!.InnerExceptions);
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        return completion.Task;
    }

    private ActiveRoute StartRoute(string name, Func<CancellationToken, Task> body)
    {
        var route = new ActiveRoute
        {
            Name = name,
            Cancellation = new CancellationTokenSource(),
        };
        var timeoutMs = _config.RouteTimeoutMs > 0 ? _config.RouteTimeoutMs : 600_000;

        lock (_gate)
        {
            if (_active is not null)
                throw new InvalidOperationException("NavexBridge is already executing another MappingTheRealm route. Only one route may run at a time; call Stop first.");
            _active = route;
            route.Timeout = new Timer(_ =>
            {
                if (route.UserStopped)
                    return;
                route.TimedOut = true;
                try { route.Cancellation.Cancel(); } catch (ObjectDisposedException) { }
            }, null, timeoutMs, Timeout.Infinite);
            route.Task = Task.Run(() => ExecuteRouteAsync(route, body));
        }

        return route;
    }

    private async Task ExecuteRouteAsync(ActiveRoute route, Func<CancellationToken, Task> body)
    {
        _log.Information($"[NavexBridge] MTR route {route.Name} started.");
        try
        {
            await body(route.Cancellation.Token).ConfigureAwait(false);
            _log.Information($"[NavexBridge] MTR route {route.Name} completed.");
        }
        catch (OperationCanceledException) when (route.TimedOut && !route.UserStopped)
        {
            var error = new TimeoutException($"MappingTheRealm route {route.Name} exceeded RouteTimeoutMs={_config.RouteTimeoutMs}.");
            _lastFailure = new FailureInfo("Timeout", error.Message, route.Name);
            // The deadline cancels our token, but Navex has no way to observe a
            // .NET token: explicitly stop the move (and a pending Lifestream
            // teleport) so a timed-out route cannot leave the character walking.
            _navex.MoveStop();
            if (route.UsedLifestream)
                _lifestream.Abort();
            _log.Warning(error, $"[NavexBridge] {error.Message}");
            throw error;
        }
        catch (OperationCanceledException)
        {
            _log.Information($"[NavexBridge] MTR route {route.Name} canceled.");
            _lastFailure = new FailureInfo("Canceled", $"Route {route.Name} was canceled.", route.Name);
            throw;
        }
        catch (Exception ex)
        {
            var code = ex.Data["MappingTheRealm.Code"] as string ?? "Failed";
            _lastFailure = new FailureInfo(code, ex.Message, route.Name);
            _log.Warning(ex, $"[NavexBridge] MTR route {route.Name} failed: {ex.Message}");
            throw;
        }
        finally
        {
            route.Timeout.Dispose();
            lock (_gate)
            {
                if (ReferenceEquals(_active, route))
                    _active = null;
            }
            route.Cancellation.Dispose();
        }
    }

    // ---------------------------------------------------------------- high-level routing

    private async Task GoToAsync(uint territory, Vector3? position, float tolerance, MappingOptions? options, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!_clientState.IsLoggedIn)
            throw new InvalidOperationException("No logged-in character.");

        var mode = ChooseMode(options);
        if (!_navex.IsAvailable())
            throw new InvalidOperationException("Navex IPC is not available (is Navex installed and enabled?).");

        if (CurrentTerritory() != territory)
            await TeleportToTerritoryAsync(territory, options, ct, position).ConfigureAwait(false);

        if (position is null)
        {
            await WaitNavexReadyAsync(mode, ct).ConfigureAwait(false);
            return;
        }

        if (!IsUsablePosition(position.Value))
            throw new ArgumentException("The destination position is not finite / non-zero.");

        if (CurrentTerritory() != territory)
            throw new InvalidOperationException($"Expected territory {territory} after teleporting, currently in {CurrentTerritory()}.");

        // MoveAndWaitAsync summons the mount first, then waits for Navex to be
        // ready; no movement is requested during that wait.
        await MoveAndWaitAsync(position.Value, mode, tolerance, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Interactable positions come from a static game-data snapshot and are often
    /// slightly off the navmesh or on an unwalkable prop footprint. If Navex cannot
    /// plan to the raw point, try reachable ground points within the interaction
    /// range before reporting the destination unreachable.
    /// </summary>
    private async Task GoToInteractableAsync(uint territory, Vector3 target, float range, MappingOptions? options, CancellationToken ct)
    {
        try
        {
            await GoToAsync(territory, target, range, options, ct).ConfigureAwait(false);
        }
        catch (NavexNoPathException ex) when (CurrentTerritory() == territory && !ct.IsCancellationRequested)
        {
            _log.Information($"[NavexBridge] exact interaction target {target} is unreachable ({ex.Message}); probing nearby reachable ground within {range:0.00} yalms.");
            var fallbackRange = MathF.Max(range, MinimumInteractionFallbackRangeInYalms);
            var partialEndpoints = new List<Vector3>();
            if (ex.PartialEnd is { } firstPartial)
                partialEndpoints.Add(firstPartial);

            // Navex Hybrid may pick an interaction plan that dead-ends while the
            // pure ground graph has a complete corridor (or a better partial end).
            // A ground route is always allowed, even when the caller allowed mounts.
            if (ChooseMode(options) == NavModes.Hybrid)
            {
                try
                {
                    await MoveAndWaitAsync(target, NavModes.Ground, range, ct).ConfigureAwait(false);
                    _log.Information($"[NavexBridge] Navex.Ground reached interaction target {target}; Hybrid had failed.");
                    return;
                }
                catch (NavexNoPathException groundEx)
                {
                    if (groundEx.PartialEnd is { } groundPartial)
                        partialEndpoints.Add(groundPartial);
                    _log.Information($"[NavexBridge] Navex.Ground also did not complete interaction target {target}: {groundEx.Message}");
                }
            }

            foreach (var partialEnd in partialEndpoints.OrderBy(p => Vector3.Distance(p, target)))
            {
                var distanceToTarget = Vector3.Distance(partialEnd, target);
                _log.Information($"[NavexBridge] Navex partial route ends at {partialEnd} ({distanceToTarget:0.00} yalms from interaction target {target}).");
                if (distanceToTarget > fallbackRange + 0.05f)
                    continue;
                if (Vector3.Distance(PlayerPosition(), partialEnd) < 0.25f)
                {
                    _log.Information($"[NavexBridge] already at reachable interaction approach {partialEnd} ({distanceToTarget:0.00} yalms from target).");
                    return;
                }
                try
                {
                    await MoveAndWaitAsync(partialEnd, NavModes.Ground, 0.15f, ct).ConfigureAwait(false);
                    _log.Information($"[NavexBridge] followed Navex partial route to {partialEnd}; target {target} is {distanceToTarget:0.00} yalms away (generic interaction limit relaxed to {fallbackRange:0.00}).");
                    return;
                }
                catch (NavexNoPathException partialEx)
                {
                    _log.Warning($"[NavexBridge] could not follow partial endpoint {partialEnd}: {partialEx.Message}");
                }
            }

            if (await TryReachableApproachAsync(target, range, options, ct).ConfigureAwait(false))
                return;
            throw;
        }
    }

    private async Task<bool> TryReachableApproachAsync(Vector3 target, float range, MappingOptions? options, CancellationToken ct)
    {
        if (!_navex.IsGroundReady())
            return false;

        var mode = ChooseMode(options);
        var from = PlayerPosition();
        var candidates = new List<Vector3>();
        var searchRange = MathF.Max(range, MinimumInteractionFallbackRangeInYalms);
        var maxDistance = searchRange + 0.05f;
        void AddCandidate(Vector3? candidate)
        {
            if (candidate is not { } point || !IsUsablePosition(point))
                return;
            if (Vector3.Distance(point, target) > maxDistance)
                return;
            foreach (var existing in candidates)
            {
                if (Vector3.DistanceSquared(existing, point) < 0.04f)
                    return;
            }
            candidates.Add(point);
        }

        // Nearest ground under/around the interactable is the usual fix for props
        // whose reported origin is not itself on a walkable polygon.
        AddCandidate(_navex.GroundNearest(target, new Vector3(maxDistance, MathF.Max(3f, maxDistance), maxDistance)));

        // Also sample concentric rings: the nearest polygon may be on another floor
        // or on the far side of a counter where no route exists.
        const int directions = 16;
        foreach (var fraction in new[] { 0.3f, 0.55f, 0.8f, 0.97f })
        {
            var radius = searchRange * fraction;
            if (radius < 0.1f)
                continue;
            for (var i = 0; i < directions; ++i)
            {
                ct.ThrowIfCancellationRequested();
                var angle = MathF.Tau * i / directions;
                var probe = target + new Vector3(MathF.Cos(angle) * radius, 0f, MathF.Sin(angle) * radius);
                AddCandidate(_navex.GroundNearest(probe, new Vector3(0.4f, 2f, 0.4f)));
            }
        }

        candidates.Sort((a, b) => Vector3.DistanceSquared(a, target).CompareTo(Vector3.DistanceSquared(b, target)));
        foreach (var candidate in candidates)
        {
            ct.ThrowIfCancellationRequested();
            if (Vector3.Distance(candidate, from) < 0.2f)
                return true;
            var distance = Vector3.Distance(candidate, target);
            var tolerance = Math.Clamp(searchRange - distance + 0.05f, 0.1f, searchRange);
            var probe = await CanNavexPlanAsync(from, candidate, mode, tolerance, ct).ConfigureAwait(false);
            if (!probe.Ready)
            {
                if (probe.PartialEnd is { } partialEnd)
                {
                    var partialDistance = Vector3.Distance(partialEnd, target);
                    _log.Debug($"[NavexBridge] Navex partial route for probe {candidate} ends at {partialEnd} ({partialDistance:0.00} yalms from target {target}).");
                    if (partialDistance <= maxDistance)
                    {
                        if (Vector3.Distance(PlayerPosition(), partialEnd) < 0.25f)
                            return true;
                        try
                        {
                            await MoveAndWaitAsync(partialEnd, NavModes.Ground, 0.15f, ct).ConfigureAwait(false);
                            _log.Information($"[NavexBridge] moved along Navex partial route to {partialEnd}; {partialDistance:0.00} yalms from interaction target {target}.");
                            return true;
                        }
                        catch (NavexNoPathException partialEx)
                        {
                            _log.Warning($"[NavexBridge] could not follow probe's partial endpoint {partialEnd}: {partialEx.Message}");
                        }
                    }
                }
                continue;
            }
            try
            {
                await MoveAndWaitAsync(candidate, mode, tolerance, ct).ConfigureAwait(false);
                _log.Information($"[NavexBridge] moved to reachable approach point {candidate} ({distance:0.00} yalms from target {target}).");
                return true;
            }
            catch (NavexNoPathException)
            {
                // The probe said ready but execution still refused it; try the next candidate.
            }
        }

        _log.Warning($"[NavexBridge] no reachable ground approach to {target} within {searchRange:0.00} yalms ({candidates.Count} candidates probed).");
        return false;
    }

    private async Task<PlanProbe> CanNavexPlanAsync(Vector3 from, Vector3 to, int mode, float tolerance, CancellationToken ct)
    {
        var id = _navex.PlanCreate(from, to, mode, tolerance);
        if (id == 0)
            return default;
        var feasible = false;
        Vector3? partialEnd = null;
        try
        {
            for (var spin = 0; spin < 300; ++spin)
            {
                ct.ThrowIfCancellationRequested();
                var info = _navex.PlanGetInfo(id);
                if (info.State == 2)
                {
                    feasible = true;
                    break;
                }
                if (info.State == NavigationPlanFailed && info.PathStatus == 3 && info.Waypoints is { Count: > 0 } partialWaypoints)
                {
                    partialEnd = partialWaypoints[^1];
                    break;
                }
                if (info.State is 6 or 7 or 8 or 9)
                    break;
                if (info.State == 0 && spin > 8)
                    break;
                await Task.Delay(10, ct).ConfigureAwait(false);
            }
        }
        finally
        {
            if (!feasible)
                _navex.PlanCancel(id);
            _navex.PlanRelease(id);
        }
        return new PlanProbe(feasible, partialEnd);
    }

    private async Task GoToAreaAsync(uint territory, Vector3 center, float radius, bool includeHeight, MappingOptions? options, CancellationToken ct)
    {
        if (CurrentTerritory() != territory)
            await TeleportToTerritoryAsync(territory, options, ct, center).ConfigureAwait(false);

        var mode = ChooseMode(options);
        mode = await PrepareMoveModeAsync("MTR area approach", mode, ct).ConfigureAwait(false);
        if (radius <= 0f)
        {
            await MoveAndWaitAsync(center, mode, NormalArrivalToleranceInYalms, ct).ConfigureAwait(false);
            return;
        }

        // Reachable ground inside the area. Navex tolerates a 3D distance, so for
        // horizontal-radius requests we snap to walkable ground first and use a
        // small arrival margin toward the snapped point.
        var halfExtents = new Vector3(radius, includeHeight ? radius : 5f, radius);
        var endpoint = _navex.GroundNearest(center, halfExtents);
        if (endpoint is null && mode != NavexMode.Ground)
            endpoint = _navex.FlightNearest(center, halfExtents);
        if (endpoint is null)
            throw new NavexNoPathException($"No Navex ground point within radius {radius} around {center} in territory {territory}.");

        var margin = MathF.Min(DefaultInteractRangeInYalms, radius);
        await MoveAndWaitAsync(endpoint.Value, mode, margin, ct).ConfigureAwait(false);
    }

    private async Task TeleportToTerritoryAsync(uint targetTerritory, MappingOptions? options, CancellationToken ct, Vector3? finalPosition = null)
    {
        if (CurrentTerritory() == targetTerritory)
            return;

        if (options?.UseAetherytes == false)
            throw new InvalidOperationException(
                $"Changing from territory {CurrentTerritory()} to {targetTerritory} needs an aetheryte teleport, but UseAetherytes=false.");

        if (!_lifestream.IsAvailable())
            throw new InvalidOperationException(
                $"Changing territory to {targetTerritory} requires Lifestream IPC, which is not available.");

        var candidates = FindTeleportCandidates(targetTerritory, options);
        uint? accepted = null;
        foreach (var aetheryteId in candidates)
        {
            ct.ThrowIfCancellationRequested();
            if (_lifestream.Teleport(aetheryteId, 0))
            {
                accepted = aetheryteId;
                break;
            }
            await Task.Delay(100, ct).ConfigureAwait(false);
        }

        if (accepted is not null)
        {
            if (_active is { } route)
                route.UsedLifestream = true;
            _log.Information($"[NavexBridge] Teleporting toward territory {targetTerritory} via aetheryte {accepted} through Lifestream.");
            await WaitForTerritoryAsync(targetTerritory, null, ct).ConfigureAwait(false);
            return;
        }

        // City districts such as Ul'dah's Steps of Nald (130) and Steps of Thal (131)
        // are separate territories in game data. They have no main aetheryte in the
        // target district; the normal link between them is the city aethernet.
        var routes = FindAethernetRoutes(targetTerritory, options, finalPosition);
        if (routes.Count > 0)
        {
            await TeleportViaAethernetAsync(routes, targetTerritory, options, ct).ConfigureAwait(false);
            return;
        }

        // An open-world zone is not on the target city's aethernet group, so the
        // same-city lookup above finds nothing. Teleport to the main-city hub
        // that owns the target district's aethernet group, then use the existing
        // shard-to-shard transfer there (e.g. Western Thanalan 140 -> Ul'dah
        // Steps of Nald 130 via Ul'dah main aetheryte 9 -> Steps of Thal 131).
        var gateways = FindGatewayAethernetHubs(targetTerritory, options);
        foreach (var gateway in gateways)
        {
            ct.ThrowIfCancellationRequested();
            if (!_lifestream.Teleport(gateway.Id, 0))
            {
                await Task.Delay(100, ct).ConfigureAwait(false);
                continue;
            }

            if (_active is { } activeGatewayRoute)
                activeGatewayRoute.UsedLifestream = true;
            _log.Information(
                $"[NavexBridge] Gateway aetheryte {gateway.Id} in territory {gateway.Territory} owns target aethernet group {gateway.Group} for territory {targetTerritory}; teleporting through Lifestream.");
            await WaitForTerritoryAsync(gateway.Territory, null, ct).ConfigureAwait(false);

            var gatewayRoutes = FindAethernetRoutes(targetTerritory, options, finalPosition);
            if (gatewayRoutes.Count == 0)
                continue;
            await TeleportViaAethernetAsync(gatewayRoutes, targetTerritory, options, ct).ConfigureAwait(false);
            return;
        }

        if (candidates.Count == 0)
            throw new NotSupportedException(
                $"No normal aetheryte or same-city aethernet shard targeting territory {targetTerritory} was found (or all are excluded). Local Navex cannot cross zones without a Lifestream transport route.");
        throw new InvalidOperationException(
            $"Lifestream refused every teleport candidate for territory {targetTerritory} ({string.Join(",", candidates)}) and no usable aethernet route was found.");
    }

    private async Task WaitForTerritoryAsync(uint targetTerritory, Vector3? expectedPosition, CancellationToken ct)
    {
        var started = Environment.TickCount64;
        long? territoryChangedAt = null;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            if (CurrentTerritory() == targetTerritory && _objects.LocalPlayer is not null)
            {
                if (expectedPosition is null)
                    return;
                territoryChangedAt ??= Environment.TickCount64;
                var position = PlayerPosition();
                if (IsUsablePosition(position) && Vector3.Distance(position, expectedPosition.Value) <= 20f)
                    return;
                if (Environment.TickCount64 - territoryChangedAt.Value > 8000)
                {
                    _log.Warning($"[NavexBridge] territory changed to {targetTerritory} but the player is not near the expected aethernet arrival {expectedPosition}; continuing from the actual position.");
                    return;
                }
            }
            if (Environment.TickCount64 - started > 90000)
                throw new TimeoutException($"Timed out waiting for Lifestream to move the player to territory {targetTerritory}.");
            await Task.Delay(250, ct).ConfigureAwait(false);
        }
    }

    private async Task TeleportViaAethernetAsync(List<AethernetRoute> routes, uint targetTerritory, MappingOptions? options, CancellationToken ct)
    {
        const float approachRange = 3f;
        foreach (var route in routes)
        {
            ct.ThrowIfCancellationRequested();
            var here = CurrentTerritory();
            if (here == targetTerritory)
                return;
            if (route.Source.Territory != here)
                continue;

            try
            {
                // Mount immediately, but do not walk until Navex reports ready.
                await PrepareMoveModeAsync("MTR aethernet approach", NavexMode.Hybrid, ct).ConfigureAwait(false);
                // Lifestream requires the player to stand within the source crystal's
                // interaction/teleport radius. Use the same reachable-approach logic
                // as interactables because crystal origins can sit slightly off-mesh.
                await GoToInteractableAsync(here, route.Source.Position, approachRange, options, ct).ConfigureAwait(false);
            }
            catch (NavexNoPathException ex)
            {
                _log.Information($"[NavexBridge] aethernet source shard {route.Source.Id} in territory {here} is unreachable by Navex ({ex.Message}); trying another source.");
                continue;
            }

            var accepted = false;
            for (var attempt = 0; attempt < 6 && !accepted; ++attempt)
            {
                ct.ThrowIfCancellationRequested();
                if (_lifestream.IsBusy())
                {
                    await Task.Delay(250, ct).ConfigureAwait(false);
                    continue;
                }
                accepted = _lifestream.AethernetTeleportById(route.Target.Id);
                if (!accepted)
                    await Task.Delay(200, ct).ConfigureAwait(false);
            }
            if (!accepted)
            {
                _log.Warning($"[NavexBridge] Lifestream refused aethernet teleport to shard {route.Target.Id} in territory {targetTerritory} even from source {route.Source.Id}.");
                continue;
            }

            if (_active is { } active)
                active.UsedLifestream = true;
            _log.Information($"[NavexBridge] City aethernet: source shard {route.Source.Id} (territory {here}) -> target shard {route.Target.Id} (territory {targetTerritory}, group {route.Target.Group}) at {route.Target.Position}.");
            await WaitForTerritoryAsync(targetTerritory, route.Target.Position, ct).ConfigureAwait(false);
            return;
        }

        throw new InvalidOperationException(
            $"Lifestream could not start an aethernet teleport to territory {targetTerritory} from any reachable source shard ({routes.Count} routes tried).");
    }

    private async Task WaitNavexReadyAsync(int mode, CancellationToken ct)
    {
        var waited = System.Diagnostics.Stopwatch.StartNew();
        var lastLogMs = -5000L;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            if (!_navex.IsAvailable())
                throw new InvalidOperationException("Navex IPC disappeared while waiting for its mesh.");

            var ready = mode == NavexMode.Ground ? _navex.IsGroundReady() : _navex.IsReady();
            if (ready)
            {
                if (waited.ElapsedMilliseconds > 500)
                    _log.Information($"[NavexBridge] Navex mesh ready for mode {mode} after {waited.ElapsedMilliseconds} ms (territory={CurrentTerritory()}).");
                return;
            }
            if (waited.ElapsedMilliseconds - lastLogMs >= 2000)
            {
                lastLogMs = waited.ElapsedMilliseconds;
                _log.Information(
                    $"[NavexBridge] Waiting for Navex ready: mode={mode}, IsReady={_navex.IsReady()}, groundReady={_navex.IsGroundReady()}, " +
                    $"flightSupported={_navex.IsFlightSupported()}, flightReady={_navex.IsFlightReady()}, building={_navex.IsBuilding()}, " +
                    $"groundProgress={_navex.GroundProgress():0.000}, flightProgress={_navex.FlightProgress():0.000}, territory={CurrentTerritory()}.");
            }
            await Task.Delay(200, ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Prepare the player before any Navex movement is sent. For Hybrid plans the
    /// mount is summoned first while Navex may still be building; only after that
    /// do we wait for the selected mode's mesh/planning readiness. If the mount
    /// cannot be summoned, fall back to Ground and wait for the ground mesh.
    /// This method never sends a Move command, so the character stays put while
    /// Navex is getting ready.
    /// </summary>
    private async Task<int> PrepareMoveModeAsync(string reason, int mode, CancellationToken ct)
    {
        if (mode == NavexMode.Hybrid &&
            !await _mount.EnsureMountedAsync(reason, ct).ConfigureAwait(false))
        {
            _log.Warning($"[NavexBridge] Continuing in Ground mode because the mount could not be summoned before Navex movement ({reason}).");
            mode = NavexMode.Ground;
        }

        await WaitNavexReadyAsync(mode, ct).ConfigureAwait(false);
        return mode;
    }

    private async Task MoveAndWaitAsync(Vector3 destination, int mode, float tolerance, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        // Mount while Navex is still getting ready; no movement is issued until
        // the selected mode (Hybrid, or Ground fallback) is ready.
        mode = await PrepareMoveModeAsync($"MTR move to {destination:f1}", mode, ct).ConfigureAwait(false);
        var startPosition = PlayerPosition();
        _log.Information(
            $"[NavexBridge] Requesting Navex move: dest={destination:f3}, mode={mode}, tolerance={tolerance:0.00}, player={startPosition:f3}, " +
            $"territory={CurrentTerritory()}, groundReady={_navex.IsGroundReady()}, flightSupported={_navex.IsFlightSupported()}, " +
            $"flightReady={_navex.IsFlightReady()}, building={_navex.IsBuilding()}.");
        var planId = _navex.MoveTo(destination, mode, tolerance);
        if (planId == 0)
            throw new NavexNoPathException($"Navex.Move.To refused the request to {destination} (mode={mode}, tolerance={tolerance}).");

        var watch = System.Diagnostics.Stopwatch.StartNew();
        var lastLogMs = -5000L;
        var lastState = -1;
        var lastStep = -1;
        var lastProgressMs = 0L;
        var lastProgressPosition = startPosition;
        _log.Information($"[NavexBridge] Navex move accepted: plan={planId}, dest={destination:f3}, mode={mode}, tolerance={tolerance:0.00}.");
        var invalidStreak = 0;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var info = _navex.PlanGetInfo(planId);
            var elapsed = watch.ElapsedMilliseconds;
            var nowPosition = PlayerPosition();
            var stateChanged = info.State != lastState;
            var stepChanged = info.State is 2 or 3 or 4 && info.CurrentStep != lastStep;
            if (stateChanged || stepChanged || elapsed - lastLogMs >= 2000)
            {
                lastLogMs = elapsed;
                _log.Information(
                    $"[NavexBridge] Navex move plan={planId} state={info.State} pathStatus={info.PathStatus} " +
                    $"step={info.CurrentStep}/{info.TotalSteps} action={info.CurrentAction} " +
                    $"player={nowPosition:f3} dest={destination:f3} movedFromStart={Vector3.Distance(startPosition, nowPosition):0.00} " +
                    $"movedSinceProgress={Vector3.Distance(lastProgressPosition, nowPosition):0.00} elapsedMs={elapsed}; " +
                    $"game: territory={CurrentTerritory()}, groundReady={_navex.IsGroundReady()}, flightSupported={_navex.IsFlightSupported()}, " +
                    $"flightReady={_navex.IsFlightReady()}, building={_navex.IsBuilding()}.");
            }
            lastState = info.State;
            lastStep = info.CurrentStep;

            if (info.State is 3 or 4)
            {
                if (Vector3.Distance(lastProgressPosition, nowPosition) >= 0.15f)
                {
                    lastProgressPosition = nowPosition;
                    lastProgressMs = elapsed;
                }
                else if (elapsed - lastProgressMs >= 5000 && elapsed - lastLogMs == 0)
                {
                    _log.Warning(
                        $"[NavexBridge] Navex plan {planId} has made no positional progress for {elapsed - lastProgressMs} ms: " +
                        $"state={info.State}, step={info.CurrentStep}/{info.TotalSteps}, action={info.CurrentAction}, " +
                        $"player={nowPosition:f3}, dest={destination:f3}.");
                }
            }
            switch (info.State)
            {
                case 5: // Arrived
                    return;
                case NavigationPlanStuck:
                    throw new InvalidOperationException($"Navex aborted the move to {destination} (stuck).");
                case NavigationPlanFailed:
                {
                    var partialEnd = info.PathStatus == 3 && info.Waypoints is { Count: > 0 } partialWaypoints
                                         ? partialWaypoints[^1]
                                         : (Vector3?)null;
                    if (partialEnd is { } reachableEnd)
                        _log.Information($"[NavexBridge] Navex returned a partial route to {destination}; closest reachable endpoint is {reachableEnd} ({Vector3.Distance(reachableEnd, destination):0.00} yalms away).");
                    throw new NavexNoPathException($"Navex found no path to {destination} (PathStatus={info.PathStatus}).", partialEnd);
                }
                case 6: // Canceled
                case 7: // UserCanceled
                    throw new OperationCanceledException($"Navex canceled plan {planId}.", ct);
                case 1: // Planning
                case 2: // Ready (managed moves pass through here briefly)
                case 3: // Moving
                case 4: // Paused
                    invalidStreak = 0;
                    break;
                default:
                    // Invalid means either not polled yet or the plan was evicted.
                    if (++invalidStreak > 30)
                        throw new InvalidOperationException($"Navex plan {planId} disappeared before reaching {destination}.");
                    break;
            }
            await Task.Delay(100, ct).ConfigureAwait(false);
        }
    }

    private async Task<bool> TryPartialWalkAsync(Vector3 target, MappingOptions? options, CancellationToken ct)
    {
        var start = PlayerPosition();
        var mode = ChooseMode(options);
        if (!_navex.IsGroundReady())
            return false;

        // The full destination has no route. Walk to a reachable point as far as
        // possible along the straight line toward it, backing off if Navex still
        // knows no path to the candidate (walls, disconnected islands, drops).
        for (var attempt = 0; attempt < 6; ++attempt)
        {
            ct.ThrowIfCancellationRequested();
            var fraction = 0.75f * MathF.Pow(0.55f, attempt);
            var candidate = Vector3.Lerp(start, target, fraction);
            Vector3? nearest = null;
            if (_navex.IsGroundReady())
                nearest = _navex.GroundNearest(candidate, GroundSearchHalfExtents);
            nearest ??= _navex.FlightNearest(candidate, new Vector3(3f, 5f, 3f));
            if (nearest is null)
                continue;
            if (Vector3.Distance(nearest.Value, start) < 0.75f)
                continue;

            try
            {
                await MoveAndWaitAsync(nearest.Value, mode, NormalArrivalToleranceInYalms, ct).ConfigureAwait(false);
                return true;
            }
            catch (NavexNoPathException)
            {
                // Try a nearer waypoint toward the start.
            }
        }

        throw new InvalidOperationException($"Navex could not find a reachable partial waypoint toward {target}.");
    }

    // ---------------------------------------------------------------- queries

    private bool CanReachCore(uint territory, Vector3 position, MappingOptions? options)
    {
        if (territory == 0 || !IsUsablePosition(position) || !_clientState.IsLoggedIn)
            return false;
        if (CurrentTerritory() == territory)
            return true;
        if (options?.UseAetherytes == false || !_lifestream.IsAvailable())
            return false;
        return IsReachableByLifestream(territory, options, position);
    }

    private int FindClosestDestinationCore((uint TerritoryId, Vector3 Position)[] destinations)
    {
        if (destinations is null || destinations.Length == 0 || !_clientState.IsLoggedIn)
            return -1;
        var here = PlayerPosition();
        var currentTerritory = CurrentTerritory();
        var bestIndex = -1;
        var bestScore = double.MaxValue;

        for (var i = 0; i < destinations.Length; ++i)
        {
            var (territory, position) = destinations[i];
            if (territory == 0 || !IsUsablePosition(position))
                continue;

            double score;
            if (territory == currentTerritory)
            {
                score = Vector3.Distance(here, position);
            }
            else
            {
                // Without an offline cost model we only can tell whether this
                // territory is reachable via a Lifestream aetheryte. Rank those
                // after all same-territory destinations and tie-break by order.
                if (!_lifestream.IsAvailable() || !IsReachableByLifestream(territory, null, position))
                    continue;
                score = 1_000_000d;
            }

            if (score < bestScore)
            {
                bestScore = score;
                bestIndex = i;
            }
        }

        return bestIndex;
    }

    // ---------------------------------------------------------------- helpers

    private uint CurrentTerritory() => _clientState.TerritoryType;

    private Vector3 PlayerPosition()
    {
        var player = _objects.LocalPlayer ?? throw new InvalidOperationException("No local player object is available.");
        return player.Position;
    }

    private Vector3? FindLiveObject(uint baseId, Vector3 near)
    {
        Vector3? best = null;
        var bestDistance = float.MaxValue;
        try
        {
            foreach (var obj in _objects)
            {
                if (obj is null || obj.BaseId != baseId)
                    continue;
                var position = obj.Position;
                if (!IsUsablePosition(position))
                    continue;
                var distance = Vector3.DistanceSquared(position, near);
                if (distance >= bestDistance)
                    continue;
                bestDistance = distance;
                best = position;
            }
        }
        catch (Exception ex)
        {
            _log.Debug($"[NavexBridge] live object scan for baseId={baseId} failed: {ex.Message}");
        }

        return best;
    }

    private async Task<LiveObjectMatch> ResolveLiveObjectAsync(uint territory, uint baseId, Vector3? near, MappingOptions? options, CancellationToken ct)
    {
        if (baseId == 0)
            throw new ArgumentException("A non-zero game object BaseId is required for lookup.");

        // The indexed catalog is the offline path: no teleport-and-wait for an
        // actor that the game only spawns after arriving in the zone.
        if (TryResolvePlacement(territory, baseId, out var indexed))
            return new LiveObjectMatch(baseId, indexed);

        var teleported = false;
        if (CurrentTerritory() != territory)
        {
            await TeleportToTerritoryAsync(territory, options, ct, near).ConfigureAwait(false);
            teleported = true;
        }

        var from = near ?? PlayerPosition();
        for (var attempt = 0; attempt < (teleported ? 40 : 1); ++attempt)
        {
            ct.ThrowIfCancellationRequested();
            var position = FindLiveObject(baseId, from);
            if (position is not null)
                return new LiveObjectMatch(baseId, position.Value);

            if (teleported && attempt < 39)
                await Task.Delay(250, ct).ConfigureAwait(false);
        }

        throw WithCode(new InvalidOperationException(
            $"Game object BaseId={baseId} has no indexed placement in territory {territory} and is not currently loaded there."), "UnknownLocation");
    }

    private sealed record LiveObjectMatch(uint BaseId, Vector3 Position);

    private bool TryResolvePlacement(uint territory, uint baseId, out Vector3 position)
    {
        if (_places.Value.TryGetFirstInTerritory(baseId, territory, out position))
            return true;
        return TryResolveAetheryte(baseId, territory, out position);
    }

    /// <summary>
    /// MappingTheRealm's PathToInteractableById also indexes aetherytes and
    /// aethernet shards. Those are not ENPC/EOBJ rows, so resolve them from the
    /// same embedded MTR snapshot catalog used for teleports.
    /// </summary>
    private bool TryResolveAetheryte(uint baseId, uint territory, out Vector3 position)
    {
        position = default;
        try
        {
            foreach (var node in _aetherytes.Value.InTerritory(territory))
            {
                if (node.Id != baseId || !IsUsablePosition(node.Position))
                    continue;
                position = node.Position;
                return true;
            }
        }
        catch (Exception ex)
        {
            _log.Debug($"[NavexBridge] aetheryte placement lookup baseId={baseId} territory={territory} failed: {ex.Message}");
        }
        return false;
    }

    private List<uint> FindTeleportCandidates(uint territory, MappingOptions? options)
    {
        var result = new List<uint>();
        try
        {
            HashSet<uint>? excluded = null;
            if (options?.ExcludedAetheryteIds is { Length: > 0 } excludedIds)
                excluded = new HashSet<uint>(excludedIds);

            foreach (var node in _aetherytes.Value.InTerritory(territory))
            {
                if (!node.IsMain)
                    continue;
                if (node.Id == 0 || excluded?.Contains(node.Id) == true)
                    continue;
                result.Add(node.Id);
            }
        }
        catch (Exception ex)
        {
            _log.Warning(ex, $"[NavexBridge] aetheryte catalog lookup for territory {territory} failed: {ex.Message}");
        }

        return result;
    }

    private List<AetheryteNode> GetAethernetNodes(uint territory)
    {
        var result = new List<AetheryteNode>();
        try
        {
            foreach (var node in _aetherytes.Value.InTerritory(territory))
            {
                if (node.Group == 0 || !IsUsablePosition(node.Position))
                    continue;
                result.Add(new AetheryteNode(node.Id, node.TerritoryId, node.Position, node.Group));
            }
        }
        catch (Exception ex)
        {
            _log.Warning(ex, $"[NavexBridge] aethernet node lookup for territory {territory} failed: {ex.Message}");
        }
        return result;
    }

    private List<AethernetRoute> FindAethernetRoutes(uint targetTerritory, MappingOptions? options, Vector3? finalPosition)
    {
        var result = new List<AethernetRoute>();
        try
        {
            if (options?.UseAethernet == false)
                return result;
            if (!_clientState.IsLoggedIn)
                return result;
            var here = CurrentTerritory();
            if (here == 0 || here == targetTerritory)
                return result;
            var sources = GetAethernetNodes(here);
            var targets = GetAethernetNodes(targetTerritory);
            if (sources.Count == 0 || targets.Count == 0)
                return result;

            HashSet<uint>? excluded = null;
            if (options?.ExcludedAetheryteIds is { Length: > 0 } excludedIds)
                excluded = new HashSet<uint>(excludedIds);
            var sourceGroups = sources
                .Where(n => excluded?.Contains(n.Id) != true)
                .Select(n => n.Group)
                .ToHashSet();
            if (sourceGroups.Count == 0)
                return result;

            var player = PlayerPosition();
            var orderedTargets = targets
                .Where(n => sourceGroups.Contains(n.Group) && excluded?.Contains(n.Id) != true)
                .OrderBy(n => finalPosition is null ? 0f : Vector3.Distance(n.Position, finalPosition.Value))
                .ThenBy(n => n.Id);
            foreach (var target in orderedTargets)
            {
                var group = target.Group;
                foreach (var source in sources
                             .Where(n => n.Group == group && excluded?.Contains(n.Id) != true)
                             .OrderBy(n => Vector3.DistanceSquared(n.Position, player))
                             .ThenBy(n => n.Id))
                    result.Add(new AethernetRoute(source, target));
            }
        }
        catch (Exception ex)
        {
            _log.Warning(ex, $"[NavexBridge] aethernet route lookup {CurrentTerritory()} -> {targetTerritory} failed: {ex.Message}");
        }
        return result;
    }

    /// <summary>
    /// Returns main-city aetherytes whose aethernet group matches a grouped node
    /// in the target territory. These are intermediate Lifestream teleports for
    /// targets in a city district that has no main aetheryte of its own.
    /// </summary>
    private List<AetheryteNode> FindGatewayAethernetHubs(uint targetTerritory, MappingOptions? options)
    {
        var result = new List<AetheryteNode>();
        try
        {
            if (options?.UseAethernet == false || options?.UseAetherytes == false)
                return result;

            HashSet<uint>? excluded = null;
            if (options?.ExcludedAetheryteIds is { Length: > 0 } excludedIds)
                excluded = new HashSet<uint>(excludedIds);

            var targetGroups = GetAethernetNodes(targetTerritory)
                .Select(n => n.Group)
                .Where(group => group != 0)
                .Distinct()
                .OrderBy(group => group);
            foreach (var group in targetGroups)
            {
                foreach (var node in _aetherytes.Value.MainNodesInGroup(group))
                {
                    if (excluded?.Contains(node.Id) == true || !IsUsablePosition(node.Position))
                        continue;
                    result.Add(new AetheryteNode(node.Id, node.TerritoryId, node.Position, node.Group));
                }
            }
        }
        catch (Exception ex)
        {
            _log.Warning(ex, $"[NavexBridge] gateway aetheryte lookup for territory {targetTerritory} failed: {ex.Message}");
        }
        return result;
    }

    private bool IsReachableByLifestream(uint territory, MappingOptions? options, Vector3? finalPosition)
        => FindTeleportCandidates(territory, options).Count > 0 ||
           FindAethernetRoutes(territory, options, finalPosition).Count > 0 ||
           FindGatewayAethernetHubs(territory, options).Count > 0;

    private float InteractionRange(float requested)
        => requested > 0f ? requested : DefaultInteractRangeInYalms;

    private static int ChooseMode(MappingOptions? options)
        => options?.UseMount == false || options?.UseFlight == false ? NavexMode.Ground : NavexMode.Hybrid;

    private static bool IsFinite(Vector3 v)
        => float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);

    private static bool IsUsablePosition(Vector3 v)
        => IsFinite(v) && v != Vector3.Zero;
}
