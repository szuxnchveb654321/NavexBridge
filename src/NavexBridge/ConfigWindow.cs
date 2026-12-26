using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Windowing;

namespace NavexBridge;

/// <summary>Small control panel: switches, timer, and paths through to Navex.</summary>
internal sealed class ConfigWindow : Window
{
    private readonly BridgeConfig _config;
    private readonly Action _save;
    private readonly Func<string> _status;
    private readonly Func<bool> _navexReady;
    private readonly Action _cancelPlanning;
    private readonly Action _stopMove;
    private readonly Action _reload;
    private readonly Action _rebuild;

    public ConfigWindow(
        BridgeConfig config,
        Action save,
        Func<string> status,
        Func<bool> navexReady,
        Action cancelPlanning,
        Action stopMove,
        Action reload,
        Action rebuild)
        : base("NavexBridge 中控###NavexBridge.Config")
    {
        _config = config;
        _save = save;
        _status = status;
        _navexReady = navexReady;
        _cancelPlanning = cancelPlanning;
        _stopMove = stopMove;
        _reload = reload;
        _rebuild = rebuild;
        Flags = ImGuiWindowFlags.AlwaysAutoResize;
        SizeConstraints = new WindowSizeConstraints
        {
            MinimumSize = new Vector2(480f, 0f),
            MaximumSize = new Vector2(700f, float.MaxValue),
        };
    }

    public override void Draw()
    {
        var ready = _navexReady();

        ImGui.TextWrapped("NavexBridge：把各插件的寻路请求转成 Navex 的计划与移动。");
        ImGui.TextColored(ready ? new Vector4(0.45f, 0.9f, 0.55f, 1f) : new Vector4(1f, 0.65f, 0.3f, 1f),
            _status());
        ImGui.Separator();

        ImGui.Text("提供方（改动后重启插件 / 重载 NavexBridge 生效）");
        var vnav = _config.EnableVnavmeshFacade;
        if (ImGui.Checkbox("注册 vnavmesh.* 兼容接口（多数插件走这里）", ref vnav))
        {
            _config.EnableVnavmeshFacade = vnav;
            _save();
        }
        var ariadne = _config.EnableAriadneFacade;
        if (ImGui.Checkbox("注册 Ariadne.* 基础接口（仅供 Ariadne 系消费者）", ref ariadne))
        {
            _config.EnableAriadneFacade = ariadne;
            _save();
        }
        var mtr = _config.EnableMappingTheRealmFacade;
        if (ImGui.Checkbox("注册 MappingTheRealm.* 接口（MTR 系消费者；Navex + Lifestream）", ref mtr))
        {
            _config.EnableMappingTheRealmFacade = mtr;
            _save();
        }

        if (_config.EnableVnavmeshFacade || _config.EnableAriadneFacade || _config.EnableMappingTheRealmFacade)
        {
            ImGui.TextWrapped("提示：先勾选要提供的兼容接口并重载 NavexBridge，再禁用对应的原提供方（vnavmesh / Ariadne / MappingTheRealm 本体）。同名 IPC 同时注册会互相覆盖，谁最后加载谁生效。Navex 本体必须保持启用；MappingTheRealm.* 的跨区路线还需要 Lifestream。");
        }

        ImGui.Separator();
        ImGui.Text("寻路选项");
        var timeout = _config.PlanTimeoutMs;
        if (ImGui.InputInt("单次寻路超时 (ms)", ref timeout, 500, 500))
        {
            _config.PlanTimeoutMs = Math.Clamp(timeout, 500, 120000);
            _save();
            ImGui.Text($"已调整为 {_config.PlanTimeoutMs} ms");
        }
        var tol = _config.Tolerance;
        if (ImGui.InputFloat("默认终点容差 (yalm)", ref tol, 0.05f, 0.25f, "%.2f"))
        {
            _config.Tolerance = Math.Clamp(tol, 0.001f, 20f);
            _save();
        }
        var routeSeconds = Math.Max(1, _config.RouteTimeoutMs / 1000);
        if (ImGui.InputInt("MTR 整条路线超时 (秒)", ref routeSeconds, 30, 120))
        {
            _config.RouteTimeoutMs = Math.Clamp(routeSeconds, 10, 7200) * 1000;
            _save();
        }
        var autoLoad = _config.AutoLoad;
        if (ImGui.Checkbox("AutoLoad 状态位（只影响读取该查询的消费者）", ref autoLoad))
        {
            _config.AutoLoad = autoLoad;
            _save();
        }
        var alignCamera = _config.AlignCamera;
        if (ImGui.Checkbox("AlignCamera 状态位（只影响读取该查询的消费者）", ref alignCamera))
        {
            _config.AlignCamera = alignCamera;
            _save();
        }

        ImGui.Separator();
        ImGui.Text("主城自动加速（仅 Navex 正在移动时）");
        var citySprint = _config.AutoCitySprint;
        if (ImGui.Checkbox("自动使用冲刺 / Sprint（冷却完成后再次自动使用）", ref citySprint))
        {
            _config.AutoCitySprint = citySprint;
            _save();
        }
        var cityPeloton = _config.AutoCityPeloton;
        if (ImGui.Checkbox("自动使用速行 / Peloton（仅能使用该技能的职业生效）", ref cityPeloton))
        {
            _config.AutoCityPeloton = cityPeloton;
            _save();
        }
        ImGui.TextWrapped("生效条件：主城/带以太网城区、步行、脱战、Navex 计划正在移动且终点直线距离至少 8 yalm。上坐骑、飞行、小范围挪步和战斗中不会使用。");

        ImGui.Separator();
        ImGui.Text("当前会话");
        ImGui.BeginDisabled(!ready);
        if (ImGui.Button("热重载 Navex 网格"))
            _reload();
        ImGui.SameLine();
        if (ImGui.Button("重建当前区域网格"))
            _rebuild();
        ImGui.EndDisabled();
        ImGui.SameLine();
        if (ImGui.Button("取消等待中的寻路"))
            _cancelPlanning();
        ImGui.SameLine();
        if (ImGui.Button("停止移动"))
            _stopMove();

        ImGui.Separator();
        ImGui.TextWrapped("计划/移动的实际引擎是 Navex：所有移动都由 Navex 规划并执行，本插件不带自己的网格、算路或角色位移。");
    }

    public override void OnClose() => _save();
}
