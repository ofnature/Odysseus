using System;
using Dalamud.Plugin;
using Dalamud.Plugin.Ipc;

namespace Odysseus.Services.Ipc;

/// <summary>
/// Keeps Charon off the hand-over windows while a run fills them: with both picking the item, the game
/// kept the rest of the items locked until a relog (2026-12-26).
///
/// <para>
/// <c>Charon.TurnIn.Pause(seconds)</c> has a time limit (Charon caps it at 300). It is renewed while a
/// run goes and ended (0) when the run ends, and a crash simply stops the renewals, so Charon is never
/// left switched off. Without Charon, or with one from before the gate, nothing is paused.
/// </para>
/// </summary>
/// <param name="pause">Asks Charon for this many seconds; false when it did not take it.</param>
public sealed class CharonTurnInIpc(Func<int, bool> pause)
{
    public static readonly TimeSpan RenewEvery = TimeSpan.FromSeconds(20);
    public const int PauseSeconds = 60;

    private DateTime _askedAt;
    private bool _paused;

    public CharonTurnInIpc(IDalamudPluginInterface pluginInterface) : this(Gate(pluginInterface)) { }

    /// <summary>Every frame.</summary>
    public void Tick(bool running, DateTime now)
    {
        if (!running)
        {
            if (_paused) pause(0);
            _paused = false;
            _askedAt = default;
            return;
        }
        if (now - _askedAt < RenewEvery) return;   // also when Charon was not there: not every frame
        _askedAt = now;
        _paused = pause(PauseSeconds);
    }

    private static Func<int, bool> Gate(IDalamudPluginInterface pluginInterface)
    {
        ICallGateSubscriber<int, bool>? gate = null;
        return seconds =>
        {
            try { return (gate ??= pluginInterface.GetIpcSubscriber<int, bool>("Charon.TurnIn.Pause")).InvokeFunc(seconds); }
            catch { return false; }   // Charon not loaded, or too old to have the gate
        };
    }
}
