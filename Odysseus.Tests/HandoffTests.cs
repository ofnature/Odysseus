using System.Numerics;
using Odysseus.Services.Paths;
using Odysseus.Services.Run;

namespace Odysseus.Tests;

public class HandoffTests
{
    private static QuestStep Step(StepKind kind, uint? dataId = null, uint? cfc = null) => new()
    {
        Kind = kind, KindName = kind.ToString(), DataId = dataId, TerritoryId = 400, Position = Vector3.Zero,
        ContentFinderConditionId = cfc,
    };

    private static void Ticks(StepExecutor ex, FakeStepWorld w, int n, double s = 0.5)
    {
        for (var i = 0; i < n && ex.Status == StepStatus.Running; i++) { ex.Tick(); w.Advance(s); }
    }

    // ── Cutscenes hold readiness clocks ──

    [Fact]
    public void A_cutscene_holds_the_readiness_clock_instead_of_timing_the_step_out()
    {
        // Steppe Child's finale was still playing when the roll-on reached the next accept:
        // thirty seconds of ReadyWait ticked against a cutscene and faulted a healthy run.
        var w = new FakeStepWorld { TerritoryId = 957, PlayerPosition = Vector3.Zero, IsReady = false, InCutscene = true };
        w.Spawned.Add(1041332);
        var ex = new StepExecutor(w);
        ex.Begin(new QuestStep { Kind = StepKind.AcceptQuest, KindName = "AcceptQuest", DataId = 1041332, TerritoryId = 957, Position = Vector3.Zero });

        for (var i = 0; i < 120 && ex.Status == StepStatus.Running; i++) { ex.Tick(); w.Advance(1); }
        Assert.Equal(StepStatus.Running, ex.Status);   // 120s of cutscene, no fault

        // The finale ends: the clock runs again, and a genuinely stuck player still faults.
        w.InCutscene = false;
        for (var i = 0; i < 40 && ex.Status == StepStatus.Running; i++) { ex.Tick(); w.Advance(1); }
        Assert.Equal(StepStatus.Failed, ex.Status);
        Assert.Contains("never became ready", ex.FailReason);
    }

    // ── Travel vs BossMod's movement controller ──

    [Fact]
    public void Travel_commands_the_ai_off_once_and_a_fight_turns_it_back_on()
    {
        // BossMod's AI refuses "off mesh" legs and fights vnavmesh for the character: travel
        // belongs to us, the fight is its. One chat command per transition, not one per step.
        var w = new FakeStepWorld { TerritoryId = 400, ArriveOnMove = true, BossModAiInitially = true };
        var ex = new StepExecutor(w);
        ex.Begin(new QuestStep { Kind = StepKind.WalkTo, KindName = "WalkTo", TerritoryId = 400, Position = new Vector3(50, 0, 0) });
        Assert.False(w.BossModAi);
        Assert.Equal(1, w.Calls.Count(c => c.StartsWith("BmrAi")));

        // A second travel step repeats nothing — the state is already commanded.
        Ticks(ex, w, 10);
        ex.Begin(new QuestStep { Kind = StepKind.WalkTo, KindName = "WalkTo", TerritoryId = 400, Position = new Vector3(80, 0, 0) });
        Assert.Equal(1, w.Calls.Count(c => c.StartsWith("BmrAi")));

        // A fight commands it on.
        w.PlayerPosition = new Vector3(100, 0, 0);
        ex.Begin(new QuestStep { Kind = StepKind.Combat, KindName = "Combat", EnemySpawnType = EnemySpawnType.FinishCombatIfAny, TerritoryId = 400, Position = new Vector3(100, 0, 0) });
        Ticks(ex, w, 10);
        Assert.True(w.BossModAi);
        Assert.Contains("BmrAi True", w.Calls);
    }

    // ── SinglePlayerDuty → BossMod ──

    [Fact]
    public void Solo_duty_talks_to_the_npc_hands_the_instance_to_bossmod_and_takes_it_back()
    {
        var w = new FakeStepWorld { PlayerPosition = Vector3.Zero };
        w.Spawned.Add(1016034);
        var ex = new StepExecutor(w);
        ex.Begin(Step(StepKind.SinglePlayerDuty, dataId: 1016034));

        Ticks(ex, w, 3);
        Assert.Contains("Interact 1016034", w.Calls);

        // Commence prompt (occupied), then the instance loads.
        w.IsOccupied = true; Ticks(ex, w, 2); w.IsOccupied = false;
        Ticks(ex, w, 2);
        Assert.False(w.BossModAi);              // not yet inside
        w.InDuty = true; Ticks(ex, w, 2);
        Assert.True(w.BossModAi);               // inside: AI on
        Assert.Equal(StepStatus.Running, ex.Status);

        // Fight for a while, die once — that is BossMod's problem, not a fail.
        w.IsDead = true; Ticks(ex, w, 5); w.IsDead = false;
        Assert.Equal(StepStatus.Running, ex.Status);

        // Out.
        w.InDuty = false; Ticks(ex, w, 5);
        Assert.False(w.BossModAi);              // AI off again
        Assert.Equal(StepStatus.Done, ex.Status);
        Assert.Equal(1, w.Calls.Count(c => c == "Interact 1016034")); // never re-entered
    }

    // ── A lost solo duty ──

    private const ushort KeyToVictory = 2549;
    private const uint Mistress = 1021705;

    /// <summary>The quest as the game has it before the duty: sequence 1, nothing set.</summary>
    private static Odysseus.Services.Quest.QuestSnapshot Before()
        => new(KeyToVictory, 1, new byte[6]);

    /// <summary>What a win leaves behind: the sequence moves on.</summary>
    private static Odysseus.Services.Quest.QuestSnapshot Won()
        => new(KeyToVictory, 255, new byte[6]);

    /// <summary>Talk to the NPC, go in, come out — the lap each attempt makes.</summary>
    private static void Lap(StepExecutor ex, FakeStepWorld w)
    {
        Ticks(ex, w, 3);
        w.IsOccupied = true; Ticks(ex, w, 2); w.IsOccupied = false;
        Ticks(ex, w, 2);
        w.InDuty = true; Ticks(ex, w, 3);
        w.InDuty = false;
        Ticks(ex, w, 12);   // out, past the wrap-up settle, and judged
    }

    private static (StepExecutor, FakeStepWorld) Solo()
    {
        var w = new FakeStepWorld { PlayerPosition = Vector3.Zero };
        w.Spawned.Add(Mistress);
        w.QuestStates[KeyToVictory] = Before();
        var ex = new StepExecutor(w);
        ex.Begin(Step(StepKind.SinglePlayerDuty, dataId: Mistress), questId: KeyToVictory);
        return (ex, w);
    }

    [Fact]
    public void A_won_solo_duty_is_done_once_the_quest_shows_it()
    {
        var (ex, w) = Solo();
        Ticks(ex, w, 3);
        w.IsOccupied = true; Ticks(ex, w, 2); w.IsOccupied = false;
        Ticks(ex, w, 2);
        w.InDuty = true; Ticks(ex, w, 3);

        w.QuestStates[KeyToVictory] = Won();
        w.InDuty = false;
        Ticks(ex, w, 20);

        Assert.Equal(StepStatus.Done, ex.Status);
        Assert.Equal(1, w.Calls.Count(c => c == $"Interact {Mistress}"));   // won first time: never re-entered
    }

    /// <summary>
    /// The field report: a lost duty put the character back outside, the step called that done, and
    /// the controller replayed the sequence from its top — for The Key to Victory, a walk into
    /// another zone — with nobody watching. And there are no duty-AI modules for quest battles, so
    /// trying again only loses again. One loss, and it stays put.
    /// </summary>
    [Fact]
    public void A_lost_solo_duty_stays_put_and_is_not_tried_again()
    {
        var (ex, w) = Solo();
        Lap(ex, w);                                   // lost: the quest did not move

        Assert.Equal(StepStatus.Running, ex.Status);  // not "done", so the controller never replays the top
        Ticks(ex, w, 600);                            // a long wait: no fault, no wandering, no second go
        Assert.Equal(StepStatus.Running, ex.Status);
        Assert.Equal(1, w.Calls.Count(c => c == $"Interact {Mistress}"));
        Assert.Single(w.Calls.Where(c => c.StartsWith("Notify") && c.Contains("was lost") && c.Contains("staying put")));
    }

    [Fact]
    public void Won_by_hand_after_a_loss_the_run_carries_on()
    {
        var (ex, w) = Solo();
        Lap(ex, w);
        Assert.Equal(StepStatus.Running, ex.Status);

        // The player runs it: in, won, out.
        w.InDuty = true; Ticks(ex, w, 5);
        w.QuestStates[KeyToVictory] = Won();
        w.InDuty = false;
        Ticks(ex, w, 10);

        Assert.Equal(StepStatus.Done, ex.Status);
        Assert.Equal(1, w.Calls.Count(c => c == $"Interact {Mistress}"));   // the player went in, not us
    }

    /// <summary>
    /// The path data marks the quest battles known not to run unattended — 33 of 276. Going in only
    /// spends an attempt that is certain to be lost; it waits at the entrance instead.
    /// </summary>
    [Fact]
    public void A_duty_marked_not_runnable_waits_at_the_entrance_without_going_in()
    {
        var w = new FakeStepWorld { PlayerPosition = Vector3.Zero };
        w.Spawned.Add(Mistress);
        w.QuestStates[KeyToVictory] = Before();
        var step = Step(StepKind.SinglePlayerDuty, dataId: Mistress);
        step.DutyEnabled = false;
        var ex = new StepExecutor(w);
        ex.Begin(step, questId: KeyToVictory);

        Ticks(ex, w, 40);

        Assert.Equal(StepStatus.Running, ex.Status);
        Assert.DoesNotContain(w.Calls, c => c.StartsWith("Interact"));
        Assert.Contains(w.Calls, c => c.StartsWith("Notify") && c.Contains("not runnable unattended"));

        w.QuestStates[KeyToVictory] = Won();          // done by hand
        Ticks(ex, w, 5);
        Assert.Equal(StepStatus.Done, ex.Status);
    }

    /// <summary>
    /// Hearts Aligned (5492), sequence 1: a manual step naming the quest's enemy. Fought with Daedalus,
    /// pull after pull, and done only when the quest moves — not when the first fight goes quiet.
    /// </summary>
    [Fact]
    public void A_manual_step_with_enemies_is_fought_until_the_quest_moves()
    {
        var w = new FakeStepWorld { PlayerPosition = Vector3.Zero };
        w.QuestStates[KeyToVictory] = Before();
        var step = Step(StepKind.WaitForManualProgress, dataId: Mistress);
        step.KindName = "WaitForManualProgress";
        step.EnemySpawnType = EnemySpawnType.OverworldEnemies;
        step.KillEnemyDataIds = [19456];
        step.Comment = "Perform these actions twice";
        var ex = new StepExecutor(w);
        ex.Begin(step, questId: KeyToVictory);

        for (var round = 0; round < 3; round++)
        {
            w.AttackResults.Enqueue(true);
            Ticks(ex, w, 2);
            w.InCombat = true; Ticks(ex, w, 4);
            w.InCombat = false; Ticks(ex, w, 20);
            Assert.Equal(StepStatus.Running, ex.Status);   // quiet, but the quest has not moved
        }
        w.QuestStates[KeyToVictory] = Won();
        Ticks(ex, w, 5);
        Assert.Equal(StepStatus.Done, ex.Status);
        Assert.True(w.Calls.Count(c => c == "Attack") >= 3);
    }

    /// <summary>
    /// Hearts Aligned (5492): a step the path leaves to the player. Said with the path's own note,
    /// waited on, done when the quest moves — not "not implemented".
    /// </summary>
    [Fact]
    public void A_manual_progress_step_says_what_to_do_and_waits_for_the_quest_to_move()
    {
        var w = new FakeStepWorld { PlayerPosition = Vector3.Zero };
        w.Spawned.Add(Mistress);
        w.QuestStates[KeyToVictory] = Before();
        var step = Step(StepKind.WaitForManualProgress, dataId: Mistress);
        step.KindName = "WaitForManualProgress";
        step.Comment = "Perform these actions twice:\nUse First Battlehorn\nUse Trick";
        var ex = new StepExecutor(w);
        ex.Begin(step, questId: KeyToVictory);

        Ticks(ex, w, 20);
        Assert.Equal(StepStatus.Running, ex.Status);
        Assert.Contains(w.Calls, c => c.StartsWith("Notify") && c.Contains("Use First Battlehorn · Use Trick"));
        Assert.DoesNotContain(w.Calls, c => c.StartsWith("Interact"));

        w.QuestStates[KeyToVictory] = Won();          // the player did it
        Ticks(ex, w, 5);
        Assert.Equal(StepStatus.Done, ex.Status);
    }

    /// <summary>
    /// The mark is "no bossmod module yet": Spearheading Initiatives (2019) waited at the entrance
    /// with a Minerva port of its battle loaded. A module there means going in.
    /// </summary>
    [Fact]
    public void A_duty_marked_not_runnable_goes_in_when_Minerva_has_a_module_for_it()
    {
        var w = new FakeStepWorld { PlayerPosition = Vector3.Zero };
        w.Spawned.Add(Mistress);
        w.QuestStates[KeyToVictory] = Before();
        w.MinervaSoloDuties.Add(KeyToVictory);
        var step = Step(StepKind.SinglePlayerDuty, dataId: Mistress);
        step.DutyEnabled = false;
        var ex = new StepExecutor(w);
        ex.Begin(step, questId: KeyToVictory);

        Ticks(ex, w, 40);

        Assert.Contains(w.Calls, c => c.StartsWith("Interact"));
        Assert.DoesNotContain(w.Calls, c => c.StartsWith("Notify") && c.Contains("not runnable unattended"));
    }

    /// <summary>
    /// "Duty calls — begin?" is the step's own purpose. Held as an undeclared question, it would stop
    /// every solo duty — and every retry — at the door.
    /// </summary>
    [Fact]
    public void The_duty_calls_prompt_is_answered_yes_rather_than_held()
    {
        var (ex, w) = Solo();
        Ticks(ex, w, 3);
        w.IsOccupied = true;
        w.VisibleAddons.Add("SelectYesno");
        w.YesNoPromptText = "Duty calls! Commence the quest battle?";
        Ticks(ex, w, 10);

        Assert.Contains("YesNo True", w.Calls);
        Assert.DoesNotContain(w.Calls, c => c.StartsWith("Notify"));
    }

    [Fact]
    public void Solo_duty_that_never_loads_fails_with_a_reason()
    {
        var w = new FakeStepWorld();
        w.Spawned.Add(5);
        var ex = new StepExecutor(w);
        ex.Begin(Step(StepKind.SinglePlayerDuty, dataId: 5));
        Ticks(ex, w, 400, s: 1);
        Assert.Equal(StepStatus.Failed, ex.Status);
        Assert.Contains("did not start", ex.FailReason);
        Assert.False(w.BossModAi);
    }

    [Fact]
    public void Resuming_inside_a_solo_duty_turns_the_ai_on_without_interacting()
    {
        var w = new FakeStepWorld { InDuty = true };
        var ex = new StepExecutor(w);
        ex.Begin(Step(StepKind.SinglePlayerDuty, dataId: 5));
        Ticks(ex, w, 2);
        Assert.True(w.BossModAi);
        Assert.DoesNotContain(w.Calls, c => c.StartsWith("Interact"));
    }

    // ── Duty → Theseus ──

    [Fact]
    public void Duty_asks_theseus_waits_for_it_to_finish_and_is_done()
    {
        var w = new FakeStepWorld { TheseusCanEnterDuty = true };
        var ex = new StepExecutor(w);
        ex.Begin(Step(StepKind.Duty, cfc: 247));

        Ticks(ex, w, 2);
        Assert.Contains("TheseusEnter 247", w.Calls);
        Assert.Equal(StepStatus.Running, ex.Status);

        w.InDuty = true; Ticks(ex, w, 10);
        Assert.Equal(StepStatus.Running, ex.Status);

        w.TheseusBusy = false; w.InDuty = false; Ticks(ex, w, 5);
        Assert.Equal(StepStatus.Done, ex.Status);
        Assert.Equal(1, w.Calls.Count(c => c.StartsWith("TheseusEnter")));
    }

    [Fact]
    public void An_eight_player_trial_waits_for_the_player_by_name_before_theseus_is_asked()
    {
        var w = new FakeStepWorld { TheseusCanEnterDuty = true };
        w.Duties[239] = new Odysseus.Services.Quest.DutyDescription(239, "the Royal Menagerie", IsDungeon: false, PartySize: 8);
        var ex = new StepExecutor(w);
        ex.Begin(Step(StepKind.Duty, cfc: 239));
        Ticks(ex, w, 2);

        // Not ours to run: the step holds with the trial named, and says so where it is seen.
        Assert.Equal(StepStatus.Running, ex.Status);
        Assert.Contains("the Royal Menagerie", ex.PhaseName);
        Assert.Contains("8-player trial", ex.PhaseName);
        Assert.Contains(w.Calls, c => c.StartsWith("Notify") && c.Contains("the Royal Menagerie"));
        Assert.DoesNotContain(w.Calls, c => c.StartsWith("TheseusEnter"));

        // Clearing it takes a while; the time inside the duty never counts toward giving up.
        w.InDuty = true;
        for (var i = 0; i < 400; i++) { ex.Tick(); w.Advance(30); }   // over three hours inside
        Assert.Equal(StepStatus.Running, ex.Status);
    }

    [Fact]
    public void A_duty_left_to_the_player_is_given_up_on_only_after_hours_outside_it()
    {
        var w = new FakeStepWorld { TheseusCanEnterDuty = true };
        w.Duties[281] = new Odysseus.Services.Quest.DutyDescription(281, "The Royal City of Rabanastre", IsDungeon: false, PartySize: 24);
        var ex = new StepExecutor(w);
        ex.Begin(Step(StepKind.Duty, cfc: 281));
        for (var i = 0; i < 100 && ex.Status == StepStatus.Running; i++) { ex.Tick(); w.Advance(60); }   // an hour and a half
        Assert.Equal(StepStatus.Running, ex.Status);
        for (var i = 0; i < 100 && ex.Status == StepStatus.Running; i++) { ex.Tick(); w.Advance(60); }
        Assert.Equal(StepStatus.Failed, ex.Status);
        Assert.Contains("by hand", ex.FailReason);
    }

    [Fact]
    public void A_dungeon_still_goes_to_theseus()
    {
        var w = new FakeStepWorld { TheseusCanEnterDuty = true };
        w.Duties[247] = new Odysseus.Services.Quest.DutyDescription(247, "Ala Mhigo", IsDungeon: true, PartySize: 4);
        var ex = new StepExecutor(w);
        ex.Begin(Step(StepKind.Duty, cfc: 247));
        Ticks(ex, w, 2);
        Assert.Contains("TheseusEnter 247", w.Calls);
    }

    [Fact]
    public void Duty_without_theseus_waits_for_the_player_and_says_why()
    {
        var w = new FakeStepWorld { TheseusCanEnterDuty = false };
        var ex = new StepExecutor(w);
        ex.Begin(Step(StepKind.Duty, cfc: 247));
        Ticks(ex, w, 2);
        Assert.Equal(StepStatus.Running, ex.Status);
        Assert.Contains("Theseus", ex.PhaseName);
        Assert.DoesNotContain(w.Calls, c => c.StartsWith("TheseusEnter"));
    }

    [Fact]
    public void Duty_theseus_refuses_names_the_cfc()
    {
        var w = new FakeStepWorld { TheseusCanEnterDuty = true, TheseusEnterAccepted = false };
        var ex = new StepExecutor(w);
        ex.Begin(Step(StepKind.Duty, cfc: 239));
        Ticks(ex, w, 2);
        Assert.Equal(StepStatus.Failed, ex.Status);
        Assert.Contains("239", ex.FailReason);
    }

    [Fact]
    public void Duty_step_with_no_cfc_fails_at_once()
    {
        var w = new FakeStepWorld { TheseusCanEnterDuty = true };
        var ex = new StepExecutor(w);
        ex.Begin(Step(StepKind.Duty));
        Ticks(ex, w, 2);
        Assert.Equal(StepStatus.Failed, ex.Status);
        Assert.Contains("ContentFinderCondition", ex.FailReason);
    }

    // ── long tail ──

    [Fact]
    public void Emote_targets_the_npc_and_sends_the_slash_command()
    {
        var w = new FakeStepWorld();
        w.Spawned.Add(9);
        var ex = new StepExecutor(w);
        var step = Step(StepKind.Emote, dataId: 9);
        step.Emote = "psych";
        ex.Begin(step);
        Ticks(ex, w, 10);
        Assert.Contains("Target 9", w.Calls);
        Assert.Contains("Chat /psych", w.Calls);
        Assert.Equal(StepStatus.Done, ex.Status);
    }

    [Fact]
    public void Jump_is_a_general_action()
    {
        var w = new FakeStepWorld();
        var ex = new StepExecutor(w);
        ex.Begin(Step(StepKind.Jump));
        Ticks(ex, w, 10);
        Assert.Contains("Chat /generalaction Jump", w.Calls);
        Assert.Equal(StepStatus.Done, ex.Status);
    }

    /// <summary>Breaking New Ground (2080): off the ledge in the Foundation, down to the NPC on the floor below.</summary>
    [Fact]
    public void A_jump_with_a_landing_runs_off_the_edge_at_it_and_finishes_on_its_floor()
    {
        var w = new FakeStepWorld { PlayerPosition = new Vector3(84, 24, 30) };
        var ex = new StepExecutor(w);
        var step = Step(StepKind.Jump);
        step.Position = w.PlayerPosition;
        step.JumpDestination = new JumpTarget(new Vector3(85, 15, 39), null, null, false);
        ex.Begin(step);
        Ticks(ex, w, 4);

        Assert.Contains("MoveDirect 85,15,39 fly=False", w.Calls);
        Assert.Single(w.Calls, c => c == "Chat /generalaction Jump");
        Assert.Equal(StepStatus.Running, ex.Status); // still on its way

        w.PlayerPosition = new Vector3(85, 15.2f, 36); // down, a few yalms short of the mark
        w.IsMoving = false;
        Ticks(ex, w, 4);

        Assert.Equal(StepStatus.Done, ex.Status);
        Assert.Single(w.Calls, c => c == "Chat /generalaction Jump");
    }

    [Fact]
    public void A_jump_that_comes_down_on_the_wrong_floor_stops_and_says_so()
    {
        var w = new FakeStepWorld { PlayerPosition = new Vector3(84, 24, 30) };
        var ex = new StepExecutor(w);
        var step = Step(StepKind.Jump);
        step.Position = w.PlayerPosition;
        step.JumpDestination = new JumpTarget(new Vector3(85, 15, 39), null, null, false);
        ex.Begin(step);
        Ticks(ex, w, 4);
        w.IsMoving = false; // never left the ledge
        Ticks(ex, w, 4);

        Assert.Equal(StepStatus.Failed, ex.Status);
        Assert.Contains("came down at", ex.FailReason);
    }

    [Fact]
    public void A_climb_keeps_jumping_until_it_is_up_there()
    {
        var w = new FakeStepWorld { PlayerPosition = new Vector3(0, 0, 0) };
        var ex = new StepExecutor(w);
        var step = Step(StepKind.Jump);
        step.JumpDestination = new JumpTarget(new Vector3(0, 3, 2), null, 0.5f, true);
        ex.Begin(step);
        Ticks(ex, w, 8);
        w.IsMoving = false;
        Ticks(ex, w, 4);
        Assert.True(w.Calls.Count(c => c == "Chat /generalaction Jump") >= 2);
        Assert.Equal(StepStatus.Running, ex.Status);

        w.PlayerPosition = new Vector3(0.5f, 3, 1);
        Ticks(ex, w, 2);
        Assert.Equal(StepStatus.Done, ex.Status);
    }

    [Fact]
    public void UseItem_targets_uses_and_waits_out_any_dialogue()
    {
        var w = new FakeStepWorld();
        w.Spawned.Add(11);
        var ex = new StepExecutor(w);
        var step = Step(StepKind.UseItem, dataId: 11);
        step.ItemId = 2002199;
        ex.Begin(step);
        Ticks(ex, w, 2);
        Assert.Contains("Target 11", w.Calls);
        Assert.Contains("UseItem 2002199", w.Calls);

        w.IsOccupied = true; Ticks(ex, w, 2); w.IsOccupied = false;
        Ticks(ex, w, 5);
        Assert.Equal(StepStatus.Done, ex.Status);
    }

    [Fact]
    public void UseItem_that_spawns_enemies_goes_to_combat()
    {
        var w = new FakeStepWorld();
        var ex = new StepExecutor(w);
        var step = Step(StepKind.UseItem);
        step.ItemId = 30362;
        step.EnemySpawnType = EnemySpawnType.AfterItemUse;
        ex.Begin(step);
        Ticks(ex, w, 8);
        Assert.Equal("CombatWait", ex.PhaseName);
    }

    [Fact]
    public void EquipRecommended_prepares_waits_and_equips()
    {
        var w = new FakeStepWorld { RecommendedGearReady = false };
        var ex = new StepExecutor(w);
        ex.Begin(Step(StepKind.EquipRecommended));
        Ticks(ex, w, 3);
        Assert.Contains("PrepareGear", w.Calls);
        Assert.DoesNotContain("EquipGear", w.Calls);
        w.RecommendedGearReady = true;
        Ticks(ex, w, 5);
        Assert.Contains("EquipGear", w.Calls);
        Assert.Equal(StepStatus.Done, ex.Status);
    }

    [Fact]
    public void UseItem_with_a_missing_target_fails_naming_it()
    {
        var w = new FakeStepWorld();
        var ex = new StepExecutor(w);
        var step = Step(StepKind.UseItem, dataId: 12);
        step.ItemId = 1;
        ex.Begin(step);
        Ticks(ex, w, 30); // a target that is not there is asked for a few times before giving up
        Assert.Equal(StepStatus.Failed, ex.Status);
        Assert.Contains("12", ex.FailReason);
    }
}
