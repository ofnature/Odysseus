using Odysseus.Services.Ipc;
using Xunit;

namespace Odysseus.Tests;

public class CharonTurnInIpcTests
{
    private readonly List<int> _asked = [];
    private bool _there = true;
    private DateTime _now = new(2026, 12, 26, 22, 40, 0, DateTimeKind.Utc);

    private void Tick(CharonTurnInIpc ipc, bool running, int seconds)
    {
        for (var i = 0; i < seconds; i++, _now = _now.AddSeconds(1)) ipc.Tick(running, _now);
    }

    [Fact]
    public void Charon_is_paused_at_once_kept_paused_for_the_run_and_released_after_it()
    {
        var ipc = new CharonTurnInIpc(s => { _asked.Add(s); return _there; });
        Tick(ipc, running: false, 5);
        Assert.Empty(_asked);

        ipc.Tick(true, _now);
        Assert.Equal([60], _asked);
        Tick(ipc, running: true, 50);
        Assert.Equal([60, 60, 60], _asked);      // renewed well inside the minute

        Tick(ipc, running: false, 5);
        Assert.Equal([60, 60, 60, 0], _asked);   // once
        ipc.Tick(true, _now);
        Assert.Equal(60, _asked[^1]);            // the next run asks at once
    }

    [Fact]
    public void Without_Charon_nothing_is_released_and_it_is_not_asked_every_frame()
    {
        _there = false;
        var ipc = new CharonTurnInIpc(s => { _asked.Add(s); return _there; });
        Tick(ipc, running: true, 30);
        Tick(ipc, running: false, 5);
        Assert.Equal([60, 60], _asked);
    }
}
