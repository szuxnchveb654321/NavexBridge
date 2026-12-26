using Dalamud.Game.Command;
using Dalamud.Interface.Windowing;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using NavexBridge.Ipc;

namespace NavexBridge;

public sealed class Plugin : IDalamudPlugin
{
    private const string Command = "/nxb";

    private readonly IDalamudPluginInterface _pi;
    private readonly ICommandManager _commands;
    private readonly IPluginLog _log;
    private readonly IFramework _framework;
    private readonly BridgeConfig _config;
    private readonly NavexIpc _navex;
    private readonly PlanService _plans;
    private readonly MoveService _moves;
    private readonly LifestreamIpc _lifestream;
    private readonly MountService _mount;
    private readonly CitySpeedService _citySpeed;
    private readonly TravelService _travel;
    private readonly VnavmeshFacade? _vnavmesh;
    private readonly AriadneFacade? _ariadne;
    private readonly MappingTheRealmFacade? _mappingTheRealm;
    private readonly WindowSystem _windows = new("NavexBridge");
    private readonly ConfigWindow _window;
    private readonly bool _hasProviders;
    private bool _disposed;
    private DateTime _nextIpcAuditUtc;
    private const int IpcAuditIntervalMs = 100;

    public Plugin(
        IDalamudPluginInterface pi,
        ICommandManager commands,
        IPluginLog log,
        IFramework framework,
        IClientState clientState,
        IObjectTable objects,
        ICondition condition)
    {
        _pi = pi;
        _commands = commands;
        _log = log;
        _framework = framework;

        _config = pi.GetPluginConfig() as BridgeConfig ?? new BridgeConfig();
        if (_config.Version < 2)
        {
            // v0.1.0 shipped only the vnavmesh surface enabled by default. From
            // v0.2.0 every documented provider surface is on unless turned off.
            _config.Version = 2;
            _config.EnableAriadneFacade = true;
            _config.EnableMappingTheRealmFacade = true;
            pi.SavePluginConfig(_config);
        }
        _config.PlanTimeoutMs = Math.Clamp(_config.PlanTimeoutMs, 500, 120000);
        _config.RouteTimeoutMs = Math.Clamp(_config.RouteTimeoutMs, 10000, 7200000);
        if (float.IsNaN(_config.Tolerance) || _config.Tolerance <= 0f)
            _config.Tolerance = 0.25f;

        _navex = new NavexIpc(pi, log);
        _plans = new PlanService(_navex, _config, log);
        _moves = new MoveService(_navex);
        _lifestream = new LifestreamIpc(pi);
        _mount = new MountService(framework, condition, log);
        _citySpeed = new CitySpeedService(clientState, condition, objects, _moves, _config, log);
        _travel = new TravelService(clientState, objects, log, _navex, _lifestream, _mount, _config);

        _window = new ConfigWindow(
            _config,
            SaveConfig,
            BuildStatus,
            () => _navex.IsGroundReady(),
            _plans.CancelAll,
            () =>
            {
                _travel.Stop();
                _plans.CancelAll();
                _moves.Stop();
            },
            () => _navex.Reload(),
            () => _navex.Rebuild());
        _window.IsOpen = _config.WindowOpen;
        _windows.AddWindow(_window);

        try
        {
            if (_config.EnableVnavmeshFacade)
            {
                _vnavmesh = new VnavmeshFacade(pi, _plans, _moves, _navex, _config, SaveConfig);
                _hasProviders = true;
            }

            if (_config.EnableAriadneFacade)
            {
                _ariadne = new AriadneFacade(pi, _plans, _moves, _navex, _config, SaveConfig, () => _vnavmesh is not null);
                _hasProviders = true;
            }

            if (_config.EnableMappingTheRealmFacade)
            {
                _mappingTheRealm = new MappingTheRealmFacade(pi, _travel);
                _hasProviders = true;
            }
        }
        catch (Exception ex)
        {
            _log.Error(ex, "[NavexBridge] failed to register IPC facade");
            DisposeProviders();
            throw;
        }

        pi.UiBuilder.Draw += Draw;
        pi.UiBuilder.OpenConfigUi += Toggle;
        pi.UiBuilder.OpenMainUi += Toggle;
        _commands.AddHandler(Command, new CommandInfo(OnCommand)
        {
            HelpMessage = "打开 NavexBridge 中控窗口；NavexBridge 把各类寻路请求转交给 Navex。",
            ShowInHelp = true,
        });
        _framework.Update += OnFrameworkUpdate;

        _log.Information($"[NavexBridge] loaded. vnavmesh facade={_config.EnableVnavmeshFacade}, Ariadne facade={_config.EnableAriadneFacade}, MappingTheRealm facade={_config.EnableMappingTheRealmFacade}, Navex IPC reachable={_navex.IsAvailable()} (ground ready={_navex.IsGroundReady()}), Lifestream IPC reachable={_lifestream.IsAvailable()}");
    }

    private void OnCommand(string command, string args) => Toggle();

    /// <summary>
    /// Dalamud IPC names are global and unloading ANY provider clears the slot,
    /// even if this bridge registered last. Ariadne has the same problem and
    /// solves it by probing ownership and re-claiming. Do that here for every
    /// surface so consumers keep working when the original provider is disabled
    /// or re-enabled later.
    /// </summary>
    private void OnFrameworkUpdate(IFramework framework)
    {
        _citySpeed.Update();

        var now = DateTime.UtcNow;
        if (now < _nextIpcAuditUtc)
            return;
        _nextIpcAuditUtc = now.AddMilliseconds(IpcAuditIntervalMs);

        if (_vnavmesh?.EnsureOwned() == true)
            _log.Warning("[NavexBridge] vnavmesh.* IPC slot was cleared or overwritten by another provider; reclaimed.");
        if (_ariadne?.EnsureOwned() == true)
            _log.Warning("[NavexBridge] Ariadne.* IPC slot was cleared or overwritten by another provider; reclaimed.");
        if (_mappingTheRealm?.EnsureOwned() == true)
            _log.Warning("[NavexBridge] MappingTheRealm.* IPC slot was cleared or overwritten by another provider; reclaimed.");
    }

    private void Toggle()
    {
        _window.IsOpen = !_window.IsOpen;
        _config.WindowOpen = _window.IsOpen;
        _pi.SavePluginConfig(_config);
    }

    private void SaveConfig()
    {
        _config.WindowOpen = _window.IsOpen;
        _pi.SavePluginConfig(_config);
    }

    private string BuildStatus()
    {
        var missing = MissingPresenceAliases();
        var suffix = missing.Length == 0
            ? ""
            : $" | 身份占位未加载: {string.Join(", ", missing)}（部分插件会因此拒绝工作，请运行 install_presence.py 后重启游戏）";
        return BuildEngineStatus() + suffix;
    }

    private string[] MissingPresenceAliases()
    {
        var loaded = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var plugin in _pi.InstalledPlugins)
        {
            if (plugin.IsLoaded)
                loaded.Add(plugin.InternalName);
        }

        var missing = new List<string>();
        if (_config.EnableVnavmeshFacade && !loaded.Contains("vnavmesh"))
            missing.Add("vnavmesh");
        if (_config.EnableMappingTheRealmFacade && !loaded.Contains("MappingTheRealm"))
            missing.Add("MappingTheRealm");
        return missing.ToArray();
    }

    private string BuildEngineStatus()
    {
        if (!_navex.IsAvailable())
            return "未检测到 Navex（或 Navex 尚未完成载入）：所有兼容接口当前返回未就绪 / 空结果。请确认 Navex 已安装并启用。";

        return $"Navex: 地面网格 {(_navex.IsGroundReady() ? "就绪" : (_navex.IsBuilding() ? "构建中" : "未就绪"))} | 飞行网格 " +
               $"{(_navex.IsFlightSupported() ? (_navex.IsFlightReady() ? "就绪" : "未就绪") : "此区域不需要")} | " +
               $"进度 地面 {_navex.GroundProgress():0.##} / 飞行 {_navex.FlightProgress():0.##} | " +
               $"等待中的寻路 {_plans.PendingCount} | 当前移动 {(_moves.IsRunning() ? "进行中" : "空闲")} | " +
               $"Lifestream {(_lifestream.IsAvailable() ? "已连接" : "未检测到")} | MTR 路线 {(_travel.IsPathing ? "进行中" : "空闲")}";
    }

    private void Draw() => _windows.Draw();

    private void DisposeProviders()
    {
        _mappingTheRealm?.Dispose();
        _ariadne?.Dispose();
        _vnavmesh?.Dispose();
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;

        _pi.UiBuilder.Draw -= Draw;
        _pi.UiBuilder.OpenConfigUi -= Toggle;
        _pi.UiBuilder.OpenMainUi -= Toggle;
        _framework.Update -= OnFrameworkUpdate;
        _commands.RemoveHandler(Command);

        // Stop anything this plugin started before releasing the IPC names.
        // When a facade is enabled Navex must not keep following a path after the
        // consumer that asked for it has lost its bridge.
        _travel.Stop();
        if (_hasProviders)
        {
            _plans.CancelAll();
            _moves.Stop();
        }

        DisposeProviders();
        _windows.RemoveAllWindows();
    }
}
