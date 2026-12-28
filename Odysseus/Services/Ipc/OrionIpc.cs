using System;
using Dalamud.Plugin;
using Dalamud.Plugin.Ipc;

namespace Odysseus.Services.Ipc;

/// <summary>
/// Orion, wrapped — hunts monsters for the drops a craft needs, over the gates it publishes
/// (<c>Orion.Hunt.*</c>, Orion 0.1.12): it changes to the highest combat class, goes to where the
/// monsters are, and Daedalus fights. Fail-open like every handoff: without Orion, or with one from
/// before the gates, there is no hunter and the craft stops short as it always did.
/// </summary>
public sealed class OrionIpc(IDalamudPluginInterface pluginInterface, Action<string>? log = null) : Leves.IHunter
{
    private ICallGateSubscriber<uint, bool>? _isDrop;
    private ICallGateSubscriber<uint, string>? _whyNot;
    private ICallGateSubscriber<uint, int, string>? _start;
    private ICallGateSubscriber<bool>? _isRunning;
    private ICallGateSubscriber<string>? _status;
    private ICallGateSubscriber<object?>? _stop;

    public string Name => "Orion";

    public bool Available
    {
        get
        {
            try { return (_start ??= pluginInterface.GetIpcSubscriber<uint, int, string>("Orion.Hunt.Start")).HasFunction; }
            catch { return false; }
        }
    }

    public bool IsDrop(uint itemId)
        => Call(() => (_isDrop ??= pluginInterface.GetIpcSubscriber<uint, bool>("Orion.Hunt.IsDrop")).InvokeFunc(itemId), false);

    public string WhyNot(uint itemId)
        => Call(() => (_whyNot ??= pluginInterface.GetIpcSubscriber<uint, string>("Orion.Hunt.WhyNot")).InvokeFunc(itemId), "Orion is not answering");

    public string Start(uint itemId, int count)
        => Call(() => (_start ??= pluginInterface.GetIpcSubscriber<uint, int, string>("Orion.Hunt.Start")).InvokeFunc(itemId, count), "Orion is not answering");

    public bool IsHunting
        => Call(() => (_isRunning ??= pluginInterface.GetIpcSubscriber<bool>("Orion.Hunt.IsRunning")).InvokeFunc(), false);

    public string Status
        => Call(() => (_status ??= pluginInterface.GetIpcSubscriber<string>("Orion.Hunt.Status")).InvokeFunc(), "Orion is not answering");

    public void Stop()
        => Call(() => { (_stop ??= pluginInterface.GetIpcSubscriber<object?>("Orion.Hunt.Stop")).InvokeAction(); return true; }, false);

    private T Call<T>(Func<T> call, T without)
    {
        try { return call(); }
        catch (Exception ex)
        {
            log?.Invoke($"Orion did not answer: {ex.GetType().Name}: {ex.Message}");
            return without;
        }
    }
}
