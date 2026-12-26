using Dalamud.Plugin;

namespace NavexBridge.Presence;

/// <summary>
/// Identity-only plugin. It has no travel logic of its own; it exists so
/// Dalamud's loaded-plugin list reports the MappingTheRealm internal name,
/// which Questionable and similar consumers require before using MappingTheRealm.*.
/// </summary>
public sealed class Plugin : IDalamudPlugin
{
    public Plugin(IDalamudPluginInterface pi, Dalamud.Plugin.Services.IPluginLog log)
    {
        log.Information("[NavexBridge.Presence] MappingTheRealm 身份占位插件已加载（本身不提供寻路）。");
    }

    public void Dispose()
    {
    }
}
