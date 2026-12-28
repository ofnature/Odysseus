using System;
using System.Collections.Generic;
using System.Linq;
using Odysseus.Services.Leves;

namespace Odysseus.Services.Deliveries;

public enum SpendRunState
{
    Idle,
    /// <summary>On the way to an exchange, or buying there.</summary>
    Buy,
    Done,
    /// <summary>Stopped on purpose — the reason is in <see cref="SpendRunner.StatusLine"/>.</summary>
    Blocked,
    Faulted,
}

/// <summary>
/// Buys what a <see cref="SpendPlan"/> lists, one exchange after the other, with the buyer the leves use. Each thing
/// is seen to arrive before the next is asked for, and the first that does not ends it.
/// </summary>
/// <param name="exchanges">In the order <see cref="ScripOffer.Site"/> counts them.</param>
public sealed class SpendRunner(IReadOnlyList<MaterialBuyer> exchanges, Func<uint, int> held, Action<string> log)
{
    private readonly Queue<IGrouping<int, SpendLine>> _visits = new();
    private List<(SpendLine Line, int Before)> _lines = [];
    private int[] _arrived = [];
    private MaterialBuyer? _buyer;

    public SpendRunState State { get; private set; } = SpendRunState.Idle;
    public string StatusLine { get; private set; } = string.Empty;

    /// <summary>How many things the run has bought. A book may be read, and gone from the bags, before the run is over.</summary>
    public int Bought => _arrived.Sum();

    private void Count()
    {
        for (var i = 0; i < _lines.Count; i++)
            _arrived[i] = Math.Max(_arrived[i], Math.Clamp(held(_lines[i].Line.Offer.ItemId) - _lines[i].Before, 0, _lines[i].Line.Quantity));
    }

    public bool IsFinished => State != SpendRunState.Buy;

    /// <summary>Begin spending. False with a reason in <see cref="StatusLine"/>.</summary>
    public bool Start(SpendPlan plan)
    {
        if (plan.IsEmpty)
        {
            StatusLine = plan.Summary;
            return false;
        }
        _lines = plan.Lines.Select(l => (l, held(l.Offer.ItemId))).ToList();
        _arrived = new int[_lines.Count];
        _visits.Clear();
        foreach (var visit in plan.Lines.GroupBy(l => l.Offer.Site)) _visits.Enqueue(visit);
        _buyer = null;
        State = SpendRunState.Buy;
        StatusLine = plan.Summary;
        log($"Spending scrips: {string.Join(", ", plan.Lines.Select(l => $"{l.Quantity} × {l.Offer.Name} ({l.Total:N0})"))}.");
        return true;
    }

    public void Stop()
    {
        if (IsFinished) return;
        _buyer?.Cancel();
        State = SpendRunState.Idle;
        StatusLine = $"Stopped after {Bought} item(s).";
        log($"Spending scrips: {StatusLine}");
    }

    public void Tick()
    {
        if (IsFinished) return;
        try
        {
            if (_buyer is { Busy: true } buyer)
            {
                buyer.Tick();
                Count();
                StatusLine = buyer.Status;
                if (buyer.Busy) return;
            }
            if (_buyer is { Failure.Length: > 0 } failed) { End(SpendRunState.Blocked, $"Bought {Bought} item(s), then stopped: {failed.Failure}."); return; }
            if (!_visits.TryDequeue(out var visit)) { End(SpendRunState.Done, $"Bought {Bought} item(s)."); return; }

            _buyer = exchanges[visit.Key];
            _buyer.Begin(visit.Select(l => (_buyer.Shop.Offer(l.Offer.ItemId)!, held(l.Offer.ItemId) + l.Quantity)).ToList());
        }
        catch (Exception ex)
        {
            _buyer?.Cancel();
            End(SpendRunState.Faulted, $"{ex.GetType().Name}: {ex.Message}");
        }
    }

    private void End(SpendRunState state, string how)
    {
        State = state;
        StatusLine = how;
        log($"Spending scrips: {how}");
    }
}
