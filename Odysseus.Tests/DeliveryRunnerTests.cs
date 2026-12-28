using System.Numerics;
using Odysseus.Services.Deliveries;
using Odysseus.Services.Run;

namespace Odysseus.Tests;

public class DeliveryRunnerTests
{
    private const uint ItemId = 40000;

    private static readonly ScripKind Purple = new(2, 33913, "Purple Crafters' Scrip", 4000);
    private static readonly DeliveryClient Zhloe =
        new(1, "Zhloe Aliapoh", 6, 1551, 60, 478, 1017492, new Vector3(10, 0, 10));

    private sealed class Currency : ICurrencyReader
    {
        public Dictionary<uint, int> Amounts { get; } = new();
        public int Count(uint itemId) => Amounts.GetValueOrDefault(itemId);
    }

    private sealed class State : IDeliveryState
    {
        public bool Unlocked { get; set; } = true;
        public int Used { get; set; }
        public bool IsUnlocked(DeliveryClient c) => Unlocked;
        public int? UsedThisWeek(DeliveryClient c) => Used;
        public int Rank(DeliveryClient c) => 1;
        public bool DataLoaded { get; set; } = true;
        public int WeeklyAllowanceUsed { get; set; }
        public (int Current, int Max) SatisfactionGauge { get; set; } = (0, 0);
        public (int Current, int Max) Satisfaction(DeliveryClient c) => SatisfactionGauge;
    }

    private sealed class Rewards : IDeliveryRewards
    {
        public int PerTurnIn { get; set; } = 100;
        public IReadOnlyDictionary<int, int> PerDelivery(DeliveryClient c, int rank, bool bonus = false, DeliveryRoute route = DeliveryRoute.Craft)
            => new Dictionary<int, int> { [2] = PerTurnIn };
        public int PerDeliverySatisfaction { get; set; }
        public int SatisfactionPerDelivery(DeliveryClient c, int rank, bool bonus = false, DeliveryRoute route = DeliveryRoute.Craft) => PerDeliverySatisfaction;
    }

    private sealed class Bonus : IDeliveryBonus
    {
        public int WeekRow => 0;
        public string WeekSource => "test";
        public BonusFlags For(DeliveryClient c) => BonusFlags.None;
    }

    private const uint GatherItemId = 40001;

    private sealed class Requests : IDeliveryRequests
    {
        public List<DeliveryRequest> Items { get; } =
        [
            new(DeliveryRoute.Craft, 0, ItemId, "Rroneek Cheese", 500, 300, false),
            new(DeliveryRoute.Gather, 1, GatherItemId, "Yak T'el Marlin", 400, 250, false),
        ];
        public IReadOnlyList<DeliveryRequest> For(DeliveryClient c, int rank) => Items;
        public IReadOnlyList<DeliveryRequest> Possible(DeliveryClient c, int rank, DeliveryRoute route)
            => Items.Where(i => i.Route == route).ToList();
    }

    private sealed class Gatherer : IGatherer
    {
        public bool Available { get; set; } = true;
        public int Version => 1;
        public bool IsRunning { get; set; }
        public bool IsWaiting { get; set; }
        public string Status { get; set; } = string.Empty;
        public int Starts { get; private set; }
        public int Stops { get; private set; }
        public bool Refuse { get; set; }

        public bool Start()
        {
            if (Refuse) return false;
            Starts++;
            IsRunning = true;
            return true;
        }

        public void Stop() { Stops++; IsRunning = false; }
    }

    private sealed class Gathering : IGatheringSource
    {
        public GatheringOrigin? Origin { get; set; } = new("Botanist", 100, "Ok'hanu", "Yak T'el");
        public GatheringOrigin? For(uint itemId) => Origin;
        public Dictionary<uint, IReadOnlyList<uint>> Bases { get; } = new();
        public IReadOnlyList<uint> BasesFor(uint itemId) => Bases.GetValueOrDefault(itemId, []);
        public Dictionary<uint, IReadOnlyList<GatheringPointRef>> Points { get; } = new();
        public IReadOnlyList<GatheringPointRef> PointsFor(uint itemId) => Points.GetValueOrDefault(itemId, []);
    }

    private sealed class Own : Odysseus.Services.Gathering.IOwnGatherer
    {
        public HashSet<uint> Knows { get; } = [];
        public int Starts { get; private set; }
        public int Ticks { get; private set; }
        public int Stops { get; private set; }
        public bool Busy { get; set; }
        public bool Faulted { get; set; }
        public string Status { get; set; } = string.Empty;
        public (uint Item, int Count, int Collectability) LastStart { get; private set; }

        public bool CanGather(uint itemId, uint territoryHint = 0) => Knows.Contains(itemId);
        public string WhyNot(uint itemId, uint territoryHint = 0) => "test says no";
        public uint? ZoneOf(uint itemId) => null;
        public string Where(uint itemId) => "";

        public bool Start(uint itemId, int count, int collectability, uint territoryHint = 0)
        {
            if (!Knows.Contains(itemId)) return false;
            Starts++;
            LastStart = (itemId, count, collectability);
            Busy = true;
            return true;
        }

        public bool DryRun { get; set; }
        public bool ProbeOnly { get; set; }
        public bool Enabled { get; set; } = true;
        public void Tick() => Ticks++;
        public void Stop() { Stops++; Busy = false; }
    }

    private sealed class Crafter : ICrafter
    {
        public string Name => "Artisan";
        public bool Available { get; set; } = true;
        public bool IsCrafting { get; set; }
        public List<(uint Recipe, int Amount)> Asked { get; } = [];
        public bool CraftItem(uint recipeId, int amount) { Asked.Add((recipeId, amount)); return true; }
        public void StopCrafting() => IsCrafting = false;
    }

    private sealed class Recipes : IRecipeLookup
    {
        /// <summary>The same item, makeable by two jobs — CRP first in the sheet, CUL second.</summary>
        public List<RecipeOption> Options { get; } = [new(4242, 0, 90), new(4343, 7, 90)];
        public IReadOnlyList<RecipeOption> OptionsFor(uint itemId) => Options;
    }

    /// <summary>The supply and trade windows, faked as a two-step handshake per turn-in.</summary>
    private sealed class Game : IDeliveryWorld
    {
        public Dictionary<uint, int> Bag { get; } = new();
        public bool SupplyOpen { get; set; } = true;
        public bool TradeOpen { get; set; }
        public bool RefuseCommit { get; set; }
        public int Committed { get; private set; }
        public int CurrentCraftType { get; set; } = -1;

        /// <summary>Whatever the open trade is asking for — the route decides which item that is.</summary>
        private uint _pending;

        public int ItemCount(uint itemId, int minCollectability = 0) => Bag.GetValueOrDefault(itemId);
        public bool IsSupplyOpen(DeliveryClient c) => SupplyOpen;
        public void OpenRoute(DeliveryRoute route) => TradeOpen = true;
        public bool IsTradeOpen(uint itemId) { if (TradeOpen) _pending = itemId; return TradeOpen; }

        public bool CommitTrade(DeliveryRoute route)
        {
            if (RefuseCommit) return false;
            Committed++;
            TradeOpen = false;
            Bag[_pending] = Math.Max(0, Bag.GetValueOrDefault(_pending) - 1);
            return true;
        }

        // ── Vendor ──
        public int Gil { get; set; } = 1_000_000;
        public uint OpenShopId { get; set; }
        public bool ShopStocked { get; set; } = true;
        public List<(uint Item, int Count)> Bought { get; } = [];
        public bool IsShopOpen(uint shopId) => OpenShopId == shopId && shopId != 0;
        public bool OpenShop(uint vendorDataId, uint shopId) { OpenShopId = shopId; return true; }
        public bool ShopBusy(uint shopId) => false;
        public void CloseShop() => OpenShopId = 0;

        public int Closes { get; private set; }
        public void CloseSupply(bool force) { Closes++; SupplyOpen = TradeOpen = false; }

        public bool BuyFromShop(uint shopId, uint itemId, int count)
        {
            if (!ShopStocked) return false;
            Bought.Add((itemId, count));
            Bag[itemId] = Bag.GetValueOrDefault(itemId) + count;
            Gil -= count * 100;
            return true;
        }
    }

    private const uint IngredientId = 5000;
    private const uint VendorId = 1000001;

    private sealed class Ingredients : IIngredientSource
    {
        public IReadOnlyList<(uint ShopId, uint VendorDataId, string VendorName, uint Cost)> VendorsFor(uint itemId) => [];

        public bool HasVendor { get; set; } = true;
        public uint Cost { get; set; } = 100;
        public Func<uint, int>? LastHeld { get; private set; }

        public IReadOnlyList<IngredientNeed> Plan(uint recipeId, int crafts, Func<uint, int> held)
        {
            LastHeld = held;
            return
            [
                new IngredientNeed(IngredientId, "Rroneek Chuck", 2, 2 * crafts, held(IngredientId),
                    HasVendor ? 262144u : 0u, HasVendor ? VendorId : 0u, "Trader", Cost),
            ];
        }
    }

    private readonly FakeStepWorld _world = new() { ArriveOnMove = true, TerritoryId = 478 };
    private readonly Currency _currency = new();
    private readonly State _state = new();
    private readonly Rewards _rewards = new();
    private readonly Requests _requests = new();
    private readonly Crafter _crafter = new();
    private readonly Recipes _recipes = new();
    private readonly Game _game = new();
    private readonly Ingredients _ingredients = new();
    private readonly Gathering _gathering = new();
    private readonly Gatherer _gatherer = new();
    private readonly ScripLedger _scrips;
    private readonly DeliveryRunner _runner;
    private readonly DeliveryRunner _ownRunner;
    private readonly Own _own = new();
    private readonly List<string> _log = [];
    private int _preferredJob = -1;

    public DeliveryRunnerTests()
    {
        _scrips = new ScripLedger([Purple], _currency, new DeliveryCatalog([Zhloe]), _state, _rewards, new Bonus());
        _runner = new DeliveryRunner(_world, _game, _state, _requests, _scrips, _crafter, _recipes, _ingredients, _gathering, _gatherer,
            new StepExecutor(_world), () => _preferredJob, _log.Add);
        _ownRunner = new DeliveryRunner(_world, _game, _state, _requests, _scrips, _crafter, _recipes, _ingredients, _gathering, _gatherer,
            new StepExecutor(_world), () => _preferredJob, _log.Add, _own);
        _world.PlayerPosition = Zhloe.Position;   // standing at the client
        _world.Spawned.Add(Zhloe.NpcDataId);
        _world.Spawned.Add(VendorId);             // ...with the merchant beside them
    }

    /// <summary>Tick until the runner reaches a phase, so tests need not count frames.</summary>
    private void RunTo(DeliveryRunState state, int frames = 40)
    {
        for (var i = 0; i < frames && _runner.State != state && !_runner.IsFinished; i++)
        {
            _runner.Tick();
            _world.UtcNow = _world.UtcNow.AddSeconds(2);
        }
        Assert.Equal(state, _runner.State);
    }

    /// <summary>Run frames until the state settles or the budget runs out.</summary>
    private void Run(int frames = 60)
    {
        for (var i = 0; i < frames; i++)
        {
            if (_runner.IsFinished) return;
            _runner.Tick();
            _world.UtcNow = _world.UtcNow.AddSeconds(2);   // past the per-turn-in gap
        }
    }

    [Fact]
    public void A_full_week_of_deliveries_runs_to_done()
    {
        _game.Bag[ItemId] = 6;
        Assert.True(_runner.Start(Zhloe));
        Run();

        Assert.Equal(DeliveryRunState.Done, _runner.State);
        Assert.Equal(6, _runner.Delivered);
        Assert.Equal(6, _game.Committed);
        Assert.Empty(_crafter.Asked);              // already stocked, so nothing to craft
    }

    /// <summary>The one-shot used to prove a client end to end before trusting it with a week.</summary>
    [Fact]
    public void A_test_run_delivers_once_and_stops()
    {
        _game.Bag[ItemId] = 6;
        Assert.True(_runner.Start(Zhloe, limit: 1));
        Assert.Equal(1, _runner.Target);
        Run();

        Assert.Equal(DeliveryRunState.Done, _runner.State);
        Assert.Equal(1, _game.Committed);
        Assert.Equal(5, _game.Bag[ItemId]);
    }

    [Fact]
    public void A_test_run_crafts_only_the_one()
    {
        _game.Bag[ItemId] = 0;
        Assert.True(_runner.Start(Zhloe, limit: 1));
        RunTo(DeliveryRunState.Craft);
        _runner.Tick();
        Assert.Equal((4242u, 1), _crafter.Asked.Single());
    }

    [Fact]
    public void A_short_bag_goes_to_artisan_for_exactly_what_is_missing()
    {
        _game.Bag[ItemId] = 2;
        _state.Used = 1;                            // 5 to do, 2 in hand
        _state.WeeklyAllowanceUsed = 1;
        Assert.True(_runner.Start(Zhloe));
        RunTo(DeliveryRunState.Craft);
        _runner.Tick();

        Assert.Equal(((ushort)4242, 3), _crafter.Asked.Single());
    }

    /// <summary>The cap is a hard stop: refuse before the first turn-in, not after.</summary>
    [Fact]
    public void Starting_at_the_cap_is_refused_with_the_reason()
    {
        _currency.Amounts[Purple.ItemId] = 3950;    // +100 would spill 50
        _game.Bag[ItemId] = 6;

        Assert.False(_runner.Start(Zhloe));
        Assert.Contains("50 would be lost", _runner.StatusLine);
        Assert.Equal(DeliveryStop.ScripCap, _runner.StoppedBecause);
        Assert.Equal(0, _game.Committed);
    }

    /// <summary>
    /// Artisan switches the character to the recipe's job, so which recipe is chosen is the whole
    /// question. Staying put beats moving; an explicit preference beats staying put.
    /// </summary>
    [Fact]
    public void The_recipe_chosen_decides_the_job_and_the_current_one_wins_by_default()
    {
        _game.Bag[ItemId] = 0;

        _game.CurrentCraftType = 7;                 // standing there as a Culinarian
        Assert.True(_runner.Start(Zhloe, limit: 1));
        RunTo(DeliveryRunState.Craft);
        _runner.Tick();
        Assert.Equal((ushort)4343, _crafter.Asked.Single().Recipe);

        _crafter.Asked.Clear();
        _preferredJob = 0;                          // configured to Carpenter regardless
        _runner.Stop();
        Assert.True(_runner.Start(Zhloe, limit: 1));
        RunTo(DeliveryRunState.Craft);
        _runner.Tick();
        Assert.Equal((ushort)4242, _crafter.Asked.Single().Recipe);
    }

    [Fact]
    public void A_stopped_run_reports_itself_finished_so_the_button_goes_back()
    {
        _game.Bag[ItemId] = 6;
        Assert.True(_runner.Start(Zhloe));
        Assert.False(_runner.IsFinished);
        Run();
        Assert.True(_runner.IsFinished);

        _crafter.Available = false;
        _game.Bag[ItemId] = 0;
        Assert.True(_runner.Start(Zhloe));
        Run();
        Assert.Equal(DeliveryRunState.Blocked, _runner.State);
        Assert.Equal(DeliveryStop.Materials, _runner.StoppedBecause);
        Assert.True(_runner.IsFinished);
    }

    [Fact]
    public void Reaching_the_cap_mid_run_stops_and_says_why()
    {
        _game.Bag[ItemId] = 6;
        _currency.Amounts[Purple.ItemId] = 3700;    // room for three at 100 each
        Assert.True(_runner.Start(Zhloe));

        // The ledger reads live, so bank each payout as the game would.
        for (var i = 0; i < 40 && _runner.State is not (DeliveryRunState.Blocked or DeliveryRunState.Done); i++)
        {
            var before = _game.Committed;
            _runner.Tick();
            if (_game.Committed > before)
                _currency.Amounts[Purple.ItemId] += 100;
            _world.UtcNow = _world.UtcNow.AddSeconds(2);
        }

        Assert.Equal(DeliveryRunState.Blocked, _runner.State);
        Assert.Equal(3, _game.Committed);
        Assert.Equal(4000, _currency.Amounts[Purple.ItemId]);
        Assert.Contains("Purple Crafters' Scrip", _runner.StatusLine);
    }

    /// <summary>The exchange: 500 scrips a book, straight from the purse into the bags.</summary>
    private sealed class Exchange(FakeStepWorld world, Currency purse) : Odysseus.Services.Leves.IMaterialShop
    {
        public const uint Book = 600;
        public bool Sells { get; set; } = true;
        public Odysseus.Services.Leves.LeveCurrency Currency => Odysseus.Services.Leves.LeveCurrency.Scrips;
        public Odysseus.Services.Leves.ShopOffer? Offer(uint itemId) => new(itemId, "Master Carpenter X", 500, Purple.Name, Purple.ItemId);
        public string? WhyNot(Odysseus.Services.Leves.ShopOffer offer) => null;
        public int Held(Odysseus.Services.Leves.ShopOffer offer) => purse.Count(Purple.ItemId);
        public Odysseus.Services.Leves.Counter? Counter(Odysseus.Services.Leves.ShopOffer offer) => new(1003633, "scrip exchange", 478, Zhloe.Position);
        public bool IsOpen { get; private set; }
        public bool Turn(Odysseus.Services.Leves.ShopOffer offer, int step) => false;
        public bool Ask(Odysseus.Services.Leves.ShopOffer offer, int count)
        {
            if (!Sells) return false;
            world.Bag[offer.ItemId] = world.Bag.GetValueOrDefault(offer.ItemId) + count;
            purse.Amounts[Purple.ItemId] -= 500 * count;
            return true;
        }
        public bool AnswerQuantity(int count) => false;
        public void Close() => IsOpen = false;
        public void React() { if (world.Calls.Contains("Interact 1003633")) { IsOpen = true; world.Calls.Clear(); } }
    }

    /// <summary>The run with automatic spending on; each payout is banked as the game would.</summary>
    private Exchange RunSpending(bool sells = true, int books = 1, bool start = true)
    {
        _world.Spawned.Add(1003633);
        var exchange = new Exchange(_world, _currency) { Sells = sells };
        _runner.Spender = new SpendRunner([new Odysseus.Services.Leves.MaterialBuyer(_world, exchange, new StepExecutor(_world), _log.Add)],
            _world.ItemCount, _log.Add);
        _runner.PlanSpending = only =>
        {
            Assert.Equal([2], only);                 // the crafters' scrip, and no other
            return _world.ItemCount(Exchange.Book) >= books ? SpendPlan.Nothing("Every book is known.")
                : new SpendPlan([new SpendLine(new ScripOffer(Exchange.Book, "Master Carpenter X", 2, 500, ScripBook.Recipes), 1)], "1 purchase(s).");
        };
        if (!start) return exchange;
        Assert.True(_runner.Start(Zhloe));
        for (var i = 0; i < 300 && !_runner.IsFinished; i++)
        {
            var before = _game.Committed;
            _runner.Tick();
            exchange.React();
            if (_runner.State == DeliveryRunState.Interact) _game.SupplyOpen = true;   // talked to again
            if (_game.Committed > before) _currency.Amounts[Purple.ItemId] += 100;
            _world.UtcNow = _world.UtcNow.AddSeconds(2);
        }
        return exchange;
    }

    [Fact]
    public void At_the_cap_the_scrips_are_spent_and_the_run_goes_on()
    {
        _game.Bag[ItemId] = 6;
        _currency.Amounts[Purple.ItemId] = 3700;    // room for three at 100 each
        RunSpending();

        Assert.Equal(DeliveryRunState.Done, _runner.State);
        Assert.Equal(6, _game.Committed);
        Assert.Equal(1, _world.ItemCount(Exchange.Book));
        Assert.Equal(3700 + 600 - 500, _currency.Amounts[Purple.ItemId]);
        Assert.True(_game.Closes > 0);              // the client's window was closed before leaving
    }

    [Fact]
    public void Started_at_the_cap_it_spends_first()
    {
        _game.Bag[ItemId] = 6;
        _currency.Amounts[Purple.ItemId] = 3950;    // full before the first hand-over, and again before the last
        RunSpending(books: 2);
        Assert.Equal(2, _world.ItemCount(Exchange.Book));
        Assert.Equal(DeliveryRunState.Done, _runner.State);
        Assert.Equal(6, _game.Committed);
    }

    [Fact]
    public void With_nothing_left_to_buy_it_stops_at_the_cap_and_says_both()
    {
        _game.Bag[ItemId] = 6;
        _currency.Amounts[Purple.ItemId] = 3950;
        RunSpending(books: 0, start: false);
        Assert.False(_runner.Start(Zhloe));
        Assert.Equal(DeliveryStop.ScripCap, _runner.StoppedBecause);
        Assert.Contains("50 would be lost", _runner.StatusLine);
        Assert.Contains("Every book is known.", _runner.StatusLine);
    }

    [Fact]
    public void A_purchase_that_fails_ends_the_run_with_the_reason_and_is_not_tried_again()
    {
        _game.Bag[ItemId] = 6;
        _currency.Amounts[Purple.ItemId] = 3700;
        RunSpending(sells: false);
        Assert.Equal(DeliveryRunState.Blocked, _runner.State);
        Assert.Equal(DeliveryStop.ScripCap, _runner.StoppedBecause);
        Assert.Contains("is not in the scrip exchange's list", _runner.StatusLine);
        Assert.Equal(3, _game.Committed);
        Assert.Single(_log, l => l.StartsWith("Spending scrips: 1 ×"));
    }

    [Fact]
    public void Without_artisan_it_stops_and_names_what_is_missing()
    {
        _crafter.Available = false;
        _game.Bag[ItemId] = 1;
        Assert.True(_runner.Start(Zhloe));
        Run();

        Assert.Equal(DeliveryRunState.Blocked, _runner.State);
        Assert.Contains("5 × Rroneek Cheese", _runner.StatusLine);
        Assert.Contains("Artisan is not installed", _runner.StatusLine);
    }

    [Fact]
    public void Artisan_giving_up_short_reports_the_shortfall_rather_than_looping()
    {
        _game.Bag[ItemId] = 0;
        Assert.True(_runner.Start(Zhloe));
        RunTo(DeliveryRunState.Craft);
        _runner.Tick();                             // asks Artisan for six
        Assert.Single(_crafter.Asked);
        _runner.Tick();                             // Artisan is not running and the bag is still empty

        Assert.Equal(DeliveryRunState.Blocked, _runner.State);
        Assert.Contains("Nothing nearby sells the rest", _runner.StatusLine);
        Assert.Single(_crafter.Asked);              // and it did not ask again
    }

    /// <summary>
    /// Travel comes before shopping so the merchant beside the client is in reach. Two crafts need
    /// four of an ingredient; the bag has one, so three get bought and Artisan is asked afterwards.
    /// </summary>
    [Fact]
    public void Ingredients_are_bought_from_the_merchant_beside_the_client()
    {
        _game.Bag[ItemId] = 4;                      // four made, two still to make
        _game.Bag[IngredientId] = 1;
        _state.WeeklyAllowanceUsed = 6;             // six left for the week, six for the client
        Assert.True(_runner.Start(Zhloe));
        Assert.Equal(6, _runner.Target);

        Run();
        Assert.Equal((IngredientId, 3), _game.Bought.Single());   // 2 crafts × 2 each, minus the one held
        Assert.Equal(((ushort)4242, 2), _crafter.Asked.Single());
    }

    [Fact]
    public void Shopping_is_skipped_when_the_bag_already_has_enough()
    {
        _game.Bag[ItemId] = 6;
        Assert.True(_runner.Start(Zhloe));
        Run();

        Assert.Empty(_game.Bought);
        Assert.Empty(_crafter.Asked);
        Assert.Equal(DeliveryRunState.Done, _runner.State);
    }

    /// <summary>Nothing nearby sells it, so hand it to Artisan and let it say what is missing.</summary>
    [Fact]
    public void An_ingredient_with_no_nearby_vendor_falls_through_to_artisan()
    {
        _ingredients.HasVendor = false;
        _game.Bag[ItemId] = 5;
        Assert.True(_runner.Start(Zhloe, limit: 6));
        Run();

        Assert.Empty(_game.Bought);
        Assert.Equal((4242u, 1), _crafter.Asked.Single());
    }

    [Fact]
    public void Not_enough_gil_stops_before_buying_anything()
    {
        _game.Bag[ItemId] = 0;
        _game.Gil = 50;                             // 12 ingredients at 100 each is well past it
        Assert.True(_runner.Start(Zhloe, limit: 1));
        Run();

        Assert.Equal(DeliveryRunState.Blocked, _runner.State);
        Assert.Equal(DeliveryStop.Materials, _runner.StoppedBecause);
        Assert.Contains("gil", _runner.StatusLine);
        Assert.Empty(_game.Bought);
    }

    /// <summary>
    /// Gather has no sourcing of its own, but everything after it is shared — so with the items in
    /// the bag the route runs end to end, never touching the vendor or Artisan.
    /// </summary>
    [Fact]
    public void A_gather_delivery_runs_when_the_items_are_already_in_the_bag()
    {
        _game.Bag[GatherItemId] = 6;
        Assert.True(_runner.Start(Zhloe, DeliveryRoute.Gather));
        Run();

        Assert.Equal(DeliveryRunState.Done, _runner.State);
        Assert.Equal(6, _game.Committed);
        Assert.Equal(0, _game.Bag[GatherItemId]);   // the gathered items, not the crafted one
        Assert.Empty(_game.Bought);
        Assert.Empty(_crafter.Asked);
        Assert.Equal(DeliveryRoute.Gather, _runner.Route);
    }

    /// <summary>
    /// GatherBuddy takes no request and reports no progress, so the handoff is: switch on, watch
    /// the bag, switch off. Nothing is ever asked of it beyond running or not.
    /// </summary>
    [Fact]
    public void A_run_stops_at_the_rank_up_because_the_request_changes_there()
    {
        // A fresh client fills the gauge in about three turn-ins, and the rank-up re-rolls what
        // they ask for — so a run sized to six spends its back half handing over the wrong item.
        _state.SatisfactionGauge = (0, 300);
        _rewards.PerDeliverySatisfaction = 100;      // three fills it
        _game.Bag[ItemId] = 6;

        Assert.True(_runner.Start(Zhloe, DeliveryRoute.Craft));
        RunTo(DeliveryRunState.Done, frames: 200);

        Assert.Equal(DeliveryRunState.Done, _runner.State);
        Assert.Equal(3, _game.Committed);
        Assert.Contains("rank-up changes", _runner.StatusLine);
    }

    [Fact]
    public void The_gather_route_gets_the_item_before_going_to_the_client()
    {
        // Travelling to the client first is right for the craft route — the ingredient merchant
        // stands beside them — and a wasted trip on this one, which is sent straight back out.
        _own.Knows.Add(GatherItemId);
        _game.Bag[GatherItemId] = 0;
        _world.PlayerPosition = new Vector3(500, 0, 500);   // nowhere near the client

        Assert.True(_ownRunner.Start(Zhloe, DeliveryRoute.Gather, limit: 6));
        Assert.Equal(DeliveryRunState.Gather, _ownRunner.State);

        Own_RunTo(() => _own.Starts > 0);
        Assert.Equal(1, _own.Starts);

        // Once the bag is full it goes to the client, not before.
        _game.Bag[GatherItemId] = 6;
        _own.Busy = false;
        Own_RunTo(() => _ownRunner.State == DeliveryRunState.Travel);
        Assert.Equal(DeliveryRunState.Travel, _ownRunner.State);
    }

    [Fact]
    public void The_craft_route_still_travels_first_for_the_merchant()
    {
        _game.Bag[ItemId] = 0;
        _world.PlayerPosition = new Vector3(500, 0, 500);
        Assert.True(_runner.Start(Zhloe, DeliveryRoute.Craft, limit: 1));
        Assert.Equal(DeliveryRunState.Travel, _runner.State);
    }

    [Fact]
    public void Arriving_with_a_full_bag_hands_over_rather_than_looking_for_more()
    {
        _game.Bag[GatherItemId] = 6;                        // already have them
        Assert.True(_ownRunner.Start(Zhloe, DeliveryRoute.Gather, limit: 6));
        Assert.Equal(DeliveryRunState.Travel, _ownRunner.State);   // nothing to gather, so straight there

        Own_RunTo(() => _ownRunner.IsFinished, frames: 80);
        Assert.Equal(DeliveryRunState.Done, _ownRunner.State);
        Assert.Equal(0, _own.Starts);
    }

    [Fact]
    public void Our_own_gathering_is_preferred_over_the_handoff_where_we_have_a_node()
    {
        // GatherBuddy's lists cannot say "at this collectability or better", which is all a
        // delivery asks for — so where we know a node, we go ourselves.
        _own.Knows.Add(GatherItemId);
        _game.Bag[GatherItemId] = 4;
        Assert.True(_ownRunner.Start(Zhloe, DeliveryRoute.Gather, limit: 6));
        Own_RunTo(() => _own.Starts > 0);

        Assert.Equal(1, _own.Starts);
        Assert.Equal(0, _gatherer.Starts);                       // the handoff was not touched
        Assert.Equal((GatherItemId, 2, 400), _own.LastStart);    // the shortfall, aimed at the top band

        _ownRunner.Tick();                                       // busy: it is driven, not just watched
        Assert.True(_own.Ticks > 0);

        _game.Bag[GatherItemId] = 6;
        _own.Busy = false;
        Own_RunTo(() => _ownRunner.IsFinished, frames: 80);
        Assert.Equal(DeliveryRunState.Done, _ownRunner.State);
        Assert.Equal(6, _game.Committed);
    }

    /// <summary>The same tick-with-time loop the other tests use, against the runner that has ours.</summary>
    private void Own_RunTo(Func<bool> until, int frames = 40)
    {
        for (var i = 0; i < frames && !until(); i++)
        {
            _ownRunner.Tick();
            _world.UtcNow = _world.UtcNow.AddSeconds(2);
        }
    }

    [Fact]
    public void An_item_we_have_no_node_for_still_goes_to_the_handoff()
    {
        _game.Bag[GatherItemId] = 4;                             // _own.Knows is empty
        Assert.True(_ownRunner.Start(Zhloe, DeliveryRoute.Gather, limit: 6));
        Own_RunTo(() => _gatherer.Starts > 0);

        Assert.Equal(0, _own.Starts);
        Assert.Equal(1, _gatherer.Starts);
    }

    [Fact]
    public void Gathering_is_handed_to_gatherbuddy_and_the_bag_is_the_progress_meter()
    {
        _game.Bag[GatherItemId] = 4;
        Assert.True(_runner.Start(Zhloe, DeliveryRoute.Gather, limit: 6));
        RunTo(DeliveryRunState.Gather);

        _runner.Tick();
        Assert.Equal(1, _gatherer.Starts);
        Assert.True(_gatherer.IsRunning);

        _runner.Tick();                              // still short: leave it running
        Assert.Equal(1, _gatherer.Starts);
        Assert.Equal(0, _gatherer.Stops);

        _game.Bag[GatherItemId] = 6;                 // it delivered
        Run();
        Assert.Equal(1, _gatherer.Stops);
        Assert.Equal(DeliveryRunState.Done, _runner.State);
        Assert.Equal(6, _game.Committed);
    }

    /// <summary>Idle means it has nothing it can reach — usually the item is on no list of its own.</summary>
    [Fact]
    public void A_gatherbuddy_that_sits_idle_stops_the_run_and_quotes_it()
    {
        _game.Bag[GatherItemId] = 0;
        Assert.True(_runner.Start(Zhloe, DeliveryRoute.Gather, limit: 1));
        RunTo(DeliveryRunState.Gather);
        _runner.Tick();                              // starts it

        _gatherer.IsWaiting = true;
        _gatherer.Status = "No nodes available";
        _runner.Tick();
        Assert.Equal(DeliveryRunState.Gather, _runner.State);   // brief idling is tolerated

        _world.UtcNow = _world.UtcNow.AddMinutes(3);
        _runner.Tick();

        Assert.Equal(DeliveryRunState.Blocked, _runner.State);
        Assert.Contains("No nodes available", _runner.StatusLine);
        Assert.Contains("auto-gather lists", _runner.StatusLine);
        Assert.Equal(1, _gatherer.Stops);
    }

    [Fact]
    public void Without_gatherbuddy_it_stops_and_says_where_to_find_them()
    {
        _gatherer.Available = false;
        _game.Bag[GatherItemId] = 2;
        Assert.True(_runner.Start(Zhloe, DeliveryRoute.Gather));
        Run();

        Assert.Equal(DeliveryRunState.Blocked, _runner.State);
        Assert.Equal(DeliveryStop.Materials, _runner.StoppedBecause);
        Assert.Contains("4 × Yak T'el Marlin", _runner.StatusLine);
        Assert.Contains("collectability 250", _runner.StatusLine);   // the minimum, not the high tier
        Assert.Contains("Ok'hanu, Yak T'el — Botanist Lv 100", _runner.StatusLine);
        Assert.Equal(0, _gatherer.Starts);
        Assert.Equal(0, _game.Committed);
    }

    /// <summary>GatherBuddy does not fish, so the fish route never hands off to it however present it is.</summary>
    [Fact]
    public void Fishing_never_goes_to_GatherBuddy()
    {
        _requests.Items.Add(new DeliveryRequest(DeliveryRoute.Fish, 2, 40002, "Coral Trout", 400, 250, false));
        Assert.True(_runner.Start(Zhloe, DeliveryRoute.Fish, limit: 1));
        Run();

        Assert.Equal(DeliveryRunState.Blocked, _runner.State);
        Assert.Contains("fish", _runner.StatusLine);
        Assert.Equal(0, _gatherer.Starts);
    }

    /// <summary>Demeter fishes: the fish route goes to the own gatherer with the collectability the client asks for.</summary>
    [Fact]
    public void Fishing_goes_to_Demeter_at_the_collectability_asked()
    {
        _requests.Items.Add(new DeliveryRequest(DeliveryRoute.Fish, 2, 40002, "Coral Trout", 400, 250, false));
        _own.Knows.Add(40002);
        _game.Bag[40002] = 0;

        Assert.True(_ownRunner.Start(Zhloe, DeliveryRoute.Fish, limit: 1));
        Own_RunTo(() => _own.Starts > 0);

        Assert.Equal(1, _own.Starts);
        Assert.Equal(40002u, _own.LastStart.Item);
        Assert.Equal(400, _own.LastStart.Collectability);
        Assert.Equal(0, _gatherer.Starts);
    }

    [Fact]
    public void An_item_no_node_lists_still_stops_cleanly()
    {
        _gatherer.Available = false;
        _gathering.Origin = null;
        Assert.True(_runner.Start(Zhloe, DeliveryRoute.Gather, limit: 1));
        Run();

        Assert.Equal(DeliveryRunState.Blocked, _runner.State);
        Assert.Contains("nor GatherBuddy is there", _runner.StatusLine);
        Assert.DoesNotContain("Found at", _runner.StatusLine);
    }

    /// <summary>Two different limits, two different reasons — "done this week" is not specific enough.</summary>
    [Fact]
    public void The_weekly_limit_and_the_client_limit_give_different_reasons()
    {
        _state.Used = 6;                            // this client is finished, the week is not
        _state.WeeklyAllowanceUsed = 6;
        Assert.False(_runner.Start(Zhloe));
        Assert.Contains("all 6 of its own deliveries", _runner.StatusLine);

        _state.Used = 2;                            // the client has room; the week does not
        _state.WeeklyAllowanceUsed = 12;
        Assert.False(_runner.Start(Zhloe));
        Assert.Contains("weekly allowance is spent", _runner.StatusLine);
        Assert.Contains("Tuesday 08:00 UTC", _runner.StatusLine);
    }

    [Fact]
    public void A_run_is_capped_by_what_the_week_has_left()
    {
        _game.Bag[ItemId] = 6;
        _state.WeeklyAllowanceUsed = 10;            // two left for the week, six for the client
        Assert.True(_runner.Start(Zhloe));
        Assert.Equal(2, _runner.Target);
    }

    [Fact]
    public void A_locked_client_or_unloaded_data_is_refused_before_anything_moves()
    {
        _state.Unlocked = false;
        Assert.False(_runner.Start(Zhloe));
        Assert.Contains("not unlocked", _runner.StatusLine);

        _state.Unlocked = true;
        _state.DataLoaded = false;
        Assert.False(_runner.Start(Zhloe));
        Assert.Contains("Custom Deliveries window", _runner.StatusLine);
    }

    [Fact]
    public void A_refused_turn_in_retries_and_eventually_faults()
    {
        _game.Bag[ItemId] = 6;
        _game.RefuseCommit = true;
        Assert.True(_runner.Start(Zhloe));
        Run(frames: 200);

        Assert.Equal(DeliveryRunState.Faulted, _runner.State);
        Assert.Equal(0, _game.Committed);
    }

    /// <summary>
    /// Picking a route closes the supply window and opens the trade one. Reading "supply window
    /// gone" as a failure mid-transition faulted a run that had just delivered successfully.
    /// </summary>
    [Fact]
    public void The_gap_between_the_two_windows_is_not_a_failure()
    {
        _game.Bag[ItemId] = 6;
        Assert.True(_runner.Start(Zhloe, limit: 1));

        // Craft is skipped (stocked), travel is instant, then: supply open, route picked, and the
        // client shuts the supply window before the trade window is acknowledged.
        for (var i = 0; i < 10 && _runner.State != DeliveryRunState.TurnIn; i++) _runner.Tick();
        Assert.Equal(DeliveryRunState.TurnIn, _runner.State);

        _runner.Tick();                          // the window settles...
        _world.UtcNow = _world.UtcNow.AddSeconds(1);
        _runner.Tick();                          // ...then the route is opened
        _game.SupplyOpen = false;                // ...and the supply window goes away
        _world.UtcNow = _world.UtcNow.AddSeconds(2);
        _runner.Tick();

        Assert.NotEqual(DeliveryRunState.Faulted, _runner.State);
        Assert.Equal(1, _game.Committed);
        Assert.Equal(DeliveryRunState.Done, _runner.State);
    }

    /// <summary>
    /// Kai-Shirr crashed the game while his window was opening: his menu answered on every frame it
    /// stayed visible, and the route picked the frame the window registered.
    /// </summary>
    [Fact]
    public void The_menu_is_answered_once_and_the_route_waits_for_the_window_to_settle()
    {
        _game.Bag[ItemId] = 6;
        _game.SupplyOpen = false;
        Assert.True(_runner.Start(Zhloe, limit: 1));
        for (var i = 0; i < 10 && _runner.State != DeliveryRunState.Interact; i++) _runner.Tick();
        Assert.Equal(DeliveryRunState.Interact, _runner.State);

        _world.VisibleAddons.Add("SelectString");
        for (var i = 0; i < 5; i++) { _runner.Tick(); _world.UtcNow = _world.UtcNow.AddSeconds(0.1); }
        Assert.Single(_world.Calls, c => c == "Select 0");

        _world.VisibleAddons.Remove("SelectString");
        _game.SupplyOpen = true;
        _runner.Tick();                          // into the turn-in
        Assert.Equal(DeliveryRunState.TurnIn, _runner.State);
        _runner.Tick();                          // the window has only just come up
        Assert.False(_game.TradeOpen);
        _world.UtcNow = _world.UtcNow.AddSeconds(0.2);
        _runner.Tick();
        Assert.False(_game.TradeOpen);
        _world.UtcNow = _world.UtcNow.AddSeconds(0.5);
        _runner.Tick();
        Assert.True(_game.TradeOpen);
    }

    [Fact]
    public void A_client_that_never_opens_the_window_faults_at_the_interact()
    {
        _game.Bag[ItemId] = 6;
        _game.SupplyOpen = false;
        Assert.True(_runner.Start(Zhloe, limit: 1));
        Run(frames: 200);

        Assert.Equal(DeliveryRunState.Faulted, _runner.State);
        Assert.Contains("could not open the delivery window", _runner.StatusLine);
    }

    /// <summary>Tolerating the transition must not mean waiting forever for a window that is gone.</summary>
    [Fact]
    public void Both_windows_vanishing_before_the_first_hand_over_still_faults()
    {
        _game.Bag[ItemId] = 6;
        Assert.True(_runner.Start(Zhloe, limit: 1));
        for (var i = 0; i < 10 && _runner.State != DeliveryRunState.TurnIn; i++) _runner.Tick();
        Assert.Equal(DeliveryRunState.TurnIn, _runner.State);

        _game.SupplyOpen = false;                // and OpenRoute will never be reached
        Run(frames: 200);

        Assert.Equal(DeliveryRunState.Faulted, _runner.State);
        Assert.Contains("never came up", _runner.StatusLine);
        Assert.Equal(0, _game.Committed);
    }
}
