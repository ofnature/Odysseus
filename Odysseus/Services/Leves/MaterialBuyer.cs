using System;
using System.Collections.Generic;
using System.Numerics;
using Odysseus.Services.Paths;
using Odysseus.Services.Run;

namespace Odysseus.Services.Leves;

/// <summary>What a leve's materials may be bought with, besides gil. Each is the player's to allow.</summary>
[Flags]
public enum LeveCurrency
{
    None = 0,
    Seals = 1,
    Scrips = 2,
    Gemstones = 4,
}

/// <summary>A material one of the shops sells.</summary>
/// <param name="Money">What it costs, as a message names it: "company seals".</param>
/// <param name="MoneyItem">The currency's item, so two materials paid from one purse are added up.</param>
public sealed record ShopOffer(uint ItemId, string Name, int Cost, string Money, uint MoneyItem);

/// <summary>Who sells it, and where to stand to be served.</summary>
public sealed record Counter(uint NpcDataId, string Name, uint TerritoryId, Vector3 Position, float StopDistance = 3f);

/// <summary>A shop that takes one kind of currency, and its window.</summary>
public interface IMaterialShop
{
    LeveCurrency Currency { get; }

    /// <summary>Null when it does not sell the material. Whether this character may buy it is <see cref="WhyNot"/>.</summary>
    ShopOffer? Offer(uint itemId);

    /// <summary>Why this character cannot buy it yet, to follow "which": "takes a higher rank"; null when it can.</summary>
    string? WhyNot(ShopOffer offer);

    /// <summary>How much of its currency is held.</summary>
    int Held(ShopOffer offer);

    /// <summary>Null when there is no counter this character can get to.</summary>
    Counter? Counter(ShopOffer offer);

    bool IsOpen { get; }

    /// <summary>The next click toward the page that lists the offer, counted from 0. False when there is none left to make.</summary>
    bool Turn(ShopOffer offer, int step);

    /// <summary>Ask for some. False when the list on screen does not hold it.</summary>
    bool Ask(ShopOffer offer, int count);

    /// <summary>Answer the window that asks how many, or to confirm. False when none is up. A yes/no is not its business.</summary>
    bool AnswerQuantity(int count);

    void Close();
}

/// <summary>
/// Buys with something other than gil: to the counter, through the window's pages, the purchase, and out
/// again. Several things from one counter are bought in one visit.
/// </summary>
public sealed class MaterialBuyer(IStepWorld world, IMaterialShop shop, StepExecutor travel, Action<string> log)
{
    private enum Phase { Idle, Walk, Buy, Leave }

    /// <summary>What a page or a click is given to show; between talks to the vendor.</summary>
    private static readonly TimeSpan Settle = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan TalkGap = TimeSpan.FromSeconds(3);

    /// <summary>How long a purchase may take to reach the bags, how often it is tried, and the most it goes on with nothing bought.</summary>
    private static readonly TimeSpan BuyWait = TimeSpan.FromSeconds(8);
    private const int Tries = 3;
    private static readonly TimeSpan NothingMax = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan LeaveMax = TimeSpan.FromSeconds(10);

    /// <summary>The most one purchase takes.</summary>
    private const int MostAtOnce = 99;

    private Phase _phase;
    private DateTime _phaseStart;
    private DateTime _lastAction;
    private DateTime _asked;
    private readonly Queue<(ShopOffer Offer, int Wanted)> _next = new();
    private ShopOffer _offer = null!;
    private Counter _counter = null!;
    private int _wanted;
    private int _held;
    private int _page;
    private int _tries;
    /// <summary>The menu entry to answer with next; a vendor can keep its stock behind several.</summary>
    private int _menu;
    private bool _quantitySent;

    public IMaterialShop Shop => shop;
    public bool Busy => _phase != Phase.Idle;
    public string Status { get; private set; } = string.Empty;

    /// <summary>Why it came away without; empty when it has the material.</summary>
    public string Failure { get; private set; } = string.Empty;

    /// <summary>Told of each click once it is made. The debug build's shop test waits on it.</summary>
    public Action<string>? Clicked { get; set; }

    /// <summary>Time it was not ticked for on purpose; none of its limits count it.</summary>
    public void Excuse(TimeSpan waited)
    {
        _phaseStart += waited;
        if (_asked != default) _asked += waited;
    }

    private void Click(string what)
    {
        _lastAction = world.UtcNow;
        log($"{_counter.Name}: {what}.");
        Clicked?.Invoke(what);
    }

    /// <summary>Go and buy until the bags hold <paramref name="wanted"/>.</summary>
    public void Begin(ShopOffer offer, int wanted) => Begin([(offer, wanted)]);

    /// <summary>The same for several things, all of them the first one's counter's.</summary>
    public void Begin(IReadOnlyList<(ShopOffer Offer, int Wanted)> list)
    {
        _next.Clear();
        foreach (var line in list) _next.Enqueue(line);
        (_offer, _wanted) = _next.Dequeue();
        var offer = _offer;
        _tries = 0;
        _menu = 0;
        Failure = string.Empty;
        if (shop.Counter(offer) is not { } counter) { Failure = $"nobody who sells {offer.Name} for {offer.Money} can be reached"; return; }
        _counter = counter;
        Status = $"on the way to the {counter.Name} for {offer.Name}";
        travel.Begin(new QuestStep
        {
            Kind = StepKind.WalkTo, KindName = "WalkTo", TerritoryId = counter.TerritoryId, Position = counter.Position, StopDistance = counter.StopDistance,
        });
        Enter(Phase.Walk);
    }

    /// <summary>Called off: the window does not stay open behind it.</summary>
    public void Cancel()
    {
        if (_phase == Phase.Walk) travel.Cancel();
        if (Busy && shop.IsOpen) shop.Close();
        _phase = Phase.Idle;
    }

    public void Tick()
    {
        switch (_phase)
        {
            case Phase.Walk:
                var walked = travel.Tick();
                if (walked == StepStatus.Failed) Leave($"could not get to the {_counter.Name} — {travel.FailReason}");
                else if (walked == StepStatus.Done) Enter(Phase.Buy);
                return;
            case Phase.Buy: TickBuy(); return;
            case Phase.Leave: TickLeave(); return;
        }
    }

    private void TickBuy()
    {
        var now = world.UtcNow;
        var held = world.ItemCount(_offer.ItemId);
        if (held >= _wanted)
        {
            log($"Bought {_offer.Name} with {_offer.Money}: {held} in the bags, {shop.Held(_offer):N0} {_offer.Money} left.");
            if (_next.TryDequeue(out var next))
            {
                (_offer, _wanted) = next;
                _tries = 0;
                Enter(Phase.Buy);
                _lastAction = now;
            }
            else Leave(string.Empty);
            return;
        }
        if (now - _phaseStart > NothingMax) { Leave($"{_offer.Name} could not be bought from the {_counter.Name}"); return; }
        Status = $"buying {_wanted - held} × {_offer.Name} with {_offer.Money}";

        if (_asked != default)
        {
            if (held > _held) { _asked = default; _phaseStart = now; return; }    // some came; the rest is asked for anew
            if (now - _asked > BuyWait)
            {
                _asked = default;
                _page = 0;
                if (++_tries >= Tries) Leave($"the {_counter.Name}'s window did not sell {_offer.Name}");
                return;
            }
            if (now - _lastAction < Settle) return;
            if (world.IsAddonVisible("SelectYesno"))
            {
                var prompt = world.YesNoPrompt();
                world.SelectYesNo(true);
                Click($"answered yes to \"{prompt}\"");
            }
            else if (!_quantitySent && shop.AnswerQuantity(Count(held)))
            {
                _quantitySent = true;
                Click($"confirmed {Count(held)} × {_offer.Name}");
            }
            return;
        }

        if (now - _lastAction < Settle) return;
        if (!shop.IsOpen)
        {
            _page = 0;
            Open(now);
            return;
        }
        _lastAction = now;
        if (shop.Turn(_offer, _page)) { Click($"turned the pages, click {++_page}"); return; }

        var count = Count(held);
        if ((long)count * _offer.Cost > shop.Held(_offer))
        {
            Leave($"{_offer.Name} costs {count * _offer.Cost:N0} {_offer.Money}, and {shop.Held(_offer):N0} are held");
            return;
        }
        if (!shop.Ask(_offer, count))
        {
            _page = 0;
            if (++_tries >= Tries) Leave($"{_offer.Name} is not in the {_counter.Name}'s list");
            else if (_menu > 0) shop.Close();   // it may be behind the menu's next entry
            return;
        }
        _held = held;
        _asked = now;
        _quantitySent = false;
        Click($"asked for {count} × {_offer.Name}");
    }

    private void Open(DateTime now)
    {
        if (world.IsAddonVisible("Talk")) { world.AdvanceTalk(); _lastAction = now; }
        else if (world.IsAddonVisible("SelectString")) { world.SelectStringIndex(0); Click("picked the menu's first entry"); }
        else if (world.SelectIconStringEntries() is { Count: > 0 } entries)
        {
            var entry = _menu++ % entries.Count;
            world.SelectIconStringIndex(entry);
            Click($"picked the menu's \"{entries[entry]}\"");
        }
        else if (!world.IsOccupied && now - _lastAction >= TalkGap) { world.TryInteractWithDataId(_counter.NpcDataId); Click("spoke to them"); }
    }

    private int Count(int held) => Math.Min(MostAtOnce, _wanted - held);

    private void TickLeave()
    {
        var now = world.UtcNow;
        if ((!shop.IsOpen && !world.IsOccupied) || now - _phaseStart > LeaveMax) { _phase = Phase.Idle; return; }
        if (now - _lastAction < Settle) return;
        _lastAction = now;
        if (world.IsAddonVisible("SelectYesno")) world.SelectYesNo(false);
        else if (shop.IsOpen) shop.Close();
        else if (world.IsAddonVisible("Talk")) world.AdvanceTalk();
        else if (world.IsAddonVisible("SelectString")) world.SelectStringIndex(Math.Max(0, world.SelectStringEntries().Count - 1));
        else if (world.IsAddonVisible("SelectIconString")) world.SelectIconStringIndex(-1);
    }

    private void Leave(string failure)
    {
        Failure = failure;
        Enter(Phase.Leave);
    }

    private void Enter(Phase phase)
    {
        _phase = phase;
        _phaseStart = world.UtcNow;
        _lastAction = default;
        _asked = default;
        _page = 0;
    }
}
