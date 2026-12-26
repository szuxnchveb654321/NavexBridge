using Dalamud.Plugin;
using Dalamud.Plugin.Ipc;

namespace NavexBridge.Ipc;

/// <summary>
/// Safe client for the small part of Lifestream we need: teleports, state,
/// cancellation. Lifestream registers these through ECommons.EzIPC, whose
/// default naming is "&lt;InternalName&gt;.&lt;MethodName&gt;".
/// </summary>
internal sealed class LifestreamIpc
{
    private readonly ICallGateSubscriber<bool> _isBusy;
    private readonly ICallGateSubscriber<object> _abort;
    private readonly ICallGateSubscriber<uint, byte, bool> _teleport;
    private readonly ICallGateSubscriber<uint, bool> _aethernetTeleportById;

    public LifestreamIpc(IDalamudPluginInterface pi)
    {
        _isBusy = pi.GetIpcSubscriber<bool>("Lifestream.IsBusy");
        _abort = pi.GetIpcSubscriber<object>("Lifestream.Abort");
        _teleport = pi.GetIpcSubscriber<uint, byte, bool>("Lifestream.Teleport");
        _aethernetTeleportById = pi.GetIpcSubscriber<uint, bool>("Lifestream.AethernetTeleportById");
    }

    public bool IsAvailable()
    {
        try
        {
            _ = _isBusy.InvokeFunc();
            return true;
        }
        catch
        {
            return false;
        }
    }

    public bool IsBusy()
    {
        try
        {
            return _isBusy.InvokeFunc();
        }
        catch
        {
            return false;
        }
    }

    public void Abort()
    {
        try
        {
            _abort.InvokeAction();
        }
        catch
        {
            // Lifestream is optional for same-territory routes.
        }
    }

    public bool Teleport(uint destination, byte subIndex = 0)
    {
        try
        {
            return _teleport.InvokeFunc(destination, subIndex);
        }
        catch
        {
            return false;
        }
    }

    public bool AethernetTeleportById(uint id)
    {
        try
        {
            return _aethernetTeleportById.InvokeFunc(id);
        }
        catch
        {
            return false;
        }
    }
}
