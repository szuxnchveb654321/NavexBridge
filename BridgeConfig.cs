using Dalamud.Configuration;

namespace NavexBridge;

public sealed class BridgeConfig : IPluginConfiguration
{
    public int Version { get; set; } = 2;

    // vnavmesh.* is the surface every existing consumer speaks. On by default.
    public bool EnableVnavmeshFacade { get; set; } = true;

    // Ariadne.* is a different, newer, partially-covered surface. Never enable
    // while the real Ariadne plugin is loaded.
    public bool EnableAriadneFacade { get; set; } = true;

    // MappingTheRealm.* is a high-level travel API. Local pathing/movement is
    // Navex; zone changes are delegated to Lifestream. Never enable while the
    // real MappingTheRealm plugin is loaded (both own the same IPC names).
    public bool EnableMappingTheRealmFacade { get; set; } = true;

    // Whole-route timeout for MappingTheRealm.* calls (the consumer cancels via Stop).
    public int RouteTimeoutMs { get; set; } = 600000;

    // How long a synchronous facade query may block before it cancels the Navex plan.
    public int PlanTimeoutMs { get; set; } = 15000;

    // Local emulation of vnavmesh-owned settings that Navex has no IPC for.
    public bool AutoLoad { get; set; } = true;
    public bool AlignCamera { get; set; } = false;
    public float Tolerance { get; set; } = 0.25f;
    public bool DtrShown { get; set; } = false;
    public bool WindowOpen { get; set; } = false;

    // Main-city movement acceleration (on foot, out of combat, actively moving
    // on a sufficiently long Navex plan). Both default on.
    public bool AutoCitySprint { get; set; } = true;
    public bool AutoCityPeloton { get; set; } = true;
}
