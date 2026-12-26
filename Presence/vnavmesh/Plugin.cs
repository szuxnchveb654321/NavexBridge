using Dalamud.Plugin;

namespace NavexBridge.Presence;

/// <summary>
/// Identity-only plugin. It has no navigation logic of its own; it exists so
/// Dalamud's loaded-plugin list reports the vnavmesh internal name, which many
/// consumers require before they will use the vnavmesh.* IPC facade.
/// </summary>
public sealed class Plugin : IDalamudPlugin
{
    public Plugin(IDalamudPluginInterface pi, Dalamud.Plugin.Services.IPluginLog log)
    {
        log.Information("[NavexBridge.Presence] vnavmesh 身份占位插件已加载（本身不提供寻路）。");
    }

    public void Dispose()
    {
    }
}
