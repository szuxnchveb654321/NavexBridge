using Dalamud.Game.ClientState.Conditions;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.UI;
using NativeControl = FFXIVClientStructs.FFXIV.Client.Game.Control.Control;

namespace NavexBridge;

/// <summary>
/// Navex's Hybrid planner emits Takeoff/Fly steps in flight-capable zones, but its
/// Takeoff driver returns PauseTimer forever when FlightAllowedStatus is NotMounted.
/// It never summons a mount itself. This service summons the mount roulette on the
/// framework thread before handing a Hybrid move to Navex. If mounting is impossible
/// (combat, cooldown, player settings) the caller falls back to Ground mode so a
/// route can still walk instead of hanging on the Takeoff step.
/// </summary>
internal sealed class MountService
{
    private const uint MountRouletteGeneralActionId = 9;
    private const uint MountSettleDelayMs = 350;
    private const int MountTimeoutMs = 8000;

    private readonly IFramework _framework;
    private readonly ICondition _condition;
    private readonly IPluginLog _log;
    private long _nextAttemptTicks;

    public MountService(IFramework framework, ICondition condition, IPluginLog log)
    {
        _framework = framework;
        _condition = condition;
        _log = log;
    }

    public bool IsMounted
    {
        get
        {
            try
            {
                return _condition[ConditionFlag.Mounted];
            }
            catch
            {
                return false;
            }
        }
    }

    /// <summary>True when the current zone would allow flying once mounted (or already does).</summary>
    public static unsafe bool CanUseFlightInCurrentZone()
    {
        try
        {
            var status = NativeControl.GetFlightAllowedStatus();
            if (status == NativeControl.FlightAllowedStatus.CanFly)
                return true;
            if (status != NativeControl.FlightAllowedStatus.NotMounted)
                return false;

            var uiState = UIState.Instance();
            if (uiState == null || !uiState->PlayerState.IsLoaded || !uiState->PlayerState.CanFly)
                return false;

            var territoryInfo = TerritoryInfo.Instance();
            return territoryInfo == null ||
                   (!territoryInfo->FlyingDisabled &&
                    !territoryInfo->MountsAndOrnamentsDisabled &&
                    !territoryInfo->LalafellOnly);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Returns true when flying is impossible/not needed in this zone (so Hybrid stays
    /// safe) OR the player is now mounted. Returns false only when flight is possible
    /// here, the player is still on foot after trying, so the caller should use Ground.
    /// </summary>
    public async Task<bool> EnsureMountedAsync(string reason, CancellationToken ct)
    {
        if (IsMounted)
            return true;
        if (!CanUseFlightInCurrentZone())
            return true;

        _log.Information($"[NavexBridge] Hybrid route needs a mount for {reason}; summoning roulette (general action {MountRouletteGeneralActionId}).");
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var attempts = 0;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            if (IsMounted)
            {
                // Let the mount animation settle so GetFlightAllowedStatus reports CanFly
                // by the time Navex enters its first Takeoff step.
                _log.Information($"[NavexBridge] Mount summoned after {watch.ElapsedMilliseconds} ms ({attempts} attempts); continuing Hybrid move.");
                await Task.Delay((int)MountSettleDelayMs, ct).ConfigureAwait(false);
                return true;
            }
            if (watch.ElapsedMilliseconds >= MountTimeoutMs)
                break;

            const long attemptIntervalTicks = 500 * TimeSpan.TicksPerMillisecond;
            if (Environment.TickCount64 * TimeSpan.TicksPerMillisecond >= Interlocked.Read(ref _nextAttemptTicks))
            {
                Interlocked.Exchange(ref _nextAttemptTicks, Environment.TickCount64 * TimeSpan.TicksPerMillisecond + attemptIntervalTicks);
                Interlocked.Increment(ref attempts);
                await _framework.RunOnFrameworkThread(TrySummonOnFrameworkThread).ConfigureAwait(false);
            }
            await Task.Delay(100, ct).ConfigureAwait(false);
        }

        _log.Warning($"[NavexBridge] Auto-mount failed after {MountTimeoutMs} ms ({attempts} attempts; mounted={IsMounted}); falling back to Ground for {reason}.");
        return false;
    }

    private unsafe void TrySummonOnFrameworkThread()
    {
        try
        {
            if (_condition[ConditionFlag.Mounted])
                return;

            var actionManager = ActionManager.Instance();
            if (actionManager == null)
            {
                _log.Warning("[NavexBridge] Auto-mount skipped: ActionManager.Instance() was null.");
                return;
            }

            var status = actionManager->GetActionStatus(ActionType.GeneralAction, MountRouletteGeneralActionId);
            _log.Information($"[NavexBridge] Auto-mount: Mount Roulette (GeneralAction {MountRouletteGeneralActionId}) status={status}.");
            if (status != 0)
                return;

            var used = actionManager->UseAction(ActionType.GeneralAction, MountRouletteGeneralActionId);
            _log.Information($"[NavexBridge] Auto-mount: UseAction(GeneralAction {MountRouletteGeneralActionId}) returned {used}; mounted={_condition[ConditionFlag.Mounted]}.");
        }
        catch (Exception ex)
        {
            _log.Warning(ex, "[NavexBridge] Auto-mount attempt threw.");
        }
    }
}
