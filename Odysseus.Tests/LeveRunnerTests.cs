using System.Numerics;
using Odysseus.Services.Deliveries;
using Odysseus.Services.Leves;
using Odysseus.Services.Run;

namespace Odysseus.Tests;

public class LeveRunnerTests
{
    private const uint Carpenter = 8;
    private const uint Territory = 100;
    private const uint Lumber = 500;
    private const uint Log = 501;
    private const uint RecipeId = 5000;

    private static readonly Levemete Giver = new(1000, "Levemete", Territory, new Vector3(0, 0, 0), 10, true);
    private static readonly LeveNpc Client = new(1001, "Client", Territory, new Vector3(40, 0, 0));
    private static readonly LeveJob CarpenterJob = new(Carpenter, "CRP", "Carpenter", 0);
    private static readonly string[] LevemeteMenu = ["Battlecraft Leves", "Tradecraft Leves", "Nothing"];

    private static CraftLeveInfo Leve(ushort id, int handIns = 1, uint exp = 1000, int count = 1)
        => new(id, $"Leve {id}", Carpenter, 0, 20, 1, exp, 100, handIns, [new LeveItem(Lumber, "Lumber", count)], Giver, Client);

    private sealed class State : ILeveState
    {
        public int Allowances { get; set; } = 10;
        public DateTime? NextAllowancesUtc => null;
        public List<ushort> InJournal { get; } = [];
        public IReadOnlyList<ushort> Accepted => InJournal;
        public int Level { get; set; } = 20;
        public long ExpToNext { get; set; }
        public bool Unlocked { get; set; } = true;
        /// <summary>Another class, already at the cap.</summary>
        public uint MaxedJob { get; set; }
        public Dictionary<uint, int> Levels { get; } = [];
        public int JobLevel(uint classJobId) => Levels.TryGetValue(classJobId, out var level) ? level
            : classJobId == Carpenter ? Level : classJobId == MaxedJob ? 100 : 0;
        public long ExpToNextLevel(uint classJobId) => ExpToNext;
        public bool IsUnlocked(Levemete levemete) => Unlocked;
    }

    private sealed class LeveList : ILeveWorld
    {
        public bool Open { get; set; }
        public List<ushort> Offered { get; } = [];
        public ushort Selected { get; set; }
        public List<ushort> Accepts { get; } = [];
        public Action<ushort>? OnAccept { get; set; }
        public Action? OnClose { get; set; }
        public (uint Job, int Level) Tab { get; private set; }

        public bool IsLeveListOpen => Open;
        public IReadOnlyList<ushort> OfferedLeves => Open ? Offered : [];
        public ushort SelectedLeve => Selected;
        public bool ShowJobTab(uint classJobId, int leveLevel) { Tab = (classJobId, leveLevel); return true; }
        public void SelectLeve(ushort leveId) => Selected = leveId;
        public void AcceptLeve(ushort leveId) { Accepts.Add(leveId); OnAccept?.Invoke(leveId); }
        public void CloseLeveList() { Open = false; OnClose?.Invoke(); }
        public IReadOnlyList<string> TradecraftMenuTexts => ["Tradecraft Leves"];
        public IReadOnlyList<string> FieldcraftMenuTexts => ["Fieldcraft Leves"];
        public IReadOnlyList<string> RewardMenuTexts => ["Collect Reward."];
    }

    private sealed class Crafter(FakeStepWorld world) : ICrafter
    {
        public string Name => "Hephaestus";
        public bool Available { get; set; } = true;
        public bool IsCrafting { get; set; }
        /// <summary>Whether asking for a craft puts the items in the bag.</summary>
        public bool Delivers { get; set; } = true;
        public List<(uint Recipe, int Amount)> Asked { get; } = [];

        public bool CraftItem(uint recipeId, int amount)
        {
            Asked.Add((recipeId, amount));
            if (Delivers) world.Bag[Lumber] = world.Bag.GetValueOrDefault(Lumber) + amount;
            return true;
        }

        public void StopCrafting() => IsCrafting = false;
    }

    private sealed class Recipes : IRecipeLookup
    {
        public IReadOnlyList<RecipeOption> OptionsFor(uint itemId) => itemId == Lumber ? [new RecipeOption(RecipeId, 0, 1)] : [];
    }

    private sealed class Ingredients : IIngredientSource
    {
        public IReadOnlyList<(uint ShopId, uint VendorDataId, string VendorName, uint Cost)> VendorsFor(uint itemId) => [];
        public IReadOnlyList<IngredientNeed> Plan(uint recipeId, int crafts, Func<uint, int> held)
            => [new IngredientNeed(Log, "Log", 1, crafts, held(Log), 0u, 0u, string.Empty, 0)];
    }

    private readonly FakeStepWorld _world = new() { ArriveOnMove = true, TerritoryId = Territory, CurrentClassJob = Carpenter };
    private readonly State _state = new();
    private readonly LeveList _list = new();
    private readonly Crafter _crafter;
    private readonly List<CraftLeveInfo> _leves = [Leve(1)];
    private readonly List<string> _log = [];
    private LeveRunner _runner = null!;

    // What the fake game is doing: who is being talked to, and how far the hand-in has got.
    private uint _talkingTo;
    private int _handIns;
    private int _seen;

    /// <summary>The class gains a level when this many leves have been handed in.</summary>
    private int _levelUpAfter = int.MaxValue;
    private int _handedIn;

    public LeveRunnerTests()
    {
        _crafter = new Crafter(_world);
        _world.PlayerPosition = new Vector3(200, 0, 0);
        _world.Spawned.Add(Giver.NpcDataId);
        _world.Spawned.Add(Client.NpcDataId);
        _list.Offered.Add(1);
        _list.OnAccept = id =>
        {
            _state.InJournal.Add(id);
            _state.Allowances -= _leves.First(l => l.LeveId == id).AllowanceCost;
        };
        _list.OnClose = () => Menu(_levemeteMenu);
    }

    private const uint Skin = 502;
    private const uint SkinRecipe = 5001;
    private const uint Plank = 600;
    private const uint PlankRecipe = 5002;

    /// <summary>Orion: hunts what it is asked for until the test puts it in the bags.</summary>
    private sealed class Orion : IHunter
    {
        public string Name => "Orion";
        public bool Available { get; set; } = true;
        public Dictionary<uint, string> Refuses { get; } = [];
        public HashSet<uint> Drops { get; } = [Skin];
        public bool IsDrop(uint itemId) => Drops.Contains(itemId);
        public string WhyNot(uint itemId) => Refuses.GetValueOrDefault(itemId, "");
        public List<(uint Item, int Count)> Asked { get; } = [];
        public string Start(uint itemId, int count) { Asked.Add((itemId, count)); IsHunting = true; return ""; }
        public bool IsHunting { get; set; }
        public string Status { get; set; } = "";
        public int Stops { get; private set; }
        public void Stop() { Stops++; IsHunting = false; }
    }

    /// <summary>The leve's item is made of leather (item 501), and the leather of two skins, which only monsters drop.</summary>
    private sealed class LeatherRecipes : IRecipeLookup
    {
        public IReadOnlyList<RecipeOption> OptionsFor(uint itemId)
            => itemId == Lumber ? [new RecipeOption(RecipeId, 0, 1)] : itemId == Log ? [new RecipeOption(SkinRecipe, 0, 1)]
                : itemId == Plank ? [new RecipeOption(PlankRecipe, 0, 1)] : [];
    }
    private sealed class LeatherIngredients : IIngredientSource
    {
        public IReadOnlyList<(uint ShopId, uint VendorDataId, string VendorName, uint Cost)> VendorsFor(uint itemId) => [];
        public IReadOnlyList<IngredientNeed> Plan(uint recipeId, int crafts, Func<uint, int> held)
            => recipeId == PlankRecipe ? [] : recipeId == RecipeId ? [new IngredientNeed(Log, "Leather", 1, crafts, held(Log), 0u, 0u, string.Empty, 0)]
                : [new IngredientNeed(Skin, "Skin", 2, 2 * crafts, held(Skin), 0u, 0u, string.Empty, 0)];
    }

    /// <summary>A crafter that makes a thing only once the skins for it are in the bags.</summary>
    private sealed class Tanner(FakeStepWorld world) : ICrafter
    {
        public string Name => "Hephaestus";
        public bool Available => true;
        public bool IsCrafting => false;
        public int Asks { get; private set; }
        public List<int> Amounts { get; } = [];
        public List<bool> AskedInSanctuary { get; } = [];
        public bool CraftItem(uint recipeId, int amount)
        {
            Asks++;
            Amounts.Add(amount);
            AskedInSanctuary.Add(world.InSanctuary);
            for (; amount > 0 && world.Bag.GetValueOrDefault(Skin) >= 2; amount--)
            {
                world.Bag[Skin] -= 2;
                world.Bag[Lumber] = world.Bag.GetValueOrDefault(Lumber) + 1;
            }
            return true;
        }
        public void StopCrafting() { }
    }

    private Orion BuildForDrops(out Tanner tanner, params CraftLeveInfo[] leves)
    {
        if (leves.Length > 0) { _leves.Clear(); _leves.AddRange(leves); _list.Offered.Clear(); _list.Offered.AddRange(leves.Select(l => l.LeveId)); }
        _world.SavedGearsets.Add(new GearsetInfo(1, Carpenter, 0, 20, JobKind.Crafter));
        var orion = new Orion();
        _runner = new LeveRunner(_world, _list, _state, new LeveCatalog(_leves, [Giver], [CarpenterJob]), tanner = new Tanner(_world),
            new LeatherRecipes(), new LeatherIngredients(), new StepExecutor(_world), _log.Add) { Hunter = orion };
        return orion;
    }

    [Fact]
    public void A_leve_needing_monster_drops_is_taken_first_then_hunted_for_crafted_and_handed_in()
    {
        var orion = BuildForDrops(out var tanner, Leve(1, count: 3));
        _world.Bag[Skin] = 1;
        _runner.Start(Goal());
        for (var i = 0; i < 100 && orion.Asked.Count == 0 && !_runner.IsFinished; i++) Run(1);

        Assert.Equal((Skin, 6), Assert.Single(orion.Asked));     // three leathers of two skins, the one held counted
        Assert.Equal([(ushort)1], _list.Accepts);                // in the journal before the hunt
        Assert.Equal(LeveRunState.Hunt, _runner.State);
        Run(5);
        Assert.Equal(LeveRunState.Hunt, _runner.State);          // and waited for

        _world.Bag[Skin] = 6;
        orion.IsHunting = false;
        Run();
        Assert.Equal(LeveRunState.Done, _runner.State);
        Assert.Equal(1, _runner.Completed);
        Assert.Equal(2, tanner.Asks);                            // short once, then made
        Assert.Single(orion.Asked);
    }

    /// <summary>Hunting in a field zone, the skins in the bags; the camp's aetheryte is 700, the client's city's 800.</summary>
    private Orion HuntedInTheField(out Tanner tanner, bool campAttuned)
    {
        const uint field = 77;
        var orion = BuildForDrops(out tanner, Leve(1));
        _world.AetheryteTerritories[700] = field;
        _world.AetheryteTerritories[800] = Territory;
        _world.AethernetByTerritory[Client.TerritoryId] = (800, "", Territory);
        if (campAttuned) _world.AttunedAetherytesAt[700] = (field, new Vector3(900, 0, 900));
        _runner.Start(Goal());
        for (var i = 0; i < 100 && orion.Asked.Count == 0 && !_runner.IsFinished; i++) Run(1);
        _world.TerritoryId = field;
        _world.InSanctuary = false;
        _world.Bag[Skin] = 2;
        orion.IsHunting = false;
        return orion;
    }

    [Theory]
    [InlineData(true, "Teleport 700")]
    [InlineData(false, "Teleport 800")]
    public void After_a_hunt_the_nearest_aetheryte_is_teleported_to_before_crafting(bool campAttuned, string teleport)
    {
        HuntedInTheField(out var tanner, campAttuned);
        var asks = tanner.Asks;
        _world.InCombat = true;                                  // no teleport in a fight
        Run(20);
        Assert.DoesNotContain(_world.Calls, c => c.StartsWith("Teleport"));

        _world.InCombat = false;
        for (var i = 0; i < 20 && !_world.Calls.Contains(teleport); i++) Run(1);
        Assert.Equal(teleport, Assert.Single(_world.Calls, c => c.StartsWith("Teleport")));
        Assert.Equal(asks, tanner.Asks);                         // nothing asked for out there

        _world.InSanctuary = true;
        for (var i = 0; i < 20 && tanner.Asks == asks; i++) Run(1);
        Assert.Equal(asks + 1, tanner.Asks);
        Assert.True(tanner.AskedInSanctuary[^1]);
    }

    [Fact]
    public void A_teleport_that_never_lands_is_tried_three_times_and_the_craft_made_where_the_character_is()
    {
        HuntedInTheField(out var tanner, campAttuned: true);
        var asks = tanner.Asks;
        _world.TeleportAccepted = false;
        for (var i = 0; i < 100 && tanner.Asks == asks; i++) Run(1);
        Assert.Equal(asks + 1, tanner.Asks);
        Assert.Equal(3, _world.Calls.Count(c => c == "Teleport 700"));
    }

    /// <summary>Orion was asked mid-fight, could not change class, and gave the hunt up (2026-12-26).</summary>
    [Fact]
    public void A_hunt_is_not_asked_for_in_the_middle_of_a_fight()
    {
        var orion = BuildForDrops(out _, Leve(1));
        _runner.Start(Goal());
        RunTo(LeveRunState.Hunt);
        _world.InCombat = true;
        Run(20);
        Assert.Empty(orion.Asked);

        _world.InCombat = false;
        Run(3);
        Assert.Single(orion.Asked);
    }

    [Fact]
    public void A_crafting_leve_whose_fish_cannot_be_caught_is_passed_over_and_with_no_other_the_reason_is_given()
    {
        var plain = new CraftLeveInfo(2, "Plain", Carpenter, 0, 20, 1, 10, 100, 1, [new LeveItem(Plank, "Plank", 1)], Giver, Client);
        var demeter = new Gatherer();
        void Fishy(params CraftLeveInfo[] leves)
        {
            _leves.Clear();
            _leves.AddRange(leves);
            _world.SavedGearsets.Add(new GearsetInfo(1, Carpenter, 0, 20, JobKind.Crafter));
            _runner = new LeveRunner(_world, _list, _state, new LeveCatalog(_leves, [Giver], [CarpenterJob]), new Tanner(_world),
                new LeatherRecipes(), new LeatherIngredients(), new StepExecutor(_world) { OwnGatherer = demeter }, _log.Add) { IsFish = id => id == Skin };
            _runner.Start(Goal());
        }

        Fishy(Leve(1), plain);
        Assert.Equal((ushort)2, _runner.Leve!.LeveId);
        Assert.Contains(_log, l => l.Contains("passing over Leve 1"));

        Fishy(Leve(1));
        Assert.Equal(LeveRunState.Blocked, _runner.State);
        Assert.Contains("Leve 1 needs Skin, and Demeter cannot catch it: Mooch is not learned yet", _runner.StatusLine);

        demeter.Fish[Skin] = TimeSpan.Zero;                      // it can be caught
        Fishy(Leve(1), plain);
        Assert.Equal((ushort)1, _runner.Leve!.LeveId);

        demeter.Fish.Clear();
        _world.Bag[Skin] = 200;                                  // or is held already
        Fishy(Leve(1), plain);
        Assert.Equal((ushort)1, _runner.Leve!.LeveId);
    }

    /// <summary>2026-12-27: Pudding Flesh. Nobody sells it, no node or known monster gives it, and the leve was taken on.</summary>
    [Fact]
    public void A_leve_with_a_material_nothing_can_get_is_passed_over_and_with_no_other_the_reason_is_given()
    {
        var plain = new CraftLeveInfo(2, "Plain", Carpenter, 0, 20, 1, 10, 100, 1, [new LeveItem(Plank, "Plank", 1)], Giver, Client);
        var orion = new Orion();
        orion.Drops.Clear();
        var demeter = new Gatherer();
        void Begin(params CraftLeveInfo[] leves)
        {
            _leves.Clear();
            _leves.AddRange(leves);
            _world.SavedGearsets.Clear();
            _world.SavedGearsets.Add(new GearsetInfo(1, Carpenter, 0, 20, JobKind.Crafter));
            _runner = new LeveRunner(_world, _list, _state, new LeveCatalog(_leves, [Giver], [CarpenterJob]), new Tanner(_world),
                new LeatherRecipes(), new LeatherIngredients(), new StepExecutor(_world) { OwnGatherer = demeter }, _log.Add) { Hunter = orion };
            _runner.Start(Goal());
        }

        Begin(Leve(1), plain);
        Assert.Equal((ushort)2, _runner.Leve!.LeveId);
        Assert.Contains(_log, l => l.Contains("passing over Leve 1") && l.Contains("Skin"));

        Begin(Leve(1));
        Assert.Equal(LeveRunState.Blocked, _runner.State);
        Assert.Contains("Leve 1 needs Skin", _runner.StatusLine);

        orion.Available = false;                                 // nobody to ask about monsters: tried, as before
        Begin(Leve(1), plain);
        Assert.Equal((ushort)1, _runner.Leve!.LeveId);
        orion.Available = true;

        demeter.Fish[Skin] = TimeSpan.Zero;                      // it can be gathered
        Begin(Leve(1), plain);
        Assert.Equal((ushort)1, _runner.Leve!.LeveId);

        demeter.Fish.Clear();
        demeter.Timed.Add(Skin);                                 // or will be, once its node is up
        Begin(Leve(1), plain);
        Assert.Equal((ushort)1, _runner.Leve!.LeveId);

        demeter.Timed.Clear();
        _world.Bag[Skin] = 200;                                  // or is held already
        Begin(Leve(1), plain);
        Assert.Equal((ushort)1, _runner.Leve!.LeveId);
    }

    /// <summary>The company sells skins at 200 seals. Its window opens when the quartermaster is spoken to.</summary>
    private sealed class Company(FakeStepWorld world) : IMaterialShop
    {
        public LeveCurrency Currency { get; set; } = LeveCurrency.Seals;
        public Counter? Counter(ShopOffer offer) => new(1002, "Serpent Quartermaster", Territory, new Vector3(-60, 0, 0));
        public ShopOffer? Offer(uint itemId) => itemId == Skin ? new ShopOffer(Skin, "Skin", 200, "company seals", 21) : null;
        public string? WhyNot(ShopOffer offer) => Rank < 4 ? "takes a higher Grand Company rank to buy" : null;
        public int Held(ShopOffer offer) => Seals;
        public int Seals { get; set; } = 4816;
        public int Rank { get; set; } = 9;
        public bool Sells { get; set; } = true;
        /// <summary>A window asks how many before the yes/no does.</summary>
        public bool AsksHowMany { get; set; }
        public bool OnMaterials { get; private set; }
        private bool _rankShown;
        private int _pending;
        public List<int> Bought { get; } = [];
        public int Asks { get; private set; }
        public Action? OnAsk { get; set; }

        private int _heard;
        /// <summary>The game's side: a talk opens the window, a yes completes what was asked for.</summary>
        public void React()
        {
            for (; _heard < world.Calls.Count; _heard++)
            {
                if (world.Calls[_heard] == "Interact 1002")
                {
                    world.IsOccupied = true;
                    if (OpensFromMenu == 0) Open(); else world.VisibleAddons.Add("SelectIconString");
                }
                if (world.Calls[_heard].StartsWith("IconSelect")) { world.VisibleAddons.Remove("SelectIconString"); _entry = int.Parse(world.Calls[_heard][11..]); Open(); }
                if (world.Calls[_heard].StartsWith("YesNo") && _pending > 0)
                {
                    world.VisibleAddons.Remove("SelectYesno");
                    if (Sells) { Seals -= 200 * _pending; Bought.Add(_pending); world.Bag[Skin] = world.Bag.GetValueOrDefault(Skin) + _pending; }
                    _pending = 0;
                }
            }
        }
        private void Open() { IsOpen = true; _rankShown = OnMaterials = false; }
        /// <summary>The material is behind this entry of a menu, counted from 1; 0 for a vendor with no menu.</summary>
        public int OpensFromMenu { get; set; }
        private int _entry;
        public bool IsOpen { get; private set; }
        public bool Turn(ShopOffer offer, int step)
        {
            if (step == 0) _rankShown = true;
            if (step == 1) OnMaterials = _rankShown;
            return step < 2;
        }
        public bool Ask(ShopOffer offer, int count)
        {
            Asks++;
            OnAsk?.Invoke();
            if (!OnMaterials || (OpensFromMenu > 0 && _entry != OpensFromMenu - 1)) return false;
            _pending = count;
            if (!AsksHowMany) world.VisibleAddons.Add("SelectYesno");
            return true;
        }
        public bool AnswerQuantity(int count)
        {
            if (!AsksHowMany || _pending == 0) return false;
            _pending = count;
            world.VisibleAddons.Add("SelectYesno");
            return true;
        }
        public void Close() => IsOpen = world.IsOccupied = false;
    }

    private Orion _orion = null!;

    private static LevelingGoal Spending(LeveCurrency spend, bool one = true) => Goal(one: one) with { Spend = spend };

    private Company BuildForSeals(out Tanner tanner, params CraftLeveInfo[] leves)
    {
        _leves.Clear();
        _leves.AddRange(leves);
        _list.Offered.Clear();
        _list.Offered.AddRange(leves.Select(l => l.LeveId));
        _world.Spawned.Add(1002);
        _world.SavedGearsets.Add(new GearsetInfo(1, Carpenter, 0, 20, JobKind.Crafter));
        var orion = new Orion();
        orion.Drops.Clear();
        var company = new Company(_world);
        var travel = new StepExecutor(_world) { OwnGatherer = new Gatherer() };
        _runner = new LeveRunner(_world, _list, _state, new LeveCatalog(_leves, [Giver], [CarpenterJob]), tanner = new Tanner(_world),
            new LeatherRecipes(), new LeatherIngredients(), travel, _log.Add)
            { Hunter = _orion = orion, Buyers = [new MaterialBuyer(_world, company, travel, _log.Add)], Warn = _warned.Add };
        return company;
    }

    private void RunWith(Company company, int frames = 250)
    {
        for (var i = 0; i < frames && !_runner.IsFinished; i++) { Run(1); company.React(); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_material_only_the_grand_company_sells_is_bought_with_seals_once_the_leve_is_taken(bool asksHowMany)
    {
        var company = BuildForSeals(out var tanner, Leve(1, count: 3));
        company.AsksHowMany = asksHowMany;
        var takenWhenAsked = false;
        company.OnAsk = () => takenWhenAsked = _state.InJournal.Contains((ushort)1);
        _world.Bag[Skin] = 1;
        _runner.Start(Spending(LeveCurrency.Seals));
        RunWith(company);

        Assert.True(_runner.State == LeveRunState.Done, _runner.StatusLine);
        Assert.Equal([5], company.Bought);                       // three leathers of two skins, one held
        Assert.Equal(4816 - 1000, company.Seals);
        Assert.True(takenWhenAsked);
        Assert.False(company.IsOpen);
        Assert.Equal([3], tanner.Amounts);
        Assert.Equal(1, _runner.Completed);
    }

    [Theory]
    [InlineData(399, 9, "Skin, which costs 400 company seals, and 399 are held")]
    [InlineData(4816, 3, "Skin, which takes a higher Grand Company rank to buy")]
    public void A_leve_whose_material_the_company_will_not_sell_yet_is_passed_over(int seals, int rank, string why)
    {
        var plain = new CraftLeveInfo(2, "Plain", Carpenter, 0, 20, 1, 10, 100, 1, [new LeveItem(Plank, "Plank", 1)], Giver, Client);
        var company = BuildForSeals(out _, Leve(1), plain);
        company.Seals = seals;
        company.Rank = rank;
        _runner.Start(Spending(LeveCurrency.Seals));
        Assert.Equal((ushort)2, _runner.Leve!.LeveId);
        Assert.Contains(_log, l => l.Contains("passing over Leve 1") && l.Contains(why));
    }

    [Fact]
    public void Seals_are_weighed_against_one_leve_not_every_repeat_of_it()
    {
        _state.ExpToNext = 5000;                                 // five of them to the level
        var company = BuildForSeals(out _, Leve(1));
        company.Seals = 400;
        _runner.Start(Spending(LeveCurrency.Seals, one: false));
        Assert.Equal((ushort)1, _runner.Leve!.LeveId);
    }

    [Fact]
    public void A_purchase_that_does_not_go_through_is_given_up_after_three_tries_with_the_window_closed()
    {
        var company = BuildForSeals(out var tanner, Leve(1));
        company.Sells = false;
        _runner.Start(Spending(LeveCurrency.Seals));
        RunWith(company);
        Assert.Equal(LeveRunState.Blocked, _runner.State);
        Assert.Contains("did not sell Skin", _runner.StatusLine);
        Assert.Equal(3, company.Asks);
        Assert.False(company.IsOpen);
        Assert.Empty(tanner.Amounts);
    }

    private static CraftLeveInfo Plain => new(2, "Plain", Carpenter, 0, 20, 1, 10, 100, 1, [new LeveItem(Plank, "Plank", 1)], Giver, Client);

    [Theory]
    [InlineData(LeveCurrency.Seals, "company seals")]
    [InlineData(LeveCurrency.Scrips, "scrips")]
    [InlineData(LeveCurrency.Gemstones, "bicolor gemstones")]
    public void A_leve_that_takes_a_currency_not_ticked_is_passed_over_and_the_player_told_which(LeveCurrency takes, string named)
    {
        var company = BuildForSeals(out _, Leve(1), Plain);
        company.Currency = takes;
        var others = (LeveCurrency.Seals | LeveCurrency.Scrips | LeveCurrency.Gemstones) & ~takes;
        var why = $"Skin, which takes {named}, and spending those is switched off";
        Assert.Equal($"it needs {why}", _runner.Unmet(_leves[0], others));
        Assert.Null(_runner.Unmet(_leves[0], takes));

        _runner.Start(Spending(others));
        Assert.Equal((ushort)2, _runner.Leve!.LeveId);
        Assert.Equal([$"Leve 1 skipped: it needs {why}."], _warned);
    }

    [Fact]
    public void A_drop_that_can_be_hunted_is_hunted_even_when_it_may_be_bought()
    {
        var company = BuildForSeals(out _, Leve(1));
        company.Currency = LeveCurrency.Gemstones;
        _orion.Drops.Add(Skin);
        _runner.Start(Spending(LeveCurrency.Gemstones));
        for (var i = 0; i < 250 && _orion.Asked.Count == 0 && !_runner.IsFinished; i++) { Run(1); company.React(); }
        Assert.Single(_orion.Asked);
        Assert.Empty(company.Bought);
    }

    [Fact]
    public void A_drop_that_cannot_be_hunted_now_is_bought_when_that_is_allowed_and_passed_over_when_not()
    {
        var company = BuildForSeals(out _, Leve(1), Plain);
        company.Currency = LeveCurrency.Gemstones;
        _orion.Drops.Add(Skin);
        _orion.Refuses[Skin] = "too strong";
        _runner.Start(Spending(LeveCurrency.None));
        Assert.Equal((ushort)2, _runner.Leve!.LeveId);
        Assert.Equal(["Leve 1 skipped: it needs Skin, and Orion cannot hunt it: too strong; buying it takes bicolor gemstones, and spending those is switched off."], _warned);
        _runner.Stop();

        _runner.Start(Spending(LeveCurrency.Gemstones));
        Assert.Equal((ushort)1, _runner.Leve!.LeveId);
        RunWith(company);
        Assert.True(_runner.State == LeveRunState.Done, _runner.StatusLine);
        Assert.Equal([2], company.Bought);
        Assert.Empty(_orion.Asked);
    }

    [Fact]
    public void A_vendor_with_a_menu_has_its_entries_tried_in_turn()
    {
        var company = BuildForSeals(out _, Leve(1));
        company.OpensFromMenu = 2;
        _world.IconEntries.AddRange(["First wares", "Second wares"]);
        _runner.Start(Spending(LeveCurrency.Seals));
        RunWith(company, 400);
        Assert.True(_runner.State == LeveRunState.Done, _runner.StatusLine);
        Assert.Equal([2], company.Bought);
    }

    private sealed class ThreeAtOnce : IRecipeLookup
    {
        public IReadOnlyList<RecipeOption> OptionsFor(uint itemId) => itemId == Lumber ? [new RecipeOption(RecipeId, 0, 1, Yield: 3)] : [];
    }

    /// <summary>2026-12-27: nine potions, three to a craft, were asked for as nine crafts: materials for 27 potions.</summary>
    [Theory]
    [InlineData(9, 0, 3)]
    [InlineData(9, 2, 3)]
    [InlineData(3, 2, 1)]
    public void The_crafter_is_asked_for_crafts_not_items(int wanted, int held, int crafts)
    {
        var tanner = new Tanner(_world);
        _leves.Clear();
        _leves.Add(Leve(1, count: wanted));
        _world.SavedGearsets.Add(new GearsetInfo(1, Carpenter, 0, 20, JobKind.Crafter));
        _world.Bag[Lumber] = held;
        _runner = new LeveRunner(_world, _list, _state, new LeveCatalog(_leves, [Giver], [CarpenterJob]), tanner,
            new ThreeAtOnce(), new LeatherIngredients(), new StepExecutor(_world), _log.Add);
        _runner.Start(Goal());
        Run(60);
        Assert.Equal(crafts, tanner.Amounts[0]);
    }

    private const uint Alchemist = 14;
    private readonly List<string> _warned = [];

    /// <summary>The leve's item takes a part only a level 40 Alchemist makes.</summary>
    private sealed class AlchemyRecipes : IRecipeLookup
    {
        public IReadOnlyList<RecipeOption> OptionsFor(uint itemId)
            => itemId == Lumber ? [new RecipeOption(RecipeId, 0, 1)] : itemId == Log ? [new RecipeOption(SkinRecipe, (int)(Alchemist - Carpenter), 40)]
                : itemId == Plank ? [new RecipeOption(PlankRecipe, 0, 1)] : [];
    }

    private void StartForAlchemy(Orion? orion, params CraftLeveInfo[] leves)
    {
        _leves.Clear();
        _leves.AddRange(leves);
        _world.SavedGearsets.Clear();
        _world.SavedGearsets.Add(new GearsetInfo(1, Carpenter, 0, 20, JobKind.Crafter));
        _world.SavedGearsets.Add(new GearsetInfo(2, Alchemist, 0, 16, JobKind.Crafter));
        _runner = new LeveRunner(_world, _list, _state, new LeveCatalog(_leves, [Giver], [CarpenterJob, new LeveJob(Alchemist, "ALC", "Alchemist", 6)]), new Tanner(_world),
            new AlchemyRecipes(), new LeatherIngredients(), new StepExecutor(_world), _log.Add) { Hunter = orion, Warn = _warned.Add };
        _runner.Start(Goal());
    }

    [Fact]
    public void A_leve_with_a_part_no_class_of_the_character_can_make_is_passed_over_and_with_no_other_the_reason_is_given()
    {
        var plain = new CraftLeveInfo(2, "Plain", Carpenter, 0, 20, 1, 10, 100, 1, [new LeveItem(Plank, "Plank", 1)], Giver, Client);
        _state.Levels[Alchemist] = 16;
        StartForAlchemy(new Orion(), Leve(1), plain);
        Assert.Equal((ushort)2, _runner.Leve!.LeveId);
        Assert.Contains(_log, l => l.Contains("passing over Leve 1") && l.Contains("Leather"));
        Assert.Equal("Leve 1 skipped: Alchemist 16 does not meet the requirements — Leather takes level 40.", Assert.Single(_warned));
        Assert.Equal("Alchemist 16 does not meet the requirements — Leather takes level 40", _runner.Unmet(_leves[0]));
        Assert.Null(_runner.Unmet(plain));

        StartForAlchemy(new Orion(), Leve(1));
        Assert.Equal(LeveRunState.Blocked, _runner.State);
        Assert.Contains("Leve 1: Alchemist 16 does not meet the requirements — Leather takes level 40", _runner.StatusLine);
        Assert.Empty(_list.Accepts);

        _world.Bag[Log] = 200;                                   // held already
        StartForAlchemy(new Orion(), Leve(1), plain);
        Assert.Equal((ushort)1, _runner.Leve!.LeveId);

        _world.Bag.Remove(Log);
        _state.Levels[Alchemist] = 40;                           // or the class has got there
        StartForAlchemy(new Orion(), Leve(1), plain);
        Assert.Equal((ushort)1, _runner.Leve!.LeveId);
    }

    [Theory]
    [InlineData(0, true, "Alchemist does not meet the requirements — Leather takes level 40 and the class is not taken up")]
    [InlineData(45, false, "Alchemist 45 does not meet the requirements — no gearset is saved for it, and Leather takes one")]
    public void What_the_class_lacks_is_said(int level, bool gearset, string expected)
    {
        _state.Levels[Alchemist] = level;
        StartForAlchemy(null, Leve(1));
        if (!gearset) _world.SavedGearsets.RemoveAll(g => g.ClassJobId == Alchemist);
        Assert.Equal(expected, _runner.Unmet(_leves[0]));
    }

    [Fact]
    public void A_leve_in_the_journal_that_cannot_be_made_is_left_there_and_another_is_taken()
    {
        var plain = new CraftLeveInfo(2, "Plain", Carpenter, 0, 20, 1, 10, 100, 1, [new LeveItem(Plank, "Plank", 1)], Giver, Client);
        _state.Levels[Alchemist] = 16;
        _state.InJournal.Add(1);
        StartForAlchemy(new Orion(), Leve(1), plain);
        Assert.Equal((ushort)2, _runner.Leve!.LeveId);
        Assert.Contains("Leve 1 stays in the journal: Alchemist 16 does not meet the requirements", Assert.Single(_warned));

        _state.Levels[Alchemist] = 40;                           // and is finished first once it can be
        StartForAlchemy(new Orion(), Leve(1), plain);
        Assert.Equal((ushort)1, _runner.Leve!.LeveId);
    }

    [Fact]
    public void Only_one_run_is_hunted_for_at_a_time_and_a_leve_with_its_skins_held_is_made_first_as_ever()
    {
        _state.ExpToNext = 100_000;
        var orion = BuildForDrops(out _, Leve(1));
        _runner.Start(Goal(one: false));
        for (var i = 0; i < 100 && orion.Asked.Count == 0; i++) Run(1);
        Assert.Equal((Skin, 2), orion.Asked[0]);                 // not the ten runs' twenty
        _runner.Stop();
        Assert.Equal(1, orion.Stops);

        _state.InJournal.Clear();
        _world.Bag[Skin] = 200;
        _runner.Start(Goal());
        Assert.Equal(LeveRunState.Craft, _runner.State);
    }

    [Fact]
    public void A_leve_whose_drop_cannot_be_hunted_is_passed_over_and_with_no_other_the_reason_is_given()
    {
        // The better-paid leve wants skins; the other wants nothing hunted.
        var plain = new CraftLeveInfo(2, "Plain", Carpenter, 0, 20, 1, 10, 100, 1, [new LeveItem(Plank, "Plank", 1)], Giver, Client);
        var orion = BuildForDrops(out _, Leve(1), plain);
        orion.Refuses[Skin] = "Boar is level 46, too high for ninja 20";
        _runner.Start(Goal());
        Assert.Equal((ushort)2, _runner.Leve!.LeveId);
        Assert.Equal(LeveRunState.Craft, _runner.State);
        Assert.Contains(_log, l => l.Contains("passing over Leve 1"));

        orion = BuildForDrops(out _, Leve(1));
        orion.Refuses[Skin] = "Boar is level 46, too high for ninja 20";
        _runner.Start(Goal());
        Assert.Equal(LeveRunState.Blocked, _runner.State);
        Assert.Contains("Leve 1 needs Skin, and Orion cannot hunt it: Boar is level 46, too high for ninja 20", _runner.StatusLine);
        Assert.Empty(_list.Accepts);
        Assert.Empty(orion.Asked);
    }

    [Theory]
    [InlineData(false)]      // Orion gave up: it died, or was stopped
    [InlineData(true)]       // or goes on for ever with nothing to show
    public void A_hunt_that_comes_to_nothing_stops_the_run_with_the_leve_still_in_the_journal(bool goesOn)
    {
        var orion = BuildForDrops(out _);
        _runner.Start(Goal());
        for (var i = 0; i < 100 && orion.Asked.Count == 0; i++) Run(1);
        if (!goesOn) { orion.IsHunting = false; orion.Status = "the character died"; }
        Run(600);
        Assert.Equal(LeveRunState.Blocked, _runner.State);
        Assert.Contains(goesOn ? "brought in no Skin for 15 minutes" : "still to hunt — the character died", _runner.StatusLine);
        Assert.Equal(goesOn ? 1 : 0, orion.Stops);
        Assert.Contains((ushort)1, _state.InJournal);
    }

    [Fact]
    public void Without_Orion_the_items_are_still_made_first_and_the_stop_says_it_is_missing()
    {
        BuildForDrops(out _).Available = false;
        _runner.Start(Goal());
        Run();
        Assert.Equal(LeveRunState.Blocked, _runner.State);
        Assert.Empty(_list.Accepts);
        Assert.Contains("Orion, which hunts monster drops, is not loaded", _runner.StatusLine);
    }

    [Fact]
    public void Drops_are_counted_once_across_recipes_by_yield_and_never_for_what_is_sold_or_beyond_the_class()
    {
        var recipes = new Table { [1] = [new(10, 0, 1)], [2] = [new(20, 0, 1, Yield: 2)], [3] = [new(30, 1, 50)] };
        var ingredients = new Bill
        {
            [10] = [(2, "Yarn", 3, false), (4, "Skin", 1, false), (5, "Ore", 1, true)],
            [20] = [(4, "Skin", 2, false), (3, "Plate", 1, false)],
        };
        var held = new Dictionary<uint, int> { [2] = 1, [4] = 3 };
        // Two of item 1: six yarn less the one held, five to make at two a craft — three crafts of two skins,
        // and two skins more: eight, three of them held. The plate's recipe is beyond the class.
        var found = LeveDrops.Short([(new RecipeOption(10, 0, 1), 2)], ingredients, recipes, o => o.Level <= 20, i => held.GetValueOrDefault(i));
        Assert.Equal([new LeveMaterial(4, "Skin", 8), new LeveMaterial(3, "Plate", 3)], found.OrderByDescending(f => f.ItemId));
    }

    private sealed class Table : Dictionary<uint, RecipeOption[]>, IRecipeLookup
    {
        public IReadOnlyList<RecipeOption> OptionsFor(uint itemId) => TryGetValue(itemId, out var found) ? found : [];
    }
    private sealed class Bill : Dictionary<uint, (uint Item, string Name, int Per, bool Sold)[]>, IIngredientSource
    {
        public IReadOnlyList<(uint ShopId, uint VendorDataId, string VendorName, uint Cost)> VendorsFor(uint itemId) => [];
        public IReadOnlyList<IngredientNeed> Plan(uint recipeId, int crafts, Func<uint, int> held)
            => this[recipeId].Select(i => new IngredientNeed(i.Item, i.Name, i.Per, i.Per * crafts, held(i.Item), i.Sold ? 1u : 0u, i.Sold ? 1u : 0u, "", 1)).ToList();
    }

    private string[] _levemeteMenu = LevemeteMenu;
    private readonly List<GatherLeveInfo> _gatherLeves = [];
    private Odysseus.Services.Gathering.IOwnGatherer? _gatherer;

    private LeveCatalog _catalog = null!;

    private LeveRunner Build()
        => _runner = new LeveRunner(_world, _list, _state,
            _catalog = new LeveCatalog(_leves, [Giver], [CarpenterJob, new LeveJob(9, "BSM", "Blacksmith", 0)], _gatherLeves, [BotanistJob, new LeveJob(Fisher, "FSH", "Fisher", -1)]), _crafter,
            new Recipes(), new Ingredients(), new StepExecutor(_world) { OwnGatherer = _gatherer }, _log.Add);

    private const uint Botanist = 17;
    private const uint Fisher = 18;
    private static readonly LeveJob BotanistJob = new(Botanist, "BTN", "Botanist", 0);

    /// <summary>Demeter, for the leve: busy from being asked until the test says otherwise.</summary>
    private sealed class Gatherer : Odysseus.Services.Gathering.IOwnGatherer
    {
        public bool Enabled { get; set; } = true;
        /// <summary>The fish it can catch, and how long each has to be waited for.</summary>
        public Dictionary<uint, TimeSpan> Fish { get; } = [];
        /// <summary>Only from timed nodes, none of them up.</summary>
        public HashSet<uint> Timed { get; } = [];
        public bool CanGather(uint itemId, uint territoryHint = 0) => Fish.ContainsKey(itemId);
        public string WhyNot(uint itemId, uint territoryHint = 0) => "Mooch is not learned yet";
        public TimeSpan? WaitFor(uint itemId, DateTime utc) => Fish.TryGetValue(itemId, out var wait) ? wait : Timed.Contains(itemId) ? TimeSpan.FromMinutes(20) : null;
        public uint? ZoneOf(uint itemId) => null;
        public string Where(uint itemId) => "";
        public bool Start(uint itemId, int count, int collectability, uint territoryHint = 0)
        {
            if (!Fish.ContainsKey(itemId)) return false;
            Asked.Add((itemId, count));
            OnAsked?.Invoke();
            return Busy = true;
        }
        public List<(uint Item, int Count)> Asked { get; } = [];
        public Action? OnAsked { get; set; }
        public bool StartAt(uint itemId, int count, uint classJobId, uint territoryId, IReadOnlyList<uint> nodeIds, IReadOnlyList<Vector3> spots)
        {
            Asked.Add((itemId, count));
            Busy = true;
            OnAsked?.Invoke();
            return true;
        }
        public void Tick() { }
        public bool Busy { get; set; }
        public bool Faulted => false;
        public string Status => "";
        public bool DryRun { get; set; }
        public bool ProbeOnly { get; set; }
        public int Stopped { get; private set; }
        public void Stop() { Stopped++; Busy = false; }
    }

    private sealed class Charon : Odysseus.Services.Gear.IGearEquipper
    {
        public int Passes;
        public bool Available => true;
        public bool Equip() { Passes++; return true; }
        public bool Busy => false;
    }
    private sealed class Bare : Odysseus.Services.Gear.IWornGear, Odysseus.Services.Gear.IGearShelf
    {
        public IReadOnlyDictionary<int, Odysseus.Services.Gear.WornPiece>? Read(uint classJobId) => new Dictionary<int, Odysseus.Services.Gear.WornPiece>();
        public bool Ready => true;
        public IReadOnlyList<Odysseus.Services.Gear.GearOffer> For(uint classJobId) => [];
        public IReadOnlyList<Odysseus.Services.Gear.GearVendor> VendorsFor(uint itemId) => [];
    }

    [Theory]
    [InlineData(true, false, 1)]
    [InlineData(false, false, 0)]    // not asked for
    [InlineData(true, true, 0)]      // a leve under way is finished first, as dressed
    public void Gear_is_looked_over_before_a_gathering_leve_is_taken(bool buyGear, bool inJournal, int passes)
    {
        _gatherLeves.Add(new GatherLeveInfo(700, "Bleeding Them Dry", Botanist, 5, 1, 3, Giver, Territory, new Vector3(300, 0, 0),
            new LeveGather(Botanist, 2000467, "Oschon Roselle", 32, [30574])));
        _leves.Clear();
        _state.Levels[Botanist] = 7;
        _world.CurrentClassJob = Botanist;
        if (inJournal) { _state.InJournal.Add(700); _world.LeveJournal[700] = new LeveJournalEntry(1, 0); }
        _gatherer = new Gatherer();
        var charon = new Charon();
        var bare = new Bare();
        var runner = Build();
        runner.Shopper = new Odysseus.Services.Gear.GearShopper(_world, bare, bare, charon, new StepExecutor(_world), _log.Add);
        runner.Start(new LevelingGoal([Botanist], 50, 0, false, BuyGear: buyGear, GilToKeep: 20_000));
        for (var i = 0; i < 20 && runner.State is LeveRunState.Job or LeveRunState.Gear; i++) { runner.Tick(); _world.Advance(1); }
        Assert.Equal(passes, charon.Passes);
        Assert.Equal(inJournal ? LeveRunState.Field : LeveRunState.ToLevemete, runner.State);
    }

    [Theory]
    [InlineData(false)]     // started again with the finished leve in the journal
    [InlineData(true)]      // the lift back just taken
    public void A_finished_gathering_leve_has_its_reward_collected_from_the_levemete_and_is_not_run_again(bool justDone)
    {
        _gatherLeves.Add(new GatherLeveInfo(700, "Bleeding Them Dry", Botanist, 5, 1, 3, Giver, Territory, new Vector3(300, 0, 0),
            new LeveGather(Botanist, 2000467, "Oschon Roselle", 32, [30574])));
        _leves.Clear();
        _state.Levels[Botanist] = 7;
        _world.CurrentClassJob = Botanist;
        _state.InJournal.Add(700);
        _world.LeveJournal[700] = new LeveJournalEntry(justDone ? (byte)0 : (byte)255, 0);
        var demeter = new Gatherer();
        _gatherer = demeter;
        Build().Start(new LevelingGoal([Botanist], 50, 0, false, true));
        if (justDone)
        {
            for (var i = 0; i < 100 && demeter.Asked.Count == 0; i++) { _runner.Tick(); _world.Advance(1); }
            _world.LeveJournal[700] = new LeveJournalEntry(255, 0);
            _world.VisibleAddons.Add("SelectYesno");
        }
        string[] menu = ["Fieldcraft Leves", "Tradecraft Leves", "Collect Reward.", "Nothing"];
        DateTime opened = default;
        for (var i = 0; i < 200 && !_runner.IsFinished; i++)
        {
            // The window stands empty at first, past the time a menu is given to offer the reward.
            if (opened != default && _world.UtcNow - opened > TimeSpan.FromSeconds(12)) { Menu(menu); opened = default; }
            _runner.Tick();
            for (; _seen < _world.Calls.Count; _seen++)
            {
                var call = _world.Calls[_seen];
                if (call == "YesNo True") _world.VisibleAddons.Remove("SelectYesno");
                else if (call == $"Interact {Giver.NpcDataId}") { Menu([]); opened = _world.UtcNow; }
                else if (call == "Select 2") { _world.VisibleAddons.Remove("SelectString"); _world.VisibleAddons.Add("JournalResult"); }
                else if (call == "Select 3") { _world.VisibleAddons.Remove("SelectString"); _world.IsOccupied = false; }
                else if (call == "CompleteReward") { _state.InJournal.Clear(); _world.LeveJournal.Clear(); Menu(menu); }
            }
            _world.Advance(1);
        }

        Assert.Equal(LeveRunState.Done, _runner.State);
        Assert.Contains("CompleteReward", _world.Calls);
        Assert.Equal(justDone ? 1 : 0, demeter.Asked.Count);
        Assert.Equal(justDone ? 1 : 0, _world.Calls.Count(c => c == "Initiate"));
        Assert.Contains("Select 3", _world.Calls);                       // and the menu left
    }

    [Theory]
    [InlineData(new ushort[] { 701, 698 }, 698)]     // the picked one not shown: the best shown, 701 able to run out of places
    [InlineData(new ushort[] { 701, 9999 }, 701)]
    [InlineData(new ushort[] { 9999 }, 0)]           // nothing on it for the class
    public void A_gathering_leve_the_levemete_is_not_showing_gives_way_to_the_best_one_it_shows(ushort[] shown, int taken)
    {
        GatherLeveInfo Gathering(ushort id, int rule, int count) => new(id, $"Gathering {id}", Botanist, 5, 1, rule, Giver, Territory, new Vector3(300, 0, 0),
            new LeveGather(Botanist, 2000000u + id, "Leaf", count, [30200]));
        _gatherLeves.AddRange([Gathering(697, 3, 32), Gathering(698, 1, 0), Gathering(699, 2, 40), Gathering(701, 3, 32)]);
        _leves.Clear();
        _state.Levels[Botanist] = 7;
        _list.Offered.Clear();
        _list.Offered.AddRange(shown);
        _list.OnAccept = id => { _state.InJournal.Add(id); _world.LeveJournal[id] = new LeveJournalEntry(0, 0); _state.Allowances--; };
        string[] fieldMenu = ["Battlecraft Leves", "Fieldcraft Leves", "Tradecraft Leves", "Nothing"];
        _list.OnClose = () => Menu(fieldMenu);
        _world.SavedGearsets.Add(new GearsetInfo(6, Botanist, 0, 7, JobKind.Gatherer));
        var demeter = new Gatherer();
        _gatherer = demeter;
        Build().Start(new LevelingGoal([Botanist], 50, 0, false, true));
        for (var i = 0; i < 200 && demeter.Asked.Count == 0 && !_runner.IsFinished; i++)
        {
            _runner.Tick();
            for (; _seen < _world.Calls.Count; _seen++)
            {
                if (_world.Calls[_seen] == $"Interact {Giver.NpcDataId}") { _talkingTo = Giver.NpcDataId; Menu(fieldMenu); }
                else React(_world.Calls[_seen]);
            }
            _world.Advance(2);
        }

        if (taken == 0)
        {
            Assert.Equal(LeveRunState.Blocked, _runner.State);
            Assert.Empty(_list.Accepts);
            return;
        }
        Assert.Equal([(ushort)taken], _list.Accepts);
        Assert.Equal(2000000u + (uint)taken, Assert.Single(demeter.Asked).Item1);   // its own item is gathered
    }

    [Fact]
    public void A_botanist_takes_a_gathering_leve_from_the_fieldcraft_tab_and_Demeter_gathers_it()
    {
        // Two leves the botanist could take: the higher-level one is chosen.
        var start = new Vector3(300, 0, 0);
        GatherLeveInfo Gathering(ushort id, ushort level) => new(id, $"Gathering {id}", Botanist, level, 1, 2, Giver, Territory, start,
            new LeveGather(Botanist, 2000271, "Chopped Firewood", 35, [30200]));
        _gatherLeves.AddRange([Gathering(676, 1), Gathering(681, 5)]);
        _leves.Clear();
        _state.Levels[Botanist] = 7;
        _list.Offered.Clear();
        _list.Offered.Add(681);
        _list.OnAccept = id => { _state.InJournal.Add(id); _world.LeveJournal[id] = new LeveJournalEntry(0, 0); _state.Allowances--; };
        string[] fieldMenu = ["Battlecraft Leves", "Fieldcraft Leves", "Tradecraft Leves", "Nothing"];
        _list.OnClose = () => Menu(fieldMenu);
        _world.SavedGearsets.Add(new GearsetInfo(6, Botanist, 0, 7, JobKind.Gatherer));
        var demeter = new Gatherer();
        _gatherer = demeter;
        Build().Start(new LevelingGoal([Botanist], 50, 0, false, true));

        // The levemete's menu offers the fieldcraft leves at index 1, as React expects.
        for (var i = 0; i < 200 && demeter.Asked.Count == 0 && !_runner.IsFinished; i++)
        {
            _runner.Tick();
            for (; _seen < _world.Calls.Count; _seen++)
            {
                if (_world.Calls[_seen] == $"Interact {Giver.NpcDataId}") { _talkingTo = Giver.NpcDataId; Menu(fieldMenu); }
                else React(_world.Calls[_seen]);
            }
            _world.Advance(2);
        }

        Assert.Contains("Gearset 6", _world.Calls);
        Assert.Equal((Botanist, 5), _list.Tab);
        Assert.Equal([(ushort)681], _list.Accepts);
        Assert.Equal((2000271u, 35), Assert.Single(demeter.Asked));
        Assert.Equal(LeveRunState.Field, _runner.State);

        // Complete: the lift back is offered and taken, and the test run ends.
        _world.CompletedLeves.Add(681);
        _state.InJournal.Clear();
        for (var i = 0; i < 4; i++) { _runner.Tick(); _world.Advance(1); }
        Assert.Equal(LeveRunState.Return, _runner.State);
        Assert.Equal(1, demeter.Stopped);
        _world.VisibleAddons.Add("SelectYesno");
        _world.YesNoPromptText = "Return to the levemete at the Bannock?";
        for (var i = 0; i < 20 && !_runner.IsFinished; i++)
        {
            _runner.Tick();
            if (_world.Calls.Contains("YesNo True")) _world.VisibleAddons.Remove("SelectYesno");
            _world.Advance(1);
        }
        Assert.Contains("YesNo True", _world.Calls);
        Assert.Equal(LeveRunState.Done, _runner.State);
        Assert.Equal(1, _runner.Completed);
    }

    private Charon ShopWith(LeveRunner runner)
    {
        var charon = new Charon();
        var bare = new Bare();
        runner.Shopper = new Odysseus.Services.Gear.GearShopper(_world, bare, bare, charon, new StepExecutor(_world), _log.Add);
        return charon;
    }

    [Theory]
    [InlineData(true, false, 1)]
    [InlineData(false, false, 0)]    // not asked for
    [InlineData(true, true, 0)]      // a leve under way is finished first, as dressed
    public void A_crafters_gear_is_looked_over_once_before_the_items_are_made(bool buyGear, bool inJournal, int passes)
    {
        _state.ExpToNext = 2000;                                  // two runs of the leve, both made for at once
        _levelUpAfter = 2;
        if (inJournal) _state.InJournal.Add(1);
        var charon = ShopWith(Build());
        _runner.Start(new LevelingGoal([Carpenter], 21, 0, false, inJournal, BuyGear: buyGear));
        for (var i = 0; i < 40 && _crafter.Asked.Count == 0; i++) Run(1);
        Assert.Single(_crafter.Asked);
        Assert.Equal(passes, charon.Passes);                      // dressed before the first is made
        Assert.Equal(inJournal ? 1 : 0, _state.InJournal.Count);  // and made before the leve is taken, as ever
        Run(400);
        Assert.Equal(LeveRunState.Done, _runner.State);
        Assert.Equal(inJournal ? 1 : 2, _runner.Completed);
        Assert.Equal(passes, charon.Passes);
    }

    [Fact]
    public void A_leve_needing_drops_is_dressed_for_before_it_is_taken()
    {
        var orion = BuildForDrops(out _);
        var charon = ShopWith(_runner);
        _runner.Start(new LevelingGoal([Carpenter], 50, 0, false, true, BuyGear: true));
        RunTo(LeveRunState.ToLevemete);
        Assert.Equal(1, charon.Passes);
        Assert.Empty(_list.Accepts);
        for (var i = 0; i < 100 && orion.Asked.Count == 0; i++) Run(1);
        Assert.Single(orion.Asked);
        Assert.Equal(1, charon.Passes);
    }

    private const uint Anchovy = 4870, Eel = 4958;

    private static CraftLeveInfo Fishing(ushort id, uint fish, uint exp = 1000, int handIns = 1)
        => new(id, $"Fishing {id}", Fisher, -1, 5, 1, exp, 10, handIns, [new LeveItem(fish, $"Fish {fish}", 3)], Giver, Client);

    /// <summary>A Fisher at level 7, Demeter able to catch the fish given, the levemete showing the leves given.</summary>
    private Gatherer FisherWith(CraftLeveInfo[] leves, ushort[] shown, params uint[] fish)
    {
        _leves.Clear();
        _leves.AddRange(leves);
        _list.Offered.Clear();
        _list.Offered.AddRange(shown);
        _levemeteMenu = ["Tradecraft Leves", "Fieldcraft Leves", "Nothing"];
        _state.Levels[Fisher] = 7;
        _world.SavedGearsets.Add(new GearsetInfo(7, Fisher, 0, 7, JobKind.Gatherer));
        var demeter = new Gatherer();
        foreach (var id in fish) demeter.Fish[id] = TimeSpan.Zero;
        _gatherer = demeter;
        Build();
        return demeter;
    }
    private static readonly LevelingGoal OneFishing = new([Fisher], 50, 0, false, true, BuyGear: true);

    [Fact]
    public void A_fishers_leve_is_dressed_for_and_taken_then_Demeter_fishes_and_the_fish_are_handed_in()
    {
        // The best paid once its three hand-ins are counted.
        var demeter = FisherWith([Fishing(754, Eel, exp: 2000), Fishing(760, Anchovy, handIns: 3)], [754, 760], Anchovy, Eel);
        _world.Bag[Anchovy] = 2;
        var charon = ShopWith(_runner);
        demeter.OnAsked = () => Assert.Equal((1, 1), (charon.Passes, _state.InJournal.Count));
        _runner.Start(OneFishing);
        for (var i = 0; i < 100 && demeter.Asked.Count == 0 && !_runner.IsFinished; i++) Run(1);

        Assert.Contains("Gearset 7", _world.Calls);
        Assert.Equal((Fisher, 5), _list.Tab);
        Assert.Equal([(ushort)760], _list.Accepts);
        Assert.Equal((Anchovy, 7), Assert.Single(demeter.Asked));     // nine, less the two held
        Run(30);
        Assert.Equal(LeveRunState.Craft, _runner.State);              // waited for while Demeter is at it
        Assert.Empty(_crafter.Asked);

        _world.Bag[Anchovy] = 9;
        demeter.Busy = false;
        Run();
        Assert.Equal(LeveRunState.Done, _runner.State);
        Assert.Equal(1, _runner.Completed);
        Assert.Equal(0, _world.Bag[Anchovy]);
        Assert.Single(demeter.Asked);
    }

    [Theory]
    [InlineData(false, 0)]    // cannot be caught at all
    [InlineData(true, 90)]    // or not for an hour and a half
    public void A_fishers_leve_whose_fish_cannot_be_caught_now_is_passed_over(bool known, int minutes)
    {
        var demeter = FisherWith([Fishing(754, Eel, exp: 2000), Fishing(755, Anchovy)], [754, 755], Anchovy);
        if (known) demeter.Fish[Eel] = TimeSpan.FromMinutes(minutes);
        _runner.Start(OneFishing);
        Assert.Equal((ushort)755, _runner.Leve!.LeveId);
        _runner.Stop();

        demeter.Fish.Remove(Anchovy);
        _runner.Start(OneFishing);
        Assert.Equal(LeveRunState.Blocked, _runner.State);
        Assert.Contains("Fishing 754: " + (known ? "Fish 4958 bites again in 1:30" : "Fish 4958 — Mooch is not learned yet"), _runner.StatusLine);
        _world.Bag[Eel] = 3;                                          // held already: nothing to catch
        _runner.Start(OneFishing);
        Assert.Equal((ushort)754, _runner.Leve!.LeveId);
    }

    [Theory]
    [InlineData(new ushort[] { 755, 756 }, 756)]    // 755 is shown, but its fish does not bite
    [InlineData(new ushort[] { 755 }, 0)]
    public void A_fishers_leve_the_levemete_is_not_showing_gives_way_to_one_it_shows(ushort[] shown, int taken)
    {
        FisherWith([Fishing(754, Anchovy, exp: 3000), Fishing(755, Eel, exp: 2000), Fishing(756, Anchovy)], shown, Anchovy);
        var learned = 0;
        _catalog.Learned = (_, _) => learned++;
        _runner.Start(OneFishing);
        for (var i = 0; i < 200 && _list.Accepts.Count == 0 && !_runner.IsFinished; i++) Run(1);
        Assert.Equal(taken == 0 ? [] : [(ushort)taken], _list.Accepts);
        Assert.Equal(0, learned);                                     // the list changes: nothing to keep from it
        if (taken != 0) return;
        Assert.Equal(LeveRunState.Blocked, _runner.State);
        Assert.Contains("not showing one just now", _runner.StatusLine);
    }

    [Fact]
    public void Fishing_that_stops_short_or_is_stopped_leaves_the_leve_in_the_journal_for_the_next_start()
    {
        var demeter = FisherWith([Fishing(754, Anchovy)], [754], Anchovy);
        void ToFishing(int asks) { for (var i = 0; i < 100 && demeter.Asked.Count < asks && !_runner.IsFinished; i++) Run(1); }
        _runner.Start(OneFishing);
        ToFishing(1);
        _world.Bag[Anchovy] = 1;
        demeter.Busy = false;
        Run();
        Assert.Equal(LeveRunState.Blocked, _runner.State);
        Assert.Contains("Demeter stopped with 2 × Fish 4870 still to catch", _runner.StatusLine);

        _runner.Start(OneFishing);
        ToFishing(2);
        Assert.Equal((Anchovy, 2), demeter.Asked[1]);
        var stops = demeter.Stopped;
        _runner.Stop();
        Assert.Equal(stops + 1, demeter.Stopped);
        Assert.Contains((ushort)754, _state.InJournal);
        Assert.Single(_list.Accepts);
    }

    [Fact]
    public void A_gathering_leve_behind_a_locked_levemete_says_which_to_unlock()
    {
        _gatherLeves.Add(new GatherLeveInfo(676, "Gathering", Botanist, 1, 1, 2, Giver, Territory, Vector3.Zero,
            new LeveGather(Botanist, 2000271, "Chopped Firewood", 35, [30200])));
        _state.Levels[Botanist] = 7;
        _state.Unlocked = false;
        Build().Start(new LevelingGoal([Botanist], 50, 0, false, true));
        Assert.Equal(LeveRunState.Blocked, _runner.State);
        Assert.Contains("Botanist: Every leve for this class is behind a locked levemete — unlock Levemete.", _runner.StatusLine);
    }

    private static LevelingGoal Goal(int target = 50, int reserve = 0, bool one = true)
        => new([Carpenter], target, reserve, false, one);

    private void Menu(string[] entries)
    {
        _world.ListEntries.Clear();
        _world.ListEntries.AddRange(entries);
        _world.VisibleAddons.Add("SelectString");
        _world.IsOccupied = true;
    }

    private void AskForItems()
    {
        var leve = _leves.First(l => _state.InJournal.Contains(l.LeveId));
        _world.Requests.Clear();
        _world.Requests.AddRange(leve.Items.Select(i => new HandOverRequest(i.ItemId, i.Name, i.Count)));
        _world.CanSatisfyHandOver = leve.Items.All(i => _world.Bag.GetValueOrDefault(i.ItemId) >= i.Count);
        _world.VisibleAddons.Add("Request");
        _world.IsOccupied = true;
    }

    /// <summary>The game's side of every click the runner made this tick.</summary>
    private void React(string call)
    {
        if (call == $"Interact {Giver.NpcDataId}" && _world.Spawned.Contains(Giver.NpcDataId))
        {
            _talkingTo = Giver.NpcDataId;
            Menu(_levemeteMenu);
        }
        else if (call == $"Interact {Client.NpcDataId}" && _state.InJournal.Count > 0)
        {
            _talkingTo = Client.NpcDataId;
            AskForItems();
        }
        else if (call.StartsWith("Select ", StringComparison.Ordinal))
        {
            var index = int.Parse(call["Select ".Length..]);
            _world.VisibleAddons.Remove("SelectString");
            if (_talkingTo == Giver.NpcDataId)
            {
                if (index == 1) _list.Open = true;
                else _world.IsOccupied = false;
            }
            else if (index == 0) AskForItems();
            else _world.IsOccupied = false;
        }
        else if (call == "HandOver" && _talkingTo == Client.NpcDataId && !_world.VisibleAddons.Contains("Request"))
        {
            var leve = _leves.First(l => _state.InJournal.Contains(l.LeveId));
            foreach (var item in leve.Items)
                _world.Bag[item.ItemId] = _world.Bag.GetValueOrDefault(item.ItemId) - item.Count;
            _handIns++;
            if (_handIns < leve.HandIns) Menu(["Yes", "No"]);
            else
            {
                _world.VisibleAddons.Add("JournalResult");
                _world.IsOccupied = true;
            }
        }
        else if (call == "CompleteReward" && !_world.VisibleAddons.Contains("JournalResult"))
        {
            _state.InJournal.Clear();
            _handIns = 0;
            _talkingTo = 0;
            if (++_handedIn >= _levelUpAfter) _state.Level++;
        }
    }

    private void Run(int frames = 120)
    {
        for (var i = 0; i < frames && !_runner.IsFinished; i++)
        {
            _runner.Tick();
            for (; _seen < _world.Calls.Count; _seen++) React(_world.Calls[_seen]);
            _world.Advance(2);
        }
    }

    private void RunTo(LeveRunState state, int frames = 120)
    {
        for (var i = 0; i < frames && _runner.State != state && !_runner.IsFinished; i++)
        {
            _runner.Tick();
            for (; _seen < _world.Calls.Count; _seen++) React(_world.Calls[_seen]);
            _world.Advance(2);
        }
        Assert.Equal(state, _runner.State);
    }

    [Fact]
    public void One_leve_is_crafted_taken_and_handed_in()
    {
        Build().Start(Goal());
        Run();

        Assert.Equal(LeveRunState.Done, _runner.State);
        Assert.Equal([(RecipeId, 1)], _crafter.Asked);
        Assert.Equal([(ushort)1], _list.Accepts);
        Assert.Equal((Carpenter, 20), _list.Tab);
        Assert.Contains("Select 1", _world.Calls);          // the Tradecraft entry, not the first one
        Assert.Contains("HandOver", _world.Calls);
        Assert.Equal(1, _runner.Completed);
        Assert.Equal(9, _state.Allowances);
        Assert.Empty(_state.InJournal);
        Assert.Contains(_log, l => l.Contains("asked Hephaestus for 1 × Lumber (recipe"));   // the craft step is in the log
        Assert.Contains(_log, l => l.Contains("Hephaestus made the items (1 × Lumber)"));
    }

    [Fact]
    public void A_levemete_that_does_not_give_the_leve_out_is_learned_and_the_next_likeliest_is_tried()
    {
        // Bad to the Bone: guessed to be Poponagu's (Camp Drybone), whose list holds other Goldsmith
        // leves of its level and not it. The run keeps what the list holds and goes to the next guess.
        var other = new Levemete(1002, "Other levemete", Territory, new Vector3(-60, 0, 0), 10, true);
        _world.Spawned.Add(other.NpcDataId);
        _leves.Clear();
        _leves.AddRange([Leve(1) with { OtherLevemetes = [other] }, Leve(2)]);
        var learned = new Dictionary<uint, IReadOnlyCollection<ushort>>();
        uint talking = 0;
        _list.OnClose = () => Menu(_levemeteMenu);
        Build();
        _catalog.Learned = (npc, leves) => learned[npc] = leves;
        _runner.Start(Goal());

        for (var i = 0; i < 300 && !_runner.IsFinished; i++)
        {
            _list.Offered.Clear();
            _list.Offered.Add(talking == other.NpcDataId ? (ushort)1 : (ushort)2);
            _runner.Tick();
            for (; _seen < _world.Calls.Count; _seen++)
            {
                var call = _world.Calls[_seen];
                if (call == $"Interact {Giver.NpcDataId}") talking = Giver.NpcDataId;
                if (call == $"Interact {other.NpcDataId}") { talking = other.NpcDataId; _talkingTo = Giver.NpcDataId; Menu(LevemeteMenu); }
                else React(call);
            }
            _world.Advance(2);
        }

        Assert.Equal(LeveRunState.Done, _runner.State);
        Assert.Contains(_log, l => l.Contains("Levemete does not give out Leve 1"));
        Assert.Equal([(ushort)2], learned[Giver.NpcDataId]);
        Assert.Equal([(ushort)1], learned[other.NpcDataId]);
        Assert.Equal([(ushort)1], _list.Accepts);
        Assert.Single(_crafter.Asked);                               // made once: the bags still held it
        Assert.Equal(other, _catalog.Leves.First(l => l.LeveId == 1).Levemete);
    }

    [Fact]
    public void A_levemete_whose_list_does_not_show_the_leves_level_is_not_ruled_out()
    {
        var other = new Levemete(1002, "Other levemete", Territory, new Vector3(-60, 0, 0), 10, true);
        var low = Leve(3) with { Level = 5 };
        var catalog = new LeveCatalog([Leve(1) with { OtherLevemetes = [other] }, low], [Giver, other], [CarpenterJob]);
        Assert.True(catalog.Learn(Giver.NpcDataId, [low.LeveId]));     // only a level-5 leve on its list
        Assert.Equal(Giver, catalog.Leves.First(l => l.LeveId == 1).Levemete);
        Assert.False(catalog.Learn(Giver.NpcDataId, [low.LeveId]));    // nothing new

        Assert.True(catalog.Learn(other.NpcDataId, [1]));              // seen on the other's list: it is the other's
        Assert.Equal(other, catalog.Leves.First(l => l.LeveId == 1).Levemete);

        // Another class's tab at the same levemete adds to what was seen, and forgets nothing.
        var learned = new List<IReadOnlyCollection<ushort>>();
        catalog.Learned = (_, leves) => learned.Add(leves);
        Assert.True(catalog.Learn(other.NpcDataId, [7]));
        Assert.Equal(other, catalog.Leves.First(l => l.LeveId == 1).Levemete);
        Assert.Equal([(ushort)1, (ushort)7], learned.Single().OrderBy(id => id));
    }

    [Fact]
    public void Stop_after_this_leve_hands_the_leve_in_hand_in_and_stops()
    {
        Build().Start(Goal(one: false));
        for (var i = 0; i < 3; i++) { _runner.Tick(); for (; _seen < _world.Calls.Count; _seen++) React(_world.Calls[_seen]); _world.Advance(2); }
        Assert.False(_runner.IsFinished);
        _runner.ToggleStopAfterLeve();
        Run();

        Assert.Equal(LeveRunState.Done, _runner.State);
        Assert.Equal(1, _runner.Completed);                 // without it, leves go on until the allowances are spent
        Assert.Equal(9, _state.Allowances);
        Assert.Contains("stopped after the leve, as asked", _runner.StatusLine);
    }

    [Fact]
    public void Items_already_in_the_bags_are_not_crafted_again()
    {
        _world.Bag[Lumber] = 1;
        Build().Start(Goal());
        Run();

        Assert.Equal(LeveRunState.Done, _runner.State);
        Assert.Empty(_crafter.Asked);
        Assert.Contains(_log, l => l.Contains("the bags already hold what it takes (1 × Lumber)"));
    }

    [Fact]
    public void A_crafter_that_stops_short_blocks_the_run_and_names_what_ran_out()
    {
        _crafter.Delivers = false;
        Build().Start(Goal());
        Run();

        Assert.Equal(LeveRunState.Blocked, _runner.State);
        Assert.Contains("1 × Lumber still to make", _runner.StatusLine);
        Assert.Contains("1 × Log", _runner.StatusLine);
        Assert.Empty(_list.Accepts);                          // nothing was taken for items that do not exist
    }

    [Fact]
    public void A_missing_crafter_blocks_before_anything_is_taken()
    {
        _crafter.Available = false;
        Build().Start(Goal());
        Run();

        Assert.Equal(LeveRunState.Blocked, _runner.State);
        Assert.Contains("not installed", _runner.StatusLine);
    }

    [Fact]
    public void A_levemete_that_never_answers_faults_the_run()
    {
        _world.Bag[Lumber] = 1;
        _world.Spawned.Remove(Giver.NpcDataId);
        Build().Start(Goal());
        Run();

        Assert.Equal(LeveRunState.Faulted, _runner.State);
        Assert.Contains("could not take the leve", _runner.StatusLine);
    }

    [Fact]
    public void A_leve_the_levemete_is_not_offering_blocks_the_run()
    {
        _world.Bag[Lumber] = 1;
        _list.Offered.Clear();
        Build().Start(Goal());
        Run();

        Assert.Equal(LeveRunState.Blocked, _runner.State);
        Assert.Contains("is not offering Leve 1", _runner.StatusLine);
    }

    [Fact]
    public void A_triple_leve_is_crafted_for_and_handed_in_three_times()
    {
        _leves[0] = Leve(1, handIns: 3);
        Build().Start(Goal());
        Run();

        Assert.Equal(LeveRunState.Done, _runner.State);
        Assert.Equal([(RecipeId, 3)], _crafter.Asked);
        Assert.Equal(3, _world.Calls.Count(c => c == "HandOver"));
        Assert.Equal(2, _world.Calls.Count(c => c == "Select 0")); // "hand in again?" answered yes twice
        Assert.Equal(1, _runner.Completed);
        Assert.Equal(0, _world.Bag[Lumber]);
    }

    /// <summary>Charon fills these windows too; both picking the item at once left the rest greyed out (2026-12-26).</summary>
    [Fact]
    public void The_hand_over_window_is_left_to_another_plugin_first()
    {
        Build().Start(Goal());
        RunTo(LeveRunState.HandIn);
        for (var i = 0; i < 20 && !_world.VisibleAddons.Contains("Request"); i++) Run(1);
        Assert.Contains("Request", _world.VisibleAddons);
        for (var i = 0; i < 3; i++) { _runner.Tick(); _world.Advance(0.5); }
        Assert.DoesNotContain("HandOver", _world.Calls);
        Run();
        Assert.Equal(1, _world.Calls.Count(c => c == "HandOver"));
        Assert.Equal(LeveRunState.Done, _runner.State);
    }

    [Fact]
    public void The_character_changes_to_the_leves_class_before_taking_it()
    {
        _world.Bag[Lumber] = 1;
        _world.CurrentClassJob = 1;
        _world.SavedGearsets.Add(new GearsetInfo(4, Carpenter, 0, 20, JobKind.Crafter));
        Build().Start(Goal());
        Run();

        Assert.Equal(LeveRunState.Done, _runner.State);
        Assert.True(_world.Calls.IndexOf("Gearset 4") < _world.Calls.IndexOf($"Interact {Giver.NpcDataId}"));
    }

    [Fact]
    public void No_gearset_for_the_class_blocks_the_run()
    {
        _world.Bag[Lumber] = 1;
        _world.CurrentClassJob = 1;
        Build().Start(Goal());
        Run();

        Assert.Equal(LeveRunState.Blocked, _runner.State);
        Assert.Contains("no gearset for Carpenter", _runner.StatusLine);
    }

    [Fact]
    public void Levelling_repeats_the_leve_until_the_target_level()
    {
        _state.ExpToNext = 2000;        // two runs of a 1,000 exp leve
        _levelUpAfter = 2;
        Build().Start(Goal(target: 21, one: false));
        Run(300);

        Assert.Equal(LeveRunState.Done, _runner.State);
        Assert.Equal(2, _runner.Completed);
        Assert.Equal([(RecipeId, 2)], _crafter.Asked);        // both runs' items made before the first is taken
        Assert.Equal(8, _state.Allowances);
        Assert.Contains("level 21", _runner.StatusLine);
    }

    [Fact]
    public void A_class_at_the_target_level_is_left_alone_unless_told_to_keep_going()
    {
        Build().Start(Goal(target: 20, one: false));
        Run();

        Assert.Equal(LeveRunState.Done, _runner.State);
        Assert.Equal(0, _runner.Completed);
        Assert.Contains("Keep going", _runner.StatusLine);
    }

    [Fact]
    public void Keeping_going_at_the_target_level_spends_every_allowance_but_those_kept_back()
    {
        _state.Allowances = 9;
        Build().Start(Goal(target: 20, reserve: 2, one: false) with { KeepGoing = true });
        Run(600);

        Assert.Equal(LeveRunState.Done, _runner.State);
        Assert.Equal(7, _runner.Completed);
        Assert.Equal([(RecipeId, 5), (RecipeId, 2)], _crafter.Asked);  // made a few runs at a time
        Assert.Equal(2, _state.Allowances);
    }

    [Fact]
    public void A_class_still_to_level_goes_before_one_at_the_target()
    {
        const uint blacksmith = 9;
        _state.MaxedJob = blacksmith;
        _leves.Add(Leve(2) with { ClassJobId = blacksmith });
        Build().Start(new LevelingGoal([blacksmith, Carpenter], 50, 0, false, KeepGoing: true));

        Assert.Equal(1, _runner.Leve!.LeveId);
    }

    [Fact]
    public void The_allowances_kept_back_are_not_spent()
    {
        _state.Allowances = 3;
        Build().Start(Goal(reserve: 3, one: false));
        Run();

        Assert.Equal(LeveRunState.Done, _runner.State);
        Assert.Empty(_crafter.Asked);
        Assert.Equal(3, _state.Allowances);
    }

    [Fact]
    public void A_locked_levemete_blocks_the_run_and_is_named()
    {
        _state.Unlocked = false;
        Build().Start(Goal());
        Run();

        Assert.Equal(LeveRunState.Blocked, _runner.State);
        Assert.Contains("unlock Levemete", _runner.StatusLine);
    }

    [Fact]
    public void A_stop_asked_for_is_taken_after_the_leve_is_in_the_journal_and_the_next_start_finishes_it()
    {
        var stop = new StopRequest();
        Build().StopRequest = stop;
        _runner.Start(Goal());
        RunTo(LeveRunState.ToClient);
        stop.Request(busy: true);
        Run();

        Assert.Equal(LeveRunState.Idle, _runner.State);
        Assert.Equal([(ushort)1], _state.InJournal);

        _runner.Start(Goal());
        Run();

        Assert.Equal(LeveRunState.Done, _runner.State);
        Assert.Single(_list.Accepts);                          // not taken a second time
        Assert.Single(_crafter.Asked);
        Assert.Empty(_state.InJournal);
    }

    [Fact]
    public void Nothing_starts_without_a_class_to_level()
    {
        Assert.False(Build().Start(new LevelingGoal([], 50, 0, false)));
        Assert.Equal(LeveRunState.Idle, _runner.State);
    }

    [Fact]
    public void The_menu_entry_is_matched_whatever_number_the_game_puts_in_it()
    {
        Assert.Equal(1, LeveRunner.MenuIndex(["Battlecraft Leves (3)", "Tradecraft Leves (12)", "Nothing"], ["Tradecraft Leves ()"]));
        Assert.Equal(-1, LeveRunner.MenuIndex(["Battlecraft Leves", "Nothing"], ["Tradecraft Leves"]));
    }
}
