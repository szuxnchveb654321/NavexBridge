using System.Numerics;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;

namespace NavexBridge;

/// <summary>
/// Applies the two main-city running conveniences while Navex is actively moving
/// us on foot: Sprint (GeneralAction 4) and Peloton (Action 7557, for jobs that
/// can use it). Only city territories with an aethernet network qualify, only
/// out of combat, and only for a move whose destination is at least 8 yalms away
/// so short interaction steps do not waste the cooldowns.
/// </summary>
internal sealed class CitySpeedService
{
    private const uint SprintGeneralActionId = 4;
    private const uint PelotonActionId = 7557;
    private const int StateMoving = 3;
    private const float MinimumPlanDistanceYalms = 8f;
    private const long PollIntervalMs = 200;
    private const long ActionRetryIntervalMs = 1000;

    private readonly IClientState _clientState;
    private readonly ICondition _condition;
    private readonly IObjectTable _objects;
    private readonly MoveService _moves;
    private readonly BridgeConfig _config;
    private readonly IPluginLog _log;
    private readonly MtrAetheryteIndex _aetherytes;
    private long _nextPollTick;
    private long _nextSprintTryTick;
    private long _nextPelotonTryTick;
    private int _lastSprintStatus = int.MinValue;
    private int _lastPelotonStatus = int.MinValue;
    private uint _announcedTerritory;

    public CitySpeedService(
        IClientState clientState,
        ICondition condition,
        IObjectTable objects,
        MoveService moves,
        BridgeConfig config,
        IPluginLog log)
    {
        _clientState = clientState;
        _condition = condition;
        _objects = objects;
        _moves = moves;
        _config = config;
        _log = log;
        _aetherytes = MtrAetheryteIndex.Load();
    }

    /// <summary>Must be called from the framework thread (IFramework.Update).</summary>
    public void Update()
    {
        if (!_config.AutoCitySprint && !_config.AutoCityPeloton)
            return;

        var now = Environment.TickCount64;
        if (now < _nextPollTick)
            return;
        _nextPollTick = now + PollIntervalMs;

        try
        {
            if (!_clientState.IsLoggedIn)
            {
                ResetCityTracking();
                return;
            }

            var territory = _clientState.TerritoryType;
            if (!_aetherytes.IsCityWithAethernet(territory))
            {
                ResetCityTracking();
                return;
            }

            // Buffs cannot be used mounted, and we do not spend them in combat
            // or while the game considers the character busy.
            if (_condition[ConditionFlag.Mounted] || _condition[ConditionFlag.InCombat] ||
                _condition[ConditionFlag.BetweenAreas] || _condition[ConditionFlag.Occupied])
                return;

            var info = _moves.CurrentInfo();
            if (info.State != StateMoving)
                return;
            if (info.Destination is not { } destination)
                return;
            var player = _objects.LocalPlayer;
            if (player is null)
                return;
            var distance = Vector3.Distance(player.Position, destination);
            if (distance < MinimumPlanDistanceYalms)
                return;

            if (_announcedTerritory != territory)
            {
                _announcedTerritory = territory;
                _log.Information(
                    $"[NavexBridge] City speed active in territory {territory}: remaining={distance:0.0} yalms, " +
                    $"sprint={_config.AutoCitySprint}, peloton={_config.AutoCityPeloton}.");
            }

            if (_config.AutoCitySprint && now >= _nextSprintTryTick)
            {
                _nextSprintTryTick = now + ActionRetryIntervalMs;
                TryUse(ActionType.GeneralAction, SprintGeneralActionId, "Sprint/冲刺", ref _lastSprintStatus);
            }

            if (_config.AutoCityPeloton && now >= _nextPelotonTryTick)
            {
                _nextPelotonTryTick = now + ActionRetryIntervalMs;
                TryUse(ActionType.Action, PelotonActionId, "Peloton/速行", ref _lastPelotonStatus);
            }
        }
        catch (Exception ex)
        {
            // Never let a convenience feature break Navex movement.
            _log.Debug($"[NavexBridge] City speed check failed: {ex.Message}");
        }
    }

    private void ResetCityTracking()
    {
        _announcedTerritory = 0;
        _lastSprintStatus = int.MinValue;
        _lastPelotonStatus = int.MinValue;
    }

    private unsafe void TryUse(ActionType type, uint actionId, string displayName, ref int lastStatus)
    {
        var actionManager = ActionManager.Instance();
        if (actionManager == null)
            return;

        var status = (int)actionManager->GetActionStatus(type, actionId);
        if (status != 0)
        {
            if (status != lastStatus)
            {
                lastStatus = status;
                _log.Debug($"[NavexBridge] City speed: {displayName} ({type} {actionId}) not usable yet, status={status}.");
            }
            return;
        }

        lastStatus = 0;
        var used = actionManager->UseAction(type, actionId);
        if (used)
        {
            _log.Information($"[NavexBridge] City speed: used {displayName} ({type} {actionId}).");
        }
        else
        {
            _log.Warning($"[NavexBridge] City speed: UseAction for {displayName} ({type} {actionId}) returned false despite status 0.");
        }
    }
}
