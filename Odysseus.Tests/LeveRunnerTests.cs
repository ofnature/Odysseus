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
        _list.OnClose = () => Menu(LevemeteMenu);
    }

    private readonly List<GatherLeveInfo> _gatherLeves = [];
    private Odysseus.Services.Gathering.IOwnGatherer? _gatherer;

    private LeveCatalog _catalog = null!;

    private LeveRunner Build()
        => _runner = new LeveRunner(_world, _list, _state,
            _catalog = new LeveCatalog(_leves, [Giver], [CarpenterJob, new LeveJob(9, "BSM", "Blacksmith", 0)], _gatherLeves, [BotanistJob]), _crafter,
            new Recipes(), new Ingredients(), new StepExecutor(_world) { OwnGatherer = _gatherer }, _log.Add);

    private const uint Botanist = 17;
    private static readonly LeveJob BotanistJob = new(Botanist, "BTN", "Botanist", 0);

    /// <summary>Demeter, for the leve: busy from being asked until the test says otherwise.</summary>
    private sealed class Gatherer : Odysseus.Services.Gathering.IOwnGatherer
    {
        public bool Enabled { get; set; } = true;
        public bool CanGather(uint itemId, uint territoryHint = 0) => false;
        public string WhyNot(uint itemId, uint territoryHint = 0) => "";
        public uint? ZoneOf(uint itemId) => null;
        public string Where(uint itemId) => "";
        public bool Start(uint itemId, int count, int collectability, uint territoryHint = 0) => false;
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
            Menu(LevemeteMenu);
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
        _list.OnClose = () => Menu(LevemeteMenu);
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
