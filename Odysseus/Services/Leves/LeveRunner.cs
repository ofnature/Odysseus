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
public sealed record LevelingGoal(IReadOnlyList<uint> Jobs, int TargetLevel, int AllowanceReserve, bool HighQuality,
    bool OneLeveOnly = false, bool KeepGoing = false);

public enum LeveRunState
{
    Idle,
    /// <summary>Waiting on the crafter to make what the leve asks for.</summary>
    Craft,
    /// <summary>Changing to the leve's class.</summary>
    Job,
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

    /// <summary>Between asking the crafter and it reporting busy; also how long it may sit idle and short.</summary>
    private static readonly TimeSpan CraftSettle = TimeSpan.FromSeconds(3);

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
    private int _runsLeft;
    private int _pickLevel;
    private int _completed;
    private uint _askedItem;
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
        _goal = goal;
        _completed = 0;
        Next();
        return true;
    }

    public void Stop()
    {
        _travel.Cancel();
        if (_askedItem != 0 && _crafter.IsCrafting) _crafter.StopCrafting();
        _askedItem = 0;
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
                case LeveRunState.Job: TickJob(); break;
                case LeveRunState.ToLevemete: TickToLevemete(); break;
                case LeveRunState.Accept: TickAccept(); break;
                case LeveRunState.ToClient: TickToClient(); break;
                case LeveRunState.HandIn: TickHandIn(); break;
                case LeveRunState.Field: TickField(); break;
                case LeveRunState.Return: TickReturn(); break;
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
        var left = _catalog.Leves.FirstOrDefault(l => accepted.Contains(l.LeveId) && goal.Jobs.Contains(l.ClassJobId));
        if (left is not null)
        {
            var level = _state.JobLevel(left.ClassJobId);
            Take(left, LevePicker.RecipesFor(left, level, _recipes), 1, level);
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

            var result = LevePicker.Pick(
                new LevePickRequest(jobId, job.CraftType, level, _state.ExpToNextLevel(jobId), spendable, goal.HighQuality, forGil),
                _catalog.Leves, _state.IsUnlocked, _recipes);
            if (result.Pick is not { } pick)
            {
                refusal ??= $"{job.Name}: {result.Reason}";
                continue;
            }

            Take(pick.Leve, pick.Recipes, goal.OneLeveOnly ? 1 : pick.Runs, level);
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
        Enter(LeveRunState.Job);
    }

    private void Take(CraftLeveInfo leve, IReadOnlyList<RecipeOption>? recipes, int runs, int level)
    {
        _take = _leve = leve;
        _gather = null;
        _leveRecipes = recipes;
        _runsLeft = runs;
        _pickLevel = level;
        Enter(LeveRunState.Craft);
    }

    private bool InJournal => _state.Accepted.Contains(_take!.LeveId);

    /// <summary>Where a leve taken goes next: a crafting leve to its client, a gathering leve out to where it starts.</summary>
    private LeveRunState AfterTaken => _gather is not null ? LeveRunState.Field : LeveRunState.ToClient;

    /// <summary>How many of an item the runs still to do take, less what the bags hold.</summary>
    private int Short(LeveItem item)
        => Math.Max(0, item.Count * _leve!.HandIns * _runsLeft - _world.ItemCount(item.ItemId));

    private void TickCraft()
    {
        if (StopsHere()) return;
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
            var needs = _leveRecipes is null ? []
                : _ingredients.Plan(_leveRecipes[index].RecipeId, missing, id => _world.ItemCount(id)).Where(n => n.Missing > 0).ToList();
            Block($"{leve.Name}: {_crafter.Name} stopped with {missing} × {item.Name} still to make." +
                  (needs.Count > 0 ? " Short of " + string.Join(", ", needs.Select(n => $"{n.Missing} × {n.Name}")) + "." : string.Empty));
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
        if (!_crafter.CraftItem(_leveRecipes[index].RecipeId, missing))
        {
            Block($"{leve.Name}: {_crafter.Name} would not take the craft for {item.Name}.");
            return;
        }
        _askedItem = item.ItemId;
        _lastAction = now;
        StatusLine = $"{leve.Name}: asked {_crafter.Name} for {missing} × {item.Name}";
        _log($"{StatusLine} (recipe {_leveRecipes[index].RecipeId}, {_world.ItemCount(item.ItemId)} in the bags).");
    }

    private void TickJob()
    {
        if (StopsHere()) return;
        var leve = _take!;
        if (_world.CurrentClassJob == leve.ClassJobId)
        {
            Enter(InJournal ? AfterTaken : LeveRunState.ToLevemete);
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

    private void TickToLevemete()
    {
        if (StopsHere()) return;
        var levemete = _take!.Levemete!;
        if (Arrived(levemete.TerritoryId, levemete.Position, levemete.Name))
            Enter(LeveRunState.Accept);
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
                // The sheets do not say who gives a crafting leve out; this list does. Kept, it rules
                // this levemete out for the leve, and the run chooses again.
                if (_gather is null && _catalog.Learn(levemete.NpcDataId, offered))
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
                _catalog.Learn(levemete.NpcDataId, offered);   // what it does give, kept
            }
            if (!Paced(MenuGap)) return;
            if (_list.SelectedLeve == leve.LeveId) _list.AcceptLeve(leve.LeveId);
            else _list.SelectLeve(leve.LeveId);
            return;
        }

        if (_world.IsAddonVisible("SelectString"))
        {
            var entries = _world.SelectStringEntries();
            var index = MenuIndex(entries, _gather is not null ? _list.FieldcraftMenuTexts : _list.TradecraftMenuTexts);
            if (index < 0)
            {
                if (now - _phaseStart > OfferWait)
                    Fault($"{levemete.Name}'s menu has no {(_gather is not null ? "gathering" : "crafting")} leves entry ({string.Join(" / ", entries)}).");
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
            Fault($"{leve.Name}: the hand-in to {client.Name} stalled.");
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
        if (_askedItem != 0 && _crafter.IsCrafting) _crafter.StopCrafting();
        _askedItem = 0;
        State = LeveRunState.Blocked;
        StatusLine = reason;
        _log($"Stopped: {reason}");
    }

    private void Fault(string reason)
    {
        _travel.Cancel();
        if (_askedItem != 0 && _crafter.IsCrafting) _crafter.StopCrafting();
        _askedItem = 0;
        State = LeveRunState.Faulted;
        StatusLine = reason;
        _log($"FAULT: {reason}");
    }
}
