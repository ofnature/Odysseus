using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Odysseus.Services.Paths;
using Odysseus.Services.Run;

namespace Odysseus.Services.Deliveries;

/// <summary>The gathering handoff. <c>GatherBuddyIpc</c> satisfies this as it stands.</summary>
public interface IGatherer
{
    bool Available { get; }
    int Version { get; }
    bool IsRunning { get; }
    /// <summary>Running but idle — it cannot reach anything on its list right now.</summary>
    bool IsWaiting { get; }
    string Status { get; }
    bool Start();
    void Stop();
}

/// <summary>The crafting handoff — Artisan or Hephaestus, whichever Settings names (<c>CrafterChoice</c>).</summary>
public interface ICrafter
{
    /// <summary>Who is crafting, as the status line and the log name it.</summary>
    string Name { get; }
    bool Available { get; }
    bool CraftItem(uint recipeId, int amount);
    bool IsCrafting { get; }
    void StopCrafting();
}

/// <summary>Why a run stopped — decides what the popup is headed, since not every stop is the cap.</summary>
public enum DeliveryStop
{
    None,
    /// <summary>The next turn-in would spill scrip over the cap.</summary>
    ScripCap,
    /// <summary>The item could not be made — no materials, no Artisan, no recipe.</summary>
    Materials,
    /// <summary>Something about the client or character is not ready.</summary>
    Setup,
    /// <summary>The game did not do what was asked.</summary>
    Fault,
}

public enum DeliveryRunState
{
    Idle,
    /// <summary>Waiting on Artisan to make the requested item.</summary>
    Craft,
    /// <summary>Waiting for the requested item to be gathered or fished.</summary>
    Gather,
    /// <summary>Travelling to the client.</summary>
    Travel,
    /// <summary>Buying ingredients from the merchant standing near the client.</summary>
    Shop,
    /// <summary>Talking to the client to open the supply window.</summary>
    Interact,
    /// <summary>Handing items over.</summary>
    TurnIn,
    /// <summary>Spending scrips, so the next turn-in fits under the cap.</summary>
    Spend,
    /// <summary>Stopped deliberately — the reason is in <see cref="DeliveryRunner.StatusLine"/>.</summary>
    Blocked,
    Done,
    Faulted,
}

/// <summary>
/// Runs one client's craft deliveries for the week: make what they asked for, go to them, hand it
/// over, repeat until the allowance is spent.
///
/// <para>
/// The scrip cap is a hard stop, not a warning. Before every single turn-in
/// <see cref="ScripLedger.MayTurnIn"/> is asked, and a refusal ends the run in
/// <see cref="DeliveryRunState.Blocked"/> with the reason — a turn-in that spills over the cap
/// cannot be taken back, so it is never worth guessing. With automatic spending on, the scrips that are full
/// are spent first, and the run goes on from there.
/// </para>
///
/// <para>
/// All three routes turn in the same way, so gather and fish share everything but the sourcing:
/// craft buys and crafts, while gather and fish check the bag and — when it is short — stop with
/// the item, the collectability, the job and the place to find it. Nothing walks to a node yet.
/// </para>
///
/// <para>
/// Travel comes before shopping and crafting on purpose: every client has a merchant beside them
/// stocking exactly what their craft needs, so getting there first is what makes vendor-only
/// sourcing enough. Anything no nearby vendor sells is named and the run stops — nothing is bought
/// off the market board.
/// </para>
/// </summary>
public sealed class DeliveryRunner
{
    private static readonly TimeSpan InteractStall = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan TurnInStall = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan CraftStall = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan ReinteractGap = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan TurnInGap = TimeSpan.FromSeconds(1);
    /// <summary>
    /// The client's menu is answered once, then left alone while it closes. Answering it every frame
    /// it stayed visible handed the client's script the same choice two or three times, and an extra
    /// resume landing after the script had moved on crashed the game (Kai-Shirr, 2026-11-26).
    /// </summary>
    private static readonly TimeSpan MenuGap = TimeSpan.FromSeconds(1);
    /// <summary>
    /// The supply window must have been up this long before a route is picked. Picking on the first
    /// frame the agent woke reached the client's script while it was still opening the window.
    /// </summary>
    private static readonly TimeSpan SupplySettle = TimeSpan.FromSeconds(0.5);
    private static readonly TimeSpan ShopGap = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan ShopStall = TimeSpan.FromSeconds(30);
    /// <summary>How long GatherBuddy may sit idle before we take it as stuck. Timed nodes are slow.</summary>
    private static readonly TimeSpan GatherWait = TimeSpan.FromSeconds(90);

    private readonly IStepWorld _world;
    private readonly IDeliveryWorld _game;
    private readonly IDeliveryState _state;
    private readonly IDeliveryRequests _requests;
    private readonly ScripLedger _scrips;
    private readonly ICrafter _crafter;
    private readonly IRecipeLookup _recipes;
    private readonly IIngredientSource _ingredients;
    private readonly IGatheringSource _gathering;
    private readonly IGatherer _gatherer;

    /// <summary>Odysseus gathering it itself, when it can. Null falls back to the GatherBuddy handoff.</summary>
    private readonly Gathering.IOwnGatherer? _own;
    private bool _ownStarted;
    private readonly StepExecutor _travel;
    private readonly Func<int> _preferredCraftType;
    private readonly Action<string> _log;

    private DeliveryClient? _client;
    private DeliveryRequest? _request;
    private DateTime _phaseStart;
    private DateTime _lastAction;
    private DateTime _supplySince;
    private int _delivered;
    private bool _rankCapped;
    private int _target;
    private bool _craftStarted;
    private bool _gatherStarted;
    private RecipeOption? _recipe;
    private DeliveryRoute _route = DeliveryRoute.Craft;
    private SpendPlan? _plan;
    private bool _spending;

    /// <summary>What automatic spending would buy with these scrips, by reward-currency index; null when it is off.</summary>
    public Func<IReadOnlyCollection<int>, SpendPlan?>? PlanSpending { get; set; }
    public SpendRunner? Spender { get; set; }

    public DeliveryRunner(IStepWorld world, IDeliveryWorld game, IDeliveryState state, IDeliveryRequests requests,
        ScripLedger scrips, ICrafter crafter, IRecipeLookup recipes, IIngredientSource ingredients,
        IGatheringSource gathering, IGatherer gatherer, StepExecutor travel, Func<int> preferredCraftType,
        Action<string> log, Gathering.IOwnGatherer? ownGatherer = null)
    {
        _own = ownGatherer;
        _preferredCraftType = preferredCraftType;
        _ingredients = ingredients;
        _gathering = gathering;
        _gatherer = gatherer;
        _world = world;
        _game = game;
        _state = state;
        _requests = requests;
        _scrips = scrips;
        _crafter = crafter;
        _recipes = recipes;
        _travel = travel;
        _log = log;
    }

    public DeliveryRunState State { get; private set; } = DeliveryRunState.Idle;
    public string StatusLine { get; private set; } = string.Empty;
    /// <summary>Why the last stop happened; <see cref="DeliveryStop.None"/> while running.</summary>
    public DeliveryStop StoppedBecause { get; private set; } = DeliveryStop.None;
    /// <summary>The run is over, one way or another — nothing more will happen without a new Start.</summary>
    public bool IsFinished => State is DeliveryRunState.Idle or DeliveryRunState.Done
        or DeliveryRunState.Faulted or DeliveryRunState.Blocked;
    public DeliveryClient? Client => _client;
    /// <summary>Deliveries handed over since <see cref="Start"/>.</summary>
    public int Delivered => _delivered;

    /// <summary>What the run is aiming for — the whole allowance, or fewer on a test run.</summary>
    public int Target => _target;

    /// <summary>What this client is asking for on the running route, once a run has started.</summary>
    public DeliveryRequest? Request => _request;
    public DeliveryRoute Route => _route;

    /// <summary>Begin this client's craft deliveries. False with a reason in <see cref="StatusLine"/>.</summary>
    /// <param name="limit">
    /// Cap the run at this many deliveries. 0 means the whole remaining allowance. 1 is the
    /// one-shot used to check a client end to end before trusting it with the week.
    /// </param>
    public bool Start(DeliveryClient client, int limit = 0) => Start(client, DeliveryRoute.Craft, limit);

    /// <inheritdoc cref="Start(DeliveryClient, int)"/>
    public bool Start(DeliveryClient client, DeliveryRoute route, int limit = 0)
    {
        if (!_state.IsUnlocked(client))
            return Refuse(DeliveryStop.Setup, $"{client.Name} is not unlocked yet.");
        if (!_state.DataLoaded)
            return Refuse(DeliveryStop.Setup,
                "Delivery data has not loaded — open the game's Custom Deliveries window once, then start.");

        var remaining = _scrips.RemainingDeliveries(client);
        if (remaining <= 0)
            return Refuse(DeliveryStop.Setup, _scrips.WeeklyRemaining <= 0
                ? $"The weekly allowance is spent — all {DeliveryLimits.WeeklyAllowance} deliveries are used across " +
                  "every client. It resets with the weekly reset (Tuesday 08:00 UTC)."
                : $"{client.Name} has taken all {client.DeliveriesPerWeek} of its own deliveries this week.");

        if (Spender is { IsFinished: false })
            return Refuse(DeliveryStop.Setup, "Scrips are being spent. Start it again once that is done.");

        var (allowed, reason) = _scrips.MayTurnIn(client, route);
        if (!allowed && PlanFor(client, route) is not { IsEmpty: false })
            return Refuse(DeliveryStop.ScripCap, With(reason!, PlanFor(client, route)));

        var request = _requests.For(client, _state.Rank(client)).FirstOrDefault(r => r.Route == route);
        if (request is null)
            return Refuse(DeliveryStop.Setup, $"Could not work out what {client.Name} wants for the {route} route.");
        if (client.NpcDataId == 0)
            return Refuse(DeliveryStop.Setup, $"{client.Name} has no NPC position in the sheet.");

        _client = client;
        _request = request;
        _route = route;
        _delivered = 0;
        _target = limit > 0 ? Math.Min(limit, remaining) : remaining;

        // Never past the next rank-up. Filling the gauge changes what the client asks for — a
        // fresh client re-rolls after roughly three — so a run sized to six would spend its back
        // half gathering and handing over an item that is no longer wanted. Stop at the boundary
        // instead, and the next Start reads the new rank and rolls the new request.
        _rankCapped = false;
        var untilRankUp = _scrips.PayingDeliveries(client, route);
        if (untilRankUp > 0 && untilRankUp < _target)
        {
            _target = untilRankUp;
            _rankCapped = true;
        }
        _craftStarted = false;
        _gatherStarted = false;
        _recipe = null;
        StoppedBecause = DeliveryStop.None;
        if (allowed) Enter(FirstState());
        else BeginSpending();
        _log($"{client.Name}: {_target} deliver{(_target == 1 ? "y" : "ies")} of {request.ItemName} " +
             $"(collectability {request.CollectabilityHigh}){(limit > 0 ? " — test run" : "")}.");
        return true;
    }

    /// <summary>
    /// Travel first on the craft route, because the merchant that stocks the ingredients stands
    /// beside the client. On the others there is nothing to buy there, so going to the client
    /// before the item exists is a wasted trip to be sent straight back from — get the item
    /// first, then go and hand it over.
    /// </summary>
    private DeliveryRunState FirstState()
        => _route == DeliveryRoute.Craft || Shortfall() <= 0 ? DeliveryRunState.Travel : DeliveryRunState.Gather;

    /// <summary>The reason for stopping at the cap, and why automatic spending did not help, when it is on.</summary>
    private static string With(string reason, SpendPlan? plan) => plan is null ? reason : $"{reason} {plan.Summary}";

    private SpendPlan? PlanFor(DeliveryClient client, DeliveryRoute route)
        => Spender is null ? null : PlanSpending?.Invoke(_scrips.Overflowing(client, route).Select(s => s.Scrip.RewardCurrency).ToList());

    /// <summary>Off to spend what is full. False when it is not to, or there is nothing to buy.</summary>
    private bool BeginSpending()
    {
        _plan = PlanFor(_client!, _route);
        if (_plan is not { IsEmpty: false }) return false;
        _spending = false;
        Enter(DeliveryRunState.Spend);
        return true;
    }

    private void TickSpend()
    {
        var client = _client!;
        if (!_spending)
        {
            if (!_game.IsSupplyOpen(client) && !_world.IsOccupied)
            {
                _spending = Spender!.Start(_plan!);
                if (!_spending) Block(DeliveryStop.ScripCap, _scrips.MayTurnIn(client, _route).Reason + " " + Spender.StatusLine);
                return;
            }
            StatusLine = $"{client.Name}: leaving, to spend scrips";
            var waited = _world.UtcNow - _phaseStart;
            if (waited > InteractStall) { Fault($"{client.Name}: the delivery window did not close, so the scrips could not be spent."); return; }
            if (_world.UtcNow - _lastAction < MenuGap) return;
            _lastAction = _world.UtcNow;
            if (_world.IsAddonVisible("SelectString")) _world.SelectStringIndex(Math.Max(0, _world.SelectStringEntries().Count - 1));
            else _game.CloseSupply(force: waited > TimeSpan.FromSeconds(5));
            return;
        }

        Spender!.Tick();
        StatusLine = $"{client.Name}: spending scrips first — {Spender.StatusLine}";
        if (!Spender.IsFinished) return;
        _spending = false;
        if (_scrips.MayTurnIn(client, _route) is (false, var reason))
        {
            // A purchase that failed is not tried again; one that made too little room may have more to buy.
            if (Spender.State != SpendRunState.Done || !BeginSpending())
                Block(DeliveryStop.ScripCap, With($"{reason} {Spender.StatusLine}", Spender.State == SpendRunState.Done ? _plan : null));
            return;
        }
        Enter(FirstState());
    }

    public void Stop()
    {
        if (_spending) Spender?.Stop();
        _spending = false;
        _travel.Cancel();
        if (_crafter.IsCrafting) _crafter.StopCrafting();
        if (_gatherStarted) _gatherer.Stop();
        _game.CloseShop();
        _client = null;
        State = DeliveryRunState.Idle;
        StoppedBecause = DeliveryStop.None;
    }

    /// <summary>Refuse to start, recording why so the popup can be headed correctly.</summary>
    private bool Refuse(DeliveryStop kind, string reason)
    {
        StoppedBecause = kind;
        StatusLine = reason;
        return false;
    }

    public void Tick()
    {
        if (_client is null || IsFinished)
            return;
        try
        {
            switch (State)
            {
                case DeliveryRunState.Travel: TickTravel(); break;
                case DeliveryRunState.Shop: TickShop(); break;
                case DeliveryRunState.Craft: TickCraft(); break;
                case DeliveryRunState.Gather: TickGather(); break;
                case DeliveryRunState.Interact: TickInteract(); break;
                case DeliveryRunState.TurnIn: TickTurnIn(); break;
                case DeliveryRunState.Spend: TickSpend(); break;
            }
        }
        catch (Exception ex)
        {
            Fault($"{ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>
    /// How many more we still need in the bag to finish the run. Counted against the client's
    /// minimum collectability — anything below it cannot be handed over, so counting it would leave
    /// the run thinking it was ready and then stalling at the trade window.
    /// </summary>
    /// <summary>Returns true when our own gatherer has the job in hand and nothing else should act.</summary>
    private bool TickOwnGather(Gathering.IOwnGatherer own, DeliveryClient client, DeliveryRequest request, int short_)
    {
        if (own.Busy)
        {
            own.Tick();
            StatusLine = $"{client.Name}: gathering {request.ItemName} — {own.Status}";
            _phaseStart = _world.UtcNow;
            return true;
        }

        if (_ownStarted)
        {
            // Finished or gave up with the bag still short. Say which, and let the usual block
            // message carry the item, the collectability and where it is found.
            _ownStarted = false;
            BlockNeedingItems(short_, own.Faulted && own.Status.Length > 0 ? own.Status : "gathering stopped short");
            return true;
        }

        // The top band, not the bottom one. Every band is deliverable, but they pay differently
        // and the difference is the whole point of gathering it well.
        if (!own.Start(request.ItemId, short_, request.CollectabilityHigh))
            return false; // nothing to gather it from; fall through to the handoff and its message

        _ownStarted = true;
        _phaseStart = _world.UtcNow;
        StatusLine = $"{client.Name}: gathering {request.ItemName}";
        return true;
    }

    /// <summary>Standing with the client, so a hand-over can begin without moving.</summary>
    private bool AtClient()
        => _client is { } client
           && _world.TerritoryId == client.TerritoryId
           && Vector3.Distance(_world.PlayerPosition, client.Position)
              <= StepExecutor.DefaultStopDistance + StepExecutor.ArrivalSlack;

    private int Shortfall()
        => Math.Max(0, _target - _delivered - _game.ItemCount(_request!.ItemId, _request.CollectabilityLow));

    private void TickCraft()
    {
        var client = _client!;
        var request = _request!;
        var short_ = Shortfall();

        if (short_ <= 0)
        {
            if (_craftStarted && _crafter.IsCrafting) _crafter.StopCrafting();
            Enter(DeliveryRunState.Interact);
            return;
        }

        if (_crafter.IsCrafting)
        {
            StatusLine = $"{client.Name}: {_crafter.Name} is crafting {request.ItemName} ({short_} to go)";
            _phaseStart = _world.UtcNow; // it is making progress; don't time it out
            return;
        }

        if (_craftStarted)
        {
            // Artisan stopped with the bag still short. Anything a nearby vendor sells has already
            // been bought, so what is left is something only you can supply.
            var short2 = _recipe is null
                ? []
                : _ingredients.Plan(_recipe.RecipeId, short_, id => _game.ItemCount(id)).Where(n => n.Missing > 0).ToList();
            var missing = short2.Count > 0
                ? " Still short: " + string.Join(", ", short2.Select(n => $"{n.Missing} × {n.Name}")) + "."
                : string.Empty;
            Block(DeliveryStop.Materials,
                  $"{client.Name}: {_crafter.Name} stopped with {short_} × {request.ItemName} still needed.{missing} " +
                  "Nothing nearby sells the rest, so stock up and start it again.");
            return;
        }

        if (!_crafter.Available)
        {
            Block(DeliveryStop.Materials,
                  $"{client.Name}: {short_} × {request.ItemName} needed and {_crafter.Name} is not installed. " +
                  $"Craft them yourself, or install {_crafter.Name} and start it again.");
            return;
        }

        if (Recipe() is not { } recipe)
        {
            Block(DeliveryStop.Materials, $"{client.Name}: no recipe found for {request.ItemName}.");
            return;
        }

        if (!_crafter.CraftItem(recipe.RecipeId, short_))
        {
            Block(DeliveryStop.Materials, $"{client.Name}: {_crafter.Name} would not take the craft for {request.ItemName}.");
            return;
        }
        _craftStarted = true;
        StatusLine = $"{client.Name}: asked {_crafter.Name} for {short_} × {request.ItemName} as {recipe.JobName}";

        if (_world.UtcNow - _phaseStart > CraftStall)
            Fault($"{client.Name}: {_crafter.Name} never started crafting.");
    }

    private void TickTravel()
    {
        var client = _client!;
        if (_world.TerritoryId == client.TerritoryId
            && Vector3.Distance(_world.PlayerPosition, client.Position) <= StepExecutor.DefaultStopDistance + StepExecutor.ArrivalSlack)
        {
            _travel.Cancel();
            // Buying and crafting only exist for the craft route. On the others, arriving with the
            // bag already full means there is nothing left to do but hand it over.
            Enter(_route == DeliveryRoute.Craft ? DeliveryRunState.Shop
                : Shortfall() > 0 ? DeliveryRunState.Gather
                : DeliveryRunState.Interact);
            return;
        }

        if (_travel.Status != StepStatus.Running)
        {
            _travel.Begin(new QuestStep
            {
                Kind = StepKind.WalkTo,
                KindName = "WalkTo",
                Position = client.Position,
                TerritoryId = client.TerritoryId,
            });
        }
        StatusLine = $"{client.Name}: on the way";
        if (_travel.Tick() == StepStatus.Failed)
            Fault($"{client.Name}: could not get there — {_travel.FailReason}");
    }

    /// <summary>The recipe chosen for this run, resolved once so shopping and crafting agree.</summary>
    private RecipeOption? Recipe()
    {
        if (_recipe is not null) return _recipe;
        return _recipe = RecipePicker.Pick(_recipes.OptionsFor(_request!.ItemId), _preferredCraftType(), _game.CurrentCraftType);
    }

    /// <summary>
    /// Gathering and fishing go to Demeter first, which takes the item and the collectability asked for.
    /// Without it, gathering is handed to GatherBuddy, which can only be switched on — it takes no
    /// request — so this switches it on and watches our own bag until the count is met. Fishing has no
    /// fallback: without Demeter it stops and says so.
    /// </summary>
    private void TickGather()
    {
        var client = _client!;
        var request = _request!;
        var short_ = Shortfall();

        if (short_ <= 0)
        {
            if (_gatherStarted) _gatherer.Stop();
            if (_ownStarted)
            {
                // Stop is not instant: a gathering window still open outlives it, and the teleport
                // that follows is refused while it stands. Hold here until it has shut.
                _own!.Stop();
                if (_own.Busy)
                {
                    _own.Tick();
                    StatusLine = $"{_client!.Name}: closing up at the node";
                    _phaseStart = _world.UtcNow;
                    return;
                }
                _ownStarted = false;
            }
            // Got what it came for. If that happened out in the field, the client still has to be
            // walked to; Travel sends it straight on to the hand-over once it is there.
            Enter(AtClient() ? DeliveryRunState.Interact : DeliveryRunState.Travel);
            return;
        }

        // Demeter first where it can do it — a node, or a fish: GatherBuddy's lists cannot express "at
        // this collectability or better", which is the whole of what a delivery asks for.
        if (_route is DeliveryRoute.Gather or DeliveryRoute.Fish && _own is { } own && own.CanGather(request.ItemId))
        {
            if (TickOwnGather(own, client, request, short_))
                return;
        }

        if (_route == DeliveryRoute.Fish || !_gatherer.Available)
        {
            BlockNeedingItems(short_, _route == DeliveryRoute.Fish
                ? _own is { Enabled: true } fisher ? $"Demeter cannot fish it: {fisher.WhyNot(request.ItemId)}" : "fishing needs Demeter"
                : _own is { Enabled: true } gatherer ? $"Demeter cannot gather it: {gatherer.WhyNot(request.ItemId)}" : "neither Demeter nor GatherBuddy is there to gather it");
            return;
        }

        if (_gatherer.IsRunning)
        {
            // It cannot say how far along it is, so the bag is the progress meter. Waiting means it
            // has nothing to do — a timed node, the wrong job, or the item not on any of its lists.
            if (_gatherer.IsWaiting)
            {
                if (_world.UtcNow - _phaseStart <= GatherWait) return;
                var why = _gatherer.Status;   // Block switches it off; taking the reason first.
                BlockNeedingItems(short_,
                    $"GatherBuddy has been idle for {GatherWait.TotalSeconds:N0}s" + (why.Length > 0 ? $" — \"{why}\"" : "") +
                    ". Check the item is on one of its auto-gather lists");
                return;
            }
            StatusLine = $"{client.Name}: GatherBuddy is gathering {request.ItemName} ({short_} to go)";
            _phaseStart = _world.UtcNow;    // it is working; the idle clock only runs while waiting
            return;
        }

        if (_gatherStarted)
        {
            // It switched itself off with the bag still short — finished its list, or gave up.
            BlockNeedingItems(short_, "GatherBuddy stopped on its own");
            return;
        }

        if (!_gatherer.Start())
        {
            BlockNeedingItems(short_, "GatherBuddy would not start");
            return;
        }
        _gatherStarted = true;
        _phaseStart = _world.UtcNow;
        StatusLine = $"{client.Name}: asked GatherBuddy for {short_} × {request.ItemName}";
        _log(StatusLine);
    }

    /// <summary>Stop, saying what is missing and where it is found — the useful half of "cannot".</summary>
    private void BlockNeedingItems(int missing, string because)
    {
        var request = _request!;
        var where = _gathering.For(request.ItemId) is { } origin ? $" Found at {origin.Describe()}." : string.Empty;
        Block(DeliveryStop.Materials,
              $"{_client!.Name}: {missing} × {request.ItemName} needed at collectability {request.CollectabilityLow} " +
              $"or better, and {because}.{where} Get them and start it again — the travel and turn-in are handled.");
    }

    private void TickShop()
    {
        var client = _client!;
        var short_ = Shortfall();
        if (short_ <= 0 || Recipe() is not { } recipe)
        {
            _game.CloseShop();
            Enter(DeliveryRunState.Craft);
            return;
        }

        var needs = _ingredients.Plan(recipe.RecipeId, short_, id => _game.ItemCount(id));
        var buy = needs.FirstOrDefault(n => n.CanBuy && _world.PositionOfDataId(n.VendorDataId) is not null);

        if (buy is null)
        {
            // Either nothing is missing, or nobody in reach sells what is.
            var stuck = needs.Where(n => n.Missing > 0).ToList();
            _game.CloseShop();
            if (stuck.Count > 0)
                _log($"{client.Name}: no nearby vendor for {string.Join(", ", stuck.Select(n => $"{n.Missing} × {n.Name}"))} — leaving it to {_crafter.Name}.");
            Enter(DeliveryRunState.Craft);
            return;
        }

        if (_game.ShopBusy(buy.ShopId))
        {
            _phaseStart = _world.UtcNow;  // a purchase is going through; that is progress
            return;
        }

        if (_game.Gil < buy.GilForMissing)
        {
            Block(DeliveryStop.Materials,
                  $"{client.Name}: {buy.Missing} × {buy.Name} costs {buy.GilForMissing:N0} gil and you have {_game.Gil:N0}.");
            return;
        }

        var vendorPosition = _world.PositionOfDataId(buy.VendorDataId)!.Value;
        if (Vector3.Distance(_world.PlayerPosition, vendorPosition) > StepExecutor.DefaultStopDistance + StepExecutor.ArrivalSlack)
        {
            if (_travel.Status != StepStatus.Running)
                _travel.Begin(new QuestStep
                {
                    Kind = StepKind.WalkTo, KindName = "WalkTo",
                    Position = vendorPosition, TerritoryId = client.TerritoryId,
                });
            StatusLine = $"{client.Name}: walking to {buy.VendorName}";
            if (_travel.Tick() == StepStatus.Failed)
                Fault($"{client.Name}: could not reach {buy.VendorName} — {_travel.FailReason}");
            return;
        }
        _travel.Cancel();

        StatusLine = $"{client.Name}: buying {buy.Missing} × {buy.Name} from {buy.VendorName}";
        if (_world.UtcNow - _lastAction < ShopGap) return;
        _lastAction = _world.UtcNow;

        if (!_game.IsShopOpen(buy.ShopId))
        {
            if (!_game.OpenShop(buy.VendorDataId, buy.ShopId))
                _log($"{client.Name}: could not open {buy.VendorName}'s shop yet.");
        }
        else if (!_game.BuyFromShop(buy.ShopId, buy.ItemId, buy.Missing))
        {
            Block(DeliveryStop.Materials, $"{client.Name}: {buy.VendorName} does not stock {buy.Name}.");
            return;
        }
        else
        {
            _phaseStart = _world.UtcNow;
            _log($"{client.Name}: bought {buy.Missing} × {buy.Name} for {buy.GilForMissing:N0} gil.");
        }

        if (_world.UtcNow - _phaseStart > ShopStall)
            Fault($"{client.Name}: shopping at {buy.VendorName} stalled.");
    }

    private void TickInteract()
    {
        var client = _client!;
        if (_game.IsSupplyOpen(client))
        {
            Enter(DeliveryRunState.TurnIn);
            return;
        }

        StatusLine = $"{client.Name}: opening the delivery window";
        if (_world.IsAddonVisible("SelectString"))
        {
            if (_world.UtcNow - _lastAction >= MenuGap) { _world.SelectStringIndex(0); Bump(); }
            return;
        }
        if (_world.IsOccupied) return; // mid-conversation

        if (_world.UtcNow - _lastAction > ReinteractGap)
        {
            if (!_world.TryInteractWithDataId(client.NpcDataId))
                _log($"{client.Name}: not in reach ({client.NpcDataId}).");
            _lastAction = _world.UtcNow;
        }
        if (_world.UtcNow - _phaseStart > InteractStall)
            Fault($"{client.Name}: could not open the delivery window.");
    }

    private void TickTurnIn()
    {
        var client = _client!;
        var request = _request!;

        // Re-ask the cap before every hand-over: each one moves the balance.
        if (_delivered >= _target || _scrips.RemainingDeliveries(client) <= 0)
        {
            Finish();
            return;
        }

        var (allowed, reason) = _scrips.MayTurnIn(client, _route);
        if (!allowed)
        {
            if (!BeginSpending()) Block(DeliveryStop.ScripCap, With(reason!, _plan));
            return;
        }
        if (_game.ItemCount(request.ItemId) <= 0)
        {
            Block(DeliveryStop.Materials, $"{client.Name}: out of {request.ItemName} after {_delivered} deliveries.");
            return;
        }

        StatusLine = $"{client.Name}: turning in {request.ItemName} ({_delivered}/{_target})";
        if (_world.UtcNow - _lastAction < TurnInGap) return;

        // The trade window first: picking a route closes the supply window and opens this one, so
        // asking "is the supply window still up?" at the wrong moment reads as a failure when it is
        // just the handover between the two.
        if (_game.IsTradeOpen(request.ItemId))
        {
            if (!_game.CommitTrade(_route))
            {
                // Retry rather than fault: the three events need the agent to have caught up, and
                // a refusal one frame can succeed the next. The stall clock is the real backstop.
                _lastAction = _world.UtcNow;
                if (_world.UtcNow - _phaseStart > TurnInStall)
                    Fault($"{client.Name}: the turn-in was refused by the game.");
                return;
            }
            _delivered++;
            _lastAction = _world.UtcNow;
            _phaseStart = _world.UtcNow;
            _log($"{client.Name}: delivered {_delivered}/{_target}.");
            if (_delivered >= _target) Finish();
            return;
        }

        if (_game.IsSupplyOpen(client))
        {
            if (_supplySince == default) _supplySince = _world.UtcNow;
            if (_world.UtcNow - _supplySince < SupplySettle) return;
            _game.OpenRoute(_route);
            _lastAction = _world.UtcNow;
            _supplySince = default;
            return;
        }
        _supplySince = default;

        // Neither window is up. That is normal for a beat — mid-transition, or the client closed
        // both after a hand-over — so go back and talk again rather than calling it a failure, and
        // only give up once the stall clock runs out.
        if (_delivered > 0)
        {
            Enter(DeliveryRunState.Interact);
            return;
        }
        if (_world.UtcNow - _phaseStart > TurnInStall)
            Fault($"{client.Name}: the delivery window never came up.");
    }

    private void Finish()
    {
        State = DeliveryRunState.Done;
        var weekly = _scrips.WeeklyRemaining;
        StatusLine = _rankCapped && _delivered >= _target
            ? $"{_client!.Name}: {_delivered} delivered and the satisfaction gauge is full — the rank-up changes " +
              "what they ask for. Start again to run the rest against the new request."
            : weekly <= 0
                ? $"{_client!.Name}: {_delivered} delivered — the weekly allowance of {DeliveryLimits.WeeklyAllowance} is now spent."
                : $"{_client!.Name}: {_delivered} delivered, {weekly} left in the weekly allowance.";
        _log(StatusLine);
    }

    private void Bump()
    {
        _lastAction = _world.UtcNow;
        _phaseStart = _world.UtcNow;
    }

    private void Enter(DeliveryRunState state)
    {
        State = state;
        _phaseStart = _world.UtcNow;
        _lastAction = default;
        _supplySince = default;
    }

    /// <summary>A deliberate stop — not an error. The reason is meant to be shown to the player.</summary>
    private void Block(DeliveryStop kind, string reason)
    {
        _travel.Cancel();
        if (_crafter.IsCrafting) _crafter.StopCrafting();
        if (_gatherStarted) { _gatherer.Stop(); _gatherStarted = false; }
        State = DeliveryRunState.Blocked;
        StoppedBecause = kind;
        StatusLine = reason;
        _log($"Stopped: {reason}");
    }

    private void Fault(string reason)
    {
        _travel.Cancel();
        if (_crafter.IsCrafting) _crafter.StopCrafting();
        if (_gatherStarted) { _gatherer.Stop(); _gatherStarted = false; }
        State = DeliveryRunState.Faulted;
        StoppedBecause = DeliveryStop.Fault;
        StatusLine = reason;
        _log($"FAULT: {reason}");
    }
}
