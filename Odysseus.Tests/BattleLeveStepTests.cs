using System.Numerics;
using Odysseus.Services.Leves;
using Odysseus.Services.Paths;
using Odysseus.Services.Run;

namespace Odysseus.Tests;

/// <summary>The trial leve a levemete unlock quest asks for, run in place of its "Complete the Trial Levequest" note.</summary>
public class BattleLeveStepTests
{
    private const ushort Quest = 220;                       // Leves of Bentbranch
    private const ushort LeveId = 546;                      // Too Close to Home
    private static readonly Vector3 Start = new(-135.6f, 0.6f, -110.1f);

    private readonly FakeStepWorld _world = new() { ArriveOnMove = true, TerritoryId = 148, PlayerPosition = new Vector3(55, -6, 40) };
    private readonly StepExecutor _executor;

    public BattleLeveStepTests()
    {
        _executor = new StepExecutor(_world);
        _world.LeveJournal[LeveId] = new LeveJournalEntry(0, 0);
    }

    private static QuestStep Note() => new()
    {
        Kind = StepKind.Instruction, KindName = "Instruction", TerritoryId = 148,
        Position = new Vector3(-120, 0, -100), Comment = "Complete the Trial Levequest",
    };

    private const uint Levemete = 1000105;                  // Gontrant
    private static readonly Vector3 LevemeteAt = new(55, -6, 40.8f);

    private void Trial(int rule) => _world.TrialLeves[Quest] = new BattleLeveInfo(LeveId, "Too Close to Home", rule, 148, Start,
        Levemete, 148, LevemeteAt);

    private void Ticks(int n, double seconds = 0.5)
    {
        for (var i = 0; i < n && _executor.Status == StepStatus.Running; i++)
        {
            _executor.Tick();
            _world.Advance(seconds);
        }
    }

    [Fact]
    public void A_kill_trial_leve_is_walked_to_initiated_and_fought_until_it_is_complete()
    {
        Trial(rule: 3);
        _world.LeveTargets.Enqueue(true);
        _world.LeveTargets.Enqueue(true);
        _executor.Begin(Note(), questId: Quest);
        Ticks(40);

        Assert.Equal(StepStatus.Running, _executor.Status);
        Assert.Equal(Start, _world.LastMoveTarget);                     // to where the leve starts, not the note's spot
        var calls = _world.Calls;
        var open = calls.IndexOf($"OpenLeve {LeveId}");
        var initiate = calls.IndexOf("Initiate");
        var difficulty = calls.IndexOf("LeveDifficulty");
        var attack = calls.IndexOf("AttackLeveTarget");
        Assert.True(open >= 0 && open < initiate && initiate < difficulty && difficulty < attack,
            string.Join(" | ", calls));

        _world.CompletedLeves.Add(LeveId);
        Ticks(3);
        Assert.Equal(StepStatus.Done, _executor.Status);
    }

    [Fact]
    public void A_question_raised_by_Initiate_is_answered_yes_and_the_leve_goes_on()
    {
        Trial(rule: 3);
        _executor.Begin(Note(), questId: Quest);
        for (var i = 0; i < 40 && !_world.Calls.Contains("Initiate"); i++) { _executor.Tick(); _world.Advance(0.5); }
        // The home-point warning stands in front of the difficulty window.
        _world.VisibleAddons.Remove("GuildLeveDifficulty");
        _world.VisibleAddons.Add("SelectYesno");
        _world.YesNoPromptText = "Your home point is not set to an aetheryte in this area. Proceed?";
        for (var i = 0; i < 10 && !_world.Calls.Contains("YesNo True"); i++) { _executor.Tick(); _world.Advance(0.5); }
        Assert.Contains("YesNo True", _world.Calls);

        _world.VisibleAddons.Remove("SelectYesno");
        _world.VisibleAddons.Add("GuildLeveDifficulty");
        _world.LeveTargets.Enqueue(true);
        Ticks(20);
        Assert.Contains("LeveDifficulty", _world.Calls);
        Assert.Contains("AttackLeveTarget", _world.Calls);
        Assert.Single(_world.Calls, c => c == "Initiate");                // answered, not pressed again
    }

    [Fact]
    public void With_nothing_marked_in_view_the_run_walks_the_leves_map_locations_in_turn()
    {
        Trial(rule: 8);                                                  // Round: targets wait at each location
        var near = Start + new Vector3(60, 0, 0);
        var far = Start + new Vector3(0, 0, 150);
        _world.LeveMarkerSpots.AddRange([far, near]);
        _executor.Begin(Note(), questId: Quest);
        Ticks(60);

        var moves = _world.Calls.Where(c => c.StartsWith("Log Leve") && c.Contains("going to its location")).ToList();
        Assert.True(moves.Count >= 2, string.Join(" | ", _world.Calls.Where(c => c.StartsWith("Log"))));
        Assert.Contains($"{near.X:F0}", moves[0]);                       // nearest first
        Assert.Contains($"{far.Z:F0}", moves[1]);                        // then on to the next
        Assert.Equal(StepStatus.Running, _executor.Status);
    }

    [Fact]
    public void The_hand_in_takes_the_finished_leves_lift_back_to_the_levemete()
    {
        Trial(rule: 3);
        _world.CompletedLeves.Add(LeveId);
        _world.ArriveOnMove = false;                                     // still on the way when the offer comes
        _world.VisibleAddons.Add("SelectYesno");
        _world.YesNoPromptText = "Return to the levemete at Bentbranch?";
        _executor.Begin(new QuestStep
        {
            Kind = StepKind.CompleteQuest, KindName = "CompleteQuest", DataId = Levemete, Position = LevemeteAt, TerritoryId = 148,
        }, questId: Quest);
        Ticks(6);

        Assert.Single(_world.Calls, c => c == "YesNo True");
    }

    [Fact]
    public void The_hand_in_waits_for_the_lift_back_instead_of_mounting()
    {
        Trial(rule: 3);
        _world.CompletedLeves.Add(LeveId);
        _world.ArriveOnMove = false;
        _world.PlayerPosition = LevemeteAt + new Vector3(0, 0, 200);   // far from the levemete: a trip worth a mount
        _executor.Begin(new QuestStep
        {
            Kind = StepKind.CompleteQuest, KindName = "CompleteQuest", DataId = Levemete, Position = LevemeteAt, TerritoryId = 148,
        }, questId: Quest);
        Ticks(6);                                                        // 3s: the offer has not come yet
        Assert.DoesNotContain("Mount", _world.Calls);
        Assert.DoesNotContain(_world.Calls, c => c.StartsWith("Move"));

        _world.VisibleAddons.Add("SelectYesno");
        _world.YesNoPromptText = "Return to the levemete at Bentbranch?";
        Ticks(4);
        Assert.Single(_world.Calls, c => c == "YesNo True");
        Assert.DoesNotContain("Mount", _world.Calls);                    // nor while the lift is on its way

        _world.VisibleAddons.Remove("SelectYesno");
        _world.PlayerPosition = LevemeteAt + new Vector3(0, 0, 3);       // landed at the levemete
        _world.Spawned.Add(Levemete);
        Ticks(20);
        Assert.DoesNotContain("Mount", _world.Calls);
        Assert.Contains($"Interact {Levemete}", _world.Calls);          // and on with the hand-in, on foot
    }

    [Fact]
    public void A_guide_leve_beckons_its_charge_and_leads_it_toward_the_destination_in_short_legs()
    {
        const uint sylph = 499;
        _world.TrialLeves[Quest] = new BattleLeveInfo(LeveId, "The Transporter", 9, 148, Start, Levemete, 148, LevemeteAt, EscortBaseId: sylph);
        var destination = Start + new Vector3(100, 0, 0);
        _world.LeveMarkerSpots.AddRange([Start, destination]);
        _world.Spawned.Add(sylph);
        _executor.Begin(Note(), questId: Quest);
        for (var i = 0; i < 40 && !_world.Calls.Contains("LeveDifficulty"); i++) { _executor.Tick(); _world.Advance(0.5); }

        // The charge stands with the character and follows: keep it beside them after every leg.
        for (var i = 0; i < 40 && _executor.Status == StepStatus.Running; i++)
        {
            _world.Positions[sylph] = _world.PlayerPosition;
            _executor.Tick();
            _world.Advance(0.5);
        }

        Assert.True(_world.Calls.Count(c => c == "Chat /beckon") >= 3, "beckoned after every leg");
        Assert.Contains(_world.Calls, c => c.Contains("leading to") && c.Contains($"{destination.X:F0}"));   // the far circle, not the start
        var progress = _world.PlayerPosition.X - Start.X;
        Assert.True(progress > 15 && progress <= 100, $"walked {progress:F0}y toward it");   // in legs, not one dash
        Assert.Equal(StepStatus.Running, _executor.Status);
    }

    [Fact]
    public void A_guide_leve_waits_for_the_destination_rather_than_taking_the_start_circle()
    {
        const uint sylph = 499;
        _world.TrialLeves[Quest] = new BattleLeveInfo(LeveId, "Tail in Tow", 9, 148, Start, Levemete, 148, LevemeteAt, EscortBaseId: sylph);
        _world.LeveMarkerSpots.Add(Start + new Vector3(0.5f, 0.3f, 0));   // only the start's circle, at first
        _world.Spawned.Add(sylph);
        _executor.Begin(Note(), questId: Quest);
        for (var i = 0; i < 40 && !_world.Calls.Contains("LeveDifficulty"); i++) { _executor.Tick(); _world.Advance(0.5); }
        _world.Positions[sylph] = _world.PlayerPosition;
        var at = _world.PlayerPosition;
        Ticks(10);
        Assert.Equal(at, _world.PlayerPosition);
        Assert.DoesNotContain(_world.Calls, c => c.Contains("leading to"));

        var destination = Start + new Vector3(0, 0, 120);
        _world.LeveMarkerSpots.Add(destination);                         // the destination shows
        for (var i = 0; i < 30; i++) { _world.Positions[sylph] = _world.PlayerPosition; _executor.Tick(); _world.Advance(0.5); }
        Assert.Contains(_world.Calls, c => c.Contains("leading to") && c.Contains($"{destination.Z:F0}"));
        Assert.True(_world.PlayerPosition.Z - Start.Z > 15, $"walked {_world.PlayerPosition.Z - Start.Z:F0}y toward it");
    }

    [Fact]
    public void A_guide_leve_does_not_stall_with_its_charge_waiting_a_few_yalms_off()
    {
        const uint sylph = 499;
        _world.TrialLeves[Quest] = new BattleLeveInfo(LeveId, "The Transporter", 9, 148, Start, Levemete, 148, LevemeteAt, EscortBaseId: sylph);
        _world.LeveMarkerSpots.AddRange([Start, Start + new Vector3(100, 0, 0)]);
        _world.Spawned.Add(sylph);
        _executor.Begin(Note(), questId: Quest);
        for (var i = 0; i < 40 && !_world.Calls.Contains("LeveDifficulty"); i++) { _executor.Tick(); _world.Advance(0.5); }

        // It comes when called, and stops six yalms short — where the first build stood still.
        for (var i = 0; i < 60 && _executor.Status == StepStatus.Running; i++)
        {
            if (_world.Calls.LastOrDefault(c => c.StartsWith("Chat") || c.StartsWith("Move")) == "Chat /beckon")
                _world.Positions[sylph] = _world.PlayerPosition - new Vector3(6, 0, 0);
            _executor.Tick();
            _world.Advance(0.5);
        }
        Assert.True(_world.PlayerPosition.X - Start.X > 40, $"walked {_world.PlayerPosition.X - Start.X:F0}y");
    }

    [Fact]
    public void A_guide_leve_takes_on_whatever_goes_for_its_charge_before_leading_on()
    {
        const uint sylph = 499;
        _world.TrialLeves[Quest] = new BattleLeveInfo(LeveId, "The Transporter", 9, 148, Start, Levemete, 148, LevemeteAt, EscortBaseId: sylph);
        _world.LeveMarkerSpots.AddRange([Start, Start + new Vector3(100, 0, 0)]);
        _world.Spawned.Add(sylph);
        _executor.Begin(Note(), questId: Quest);
        for (var i = 0; i < 40 && !_world.Calls.Contains("LeveDifficulty"); i++) { _executor.Tick(); _world.Advance(0.5); }
        _world.Positions[sylph] = _world.PlayerPosition;
        for (var i = 0; i < 5; i++) _world.ChargeAttackers.Enqueue(true);
        var before = _world.PlayerPosition;
        Ticks(5);

        Assert.True(_world.Calls.Count(c => c == $"DefendCharge {sylph}") >= 4);
        Assert.Equal(before, _world.PlayerPosition);                     // no leg while it is under attack
        Assert.DoesNotContain("AttackLeveTarget", _world.Calls.SkipWhile(c => c != "LeveDifficulty"));
    }

    [Fact]
    public void After_a_fight_draws_the_character_off_it_walks_back_to_the_charge_before_beckoning()
    {
        const uint sylph = 499;
        _world.TrialLeves[Quest] = new BattleLeveInfo(LeveId, "Tail in Tow", 9, 148, Start, Levemete, 148, LevemeteAt, EscortBaseId: sylph);
        _world.LeveMarkerSpots.AddRange([Start, Start + new Vector3(200, 0, 0)]);
        _world.Spawned.Add(sylph);
        _executor.Begin(Note(), questId: Quest);
        for (var i = 0; i < 40 && !_world.Calls.Contains("LeveDifficulty"); i++) { _executor.Tick(); _world.Advance(0.5); }
        _world.Positions[sylph] = _world.PlayerPosition;
        Ticks(6);

        // The fight is over 45y off; the charge stood where it was left.
        var charge = _world.PlayerPosition;
        _world.Positions[sylph] = charge;
        _world.PlayerPosition = charge + new Vector3(0, 0, 45);
        _world.Calls.Clear();
        Ticks(10);

        Assert.Contains(_world.Calls, c => c.Contains("walking back to it"));
        Assert.True(Vector3.Distance(_world.PlayerPosition, charge) <= 25, $"still {Vector3.Distance(_world.PlayerPosition, charge):F0}y off");
        var back = _world.Calls.FindIndex(c => c.Contains("walking back to it"));
        Assert.Contains("Chat /beckon", _world.Calls.Skip(back));
    }

    [Fact]
    public void A_guide_leve_beckons_again_when_its_charge_falls_behind()
    {
        const uint sylph = 499;
        _world.TrialLeves[Quest] = new BattleLeveInfo(LeveId, "The Transporter", 9, 148, Start, Levemete, 148, LevemeteAt, EscortBaseId: sylph);
        _world.LeveMarkerSpots.AddRange([Start, Start + new Vector3(100, 0, 0)]);
        _world.Spawned.Add(sylph);
        _executor.Begin(Note(), questId: Quest);
        for (var i = 0; i < 40 && !_world.Calls.Contains("LeveDifficulty"); i++) { _executor.Tick(); _world.Advance(0.5); }
        _world.Positions[sylph] = _world.PlayerPosition;
        Ticks(4);
        var beckons = _world.Calls.Count(c => c == "Chat /beckon");

        _world.Positions[sylph] = _world.PlayerPosition - new Vector3(40, 0, 0);   // left behind
        Ticks(12);
        Assert.True(_world.Calls.Count(c => c == "Chat /beckon") > beckons);
    }

    [Fact]
    public void A_hunt_leve_kills_for_the_bait_then_lays_it_at_the_spot()
    {
        const uint spot = 2000610, meat = 2000557;
        _world.TrialLeves[Quest] = new BattleLeveInfo(LeveId, "Appetite for Abduction", 11, 148, Start, Levemete, 148, LevemeteAt,
            LeveObject: spot, HuntItemId: meat, HuntItemCount: 6);
        _world.Spawned.Add(spot);
        _world.Positions[spot] = Start + new Vector3(5, 0, 0);
        _executor.Begin(Note(), questId: Quest);
        for (var i = 0; i < 40 && !_world.Calls.Contains("LeveDifficulty"); i++) { _executor.Tick(); _world.Advance(0.5); }

        // Pelicans in view: fight them, leave the spot alone.
        for (var i = 0; i < 6; i++) _world.LeveTargets.Enqueue(true);
        Ticks(6);
        Assert.Contains("AttackLeveTarget", _world.Calls);
        Assert.DoesNotContain(_world.Calls, c => c.StartsWith($"TargetAt {spot}"));

        // Six meat in hand: to the spot and lay it.
        _world.Bag[meat] = 6;
        Ticks(12);
        Assert.Contains(_world.Calls, c => c.StartsWith($"TargetAt {spot}"));
        Assert.Contains($"UseItem {meat}", _world.Calls);
        Assert.Equal(StepStatus.Running, _executor.Status);
    }

    [Fact]
    public void A_search_leve_searches_each_stash_in_view_nearest_first()
    {
        const uint stash = 2001103;
        _world.TrialLeves[Quest] = new BattleLeveInfo(LeveId, "Where the Fur's At", 6, 148, Start, Levemete, 148, LevemeteAt, LeveObject: stash);
        var near = Start + new Vector3(4, 0, 0);
        var far = Start + new Vector3(0, 0, 50);
        _world.Spawned.Add(stash);
        _world.Positions[stash] = near;
        _world.MorePositions[stash] = [far];
        _executor.Begin(Note(), questId: Quest);
        for (var i = 0; i < 40 && !_world.Calls.Contains("LeveDifficulty"); i++) { _executor.Tick(); _world.Advance(0.5); }
        for (var i = 0; i < 60; i++) { _executor.Tick(); _world.Advance(0.5); }

        var searches = _world.Calls.Where(c => c.Contains("searching the stash")).ToList();
        Assert.True(searches.Count >= 2, string.Join(" | ", _world.Calls.Where(c => c.StartsWith("Log Leve"))));
        Assert.Contains($"{near.X:F0},", searches[0]);
        Assert.Contains($",{far.Z:F0})", searches[1]);
        Assert.Contains($"Interact {stash}", _world.Calls);
        Assert.Equal(StepStatus.Running, _executor.Status);
    }

    [Fact]
    public void Laid_bait_that_lures_nothing_moves_on_to_another_spot()
    {
        const uint spot = 2000610, meat = 2000557;
        _world.TrialLeves[Quest] = new BattleLeveInfo(LeveId, "Appetite for Abduction", 11, 148, Start, Levemete, 148, LevemeteAt,
            LeveObject: spot, HuntItemId: meat, HuntItemCount: 6);
        var first = Start + new Vector3(3, 0, 0);
        var second = Start + new Vector3(40, 0, 0);
        _world.Spawned.Add(spot);
        _world.Positions[spot] = first;
        _world.MorePositions[spot] = [second];
        _world.Bag[meat] = 6;
        _executor.Begin(Note(), questId: Quest);
        for (var i = 0; i < 40 && !_world.Calls.Contains("LeveDifficulty"); i++) { _executor.Tick(); _world.Advance(0.5); }
        for (var i = 0; i < 20 && !_world.Calls.Any(c => c.StartsWith("TargetAt")); i++) { _executor.Tick(); _world.Advance(0.5); }
        Assert.Contains($"TargetAt {spot} {first.X:F0},{first.Z:F0}", _world.Calls);

        _world.Bag[meat] = 5;                                            // the spot took one; nothing came
        for (var i = 0; i < 80; i++) { _executor.Tick(); _world.Advance(0.5); }

        Assert.Contains(_world.Calls, c => c.Contains("the bait was laid"));
        Assert.Contains($"TargetAt {spot} {second.X:F0},{second.Z:F0}", _world.Calls);
    }

    [Fact]
    public void A_trial_leve_that_takes_more_than_a_fight_stays_with_the_player()
    {
        Trial(rule: 5);                                                  // Conciliate: an item used on a weakened target
        _executor.Begin(Note(), questId: Quest);
        Ticks(10);

        Assert.Equal(StepStatus.Running, _executor.Status);
        Assert.Contains(_world.Calls, c => c.Contains("Conciliate leve, which Odysseus cannot run yet"));
        Assert.DoesNotContain($"OpenLeve {LeveId}", _world.Calls);
    }

    [Fact]
    public void A_trial_leve_not_in_the_journal_is_taken_from_the_levemete_first()
    {
        Trial(rule: 3);
        _world.LeveJournal.Clear();
        _world.Spawned.Add(Levemete);
        _executor.Begin(Note(), questId: Quest);
        Ticks(10);

        Assert.Contains(_world.Calls, c => c.Contains("talking to the levemete to take it"));
        Assert.Contains($"Interact {Levemete}", _world.Calls);
        Assert.DoesNotContain($"OpenLeve {LeveId}", _world.Calls);   // nothing to initiate yet
    }

    [Fact]
    public void The_levemetes_list_opened_by_the_quest_accept_takes_the_trial_leve_and_closes()
    {
        Trial(rule: 3);
        _world.LeveJournal.Clear();
        _world.Spawned.Add(Levemete);
        _world.PlayerPosition = LevemeteAt;
        _world.TalkLength = TimeSpan.FromMinutes(5);                 // the list holds the conversation open
        _executor.Begin(new QuestStep
        {
            Kind = StepKind.AcceptQuest, KindName = "AcceptQuest", DataId = Levemete, Position = LevemeteAt, TerritoryId = 148,
        }, questId: Quest);
        Ticks(6);
        _world.IsLeveListOpen = true;
        Ticks(20);

        var calls = _world.Calls;
        var select = calls.IndexOf($"SelectLeve {LeveId}");
        var accept = calls.IndexOf($"AcceptLeve {LeveId}");
        var close = calls.IndexOf("CloseLeveList");
        Assert.True(select >= 0 && select < accept && accept < close, string.Join(" | ", calls));
    }

    [Fact]
    public void An_initiate_that_stays_greyed_out_fails_saying_so()
    {
        Trial(rule: 3);
        _world.InitiateEnabled = false;
        _executor.Begin(Note(), questId: Quest);
        Ticks(200);

        Assert.Equal(StepStatus.Failed, _executor.Status);
        Assert.Contains("could not be initiated", _executor.FailReason);
        Assert.Contains("Initiate stayed greyed out", _executor.FailReason);
    }

    [Fact]
    public void A_note_on_a_quest_with_no_trial_leve_holds_as_before()
    {
        _executor.Begin(Note(), questId: Quest);
        Ticks(10);

        Assert.Equal(StepStatus.Running, _executor.Status);
        Assert.Contains(_world.Calls, c => c.Contains("Complete the Trial Levequest — do it, then press Skip"));
    }

    /// <summary>Demeter, as the leve sees it: asked at named nodes, busy until told it is done.</summary>
    private sealed class LeveGatherer : Odysseus.Services.Gathering.IOwnGatherer
    {
        public bool Enabled { get; set; } = true;
        public bool CanGather(uint itemId, uint territoryHint = 0) => false;
        public string WhyNot(uint itemId, uint territoryHint = 0) => "";
        public uint? ZoneOf(uint itemId) => null;
        public string Where(uint itemId) => "";
        public bool Start(uint itemId, int count, int collectability, uint territoryHint = 0) => false;
        public List<string> Asked { get; } = [];
        public bool Refuse { get; set; }
        public bool StartAt(uint itemId, int count, uint classJobId, uint territoryId, IReadOnlyList<uint> nodeIds, IReadOnlyList<Vector3> spots)
        {
            if (Refuse) return false;
            Asked.Add($"{itemId}x{count} class {classJobId} zone {territoryId} nodes {string.Join(",", nodeIds)} spots {string.Join(";", spots.Select(s => $"{s.X:F0},{s.Z:F0}"))}");
            Busy = true;
            return true;
        }
        public void Tick() { }
        public bool Busy { get; set; }
        public bool Faulted { get; set; }
        public string Status { get; set; } = "";
        public bool DryRun { get; set; }
        public bool ProbeOnly { get; set; }
        public int Stopped { get; private set; }
        public void Stop() { Stopped++; Busy = false; }
    }

    // Chopped Firewood: We Couldn't Start the Fire, a Botanist's leve out of the Bannock.
    private static readonly BattleLeveInfo Firewood = new(676, "We Couldn't Start the Fire", 2, 148, Start,
        Gather: new LeveGather(17, 2000271, "Chopped Firewood", 35, [30200, 30201]));

    [Fact]
    public void A_gathering_leve_is_initiated_then_gathered_by_Demeter_at_its_nodes_until_complete()
    {
        var demeter = new LeveGatherer();
        var executor = new StepExecutor(_world) { OwnGatherer = demeter };
        _world.LeveJournal.Clear();
        _world.LeveJournal[Firewood.LeveId] = new LeveJournalEntry(0, 0);
        var circle = Start + new Vector3(40, 0, 30);
        _world.LeveMarkerSpots.Add(circle);
        executor.BeginLeve(Firewood);
        for (var i = 0; i < 60 && demeter.Asked.Count == 0; i++) { executor.Tick(); _world.Advance(0.5); }

        Assert.Equal(Start, _world.LastMoveTarget);
        Assert.Contains("Initiate", _world.Calls);
        Assert.Equal($"2000271x35 class 17 zone 148 nodes 30200,30201 spots {circle.X:F0},{circle.Z:F0}", Assert.Single(demeter.Asked));
        Assert.DoesNotContain("AttackLeveTarget", _world.Calls);        // nothing fought for

        for (var i = 0; i < 10; i++) { executor.Tick(); _world.Advance(0.5); }
        Assert.Equal(StepStatus.Running, executor.Status);
        Assert.Equal(0, demeter.Stopped);

        _world.CompletedLeves.Add(Firewood.LeveId);
        for (var i = 0; i < 3 && executor.Status == StepStatus.Running; i++) { executor.Tick(); _world.Advance(0.5); }
        Assert.Equal(StepStatus.Done, executor.Status);
        Assert.Equal(1, demeter.Stopped);                                // told to stop, the leve done
    }

    [Theory]
    [InlineData(1, 0)]
    [InlineData(3, 32)]     // its items as well as its places: 40 of 32 roselle, and 5 of 8 places
    public void A_gathering_leve_that_counts_places_asks_Demeter_for_more_than_any_has_and_again_when_it_stops_short(int rule, int count)
    {
        var demeter = new LeveGatherer();
        var executor = new StepExecutor(_world) { OwnGatherer = demeter };
        var search = Firewood with { Rule = rule, Gather = Firewood.Gather! with { Count = count } };
        _world.LeveJournal.Clear();
        _world.LeveJournal[search.LeveId] = new LeveJournalEntry(0, 0);
        executor.BeginLeve(search);
        for (var i = 0; i < 80 && demeter.Asked.Count == 0; i++) { executor.Tick(); _world.Advance(0.5); }

        // No circles on the map: from where it starts.
        Assert.StartsWith("2000271x99 ", Assert.Single(demeter.Asked));
        Assert.EndsWith($"spots {Start.X:F0},{Start.Z:F0}", demeter.Asked[0]);

        demeter.Busy = false;                                            // done, and the leve is not
        for (var i = 0; i < 60 && demeter.Asked.Count < 2; i++) { executor.Tick(); _world.Advance(0.5); }
        Assert.Equal(2, demeter.Asked.Count);
        Assert.Equal(StepStatus.Running, executor.Status);
    }

    [Theory]
    [InlineData(true)]      // the places show after a moment
    [InlineData(false)]     // they never do: the start is all there is
    public void A_gathering_leves_start_circle_is_not_taken_for_its_places(bool shows)
    {
        var demeter = new LeveGatherer();
        var executor = new StepExecutor(_world) { OwnGatherer = demeter };
        _world.LeveJournal.Clear();
        _world.LeveJournal[Firewood.LeveId] = new LeveJournalEntry(1, 0);
        _world.LeveMarkerSpots.Add(Start);
        executor.BeginLeve(Firewood);
        for (var i = 0; i < 60 && !_world.Calls.Contains("LeveDifficulty"); i++) { executor.Tick(); _world.Advance(0.5); }
        for (var i = 0; i < 3; i++) { executor.Tick(); _world.Advance(0.5); }
        Assert.Empty(demeter.Asked);

        var place = Start + new Vector3(40, 0, 30);
        if (shows) { _world.LeveMarkerSpots.Clear(); _world.LeveMarkerSpots.Add(place); }
        for (var i = 0; i < 20 && demeter.Asked.Count == 0; i++) { executor.Tick(); _world.Advance(0.5); }
        var spot = shows ? place : Start;
        Assert.EndsWith($"spots {spot.X:F0},{spot.Z:F0}", Assert.Single(demeter.Asked));
    }

    [Fact]
    public void A_gathering_leve_done_once_before_is_gathered_all_the_same()
    {
        var demeter = new LeveGatherer();
        var executor = new StepExecutor(_world) { OwnGatherer = demeter };
        _world.CompletedLeves.Add(Firewood.LeveId);                      // the game's mark, from the last time
        _world.LeveJournal.Clear();
        _world.LeveJournal[Firewood.LeveId] = new LeveJournalEntry(1, 0);
        executor.BeginLeve(Firewood);
        for (var i = 0; i < 60 && demeter.Asked.Count == 0; i++) { executor.Tick(); _world.Advance(0.5); }
        Assert.Single(demeter.Asked);

        _world.LeveJournal[Firewood.LeveId] = new LeveJournalEntry(255, 0);
        _world.VisibleAddons.Add("SelectYesno");
        for (var i = 0; i < 3 && executor.Status == StepStatus.Running; i++) { executor.Tick(); _world.Advance(0.5); }
        Assert.Equal(StepStatus.Done, executor.Status);
    }

    [Theory]
    [InlineData(1, StepStatus.Running)]     // under way again
    [InlineData(255, StepStatus.Done)]      // done again
    public void A_battle_leve_done_once_before_is_complete_by_its_journal_entry(byte sequence, StepStatus expected)
    {
        Trial(rule: 3);
        _world.CompletedLeves.Add(LeveId);
        _world.LeveJournal[LeveId] = new LeveJournalEntry(1, 0);
        _executor.Begin(Note(), questId: Quest);
        for (var i = 0; i < 40 && !_world.Calls.Contains("LeveDifficulty"); i++) { _executor.Tick(); _world.Advance(0.5); }
        Assert.Contains("LeveDifficulty", _world.Calls);
        _world.LeveJournal[LeveId] = new LeveJournalEntry(sequence, 0);
        Ticks(4);
        Assert.Equal(expected, _executor.Status);
    }

    [Fact]
    public void A_gathering_leve_whose_places_run_out_first_fails_saying_so()
    {
        var demeter = new LeveGatherer();
        var executor = new StepExecutor(_world) { OwnGatherer = demeter };
        _world.LeveJournal.Clear();
        _world.LeveJournal[Firewood.LeveId] = new LeveJournalEntry(0, 0);
        executor.BeginLeve(Firewood);
        for (var i = 0; i < 60 && demeter.Asked.Count == 0; i++) { executor.Tick(); _world.Advance(0.5); }

        _world.LeveJournal[Firewood.LeveId] = new LeveJournalEntry(3, 0);
        executor.Tick();
        Assert.Equal(StepStatus.Failed, executor.Status);
        Assert.Contains("35 × Chopped Firewood", executor.FailReason);
        Assert.Equal(1, demeter.Stopped);
    }

    [Theory]
    [InlineData(-70, true)]      // the mark hangs over the beach: the beach
    [InlineData(-0.3f, false)]   // on its floor already: left alone
    public void A_leve_start_hanging_in_the_air_is_gone_to_on_the_ground_below_it(float floorAt, bool grounded)
    {
        var floor = Start with { Y = Start.Y + floorAt };
        var asked = new List<Vector3>();
        _world.FloorBelowFn = from => { asked.Add(from); return floor; };
        var executor = new StepExecutor(_world) { OwnGatherer = new LeveGatherer() };
        _world.LeveJournal.Clear();
        _world.LeveJournal[Firewood.LeveId] = new LeveJournalEntry(0, 0);
        executor.BeginLeve(Firewood);
        for (var i = 0; i < 60 && !_world.Calls.Contains("Initiate"); i++) { executor.Tick(); _world.Advance(0.5); }

        Assert.Equal(grounded ? floor : Start, _world.LastMoveTarget);
        Assert.True(Assert.Single(asked).Y > Start.Y);                   // from above the mark: its own floor counts
        Assert.Contains("Initiate", _world.Calls);
    }

    [Theory]
    [InlineData(2, true)]       // answered at the third asking
    [InlineData(99, false)]     // never: the mark itself, and no more asking
    public void The_floor_under_a_leve_start_is_asked_for_again_when_no_answer_comes(int silent, bool grounded)
    {
        var floor = Start with { Y = Start.Y - 70 };
        var asked = 0;
        _world.FloorBelowFn = _ => ++asked > silent ? floor : null;
        var executor = new StepExecutor(_world) { OwnGatherer = new LeveGatherer() };
        _world.LeveJournal.Clear();
        _world.LeveJournal[Firewood.LeveId] = new LeveJournalEntry(0, 0);
        executor.BeginLeve(Firewood);
        for (var i = 0; i < 10; i++) { executor.Tick(); _world.Advance(0.5); }
        Assert.Equal(3, asked);
        Assert.Equal(grounded ? floor : Start, _world.LastMoveTarget);
    }

    [Fact]
    public void Landing_under_a_leve_start_that_hangs_in_the_air_is_being_there()
    {
        // No floor answered for: up to the mark, down past it, and not up again.
        var high = Firewood with { Start = Start with { Y = Start.Y + 70 } };
        var ground = Start + new Vector3(1, 0, 1);
        _world.CanFlyHere = true;
        var executor = new StepExecutor(_world) { OwnGatherer = new LeveGatherer() };
        _world.LeveJournal.Clear();
        _world.LeveJournal[high.LeveId] = new LeveJournalEntry(0, 0);
        executor.BeginLeve(high);
        for (var i = 0; i < 20 && _world.LastMoveTarget is null; i++) { executor.Tick(); _world.Advance(0.5); }
        Assert.Equal(high.Start, _world.LastMoveTarget);

        _world.HoldsMount = _world.IsMounted = _world.IsInFlight = true;  // over the mark: it lands
        _world.PlayerPosition = high.Start + new Vector3(1, 25, 1);
        executor.Tick();
        var moves = _world.Calls.Count(c => c.StartsWith("Move"));
        _world.PlayerPosition = ground + new Vector3(0, 5, 0);           // a long way down, not a descent that is stuck
        for (var i = 0; i < 14; i++) { executor.Tick(); _world.Advance(0.5); }
        Assert.Contains("Dismount", _world.Calls);
        _world.PlayerPosition = ground;
        _world.HoldsMount = _world.IsMounted = _world.IsInFlight = false;
        for (var i = 0; i < 30 && !_world.Calls.Contains("Initiate"); i++) { executor.Tick(); _world.Advance(0.5); }

        Assert.Contains("Initiate", _world.Calls);
        Assert.Equal(moves, _world.Calls.Count(c => c.StartsWith("Move")));
    }

    [Theory]
    [InlineData(false)]   // There Are No Good Answers: hovering just under the mark, on a slope
    [InlineData(true)]    // only a long way down: left to land
    public void A_leve_start_no_mount_lands_on_is_started_from_open_ground_beside_it(bool stillComingDown)
    {
        _world.CanFlyHere = true;
        // Rock no mount lands on, all but the north side; the mesh knows only the floor under it.
        _world.FloorBelowFn = p => p with { Y = Start.Y - 2f };
        _world.SolidBelowFn = p => p with { Y = p.Z < Start.Z - 5f ? Start.Y - 2f : Start.Y + 1.5f };
        var executor = new StepExecutor(_world) { OwnGatherer = new LeveGatherer() };
        _world.LeveJournal.Clear();
        _world.LeveJournal[Firewood.LeveId] = new LeveJournalEntry(0, 0);
        executor.BeginLeve(Firewood);
        for (var i = 0; i < 20 && _world.LastMoveTarget is null; i++) { executor.Tick(); _world.Advance(0.5); }

        _world.HoldsMount = _world.IsMounted = _world.IsInFlight = true;
        _world.PlayerPosition = Start + new Vector3(0, stillComingDown ? 30f : -0.3f, 0);
        for (var i = 0; i < 28 && _world.LastMoveTarget == Start; i++)
        {
            executor.Tick();
            if (stillComingDown) _world.PlayerPosition -= new Vector3(0, 1f, 0);
            _world.Advance(0.5);
        }
        if (stillComingDown)
        {
            Assert.Equal(Start, _world.LastMoveTarget);
            return;
        }
        var over = _world.LastMoveTarget!.Value;
        Assert.EndsWith("fly=True", _world.Calls.Last(c => c.StartsWith("Move")));
        Assert.True(over.Y > Start.Y + 4f);                              // from above, not along the rock
        Assert.True(over.Z < Start.Z - 6f);                              // the open side
        var moves = _world.Calls.Count(c => c.StartsWith("Move"));
        _world.PlayerPosition = over;
        for (var i = 0; i < 4; i++) { executor.Tick(); _world.Advance(0.5); }
        _world.PlayerPosition = over with { Y = Start.Y - 2f };
        _world.HoldsMount = _world.IsMounted = _world.IsInFlight = false;
        _world.IsMoving = false;
        for (var i = 0; i < 30 && !_world.Calls.Contains("Initiate"); i++) { executor.Tick(); _world.Advance(0.5); }
        Assert.Contains("Initiate", _world.Calls);
        Assert.Equal(moves, _world.Calls.Count(c => c.StartsWith("Move")));   // not back to the mark
    }

    [Fact]
    public void A_gathering_leve_with_everything_gathered_waits_for_the_game_to_complete_it_without_asking_again()
    {
        var demeter = new LeveGatherer();
        var executor = new StepExecutor(_world) { OwnGatherer = demeter };
        _world.LeveJournal.Clear();
        _world.LeveJournal[Firewood.LeveId] = new LeveJournalEntry(0, 0);
        executor.BeginLeve(Firewood);
        for (var i = 0; i < 60 && demeter.Asked.Count == 0; i++) { executor.Tick(); _world.Advance(0.5); }
        Assert.Single(demeter.Asked);

        // All 35 in the bag: the journal moves to 255 and Demeter stops, but the leve is not complete yet.
        _world.LeveJournal[Firewood.LeveId] = new LeveJournalEntry(255, 0);
        demeter.Busy = false;
        for (var i = 0; i < 120; i++) { executor.Tick(); _world.Advance(0.5); }
        Assert.Equal(StepStatus.Running, executor.Status);
        Assert.Single(demeter.Asked);                                    // not sent back to empty nodes

        // A minute on, the game completes it and offers the lift back.
        _world.VisibleAddons.Add("SelectYesno");
        for (var i = 0; i < 3 && executor.Status == StepStatus.Running; i++) { executor.Tick(); _world.Advance(0.5); }
        Assert.Equal(StepStatus.Done, executor.Status);
    }

    [Fact]
    public void A_gathering_leve_without_Demeter_fails_saying_so()
    {
        var executor = new StepExecutor(_world) { OwnGatherer = new LeveGatherer { Enabled = false } };
        _world.LeveJournal.Clear();
        _world.LeveJournal[Firewood.LeveId] = new LeveJournalEntry(0, 0);
        executor.BeginLeve(Firewood);
        for (var i = 0; i < 80 && executor.Status == StepStatus.Running; i++) { executor.Tick(); _world.Advance(0.5); }

        Assert.Equal(StepStatus.Failed, executor.Status);
        Assert.Contains("Demeter", executor.FailReason);
    }
}
