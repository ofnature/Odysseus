using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Odysseus.Services.Deliveries;
using Odysseus.Services.Paths;
using Odysseus.Services.Run;

namespace Odysseus.Services.Leves;

/// <summary>What a levelling run is asked to do.</summary>
/// <param name="Jobs">ClassJob rows of the crafters to level, taken in this order.</param>
/// <param name="TargetLevel">A class at this level is left alone, unless <paramref name="KeepGoing"/>.</param>
/// <param name="AllowanceReserve">Allowances never to spend.</param>
/// <param name="HighQuality">The items are expected high quality; only the choice of leve reads it.</param>
/// <param name="OneLeveOnly">Stop after one leve — the test run.</param>
/// <param name="KeepGoing">With no class left to level, go on doing leves for gil until the allowances are spent.</param>
/// <param name="BuyGear">Before a gathering leve is taken, buy better gear from gil vendors.</param>
/// <param name="GilToKeep">Gil that gear never takes the character under.</param>
/// <param name="SellOldTools">With <paramref name="BuyGear"/>: sell the tools that were replaced.</param>
public sealed record LevelingGoal(IReadOnlyList<uint> Jobs, int TargetLevel, int AllowanceReserve, bool HighQuality,
    bool OneLeveOnly = false, bool KeepGoing = false, bool BuyGear = false, int GilToKeep = 0, bool SellOldTools = false,
    LeveCurrency Spend = LeveCurrency.None);

public enum LeveRunState
{
    Idle,
    /// <summary>Waiting on the crafter to make what the leve asks for.</summary>
    Craft,
    /// <summary>Waiting on Orion to hunt monsters for what the craft is short of.</summary>
    Hunt,
    /// <summary>Buying what the craft is short of with company seals, scrips or gemstones.</summary>
    Buy,
    /// <summary>Changing to the leve's class.</summary>
    Job,
    /// <summary>Buying better gathering gear and putting it on.</summary>
    Gear,
    ToLevemete,
    /// <summary>Taking the leve from the levemete's list.</summary>
    Accept,
    ToClient,
    /// <summary>Handing the items to the client.</summary>
    HandIn,
    /// <summary>A gathering leve: out where it starts, initiating it and gathering until it is complete.</summary>
    Field,
    /// <summary>A gathering leve complete: taking the game's offer of a lift back to the levemete.</summary>
    Return,
    /// <summary>Collecting a complete gathering leve's reward from the levemete.</summary>
    Collect,
    /// <summary>Stopped deliberately — the reason is in <see cref="LeveRunner.StatusLine"/>.</summary>
    Blocked,
    Done,
    Faulted,
}

/// <summary>
/// Levels crafters on crafting leves: choose the leve (<see cref="LevePicker"/>), have the items
/// made, take the leve from its levemete, hand the items to the client, and choose again.
///
/// <para>
/// Every item for the runs chosen is made before the first leve is taken, so a shortage of
/// materials stops the run with nothing in the journal. A leve already in the journal — left by a
/// stop — is finished first, since the levemete will not give out a second copy.
/// </para>
///
/// <para>
/// A leve whose materials include monster drops the bags lack is the other way round: taken first,
/// one run at a time, then hunted for (<see cref="Hunter"/>) and crafted. A hunt is long, and the
/// levemete may not be showing the leve once it is over (the user, 2026-12-22).
/// </para>
///
/// <para>
/// The character is put on the leve's class before the leve is taken and stays on it through the
/// hand-in. Chilled Leves does neither, so the game allows both from any class; which class is
/// paid the experience when they differ has not been seen, and on the leve's class it cannot be
/// the wrong one.
/// </para>
///
/// <para>
/// Success is read back from the game — the leve in the journal, then gone from it — never from
/// what a click returned.
/// </para>
/// </summary>
public sealed class LeveRunner
{
    private static readonly TimeSpan JobStall = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan AcceptStall = TimeSpan.FromSeconds(45);
    private static readonly TimeSpan HandInStall = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan ReinteractGap = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan MenuGap = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan HandOverGap = TimeSpan.FromSeconds(0.5);

    /// <summary>
    /// How long a hand-over window is left to another plugin that fills them (Charon does, in under a
    /// second). Two of them picking the item at once is the likely reason the game stopped taking the
    /// last two of three grimoires (newtoon2, 2026-12-26).
    /// </summary>
    private static readonly TimeSpan OthersFillFirst = TimeSpan.FromSeconds(2);

    /// <summary>Between asking the crafter and it reporting busy; also how long it may sit idle and short.</summary>
    private static readonly TimeSpan CraftSettle = TimeSpan.FromSeconds(3);

    /// <summary>Between tries at the teleport to a safe place to craft, and how many there are.</summary>
    private static readonly TimeSpan TeleportGap = TimeSpan.FromSeconds(20);
    private const int MaxTeleports = 3;

    /// <summary>How long a hunt may bring in nothing, its travelling included.</summary>
    private static readonly TimeSpan HuntStall = TimeSpan.FromMinutes(15);

    /// <summary>How long the list may be on the right tab without offering the leve.</summary>
    private static readonly TimeSpan OfferWait = TimeSpan.FromSeconds(8);

    /// <summary>How long the character stays free, the leve gone, before the hand-in counts as over.</summary>
    private static readonly TimeSpan DoneSettle = TimeSpan.FromSeconds(1.5);

    /// <summary>How long a completed gathering leve's "return to the levemete?" is waited for.</summary>
    private static readonly TimeSpan ReturnOffer = TimeSpan.FromSeconds(8);

    /// <summary>The least, and the most, the lift back is given once taken.</summary>
    private static readonly TimeSpan ReturnLiftMin = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan ReturnLiftMax = TimeSpan.FromSeconds(15);

    /// <summary>How long a hand-over window may ask for what the bags cannot give.</summary>
    private static readonly TimeSpan RequestSettle = TimeSpan.FromSeconds(3);

    private readonly IStepWorld _world;
    private readonly ILeveWorld _list;
    private readonly ILeveState _state;
    private readonly LeveCatalog _catalog;
    private readonly ICrafter _crafter;
    private readonly IRecipeLookup _recipes;
    private readonly IIngredientSource _ingredients;
    private readonly StepExecutor _travel;
    private readonly Action<string> _log;

    private LevelingGoal? _goal;
    /// <summary>The leve in hand, either kind: what the levemete, the class change and the journal need.</summary>
    private ILeveTaken? _take;
    /// <summary>The crafting leve in hand; null while a gathering leve is.</summary>
    private CraftLeveInfo? _leve;
    /// <summary>The gathering leve in hand; null while a crafting leve is.</summary>
    private GatherLeveInfo? _gather;
    private bool _fieldBegun;
    /// <summary>At the levemete, its list read and kept.</summary>
    private bool _listLearned;
    /// <summary>At the levemete and it does not give the leve out: leaving, to choose again.</summary>
    private bool _misdirected;
    private IReadOnlyList<RecipeOption>? _leveRecipes;
    /// <summary>The leve is taken before its items are made: they need monster drops or company seals, or are fished for.</summary>
    private bool _takeFirst;
    /// <summary>The gear has been looked over for the leve in hand.</summary>
    private bool _shopped;
    private int _runsLeft;
    private int _pickLevel;
    private int _completed;
    private uint _askedItem;
    /// <summary>The drop to hunt for, whether the hunter has been asked, and how many the bags held when that last grew.</summary>
    private LeveMaterial? _drop;
    private bool _huntAsked;
    private int _huntHeld;
    /// <summary>Teleports asked for to get somewhere safe to craft.</summary>
    private int _teleports;
    /// <summary>Leves passed over for a drop that cannot be hunted, each said once a run.</summary>
    private readonly HashSet<ushort> _saidPassedOver = [];
    /// <summary>Fishing leves of levemetes that were showing none that can be fished for, left alone this run.</summary>
    private readonly HashSet<ushort> _notShown = [];
    private DateTime _phaseStart;
    private DateTime _lastAction;
    private DateTime _since;
    private DateTime _freeSince;

    public LeveRunner(IStepWorld world, ILeveWorld list, ILeveState state, LeveCatalog catalog, ICrafter crafter,
        IRecipeLookup recipes, IIngredientSource ingredients, StepExecutor travel, Action<string> log)
    {
        _world = world;
        _list = list;
        _state = state;
        _catalog = catalog;
        _crafter = crafter;
        _recipes = recipes;
        _ingredients = ingredients;
        _travel = travel;
        _log = log;
    }

    public LeveRunState State { get; private set; } = LeveRunState.Idle;
    public string StatusLine { get; private set; } = string.Empty;

    /// <summary>Another plugin's stop-after-run, read between phases.</summary>
    public StopRequest? StopRequest { get; set; }

    /// <summary>Buys crafting and gathering gear, for a goal that asks for it.</summary>
    public Gear.GearShopper? Shopper { get; set; }

    /// <summary>Hunts for the monster drops a craft needs.</summary>
    public IHunter? Hunter { get; set; }

    /// <summary>Buy with company seals, scrips and gemstones, as far as the goal allows each, what a craft can be had no other way for.</summary>
    public IReadOnlyList<MaterialBuyer> Buyers { get; set; } = [];
    private MaterialBuyer? _buyer;

    /// <summary>Tells the player, in chat, that a class does not meet a leve's requirements.</summary>
    public Action<string>? Warn { get; set; }

    /// <summary>An item is caught with a rod: a crafting leve short of one is only taken when Demeter can catch it.</summary>
    public Func<uint, bool> IsFish { get; set; } = _ => false;

    public bool IsFinished => State is LeveRunState.Idle or LeveRunState.Done or LeveRunState.Faulted or LeveRunState.Blocked;

    /// <summary>The leve in hand, or null.</summary>
    public CraftLeveInfo? Leve => IsFinished ? null : _leve;

    /// <summary>The player asked to stop once the leve in hand is done: handed in, or gathered and the lift back taken.</summary>
    public bool StopAfterLeve { get; private set; }

    /// <summary>
    /// Stop once the leve in hand is done, or — asked again — carry on after all. Only that leve's items
    /// are made: a repeat chosen for later runs is dropped.
    /// </summary>
    public void ToggleStopAfterLeve()
    {
        StopAfterLeve = !StopAfterLeve && !IsFinished;
        if (StopAfterLeve)
        {
            _runsLeft = Math.Min(_runsLeft, 1);
            _log("Leves: stopping after the leve in hand, as asked.");
        }
    }

    /// <summary>Leves handed in since Start.</summary>
    public int Completed => _completed;

    /// <summary>Begin. False, with the reason in <see cref="StatusLine"/>, when there is nothing to start.</summary>
    public bool Start(LevelingGoal goal)
    {
        if (!_catalog.Loaded)
            return Refuse("The leve sheets are still being read — try again in a moment.");
        if (goal.Jobs.Count == 0)
            return Refuse("Tick at least one class to level.");

        StopRequest?.Clear(); // a fresh start supersedes a stop asked for earlier
        StopAfterLeve = false;
        Shopper?.Reset();
        _saidPassedOver.Clear();
        _notShown.Clear();
        _goal = goal;
        _completed = 0;
        Next();
        return true;
    }

    public void Stop()
    {
        _travel.Cancel();
        StopMaking();
        StopHunting();
        _goal = null;
        State = LeveRunState.Idle;
    }

    private bool Refuse(string reason)
    {
        StatusLine = reason;
        return false;
    }

    public void Tick()
    {
        if (_goal is null || IsFinished)
            return;
        try
        {
            switch (State)
            {
                case LeveRunState.Craft: TickCraft(); break;
                case LeveRunState.Hunt: TickHunt(); break;
                case LeveRunState.Buy: TickBuy(); break;
                case LeveRunState.Job: TickJob(); break;
                case LeveRunState.Gear: TickGear(); break;
                case LeveRunState.ToLevemete: TickToLevemete(); break;
                case LeveRunState.Accept: TickAccept(); break;
                case LeveRunState.ToClient: TickToClient(); break;
                case LeveRunState.HandIn: TickHandIn(); break;
                case LeveRunState.Field: TickField(); break;
                case LeveRunState.Return: TickReturn(); break;
                case LeveRunState.Collect: TickCollect(); break;
            }
        }
        catch (Exception ex)
        {
            Fault($"{ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>Choose what to run next: the leve left in the journal, else the picker's choice for the first class under the target — then, when asked to keep going, for the first at it.</summary>
    private void Next()
    {
        var goal = _goal!;
        _askedItem = 0;

        var accepted = _state.Accepted;
        var leftGather = _catalog.GatherLeves.FirstOrDefault(l => accepted.Contains(l.LeveId) && goal.Jobs.Contains(l.ClassJobId));
        if (leftGather is not null)
        {
            TakeGather(leftGather, _state.JobLevel(leftGather.ClassJobId));
            _log($"{leftGather.Name} is already in the journal — finishing it first.");
            return;
        }
        foreach (var left in _catalog.Leves.Where(l => accepted.Contains(l.LeveId) && goal.Jobs.Contains(l.ClassJobId)))
        {
            var level = _state.JobLevel(left.ClassJobId);
            var recipes = LevePicker.RecipesFor(left, level, _recipes);
            if (Unmet(left, recipes, 1) is { } unmet)
            {
                if (_saidPassedOver.Add(left.LeveId)) SayUnmet($"{left.Name} stays in the journal: {unmet}.");
                continue;
            }
            Take(left, recipes, 1, level);
            _log($"{left.Name} is already in the journal — finishing it first.");
            return;
        }

        string? refusal = null;
        bool AtTarget(uint jobId) => _state.JobLevel(jobId) >= goal.TargetLevel;
        foreach (var jobId in goal.Jobs.OrderBy(AtTarget)) // classes still to level come first
        {
            var level = _state.JobLevel(jobId);
            var forGil = AtTarget(jobId);
            if (level <= 0 || (forGil && !goal.KeepGoing)) continue;
            var gatherJob = _catalog.GatherJobs.FirstOrDefault(j => j.ClassJobId == jobId);
            if (gatherJob is null && _catalog.Jobs.FirstOrDefault(j => j.ClassJobId == jobId) is null) continue;

            var spendable = Math.Max(0, _state.Allowances - goal.AllowanceReserve);
            if (spendable <= 0)
            {
                Finish(goal.AllowanceReserve > 0
                    ? $"{_completed} leve(s) handed in — the allowances are down to the {goal.AllowanceReserve} kept back."
                    : $"{_completed} leve(s) handed in — the allowances are spent.");
                return;
            }

            if (jobId == LeveCatalog.Fisher)
            {
                var fishing = LevePicker.PickFish(level, spendable, forGil, _catalog.Leves.Where(l => !_notShown.Contains(l.LeveId)),
                    _state.IsUnlocked, WhyNotFish);
                if (fishing.Pick is not { } catchOf)
                {
                    refusal ??= $"{gatherJob?.Name}: {fishing.Reason}" +
                                (_notShown.Count > 0 ? " The levemetes already asked are not showing one just now." : string.Empty);
                    continue;
                }
                Take(catchOf.Leve, null, 1, level, takeFirst: true);
                _log($"{gatherJob?.Name} {level}: {catchOf.Leve.Name} (Lv {catchOf.Leve.Level}) from {catchOf.Leve.Levemete!.Name}, " +
                     $"{string.Join(" + ", catchOf.Leve.Items.Select(i => $"{i.Count * catchOf.Leve.HandIns} × {i.Name}"))} for {catchOf.Leve.Client.Name}.");
                return;
            }
            if (gatherJob is not null)
            {
                var gathering = LevePicker.PickGather(jobId, level, _catalog.GatherLeves, _state.IsUnlocked);
                if (gathering.Leve is not { } gatherPick)
                {
                    refusal ??= $"{gatherJob.Name}: {gathering.Reason}";
                    continue;
                }
                if (gatherPick.AllowanceCost > spendable)
                {
                    refusal ??= $"{gatherJob.Name}: {spendable} allowance(s) to spend; {gatherPick.Name} costs {gatherPick.AllowanceCost}.";
                    continue;
                }
                TakeGather(gatherPick, level);
                _log($"{gatherJob.Name} {level}: {gatherPick.Name} (Lv {gatherPick.Level}) from {gatherPick.Levemete!.Name} — " +
                     (gatherPick.Gather.Count > 0 ? $"{gatherPick.Gather.Count} × {gatherPick.Gather.ItemName}." : $"{gatherPick.Gather.ItemName} at every location it marks."));
                return;
            }
            var job = _catalog.Jobs.First(j => j.ClassJobId == jobId);

            // A leve wanting a drop that cannot be hunted now, a fish that cannot be caught or a part no class
            // here can make is passed over for the next best.
            var passedOver = new HashSet<ushort>();
            string? materialRefusal = null;
            LevePickResult result;
            IReadOnlyList<LeveMaterial> drops, toBuy;
            while (true)
            {
                result = LevePicker.Pick(
                    new LevePickRequest(jobId, job.CraftType, level, _state.ExpToNextLevel(jobId), spendable, goal.HighQuality, forGil),
                    _catalog.Leves.Where(l => !passedOver.Contains(l.LeveId)), _state.IsUnlocked, _recipes);
                IReadOnlyList<LeveMaterial> For(int runs) => result.Pick is { } chosen
                    ? Materials(chosen.Leve, chosen.Recipes, i => Math.Max(0, i.Count * chosen.Leve.HandIns * runs - _world.ItemCount(i.ItemId)))
                    : [];
                var materials = For(goal.OneLeveOnly ? 1 : result.Pick?.Runs ?? 1);
                toBuy = ToBuy(materials, goal.Spend);
                drops = Drops(materials).Except(toBuy).ToList();
                var unmet = Uncraftable(materials);
                if (unmet is not null)
                {
                    var skipped = result.Pick!.Leve;
                    passedOver.Add(skipped.LeveId);
                    materialRefusal ??= $"{skipped.Name}: {unmet}";
                    if (_saidPassedOver.Add(skipped.LeveId))
                    {
                        _log($"{job.Name} {level}: passing over {skipped.Name} — {unmet}.");
                        Warn?.Invoke($"{skipped.Name} skipped: {unmet}.");
                    }
                    continue;
                }
                if ((Unhad(materials, goal.Spend) ?? Unaffordable(ToBuy(For(1), goal.Spend), goal.Spend)) is not { } why) break;
                var over = result.Pick!.Leve;
                passedOver.Add(over.LeveId);
                materialRefusal ??= $"{over.Name} needs {why}";
                if (_saidPassedOver.Add(over.LeveId))
                {
                    _log($"{job.Name} {level}: passing over {over.Name} — it needs {why}.");
                    Warn?.Invoke($"{over.Name} skipped: it needs {why}.");
                }
            }
            if (result.Pick is not { } pick)
            {
                refusal ??= $"{job.Name}: {materialRefusal ?? result.Reason}";
                continue;
            }

            // Hunting, seals, scrips and gemstones are only spent on a leve that is in the journal.
            var takeFirst = drops.Count > 0 || toBuy.Count > 0;
            Take(pick.Leve, pick.Recipes, goal.OneLeveOnly || takeFirst ? 1 : pick.Runs, level, takeFirst);
            if (drops.Count > 0)
                _log($"{pick.Leve.Name} needs monster drops ({string.Join(", ", drops.Select(d => d.Name))}) — taking the leve first.");
            if (toBuy.Count > 0)
                _log($"{pick.Leve.Name} needs {string.Join(", ", toBuy.Select(m => $"{m.Name} (bought with {Seller(m.ItemId, goal.Spend)!.Value.Offer.Money})"))} — taking the leve first.");
            _log($"{job.Name} {level}: {pick.Leve.Name} ×{_runsLeft} from {pick.Leve.Levemete!.Name}, handed to {pick.Leve.Client.Name}" +
                 (result.LockedBetter is { } better ? $" — {better.Name} would pay more once {better.Levemete!.Name} is unlocked." : "."));
            return;
        }

        if (refusal is not null) Block(refusal);
        else Finish($"{_completed} leve(s) handed in — every chosen class is at level {goal.TargetLevel}. Tick \"Keep going at the target level\" to do leves anyway.");
    }

    private void TakeGather(GatherLeveInfo leve, int level)
    {
        _take = _gather = leve;
        _leve = null;
        _leveRecipes = null;
        _runsLeft = 1;
        _pickLevel = level;
        _takeFirst = true;
        _shopped = false;
        Enter(LeveRunState.Job);
    }

    private void Take(CraftLeveInfo leve, IReadOnlyList<RecipeOption>? recipes, int runs, int level, bool takeFirst = false)
    {
        _take = _leve = leve;
        _gather = null;
        _leveRecipes = recipes;
        _runsLeft = runs;
        _pickLevel = level;
        _takeFirst = takeFirst;
        _shopped = false;
        Enter(takeFirst || ShopsNext ? LeveRunState.Job : LeveRunState.Craft);
    }

    /// <summary>
    /// The gear is still to be looked over for the leve in hand: before it is taken, and before its items
    /// are made. One already in the journal is finished in what is worn.
    /// </summary>
    private bool ShopsNext => _goal!.BuyGear && Shopper is not null && !_shopped && !InJournal;

    /// <summary>The leve is on the levemete's gathering side of the list.</summary>
    private bool Fieldcraft => _gather is not null || _leve is { Fished: true };

    private bool InJournal => _state.Accepted.Contains(_take!.LeveId);

    /// <summary>
    /// Where a leve taken goes next: a gathering leve out to where it starts, a crafting leve to its
    /// client — or, taken before its items were made, to making them.
    /// </summary>
    private LeveRunState AfterTaken => _gather is not null ? LeveRunState.Field
        : _leve!.Items.Any(i => Short(i) > 0) ? LeveRunState.Craft : LeveRunState.ToClient;

    /// <summary>How many of an item the runs still to do take, less what the bags hold.</summary>
    private int Short(LeveItem item)
        => Math.Max(0, item.Count * _leve!.HandIns * _runsLeft - _world.ItemCount(item.ItemId));

    /// <summary>Why a leve's fish cannot be caught now; empty when they can, or are in the bags already.</summary>
    public string WhyNotFish(CraftLeveInfo leve)
    {
        foreach (var item in leve.Items)
        {
            if (_world.ItemCount(item.ItemId) >= item.Count * leve.HandIns) continue;
            if (_travel.OwnGatherer is not { } fisher) return "Demeter is not loaded";
            if (!fisher.CanGather(item.ItemId)) return $"{item.Name} — {fisher.WhyNot(item.ItemId)}";
            if (fisher.WaitFor(item.ItemId, _world.UtcNow) is { } wait && wait > TimeSpan.Zero)
                return $"{item.Name} bites again in {(int)wait.TotalHours}:{wait.Minutes:00}";
        }
        return string.Empty;
    }

    /// <summary>The leve is taken: Demeter fishes for what the bags are short of.</summary>
    private void TickFish()
    {
        var leve = _leve!;
        var fisher = _travel.OwnGatherer;
        var item = leve.Items.FirstOrDefault(i => Short(i) > 0);
        if (_askedItem != 0)
        {
            fisher?.Tick();
            if (fisher is { Busy: true })
            {
                StatusLine = $"{leve.Name}: Demeter is fishing" + (item is null ? string.Empty : $" for {item.Name} ({Short(item)} to go)") + $" — {fisher.Status}";
                _lastAction = _world.UtcNow;
                return;
            }
            if (item?.ItemId == _askedItem)
            {
                if (_world.UtcNow - _lastAction < CraftSettle) return;
                Block($"{leve.Name}: Demeter stopped with {Short(item)} × {item.Name} still to catch — {fisher?.Status}. Start again to go on with the leve.");
                return;
            }
        }
        if (item is null)
        {
            _log($"{leve.Name}: the fish are in the bags ({string.Join(", ", leve.Items.Select(i => $"{_world.ItemCount(i.ItemId)} × {i.Name}"))}).");
            _askedItem = 0;
            Enter(LeveRunState.Job);
            return;
        }
        if (_world.IsOccupied) return;   // the levemete's menu closing
        if (WhyNotFish(leve) is { Length: > 0 } why)
        {
            Block($"{leve.Name}: {why}. Start again to go on with the leve.");
            return;
        }
        if (!fisher!.Start(item.ItemId, Short(item), 0))
        {
            Block($"{leve.Name}: Demeter would not fish for {item.Name} — see Demeter's log.");
            return;
        }
        _askedItem = item.ItemId;
        _lastAction = _world.UtcNow;
        _log($"{leve.Name}: Demeter is fishing for {Short(item)} × {item.Name}.");
    }

    private void TickCraft()
    {
        if (StopsHere()) return;
        if (_leve is { Fished: true }) { TickFish(); return; }
        var leve = _leve!;
        var now = _world.UtcNow;

        var index = -1;
        for (var i = 0; i < leve.Items.Count && index < 0; i++)
            if (Short(leve.Items[i]) > 0) index = i;

        if (index < 0)
        {
            var held = string.Join(", ", leve.Items.Select(i => $"{_world.ItemCount(i.ItemId)} × {i.Name}"));
            if (_askedItem == 0)
                _log($"{leve.Name}: the bags already hold what it takes ({held}) — nothing to craft.");
            else if (_crafter.IsCrafting)
            {
                _crafter.StopCrafting();
                _log($"{leve.Name}: the items are made ({held}) — telling {_crafter.Name} to stop.");
            }
            else _log($"{leve.Name}: {_crafter.Name} made the items ({held}).");
            _askedItem = 0;
            Enter(LeveRunState.Job);
            return;
        }

        var item = leve.Items[index];
        var missing = Short(item);
        if (_crafter.IsCrafting)
        {
            StatusLine = $"{leve.Name}: {_crafter.Name} is crafting {item.Name} ({missing} to go)";
            _lastAction = now;
            return;
        }

        if (_askedItem == item.ItemId)
        {
            if (now - _lastAction < CraftSettle) return;
            // The crafter was asked, is idle, and the bags are still short: it ran out of something.
            // A monster drop is hunted for, and the crafter asked again.
            if (BeginHunt()) return;
            var needs = _leveRecipes is null ? []
                : _ingredients.Plan(_leveRecipes[index].RecipeId, Crafts(_leveRecipes[index], missing), id => _world.ItemCount(id)).Where(n => n.Missing > 0).ToList();
            Block($"{leve.Name}: {_crafter.Name} stopped with {missing} × {item.Name} still to make." +
                  (needs.Count > 0 ? " Short of " + string.Join(", ", needs.Select(n => $"{n.Missing} × {n.Name}")) + "." : string.Empty) +
                  (Unhad(Materials(leve, _leveRecipes, Short), _goal!.Spend) is { } unhad ? $" It needs {unhad}." : string.Empty) +
                  (Hunter is { Available: false } absent ? $" {absent.Name}, which hunts monster drops, is not loaded or is too old." : string.Empty));
            return;
        }

        if (!_crafter.Available)
        {
            Block($"{leve.Name}: {missing} × {item.Name} to make and {_crafter.Name} is not installed.");
            return;
        }
        if (_leveRecipes is null || index >= _leveRecipes.Count)
        {
            Block($"{leve.Name}: no recipe this class can make for {item.Name}.");
            return;
        }
        if (BeginBuying()) return;
        if (!SafeToCraft()) return;
        if (!_crafter.CraftItem(_leveRecipes[index].RecipeId, Crafts(_leveRecipes[index], missing)))
        {
            Block($"{leve.Name}: {_crafter.Name} would not take the craft for {item.Name}.");
            return;
        }
        _askedItem = item.ItemId;
        _lastAction = now;
        StatusLine = $"{leve.Name}: asked {_crafter.Name} for {missing} × {item.Name}";
        _log($"{StatusLine} (recipe {_leveRecipes[index].RecipeId}, {_world.ItemCount(item.ItemId)} in the bags).");
    }

    /// <summary>
    /// Nobody fights for a character kneeling at the crafting log: a monster ended a craft where a hunt
    /// had left the character (2026-12-26). Out in the field the nearest attuned aetheryte is teleported
    /// to first; in a zone with none, the one for wherever the leve goes next.
    /// </summary>
    private bool SafeToCraft()
    {
        var leve = _leve!;
        if (_world.IsTravelBusy || !_world.IsReady) return false;
        if (_world.InSanctuary) return true;
        if (_world.InCombat)
        {
            StatusLine = $"{leve.Name}: waiting for the fight to end before crafting";
            return false;
        }

        var (zone, spot) = InJournal ? (leve.Client.TerritoryId, leve.Client.Position) : (leve.Levemete!.TerritoryId, leve.Levemete.Position);
        var aetheryte = _world.NearestAttunedAetheryte(_world.TerritoryId, _world.PlayerPosition, float.MaxValue)
                        ?? _world.RouteTo(zone, spot)?.AetheryteId;
        if (aetheryte is null || (_teleports >= MaxTeleports && _world.UtcNow - _lastAction >= TeleportGap))
        {
            _log($"{leve.Name}: no aetheryte could be teleported to — crafting here.");
            return true;
        }
        StatusLine = $"{leve.Name}: teleporting to an aetheryte to craft";
        if (_teleports < MaxTeleports && Paced(TeleportGap))
        {
            if (_teleports++ == 0) _log($"{leve.Name}: out in the field — teleporting to the nearest aetheryte to craft.");
            _world.Teleport(aetheryte.Value);
        }
        return false;
    }

    /// <summary>The crafter counts crafts, and one can make several: nine potions are three crafts.</summary>
    private static int Crafts(RecipeOption recipe, int items) => (items + recipe.Yield - 1) / recipe.Yield;

    /// <summary>What an item list is short of, down to the bottom of its recipes, that nobody sells for gil.</summary>
    private IReadOnlyList<LeveMaterial> Materials(CraftLeveInfo leve, IReadOnlyList<RecipeOption>? recipes, Func<LeveItem, int> missing)
    {
        if (recipes is null) return [];
        var sets = CrafterSets();
        return LeveDrops.Short(leve.Items.Take(recipes.Count).Select((item, i) => (recipes[i], missing(item))),
                _ingredients, _recipes, o => CanMake(o, sets), id => _world.ItemCount(id));
    }

    private HashSet<uint> CrafterSets() => _world.Gearsets().Select(g => g.ClassJobId).ToHashSet();

    /// <summary>The character has the class, a gearset for it and the level.</summary>
    private bool CanMake(RecipeOption o, HashSet<uint> sets)
        => sets.Contains((uint)o.CraftType + FirstCrafter) && _state.JobLevel((uint)o.CraftType + FirstCrafter) >= o.Level;

    /// <summary>
    /// Why the run would pass a leve over, for one of it with what is in the bags: a class that does not meet its
    /// requirements, or a material that cannot be had. Null when it would not.
    /// </summary>
    public string? Unmet(CraftLeveInfo leve, LeveCurrency spend = LeveCurrency.None)
    {
        var recipes = LevePicker.RecipesFor(leve, _state.JobLevel(leve.ClassJobId), _recipes);
        if (Unmet(leve, recipes, 1) is { } unmet) return unmet;
        var materials = Materials(leve, recipes, i => Math.Max(0, i.Count * leve.HandIns - _world.ItemCount(i.ItemId)));
        return (Unhad(materials, spend) ?? Unaffordable(ToBuy(materials, spend), spend)) is { } why ? $"it needs {why}" : null;
    }

    private string? Unmet(CraftLeveInfo leve, IReadOnlyList<RecipeOption>? recipes, int runs)
        => Uncraftable(Materials(leve, recipes, i => Math.Max(0, i.Count * leve.HandIns * runs - _world.ItemCount(i.ItemId))));

    private void SayUnmet(string message)
    {
        _log(message);
        Warn?.Invoke(message);
    }

    /// <summary>
    /// The first of them that is only ever crafted, by a class the character has not got far enough
    /// (Lanolin takes an Alchemist), as that class not meeting the requirements; null when there is none.
    /// </summary>
    private string? Uncraftable(IReadOnlyList<LeveMaterial> materials)
    {
        var sets = CrafterSets();
        foreach (var material in materials)
        {
            var options = _recipes.OptionsFor(material.ItemId);
            if (options.Count == 0 || options.Any(o => CanMake(o, sets))) continue;
            if (Hunter is { Available: true } hunter && hunter.IsDrop(material.ItemId)) continue;
            if (IsFish(material.ItemId) || _travel.OwnGatherer?.CanGather(material.ItemId) == true) continue;
            var by = options.MinBy(o => o.Level)!;
            var level = _state.JobLevel((uint)by.CraftType + FirstCrafter);
            var name = _catalog.Jobs.FirstOrDefault(j => j.CraftType == by.CraftType)?.Name ?? by.JobName;
            return level >= by.Level ? $"{name} {level} does not meet the requirements — no gearset is saved for it, and {material.Name} takes one"
                : level > 0 ? $"{name} {level} does not meet the requirements — {material.Name} takes level {by.Level}"
                : $"{name} does not meet the requirements — {material.Name} takes level {by.Level} and the class is not taken up";
        }
        return null;
    }

    /// <summary>The fish among them Demeter cannot catch, and why; null when it can catch them all, or is not there to ask.</summary>
    private string? Uncatchable(IReadOnlyList<LeveMaterial> materials)
        => _travel.OwnGatherer is { Enabled: true } fisher
            ? materials.Where(m => IsFish(m.ItemId) && !fisher.CanGather(m.ItemId))
                .Select(m => $"{m.Name}, and Demeter cannot catch it: {fisher.WhyNot(m.ItemId)}").FirstOrDefault()
            : null;

    /// <summary>
    /// The first of them this character cannot get, and why; null when every one can be had. Not weighed: what it costs.
    /// </summary>
    private string? Unhad(IReadOnlyList<LeveMaterial> materials, LeveCurrency spend)
        => Unhuntable(Drops(materials).Where(d => Seller(d.ItemId, spend) is null).ToList()) is { } drop
            ? drop.Why + (Unsold(drop.Item.ItemId, spend) is { } unsold ? $"; buying it {unsold}" : string.Empty)
            : Uncatchable(materials) ?? Unobtainable(materials, spend);

    /// <summary>
    /// The first of them nothing here can get: not crafted by anyone, neither gathered nor dropped as far as
    /// Demeter and Orion know (Pudding Flesh, 2026-12-27: the leve was taken on and stopped the run), and not
    /// for sale to this character. Null when there is none, or when one of the two is not there to ask.
    /// </summary>
    private string? Unobtainable(IReadOnlyList<LeveMaterial> materials, LeveCurrency spend)
        => NotFound(materials).Where(m => Seller(m.ItemId, spend) is null)
            .Select(m => $"{m.Name}, which {Unsold(m.ItemId, spend) ?? $"no gil vendor sells and neither Demeter nor {Hunter!.Name} knows how to get"}").FirstOrDefault();

    /// <summary>Those nobody crafts, gathers or hunts, as far as Demeter and Orion know. Empty without both to ask.</summary>
    private IEnumerable<LeveMaterial> NotFound(IReadOnlyList<LeveMaterial> materials)
        => Hunter is { Available: true } hunter && _travel.OwnGatherer is { Enabled: true } gatherer
            ? materials.Where(m => _recipes.OptionsFor(m.ItemId).Count == 0 && !hunter.IsDrop(m.ItemId) && !gatherer.CanGather(m.ItemId)
                                   && gatherer.WaitFor(m.ItemId, _world.UtcNow) is null) // a timed node's item: "no" until it is up
            : [];

    /// <summary>Who sells a material to this character for a currency it may spend; null for nobody.</summary>
    private (MaterialBuyer Buyer, ShopOffer Offer)? Seller(uint itemId, LeveCurrency spend)
    {
        foreach (var buyer in Buyers)
            if (spend.HasFlag(buyer.Shop.Currency) && buyer.Shop.Offer(itemId) is { } offer && buyer.Shop.WhyNot(offer) is null)
                return (buyer, offer);
        return null;
    }

    /// <summary>Why no shop that has the material sells it to this character, to follow "which"; null when no shop has it.</summary>
    private string? Unsold(uint itemId, LeveCurrency spend)
    {
        var shops = Buyers.Where(b => b.Shop.Offer(itemId) is not null).Select(b => b.Shop).ToList();
        if (shops.Count == 0) return null;
        return shops.FirstOrDefault(s => spend.HasFlag(s.Currency)) is { } allowed ? allowed.WhyNot(allowed.Offer(itemId)!)
            : $"takes {string.Join(" or ", shops.Select(s => s.Currency switch
            {
                LeveCurrency.Seals => "company seals",
                LeveCurrency.Scrips => "scrips",
                _ => "bicolor gemstones",
            }))}, and spending those is switched off";
    }

    /// <summary>
    /// What is bought: a material had no other way, and a monster drop this character cannot hunt now. One it can
    /// hunt is hunted, whatever may be spent.
    /// </summary>
    private IReadOnlyList<LeveMaterial> ToBuy(IReadOnlyList<LeveMaterial> materials, LeveCurrency spend)
        => spend == LeveCurrency.None ? []
            : NotFound(materials).Concat(Drops(materials).Where(d => Hunter!.WhyNot(d.ItemId).Length > 0))
                .Where(m => Seller(m.ItemId, spend) is not null).ToList();

    /// <summary>What they cost that is not held; null when it can all be paid for.</summary>
    private string? Unaffordable(IReadOnlyList<LeveMaterial> materials, LeveCurrency spend)
    {
        foreach (var purse in materials.Select(m => (Material: m, Sale: Seller(m.ItemId, spend)!.Value)).GroupBy(x => x.Sale.Offer.MoneyItem))
        {
            var (buyer, offer) = purse.First().Sale;
            var cost = purse.Sum(x => (x.Material.Needed - _world.ItemCount(x.Material.ItemId)) * x.Sale.Offer.Cost);
            if (cost > buyer.Shop.Held(offer))
                return $"{string.Join(", ", purse.Select(x => x.Material.Name))}, which costs {cost:N0} {offer.Money}, and {buyer.Shop.Held(offer):N0} are held";
        }
        return null;
    }

    /// <summary>Off to the shop for what the leve in hand is short of. False when there is nothing to buy; true also when it stopped the run.</summary>
    private bool BeginBuying()
    {
        var spend = _goal!.Spend;
        var wanted = ToBuy(Materials(_leve!, _leveRecipes, Short), spend);
        if (wanted.Count == 0) return false;
        if (Unaffordable(wanted, spend) is { } why)
        {
            Block($"{_leve!.Name}: needs {why}.");
            return true;
        }
        var (buyer, offer) = Seller(wanted[0].ItemId, spend)!.Value;
        Enter(LeveRunState.Buy);
        _log($"{_leve!.Name}: buying {wanted[0].Needed - _world.ItemCount(offer.ItemId)} × {offer.Name} with {offer.Money} ({buyer.Shop.Held(offer):N0} held).");
        _buyer = buyer;
        buyer.Begin(offer, wanted[0].Needed);
        return true;
    }

    private void TickBuy()
    {
        if (StopsHere()) return;
        _buyer!.Tick();
        StatusLine = $"{_leve!.Name}: {_buyer.Status}";
        if (_buyer.Busy) return;
        if (_buyer.Failure.Length > 0) Block($"{_leve.Name}: {_buyer.Failure}. Start again to go on with the leve.");
        else Enter(LeveRunState.Craft);   // the next of them, or the craft
    }

    /// <summary>The monster drops among them, which the gatherer cannot fetch. Empty without a hunter.</summary>
    private IReadOnlyList<LeveMaterial> Drops(IReadOnlyList<LeveMaterial> materials)
    {
        if (Hunter is not { Available: true } hunter) return [];
        return materials
            .Where(m => hunter.IsDrop(m.ItemId) && _travel.OwnGatherer?.CanGather(m.ItemId) != true)
            .ToList();
    }

    /// <summary>Carpenter's ClassJob row; the crafters follow it in CraftType order.</summary>
    private const uint FirstCrafter = 8;

    /// <summary>The first of the drops that cannot be hunted now, and why; null when all can.</summary>
    private (LeveMaterial Item, string Why)? Unhuntable(IReadOnlyList<LeveMaterial> drops)
    {
        foreach (var drop in drops)
            if (Hunter!.WhyNot(drop.ItemId) is { Length: > 0 } why)
                return (drop, $"{drop.Name}, and {Hunter.Name} cannot hunt it: {why}");
        return null;
    }

    /// <summary>Off hunting for what the leve in hand is short of. False when no monster drop is; true also when it stopped the run.</summary>
    private bool BeginHunt()
    {
        var leve = _leve!;
        var drops = Drops(Materials(leve, _leveRecipes, Short));
        if (drops.Count == 0) return false;
        if (Unhuntable(drops) is { } why)
        {
            Block($"{leve.Name}: needs {why.Why}.");
            return true;
        }
        _askedItem = 0;
        Enter(LeveRunState.Hunt);
        _drop = drops[0];
        _huntAsked = false;
        return true;
    }

    private void TickHunt()
    {
        if (StopsHere()) return;
        var leve = _leve!;
        var hunter = Hunter!;
        var now = _world.UtcNow;
        var wanted = _drop!;
        var held = _world.ItemCount(wanted.ItemId);
        if (!_huntAsked)
        {
            StatusLine = $"{leve.Name}: about to hunt for {wanted.Name}";
            // The crafting log closing; and in a fight the game refuses the hunter its change of class.
            if (_world.IsOccupied || _world.InCombat || now - _phaseStart < CraftSettle) return;
            if (hunter.Start(wanted.ItemId, wanted.Needed) is { Length: > 0 } refused)
            {
                Block($"{leve.Name}: {hunter.Name} would not hunt for {wanted.Name} — {refused}.");
                return;
            }
            _huntAsked = true;
            _huntHeld = held;
            _lastAction = now;
            _log($"{leve.Name}: {hunter.Name} is hunting for {wanted.Needed - held} × {wanted.Name}.");
            return;
        }

        if (held > _huntHeld) { _huntHeld = held; _lastAction = now; }
        if (hunter.IsHunting)
        {
            StatusLine = $"{leve.Name}: {hunter.Name} is hunting for {wanted.Name} ({held}/{wanted.Needed}) — {hunter.Status}";
            if (now - _lastAction > HuntStall)
                Block($"{leve.Name}: {hunter.Name} brought in no {wanted.Name} for {HuntStall.TotalMinutes:F0} minutes.");
            return;
        }
        _huntAsked = false;
        if (held < wanted.Needed)
        {
            Block($"{leve.Name}: {hunter.Name} stopped with {wanted.Needed - held} × {wanted.Name} still to hunt — {hunter.Status}. Start again to go on with the leve.");
            return;
        }
        _log($"{leve.Name}: {hunter.Name} brought in the {wanted.Name} ({held} in the bags).");
        if (!BeginHunt()) Enter(LeveRunState.Craft);   // the next drop, or the craft
    }

    /// <summary>Call off whoever is making the items, or catching them.</summary>
    private void StopMaking()
    {
        if (_askedItem != 0 && _leve is { Fished: true }) _travel.OwnGatherer?.Stop();
        else if (_askedItem != 0 && _crafter.IsCrafting) _crafter.StopCrafting();
        _askedItem = 0;
    }

    private void StopHunting()
    {
        if (_huntAsked) Hunter?.Stop();
        _huntAsked = false;
        _buyer?.Cancel();
        _buyer = null;
    }

    private void TickJob()
    {
        if (StopsHere()) return;
        var leve = _take!;
        if (_world.CurrentClassJob == leve.ClassJobId)
        {
            if (ShopsNext)
            {
                _shopped = true;
                Enter(LeveRunState.Gear);
                Shopper!.Begin(leve.ClassJobId, _state.JobLevel(leve.ClassJobId), _goal!.GilToKeep, _goal.SellOldTools);
                return;
            }
            Enter(InJournal && !RewardWaiting ? AfterTaken : LeveRunState.ToLevemete);
            return;
        }

        var jobName = _catalog.Jobs.Concat(_catalog.GatherJobs).FirstOrDefault(j => j.ClassJobId == leve.ClassJobId)?.Name ?? "the leve's class";
        if (_world.Gearsets().FirstOrDefault(g => g.ClassJobId == leve.ClassJobId) is not { } set)
        {
            Block($"{leve.Name}: no gearset for {jobName} to change to.");
            return;
        }
        StatusLine = $"{leve.Name}: changing to {jobName}";
        if (_world.UtcNow - _lastAction > MenuGap)
        {
            _world.EquipGearset(set.Id);
            _lastAction = _world.UtcNow;
        }
        if (_world.UtcNow - _phaseStart > JobStall)
            Fault($"{leve.Name}: could not change to {jobName}.");
    }

    private void TickGear()
    {
        if (StopsHere()) return;
        Shopper!.Tick();
        StatusLine = $"{_take!.Name}: {Shopper.Status}";
        if (!Shopper.Busy) Enter(_takeFirst ? LeveRunState.ToLevemete : LeveRunState.Craft);
    }

    private void TickToLevemete()
    {
        if (StopsHere()) return;
        var levemete = _take!.Levemete!;
        if (Arrived(levemete.TerritoryId, levemete.Position, levemete.Name))
            Enter(RewardWaiting ? LeveRunState.Collect : LeveRunState.Accept);
    }

    private void TickToClient()
    {
        if (StopsHere()) return;
        var client = _leve!.Client;
        if (Arrived(client.TerritoryId, client.Position, client.Name))
            Enter(LeveRunState.HandIn);
    }

    private bool Arrived(uint territory, Vector3 position, string who)
    {
        if (_world.TerritoryId == territory
            && Vector3.Distance(_world.PlayerPosition, position) <= StepExecutor.DefaultStopDistance + StepExecutor.ArrivalSlack)
        {
            _travel.Cancel();
            return true;
        }

        if (_travel.Status != StepStatus.Running)
        {
            _travel.Begin(new QuestStep
            {
                Kind = StepKind.WalkTo,
                KindName = "WalkTo",
                Position = position,
                TerritoryId = territory,
            });
        }
        StatusLine = $"{_take!.Name}: on the way to {who}";
        if (_travel.Tick() == StepStatus.Failed)
            Fault($"{_take.Name}: could not get to {who} — {_travel.FailReason}");
        return false;
    }

    private void TickAccept()
    {
        var leve = _take!;
        var levemete = leve.Levemete!;
        var now = _world.UtcNow;

        if (InJournal)
        {
            // Taken. Close the list and the menu behind it, then go.
            StatusLine = $"{leve.Name}: taken — leaving {levemete.Name}";
            if (_list.IsLeveListOpen) { if (Paced(MenuGap)) _list.CloseLeveList(); }
            else if (_world.IsAddonVisible("SelectString"))
            {
                if (Paced(MenuGap)) _world.SelectStringIndex(Math.Max(0, _world.SelectStringEntries().Count - 1));
            }
            else if (!_world.IsOccupied) Enter(AfterTaken);
            return;
        }

        if (_misdirected)
        {
            // Not this levemete's leve: out of the list and the menu, then choose again — the
            // catalogue now sends it to the next likeliest levemete.
            StatusLine = $"{leve.Name}: not given out by {levemete.Name} — choosing again";
            if (_list.IsLeveListOpen) { if (Paced(MenuGap)) _list.CloseLeveList(); }
            else if (_world.IsAddonVisible("SelectString"))
            {
                if (Paced(MenuGap)) _world.SelectStringIndex(Math.Max(0, _world.SelectStringEntries().Count - 1));
            }
            else if (!_world.IsOccupied) Next();
            return;
        }

        if (now - _phaseStart > AcceptStall)
        {
            Fault($"{leve.Name}: could not take the leve from {levemete.Name}.");
            return;
        }

        StatusLine = $"{leve.Name}: taking the leve from {levemete.Name}";
        if (_list.IsLeveListOpen)
        {
            // A yes/no while the list is up is the list's own — it asks before a large leve's ten allowances go.
            if (_world.IsAddonVisible("SelectYesno"))
            {
                if (Paced(MenuGap)) _world.SelectYesNo(true);
                return;
            }
            if (!_list.ShowJobTab(leve.ClassJobId, leve.Level))
            {
                _since = default;
                return;
            }
            if (_since == default) _since = now; // on the right tab from here
            var offered = _list.OfferedLeves;
            if (!offered.Contains(leve.LeveId))
            {
                if (now - _since <= OfferWait) return;
                // A levemete shows only some of its gathering leves at a time, and which ones changes:
                // Nahctahr has four for a Botanist and showed two. The best of those shown is taken.
                if (_gather is not null && offered.Count > 0)
                {
                    var spendable = _state.Allowances - _goal!.AllowanceReserve;
                    var shown = LevePicker.PickGather(leve.ClassJobId, _state.JobLevel(leve.ClassJobId),
                        _catalog.GatherLeves.Where(l => offered.Contains(l.LeveId) && l.AllowanceCost <= spendable
                                                        && l.Levemete?.NpcDataId == levemete.NpcDataId), _ => true).Leve;
                    if (shown is not null)
                    {
                        _log($"{levemete.Name} is not offering {leve.Name} just now ({string.Join(", ", offered)} on the list) — taking {shown.Name} (Lv {shown.Level}) instead.");
                        _take = _gather = shown;
                        return;
                    }
                    _log($"{levemete.Name}'s list: {string.Join(", ", offered)}.");
                }
                if (_leve is { Fished: true } && offered.Count > 0)
                {
                    var shown = LevePicker.PickFish(_state.JobLevel(leve.ClassJobId), _state.Allowances - _goal!.AllowanceReserve,
                        _state.JobLevel(leve.ClassJobId) >= _goal.TargetLevel, _catalog.Leves.Where(l => offered.Contains(l.LeveId)), _ => true, WhyNotFish).Pick?.Leve;
                    if (shown is not null)
                    {
                        _log($"{levemete.Name} is not offering {leve.Name} just now ({string.Join(", ", offered)} on the list) — taking {shown.Name} (Lv {shown.Level}) instead.");
                        _take = _leve = shown with { Levemete = levemete };
                        return;
                    }
                    // Its list changes, so nothing is remembered past this run.
                    _notShown.Add(leve.LeveId);
                    _notShown.UnionWith(_catalog.Leves.Where(l => l.Fished && l.Levemete?.NpcDataId == levemete.NpcDataId).Select(l => l.LeveId));
                    _log($"{levemete.Name} is showing no leve whose fish can be caught now ({string.Join(", ", offered)} on the list) — choosing again.");
                    _misdirected = true;
                    return;
                }
                // The sheets do not say who gives a crafting leve out; this list does. Kept, it rules
                // this levemete out for the leve, and the run chooses again.
                if (!Fieldcraft && _catalog.Learn(levemete.NpcDataId, offered))
                {
                    _log($"{levemete.Name} does not give out {leve.Name} ({offered.Count} leve(s) on the list) — choosing again.");
                    _misdirected = true;
                    return;
                }
                Block($"{levemete.Name} is not offering {leve.Name}. Take it by hand and start again, or lower the class's target.");
                return;
            }
            if (!_listLearned)
            {
                _listLearned = true;
                if (!Fieldcraft) _catalog.Learn(levemete.NpcDataId, offered);   // what it does give, kept
            }
            if (!Paced(MenuGap)) return;
            if (_list.SelectedLeve == leve.LeveId) _list.AcceptLeve(leve.LeveId);
            else _list.SelectLeve(leve.LeveId);
            return;
        }

        if (_world.IsAddonVisible("SelectString"))
        {
            var entries = _world.SelectStringEntries();
            var index = MenuIndex(entries, Fieldcraft ? _list.FieldcraftMenuTexts : _list.TradecraftMenuTexts);
            if (index < 0)
            {
                if (now - _phaseStart > OfferWait)
                    Fault($"{levemete.Name}'s menu has no {(Fieldcraft ? "gathering" : "crafting")} leves entry ({string.Join(" / ", entries)}).");
                return;
            }
            if (Paced(MenuGap)) _world.SelectStringIndex(index);
            return;
        }
        if (_world.IsOccupied) return; // mid-conversation; the subtitle box is advanced for us

        if (now - _lastAction > ReinteractGap)
        {
            if (!_world.TryInteractWithDataId(levemete.NpcDataId))
                _log($"{levemete.Name}: not in reach ({levemete.NpcDataId}).");
            _lastAction = now;
        }
    }

    private void TickHandIn()
    {
        var leve = _leve!;
        var client = leve.Client;
        var now = _world.UtcNow;

        if (now - _phaseStart > HandInStall)
        {
            Fault(_world.HandOverRequests is { Count: > 0 } refused
                ? $"{leve.Name}: {client.Name}'s hand-over window would not take {string.Join(", ", refused.Select(r => $"{r.Quantity} × {r.Name}"))}."
                : $"{leve.Name}: the hand-in to {client.Name} stalled.");
            return;
        }
        StatusLine = $"{leve.Name}: handing in to {client.Name}";

        if (_world.IsAddonVisible("JournalResult"))
        {
            if (Paced(MenuGap)) _world.CompleteQuestRewardWindow();
            return;
        }

        if (_world.HandOverRequests is { Count: > 0 } wanted)
        {
            if (_since == default) _since = now;
            if (!_world.CanSatisfyHandOver)
            {
                if (now - _since > RequestSettle)
                    Block($"{leve.Name}: {client.Name} asks for {string.Join(", ", wanted.Select(w => $"{w.Quantity} × {w.Name}"))}, " +
                          "and the bags do not hold it. Close the window, make the rest, and start again.");
                return;
            }
            if (now - _since < OthersFillFirst) return;
            if (Paced(HandOverGap) && _world.CompleteHandOverWindow())
                _phaseStart = now; // one hand-in through; the next gets its own clock
            return;
        }
        _since = default;

        if (_world.ConfirmTradeDialog()) { _lastAction = now; return; }
        if (_world.IsAddonVisible("SelectYesno"))
        {
            // The only questions this conversation asks are about the hand-in we came to make.
            if (Paced(MenuGap))
            {
                _log($"{leve.Name}: answering yes to \"{_world.YesNoPrompt()}\".");
                _world.SelectYesNo(true);
            }
            return;
        }

        // A client holding more than one of our leves asks which.
        if (_world.SelectIconStringEntries() is { Count: > 0 } offered)
        {
            var index = -1;
            for (var i = 0; i < offered.Count && index < 0; i++)
                if (string.Equals(offered[i].Trim(), leve.Name.Trim(), StringComparison.Ordinal)) index = i;
            if (index < 0) return; // the stall clock names it
            if (Paced(MenuGap)) _world.SelectIconStringIndex(index);
            return;
        }

        if (_world.IsAddonVisible("SelectString"))
        {
            // With the leve still in the journal this is "hand in again?" — first entry, yes. With it
            // gone, the last entry leaves.
            if (Paced(MenuGap))
                _world.SelectStringIndex(InJournal ? 0 : Math.Max(0, _world.SelectStringEntries().Count - 1));
            return;
        }
        if (_world.IsOccupied) { _freeSince = default; return; }

        if (!InJournal)
        {
            // Gone from the journal and nothing on screen — but the reward window can open a beat
            // after the last hand-over, so the character has to stay free a moment first.
            if (_freeSince == default) _freeSince = now;
            if (now - _freeSince >= DoneSettle) RunDone();
            return;
        }
        if (now - _lastAction > ReinteractGap)
        {
            if (!_world.TryInteractWithDataId(client.NpcDataId))
                _log($"{client.Name}: not in reach ({client.NpcDataId}).");
            _lastAction = now;
        }
    }

    /// <summary>
    /// A gathering leve taken: the step executor goes to where it starts, initiates it and has the
    /// gatherer work its nodes until the game counts it complete.
    /// </summary>
    private void TickField()
    {
        var leve = _gather!;
        if (!_fieldBegun)
        {
            if (StopsHere()) return;
            _fieldBegun = true;
            _travel.BeginLeve(leve.Run);
        }
        StatusLine = $"{leve.Name}: {_travel.Status switch { StepStatus.Running => "out at the leve", _ => "finishing" }}";
        switch (_travel.Tick())
        {
            case StepStatus.Failed:
                Fault($"{leve.Name}: {_travel.FailReason}");
                return;
            case StepStatus.Done:
                _runsLeft--;
                _completed++;
                _log($"{leve.Name}: complete ({_state.Allowances} allowance(s) left).");
                Enter(LeveRunState.Return);
                return;
        }
    }

    /// <summary>
    /// The game offers a lift back to the levemete a moment after a leve completes; it is where the
    /// next one is taken, so it is taken. No offer, and the run carries on from where it stands.
    /// </summary>
    private void TickReturn()
    {
        var leve = _gather!;
        var now = _world.UtcNow;
        if (_since == default && _world.IsAddonVisible("SelectYesno"))
        {
            if (!Paced(MenuGap)) return;
            _log($"{leve.Name}: answering yes to \"{_world.YesNoPrompt()}\".");
            _world.SelectYesNo(true);
            _since = now;
            return;
        }
        if (_since != default)
        {
            StatusLine = $"{leve.Name}: back to {leve.Levemete!.Name}";
            if (now - _since < ReturnLiftMin || (_world.IsOccupied && now - _since < ReturnLiftMax)) return;
        }
        else
        {
            StatusLine = $"{leve.Name}: complete";
            if (now - _phaseStart < ReturnOffer) return;
        }
        if (RewardWaiting) Enter(LeveRunState.ToLevemete);
        else GatherDone();
    }

    /// <summary>
    /// A gathering leve done in the field whose reward is not collected yet: it stays in the journal,
    /// at the last of its steps, until the levemete is asked for it.
    /// </summary>
    private bool RewardWaiting => _gather is not null && InJournal
                                  && _world.LeveInJournal(_gather.LeveId) is { Sequence: StepExecutor.LeveGathered };

    /// <summary>The finished leve's reward, from the levemete's "Collect Reward." entry.</summary>
    private void TickCollect()
    {
        var leve = _gather!;
        var levemete = leve.Levemete!;
        var now = _world.UtcNow;
        if (now - _phaseStart > HandInStall)
        {
            Fault($"{leve.Name}: could not collect the reward from {levemete.Name}.");
            return;
        }
        StatusLine = $"{leve.Name}: collecting the reward from {levemete.Name}";

        if (_world.IsAddonVisible("JournalResult"))
        {
            if (Paced(MenuGap)) _world.CompleteQuestRewardWindow();
            return;
        }
        if (_list.IsLeveListOpen) { if (Paced(MenuGap)) _list.CloseLeveList(); return; }
        // More than one finished leve: the levemete asks which.
        if (_world.SelectIconStringEntries() is { Count: > 0 } offered)
        {
            var which = offered.ToList().FindIndex(o => string.Equals(o.Trim(), leve.Name.Trim(), StringComparison.Ordinal));
            if (which >= 0 && Paced(MenuGap)) _world.SelectIconStringIndex(which);
            return;
        }
        if (_world.IsAddonVisible("SelectString"))
        {
            var entries = _world.SelectStringEntries();
            if (entries.Count == 0) return;            // the window is up a moment before its entries
            if (_since == default) _since = now;
            var index = InJournal ? MenuIndex(entries, _list.RewardMenuTexts) : entries.Count - 1;   // collected: the last entry leaves
            if (index < 0)
            {
                if (now - _since > OfferWait)
                    Fault($"{levemete.Name}'s menu has no entry for collecting {leve.Name}'s reward ({string.Join(" / ", entries)}).");
                return;
            }
            if (Paced(MenuGap)) _world.SelectStringIndex(index);
            return;
        }
        if (_world.IsOccupied) { _freeSince = default; return; }

        if (!InJournal)
        {
            if (_freeSince == default) _freeSince = now;
            if (now - _freeSince < DoneSettle) return;
            _log($"{leve.Name}: reward collected from {levemete.Name}.");
            GatherDone();
            return;
        }
        if (now - _lastAction > ReinteractGap)
        {
            if (!_world.TryInteractWithDataId(levemete.NpcDataId))
                _log($"{levemete.Name}: not in reach ({levemete.NpcDataId}).");
            _lastAction = now;
        }
    }

    private void GatherDone()
    {
        var leve = _gather!;
        if (_goal!.OneLeveOnly) Finish($"{leve.Name} complete — test run finished.");
        else if (StopAfterLeve) Finish($"{leve.Name} complete — stopped after the leve, as asked.");
        else Next();
    }

    private void RunDone()
    {
        var goal = _goal!;
        var leve = _leve!;
        _runsLeft--;
        _completed++;
        _log($"{leve.Name}: handed in to {leve.Client.Name} ({_state.Allowances} allowance(s) left).");

        if (goal.OneLeveOnly)
        {
            Finish($"{leve.Name} handed in — test run finished.");
            return;
        }
        if (StopAfterLeve)
        {
            Finish($"{leve.Name} handed in — stopped after the leve, as asked.");
            return;
        }
        // A level gained can open a better leve, so the same one is only repeated on the level it was chosen at.
        if (_runsLeft > 0 && _state.JobLevel(leve.ClassJobId) == _pickLevel) Enter(LeveRunState.Craft);
        else Next();
    }

    /// <summary>The menu entry that matches one of the wanted texts, digits ignored; -1 for none.</summary>
    internal static int MenuIndex(IReadOnlyList<string> entries, IReadOnlyList<string> wanted)
    {
        for (var i = 0; i < entries.Count; i++)
        {
            var entry = Plain(entries[i]);
            if (wanted.Any(w => string.Equals(entry, Plain(w), StringComparison.OrdinalIgnoreCase)))
                return i;
        }
        return -1;

        static string Plain(string text) => new string(text.Where(c => !char.IsDigit(c)).ToArray()).Trim();
    }

    /// <summary>True when enough time has passed since the last click; the click is then this one.</summary>
    private bool Paced(TimeSpan gap)
    {
        if (_world.UtcNow - _lastAction < gap) return false;
        _lastAction = _world.UtcNow;
        return true;
    }

    /// <summary>
    /// With a stop asked for, between phases: true when this tick goes no further — stopped, or
    /// holding for the character to come free. A leve already taken stays in the journal, and the
    /// next start finishes it.
    /// </summary>
    private bool StopsHere()
    {
        if (StopRequest is not { Requested: true } stop)
            return false;
        if (stop.At(_world.InDuty, _world.InCombat, _world.IsOccupied, _world.UtcNow) == StopVerdict.Hold)
        {
            StatusLine = "Leves: stopping once the character is free, as another plugin asked.";
            return true;
        }
        Stop();
        StatusLine = "Leves: stopped — another plugin asked. Start picks up any leve left in the journal.";
        _log(StatusLine);
        return true;
    }

    private void Enter(LeveRunState state)
    {
        State = state;
        _phaseStart = _world.UtcNow;
        _lastAction = default;
        _since = default;
        _freeSince = default;
        _fieldBegun = false;
        _listLearned = false;
        _misdirected = false;
        _teleports = 0;
    }

    private void Finish(string line)
    {
        _travel.Cancel();
        State = LeveRunState.Done;
        StatusLine = line;
        _log(line);
    }

    /// <summary>A deliberate stop — not an error. The reason is meant to be shown to the player.</summary>
    private void Block(string reason)
    {
        _travel.Cancel();
        StopMaking();
        StopHunting();
        State = LeveRunState.Blocked;
        StatusLine = reason;
        _log($"Stopped: {reason}");
    }

    private void Fault(string reason)
    {
        _travel.Cancel();
        StopMaking();
        StopHunting();
        State = LeveRunState.Faulted;
        StatusLine = reason;
        _log($"FAULT: {reason}");
    }
}
