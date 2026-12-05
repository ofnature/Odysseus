using System;
using System.Collections.Generic;
using System.Linq;
using Odysseus.Services.Paths;
using Odysseus.Services.Quest;

namespace Odysseus.Services.Run;

/// <summary>
/// Drives one quest from its current sequence to completion, ticked every frame.
///
/// <para>
/// The controller never stores progress. Every tick it asks the game for
/// <c>{questId, sequence, variables}</c>, picks the path block for that sequence, and runs the
/// block's steps in order. When the sequence changes — because a step worked, or because the
/// character logged back in mid-quest — the step index is re-derived from the variables
/// (<see cref="SelectResumeIndex"/>). That is the whole of the Wake: a read, not a restore.
/// </para>
///
/// <para>
/// A block whose steps have all run without the sequence moving is <i>replayed</i> after a
/// grace period, at most a few times, because the dominant step kinds are idempotent. A block
/// the path does not have at all is waited on — the game advances some sequences by itself.
/// Both waits are bounded and end in <see cref="RunState.Faulted"/> with a reason.
/// </para>
/// </summary>
/// <summary>What the user allows the run to hand off. Read live so a settings change applies mid-run.</summary>
public interface IRunPolicy
{
    bool HandOffSoloDuties { get; }
    bool HandOffDuties { get; }
    /// <summary>Roll into the next MSQ quest when one completes.</summary>
    bool ContinueToNextQuest { get; }
    /// <summary>Stop rolling on once the character reaches this level; 0 = never.</summary>
    int StopAtLevel { get; }
    /// <summary>Ask before picking a quest up mid-way rather than just doing it.</summary>
    bool ConfirmBeforeResume { get; }

    /// <summary>Leave the side quests a path picks up on the way, when nothing ahead needs them.</summary>
    bool SkipOptionalPickups => false;
}

public sealed class QuestController
{
    /// <summary>
    /// How long the game gets to move a sequence on once every step in it has run, before the
    /// block is replayed.
    ///
    /// <para>
    /// Two of them, because the two cases look nothing alike. A cutscene or a conversation is
    /// still playing out and the quest state trails behind it — that wants patience. Standing idle
    /// in a field means the interaction did not take: an "accept quest" that landed while the
    /// previous turn-in was still closing gets swallowed, the step reports its dialogue over, and
    /// nothing has happened. Waiting twenty seconds to find that out is the pause between one
    /// quest and the next (measured 2026-08-20: 21.2s between accepting Brotherhood of Ash and
    /// actually accepting it). The first retry is therefore quick, and only if that one does not
    /// take does it fall back to waiting properly.
    /// </para>
    /// </summary>
    private static readonly TimeSpan AdvanceGrace = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan AdvanceGraceIdle = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan NoBlockMax = TimeSpan.FromMinutes(5);
    private const int MaxReplays = 3;

    private readonly IQuestStateReader _quests;
    private readonly PathStore _paths;

    /// <summary>
    /// Paths worked out from the game's own journal data, for the 1,030 quests nobody has recorded.
    /// Asked only when the store has nothing; null when the setting is off.
    /// </summary>
    private readonly Quest.DerivedPaths? _derived;

    /// <summary>Whether a quest is on the chain the run is working towards — the story, or the priority list.</summary>
    private readonly Func<ushort, bool> _pickupNeeded;
    private readonly StepExecutor _executor;
    private readonly IStepWorld _world;
    private readonly IConditionWorld _conditions;
    private readonly IRunPolicy _policy;
    private readonly Func<ushort, ushort?> _nextQuest;
    private readonly Func<ushort, int> _questLevel;
    private readonly Func<ushort, bool> _needsHandOrLand;
    private readonly Func<ushort, bool> _needsCombat;
    private readonly Func<ushort, bool> _needsGatherer;
    /// <summary>What a craft consumes — lets a purchase see whether anything downstream still needs it.</summary>
    private readonly PurchasePlan.IngredientsOf _ingredientsOf;
    private readonly IStepLog _stepLog;
    private readonly Action<string> _log;

    /// <summary>
    /// The priority list's answer to "anything to run before the story continues?" — null when
    /// none. Set by the plugin; consulted at every quest boundary, never mid-quest.
    /// </summary>
    public Func<ushort?>? PriorityNext { get; set; }

    /// <summary>
    /// The story's next quest regardless of what just finished — used after a priority quest,
    /// where "the quest after the one that completed" is meaningless. Set by the plugin.
    /// </summary>
    public Func<ushort?>? StoryCurrent { get; set; }

    /// <summary>
    /// Whether a quest is on the Main Scenario line. A run started on one is a story run and goes on
    /// into the story; a run started on anything else (a Miner's class quests) runs the priority list
    /// and stops when nothing on it is ready. Set by the plugin; null treats every run as a story run.
    /// </summary>
    public Func<ushort, bool>? IsMainScenario { get; set; }

    /// <summary>
    /// Why the priority list has nothing ready — its first unfinished entry and what it waits on — or
    /// null when it holds nothing unfinished. For the stop line of a run that is not a story run.
    /// </summary>
    public Func<string?>? PriorityWaiting { get; set; }

    /// <summary>
    /// Something to do at a quest boundary before the next quest is chosen — collecting a zone's
    /// aether currents. True while it is still doing it; the run waits, then rolls on. Set by the
    /// plugin; null does nothing.
    /// </summary>
    public Func<bool>? BetweenQuests { get; set; }

    /// <summary>
    /// A priority quest failed: true sets it aside and the run goes on (the list without it, else the
    /// story) instead of faulting. For the quests the plugin queued itself — an aether current quest
    /// whose area the story has not opened yet. Null, or false: fault as ever.
    /// </summary>
    public Func<ushort, string, bool>? SetAside { get; set; }

    /// <summary>A quest finished and the roll-on is waiting on <see cref="BetweenQuests"/>.</summary>
    private ushort? _pendingRollOn;

    /// <summary>The running quest came from the priority list, not the story.</summary>
    private bool _runningPriority;

    /// <summary>This run started on a story quest, so it goes on into the story.</summary>
    private bool _storyRun = true;

    /// <summary>The run in hand started on a story quest (see <see cref="IsMainScenario"/>).</summary>
    public bool IsStoryRun => _storyRun;

    private ushort _questId;
    private DateTime _runStarted;
    private int _questsThisRun;
    private DateTime _stepStarted;
    private bool _awaitingResumeConfirm;
    private QuestPath? _path;
    private int _currentSequence = -1;
    private JobKind? _awaitJobKind;
    private int _awaitGearsetId;
    private DateTime _awaitJobSince;
    private DateTime _awaitJobTry;

    private void AwaitJob(JobKind kind, int gearsetId)
    {
        _awaitJobKind = kind;
        _awaitGearsetId = gearsetId;
        _awaitJobSince = _world.UtcNow;
        _awaitJobTry = _world.UtcNow;
    }
    private QuestSequence? _block;
    private int _stepIndex;
    /// <summary>Index the executor was last given, so a replay of the same step object is a fresh Begin.</summary>
    private int _activeStepIndex = -1;
    private DateTime? _waitingSince;
    private int _replays;
    private QuestSnapshot _lastSnapshot;

    /// <param name="nextQuest">Given a completed quest id, the next MSQ quest to run, or null when the story is blocked or over.</param>
    /// <param name="questLevel">Level a quest requires (0 = unknown, no gate).</param>
    public QuestController(
        IQuestStateReader quests, PathStore paths, StepExecutor executor,
        IStepWorld world, IConditionWorld conditions, IRunPolicy policy,
        Func<ushort, ushort?> nextQuest, Func<ushort, int> questLevel, IStepLog stepLog, Action<string> log,
        PurchasePlan.IngredientsOf? ingredientsOf = null, Func<ushort, bool>? needsHandOrLand = null, Func<ushort, bool>? needsCombat = null,
        Func<ushort, bool>? needsGatherer = null, Quest.DerivedPaths? derived = null,
        Func<ushort, bool>? pickupNeeded = null)
    {
        _derived = derived;
        // Unknown means needed: without the chain to consult, no pick-up is called optional.
        _pickupNeeded = pickupNeeded ?? (_ => true);
        _needsHandOrLand = needsHandOrLand ?? (_ => false);
        _needsCombat = needsCombat ?? (_ => false);
        _needsGatherer = needsGatherer ?? (_ => false);
        _ingredientsOf = ingredientsOf ?? (_ => []);
        _quests = quests;
        _paths = paths;
        _executor = executor;
        _world = world;
        _conditions = conditions;
        _policy = policy;
        _nextQuest = nextQuest;
        _questLevel = questLevel;
        _stepLog = stepLog;
        _log = log;
    }

    /// <summary>
    /// The path to run: the recorded one, else one worked out from the game's own journal data.
    /// A derived path walks, talks and interacts and nothing else — see <see cref="Quest.DerivedPath"/>.
    /// </summary>
    private QuestPath? PathFor(ushort questId) => _paths.ForQuest(questId) ?? _derived?.ForQuest(questId);

    /// <summary>A path is stored for this quest, or can be worked out from the game's journal data.</summary>
    public bool HasPathFor(ushort questId) => PathFor(questId) is not null;

    /// <summary>
    /// What to add to a fault when the path was worked out rather than recorded. A derived path
    /// stalling is the ordinary way it says "this quest wants something the sheets never carried",
    /// and that is worth saying out loud rather than leaving it to look like a bug.
    /// </summary>
    private string DerivedNote => _path?.IsDerived != true
        ? string.Empty
        : " — and this path was worked out from the game's journal data, which names places and nothing else. "
          + "An emote, an item, a duty or a dialogue answer here is yours to do; then Retry";

    /// <summary>The run is paused on the Wake's question: pick up mid-quest, or not.</summary>
    public bool AwaitingResumeConfirm => _awaitingResumeConfirm;

    /// <summary>Answer the Wake's question with yes.</summary>
    public void ConfirmResume()
    {
        if (!_awaitingResumeConfirm) return;
        _awaitingResumeConfirm = false;
        StatusLine = "Resuming.";
        _log("Resume confirmed.");
    }

    /// <summary>Armed: finish the current quest, then stop instead of rolling into the next.</summary>
    public bool StopAfterQuest { get; set; }

    /// <summary>
    /// Armed: run the objectives and stop the moment the quest reaches its hand-in (sequence 255)
    /// instead of travelling back. What batches a day of dailies into one trip home. Reset by Start.
    /// </summary>
    public bool HoldTurnIn { get; set; }

    /// <summary>Armed: finish the current step, then stop — the "Step" button.</summary>
    public bool PauseAfterStep { get; set; }

    /// <summary>
    /// Another plugin's stop after the run (<c>Odysseus.RequestStopAfterRun</c>): the step in flight is
    /// finished, no other is begun, and the run stops at the first point between steps where the
    /// character is free. Never rolls on into the next quest. Set by the plugin; null asks nothing.
    /// </summary>
    public StopRequest? StopRequest { get; set; }

    /// <summary>The step the run is on, or null.</summary>
    public QuestStep? CurrentStep => _block is not null && _stepIndex >= 0 && _stepIndex < _block.Steps.Count ? _block.Steps[_stepIndex] : null;

    /// <summary>The steps still ahead in the current block (the current one first).</summary>
    public IReadOnlyList<QuestStep> RemainingSteps
        => _block is null || _stepIndex >= _block.Steps.Count ? Array.Empty<QuestStep>() : _block.Steps.GetRange(_stepIndex, _block.Steps.Count - _stepIndex);

    /// <summary>Give up on the current step and move to the next — the "Skip" button. Logged as Skipped.</summary>
    public bool SkipStep()
    {
        if (_block is null || _path is null || State is RunState.Idle or RunState.Faulted && _block is null)
            return false;
        if (_stepIndex >= _block.Steps.Count)
            return false;
        var step = _block.Steps[_stepIndex];
        _executor.Cancel();
        _activeStepIndex = -1;
        LogStep(step, "Skipped", "skipped by user");
        _log($"Skipped step {_stepIndex + 1} ({step}) by request.");
        _stepIndex++;
        _waitingSince = null;
        if (State == RunState.Faulted)
            State = RunState.Step; // a skip is also how you get out of a fault
        StatusLine = $"Skipped step {_stepIndex}.";
        return true;
    }

    /// <summary>Run the current step again from the top — the "Stuck?" button. Also clears a fault on that step.</summary>
    public bool RetryStep()
    {
        if (_block is null || _path is null || _stepIndex >= _block.Steps.Count)
            return false;
        _executor.Cancel();
        _activeStepIndex = -1;
        _waitingSince = null;
        if (State == RunState.Faulted)
            State = RunState.Step;
        StatusLine = $"Retrying step {_stepIndex + 1}.";
        _log(StatusLine);
        return true;
    }

    /// <summary>How long the current run has been going; zero when idle.</summary>
    public TimeSpan Elapsed => State is RunState.Idle or RunState.Faulted ? TimeSpan.Zero : _world.UtcNow - _runStarted;

    /// <summary>Quests completed since Start was pressed.</summary>
    public int QuestsThisRun => _questsThisRun;

    public RunState State { get; private set; } = RunState.Idle;
    public string StatusLine { get; private set; } = string.Empty;
    public ushort QuestId => _questId;
    public QuestPath? Path => _path;
    public int Sequence => _currentSequence;
    public int StepIndex => _stepIndex;
    public int StepCount => _block?.Steps.Count ?? 0;
    public string Phase => _executor.PhaseName;
    public QuestSnapshot LastSnapshot => _lastSnapshot;
    /// <summary>Set when the current block was entered by resume rather than from step 0 — the Wake's line in the UI.</summary>
    public string WakeNote { get; private set; } = string.Empty;

    public event Action<ushort>? QuestCompleted;

    /// <summary>
    /// A hand-in is about to happen. Raised as the <c>CompleteQuest</c> step begins, which is the
    /// last moment the bag is still free of whatever the quest is about to give us — the reward
    /// sweep counts here and again at <see cref="QuestCompleted"/>, and banks the difference.
    /// </summary>
    public event Action<ushort>? QuestCompleting;

    private QuestStep? _singleStep;

    /// <summary>
    /// Run exactly one step, then stop. For checking a repaired step from the editor without
    /// committing to the quest — editing a position by hand is guesswork until something walks it.
    /// </summary>
    public bool StepOnce(QuestStep step)
    {
        if (State is not (RunState.Idle or RunState.Faulted))
            return false;
        _singleStep = step;
        _path = null;
        _block = null;
        _executor.Begin(step);
        State = RunState.Step;
        StatusLine = $"Single step: {step}";
        _log($"Step once: {step}");
        return true;
    }

    public bool Start(ushort questId)
    {
        var path = PathFor(questId);
        if (path is null)
        {
            StatusLine = $"No path stored for quest {questId}, and the game's own journal data does not "
                + "place enough of it to work one out — record it first.";
            return false;
        }
        Stop();
        _runStarted = _world.UtcNow;
        _questsThisRun = 0;
        StopAfterQuest = false;
        HoldTurnIn = false;
        // Started by hand on a listed quest: treat it as the priority run it is.
        _runningPriority = PriorityNext?.Invoke() == questId;
        _storyRun = IsMainScenario?.Invoke(questId) ?? true;
        var began = Begin(questId, path);
        // A fresh start, by hand or over IPC, supersedes a stop another plugin asked for earlier.
        if (began)
            StopRequest?.Clear();
        return began;
    }

    private bool Begin(ushort questId, QuestPath path)
    {
        // The class gate. A custom delivery client's unlock quest can only be taken as a Disciple
        // of the Hand or Land — all twelve of them — and on a combat class the NPC simply will not
        // offer it. Switching is the whole fix, and the level that matters is the crafter's, not
        // whatever the character happens to be standing there as.
        var handOrLand = _needsHandOrLand(questId) && !_quests.IsAccepted(questId);
        if (handOrLand && _world.CurrentJobKind is not (JobKind.Crafter or JobKind.Gatherer))
        {
            var set = BestHandOrLand();
            var needed = _questLevel(questId);
            if (set is null)
            {
                Stop();
                StatusLine = $"{path.Name} can only be taken as a Disciple of the Hand or Land, and there is no " +
                             "crafter or gatherer gearset to switch to. Save one, then Start.";
                _log(StatusLine);
                return false;
            }
            if (needed > 0 && set.Level < needed)
            {
                Stop();
                StatusLine = $"{path.Name} needs a Disciple of the Hand or Land at level {needed}; your highest " +
                             $"gearset for one is level {set.Level}. Level up, then Start.";
                _log(StatusLine);
                return false;
            }
            _log($"{path.Name} can only be taken as a Disciple of the Hand or Land — switching to gearset {set.Id}.");
            _world.EquipGearset(set.Id);
            AwaitJob(set.Kind, set.Id);
        }

        // The mirror gate: a quest only a Disciple of War or Magic may take — the Qitari unlock
        // chain, standing there as the culinarian the last quest needed — switches back to a
        // combat gearset the same way.
        if (_needsCombat(questId) && !_quests.IsAccepted(questId)
            && _world.CurrentJobKind is JobKind.Crafter or JobKind.Gatherer)
        {
            GearsetInfo? best = null;
            foreach (var set in _world.Gearsets())
                if (set.Kind == JobKind.Combat && (best is null || set.Level > best.Level))
                    best = set;
            if (best is null)
            {
                Stop();
                StatusLine = $"{path.Name} can only be taken as a Disciple of War or Magic, and there is no " +
                             "combat gearset to switch to. Save one, then Start.";
                _log(StatusLine);
                return false;
            }
            _log($"{path.Name} can only be taken as a Disciple of War or Magic — switching to gearset {best.Id} "
                 + $"(class {best.ClassJobId}, level {best.Level}).");
            _world.EquipGearset(best.Id);
            AwaitJob(JobKind.Combat, best.Id);
        }

        // And the narrow one: a quest only a Disciple of the Land may take — the Qitari opener,
        // offered to a warrior with "not yet available" — needs a gatherer, not any Hand-or-Land.
        if (_needsGatherer(questId) && !_quests.IsAccepted(questId)
            && _world.CurrentJobKind != JobKind.Gatherer)
        {
            GearsetInfo? best = null;
            foreach (var set in _world.Gearsets())
                if (set.Kind == JobKind.Gatherer && (best is null || set.Level > best.Level))
                    best = set;
            var needed = _questLevel(questId);
            if (best is null)
            {
                Stop();
                StatusLine = $"{path.Name} can only be taken as a Disciple of the Land, and there is no " +
                             "gatherer gearset to switch to. Save one, then Start.";
                _log(StatusLine);
                return false;
            }
            if (needed > 0 && best.Level < needed)
            {
                Stop();
                StatusLine = $"{path.Name} needs a Disciple of the Land at level {needed}; your highest " +
                             $"gatherer gearset is level {best.Level}. Level up, then Start.";
                _log(StatusLine);
                return false;
            }
            _log($"{path.Name} can only be taken as a Disciple of the Land — switching to gearset {best.Id} "
                 + $"(class {best.ClassJobId}, level {best.Level}).");
            _world.EquipGearset(best.Id);
            AwaitJob(JobKind.Gatherer, best.Id);
        }

        // The level gate: a quest the character cannot accept yet is a stop with a reason, not a
        // walk to an NPC who will not talk. (QuestFlow does the same.)
        // Not for a Hand-or-Land or Land-only quest: the level that counts there is the crafter's
        // or gatherer's, checked above against the gearset, and PlayerLevel still reads whatever
        // we were standing there as.
        var required = _questLevel(questId);
        var have = _world.PlayerLevel;
        if (!handOrLand && !_needsGatherer(questId) && required > 0 && have > 0 && required > have && !_quests.IsAccepted(questId))
        {
            Stop();
            StatusLine = $"{path.Name} needs level {required}; you are {have}. Level up, then Start.";
            _log(StatusLine);
            return false;
        }

        _singleStep = null;
        _executor.Cancel();
        _questId = questId;
        _path = path;
        _currentSequence = -1;
        _replays = 0;
        WakeNote = string.Empty;
        State = RunState.Select;
        StatusLine = $"Starting {path.Name}";
        _log($"Start quest {questId} ({path.Name}), {path.Sequences.Count} sequences / {path.StepCount} steps.");
        if (path.IsDerived)
            _log($"No path is stored for {path.Name}, so this one was worked out from the game's own journal data: "
                + "it walks, talks and interacts, and will stop and say so if the quest wants anything else.");

        // The Wake's question: this quest is already under way. Ask, if asked to.
        var snap = _quests.Read(questId);
        _awaitingResumeConfirm = _policy.ConfirmBeforeResume && snap.IsAvailable && snap.Sequence > 0;
        if (_awaitingResumeConfirm)
        {
            State = RunState.Reconcile;
            WakeNote = $"{path.Name} is at sequence {snap.Sequence} — the game says so. Resume from there?";
            StatusLine = "Waiting for you: resume?";
        }
        return true;
    }

    public void Stop([System.Runtime.CompilerServices.CallerMemberName] string? by = null)
    {
        _singleStep = null;
        _awaitingResumeConfirm = false;
        _pendingRollOn = null;
        PauseAfterStep = false;
        if (_executor.Status == StepStatus.Running && _executor.Current is { } running && _block is not null)
            LogStep(running, "Cancelled", null);
        _executor.Cancel();
        _world.StopMoving();
        _world.ReleaseDialogue();
        if (State != RunState.Idle)
            _log($"Stopped. (from {by ?? "?"}, quest {_questId}, {State})");
        State = RunState.Idle;
        _block = null;
        _waitingSince = null;
        StatusLine = string.Empty;
    }

    /// <summary>Called every framework tick.</summary>
    public void Tick()
    {
        if (State is RunState.Idle or RunState.Faulted)
            return;

        try
        {
            if (_awaitingResumeConfirm)
            {
                // Parked on the Wake's question with nothing in flight: a stop asked for is taken here.
                if (StopRequest?.Requested == true)
                    StopOnRequest("Stopped at the resume question");
                return; // parked on the Wake's question
            }
            if (_singleStep is not null)
            {
                TickSingleStep();
                return;
            }
            if (_path is null)
                return;
            TickInner();
        }
        catch (Exception ex)
        {
            Fault($"{ex.GetType().Name}: {ex.Message}");
        }
    }

    private void TickSingleStep()
    {
        var phase = _executor.PhaseName;
        State = phase.Contains("Duty") ? RunState.Handoff
            : _world.InCombat ? RunState.Combat
            : phase.StartsWith("Teleport") || phase.StartsWith("Aethernet") ? RunState.Travel
            : RunState.Step;
        StatusLine = $"Single step · {_singleStep} · {phase}";

        switch (_executor.Tick())
        {
            case StepStatus.Done:
                _log($"Step once done: {_singleStep}");
                var done = _singleStep;
                Stop();
                StatusLine = $"Step done: {done}";
                break;
            case StepStatus.Failed:
                var reason = _executor.FailReason;
                _singleStep = null;
                Fault($"single step failed: {reason}");
                break;
        }
    }

    private void TickInner()
    {
        if (_pendingRollOn is { } finished)
        {
            if (StopRequest?.Requested != true && BetweenQuests?.Invoke() == true)
            {
                State = RunState.Advance;
                StatusLine = "Between quests — picking up this zone's aether currents.";
                return;
            }
            _pendingRollOn = null;
            RollOn(finished);
            return;
        }

        if (_quests.IsComplete(_questId))
        {
            _log($"Quest {_questId} ({_path!.Name}) complete.");
            var id = _questId;
            _questsThisRun++;
            QuestCompleted?.Invoke(id);
            // Only when the run is going on: a stop asked for (Stop after, one quest at a time, the
            // level stop) is the stop, not a detour first — Stop after was armed, and the run went
            // collecting Lakeland's currents instead of stopping.
            if (BetweenQuests is not null && GoesOn)
            {
                _pendingRollOn = id;   // asked next tick, then rolled on
                return;
            }
            RollOn(id);
            return;
        }

        // A gearset change fired on the same beat as the first step's mount is dropped by the
        // game without a word — the step waits until the class has actually changed.
        if (_awaitJobKind is { } wantedKind)
        {
            if (_world.CurrentJobKind == wantedKind)
            {
                _log("Job change took.");
                _awaitJobKind = null;
            }
            else
            {
                if (_world.UtcNow - _awaitJobTry > TimeSpan.FromSeconds(2))
                {
                    _awaitJobTry = _world.UtcNow;
                    _world.EquipGearset(_awaitGearsetId);
                }
                if (_world.UtcNow - _awaitJobSince > TimeSpan.FromSeconds(20))
                {
                    Fault($"the gearset change to {_awaitGearsetId} did not take in 20s — change class yourself, then Retry");
                    _awaitJobKind = null;
                }
                StatusLine = "Waiting for the job change to take…";
                return;
            }
        }

        var snap = _quests.Read(_questId);
        _lastSnapshot = snap;
        var sequence = snap.IsAvailable ? snap.Sequence : (byte)0;

        if (HoldTurnIn && sequence == 255)
        {
            _log($"Quest {_questId}: objectives done — holding the turn-in.");
            Stop();
            return;
        }

        if (sequence != _currentSequence)
            EnterSequence(sequence, snap);

        // Another plugin asked for a stop after the run: once the step in flight is over, nothing new begins.
        if (StopRequest?.Requested == true && StopBetweenSteps())
            return;

        if (_block is null || _block.Steps.Count == 0)
        {
            // Nothing for us to do here; the game moves this one along (a duty, a cutscene, a
            // solo instance). Wait, but not forever.
            State = RunState.Advance;
            _waitingSince ??= _world.UtcNow;
            StatusLine = $"Sequence {sequence}: waiting for the game";
            if (_world.UtcNow - _waitingSince > NoBlockMax)
                Fault($"sequence {sequence} has no steps and the game did not advance in {NoBlockMax.TotalMinutes:F0} min{DerivedNote}");
            return;
        }

        if (_stepIndex >= _block.Steps.Count)
        {
            // Every step ran. The sequence should move; give it a moment, then replay the block.
            State = RunState.Advance;
            _waitingSince ??= _world.UtcNow;
            var grace = _replays == 0 && !_world.IsOccupied ? AdvanceGraceIdle : AdvanceGrace;
            var left = grace - (_world.UtcNow - _waitingSince.Value);
            StatusLine = $"Sequence {sequence}: all {_block.Steps.Count} steps done, waiting for the game" +
                         (left > TimeSpan.Zero ? $" ({left.TotalSeconds:F0}s until retry)" : "");
            if (_world.UtcNow - _waitingSince > grace)
            {
                if (_replays >= MaxReplays)
                {
                    Fault($"sequence {sequence} did not advance after {_replays} replays{DerivedNote}");
                    return;
                }
                _replays++;
                _executor.Cancel();
                _activeStepIndex = -1;
                _stepIndex = SelectResumeIndex(_block, snap);
                _waitingSince = null;
                _log($"Sequence {sequence} did not advance — replaying from step {_stepIndex} ({_replays}/{MaxReplays}).");
            }
            return;
        }

        var step = _block.Steps[_stepIndex];
        if (_activeStepIndex != _stepIndex || _executor.Status == StepStatus.Idle)
        {
            _activeStepIndex = _stepIndex;
            if (StepConditions.ShouldSkipStep(step, Conditions, snap))
            {
                _log($"Skip step {_stepIndex} ({step}) — condition holds.");
                _stepStarted = _world.UtcNow;
                LogStep(step, "Skipped", "condition holds");
                _stepIndex++;
                return;
            }
            if (OptionalPickups.Dropped(step, Conditions, _policy.SkipOptionalPickups, _pickupNeeded))
            {
                _log($"Skip step {_stepIndex} ({step}) — picking up quest {step.PickUpQuestId} is optional and nothing ahead needs it.");
                _stepStarted = _world.UtcNow;
                LogStep(step, "Skipped", "optional side-quest pick-up");
                _stepIndex++;
                return;
            }
            if (OptionalPickups.LeadsOnlyToDropped(_block.Steps, _stepIndex, Conditions, _policy.SkipOptionalPickups, _pickupNeeded))
            {
                _log($"Skip step {_stepIndex} ({step}) — it only leads to pick-ups this run is leaving.");
                _stepStarted = _world.UtcNow;
                LogStep(step, "Skipped", "leads only to skipped pick-ups");
                _stepIndex++;
                return;
            }
            if (!PurchasePlan.IsWorthGathering(_block.Steps, _stepIndex, _conditions.ItemCount, _ingredientsOf))
            {
                _log($"Skip step {_stepIndex} ({step}) — its materials only feed crafts that are already made.");
                _stepStarted = _world.UtcNow;
                LogStep(step, "Skipped", "the craft it feeds is already made");
                _stepIndex++;
                return;
            }
            if (!PurchasePlan.IsWorthBuying(_block.Steps, _stepIndex, _conditions.ItemCount, _ingredientsOf))
            {
                _log($"Skip step {_stepIndex} ({step}) — nothing left in this sequence needs it.");
                _stepStarted = _world.UtcNow;
                LogStep(step, "Skipped", "the craft it feeds is already made");
                _stepIndex++;
                return;
            }
            if (snap.IsAvailable && !step.RequiredVariablesMet(snap.Variables.Span))
            {
                _log($"Skip step {_stepIndex} ({step}) — quest variables do not select it ({snap}).");
                _stepStarted = _world.UtcNow;
                LogStep(step, "Skipped", "not selected by quest variables");
                _stepIndex++;
                return;
            }
            // The other gate: a step whose own completion flags are already set is done — the
            // vial was taken, the plant despawned. Chasing it anyway ground a whole afternoon
            // against a mark whose object was gone. Done-ness is per step, not a prefix, so the
            // resume index alone cannot cover this.
            if (snap.IsAvailable && step.CompletionQuestVariablesFlags is { } doneMask && snap.Satisfies(doneMask))
            {
                _log($"Skip step {_stepIndex} ({step}) — its completion flags are already set ({snap}).");
                _stepStarted = _world.UtcNow;
                LogStep(step, "Skipped", "already done per quest variables");
                _stepIndex++;
                return;
            }
            if (!step.IsReplaySafe && _replays > 0)
            {
                _log($"Not replaying step {_stepIndex} ({step}) — not replay-safe; skipping.");
                _stepStarted = _world.UtcNow;
                LogStep(step, "Skipped", "not replay-safe");
                _stepIndex++;
                return;
            }
            if (step.Kind == StepKind.SinglePlayerDuty && !_policy.HandOffSoloDuties)
            {
                Fault("solo duty ahead and the BossMod handoff is off — run it yourself, then Retry");
                return;
            }
            var skipTeleport = StepConditions.ShouldSkipAetheryte(step, Conditions, snap);
            _stepStarted = _world.UtcNow;
            if (step.Kind == StepKind.CompleteQuest)
                QuestCompleting?.Invoke(_questId);
            // Every choice the sequence records, not just this step's: a yes/no is attached to the
            // step that provokes it and the window often opens while a neighbour is running.
            _executor.SequenceChoices = _block.Steps
                .SelectMany(s => (IEnumerable<DialogueChoice>?)s.DialogueChoices ?? [])
                .ToList();
            _executor.Begin(step, skipTeleport, _questId, GroundOnly,
                dutyByHand: step.Kind == StepKind.Duty && !_policy.HandOffDuties);
            _log($"Step {_stepIndex + 1}/{_block.Steps.Count} in seq {sequence}: {step}" +
                 (step.AetheryteShortcut is { } a ? $" via {a}{(skipTeleport ? " (skipped)" : "")}" : ""));
        }

        var phase = _executor.PhaseName;
        State = phase.Contains("Duty") ? RunState.Handoff
            : _world.InCombat ? RunState.Combat
            : phase.StartsWith("Teleport") || phase.StartsWith("Aethernet") ? RunState.Travel
            : RunState.Step;
        StatusLine = $"Seq {sequence} · step {_stepIndex + 1}/{_block.Steps.Count} · {step.Kind} · {_executor.PhaseName}";

        switch (_executor.Tick())
        {
            case StepStatus.Done:
                LogStep(step, "Done", null);
                _stepIndex++;
                _waitingSince = null;
                if (PauseAfterStep)
                {
                    PauseAfterStep = false;
                    _executor.Cancel();
                    _activeStepIndex = -1;
                    var line = $"Paused after step {_stepIndex} of sequence {sequence}. Start resumes from the game's state.";
                    Stop();
                    StatusLine = line;
                }
                break;
            case StepStatus.Failed:
                LogStep(step, "Failed", _executor.FailReason);
                // An NPC that is not there, with more of this sequence still to run, reads as one
                // already dealt with — a "talk to each of these three" block resumed part-done
                // leaves nothing standing where its first name says. Move on rather than fault: if
                // the others are missing too, the block runs out and the replay above says so.
                if (_executor.TargetMissing && _stepIndex + 1 < _block.Steps.Count)
                {
                    _log($"Step {_stepIndex + 1} ({step}) — {_executor.FailReason}; taking it as already done and going on.");
                    _stepIndex++;
                    _waitingSince = null;
                    break;
                }
                Fault($"step {_stepIndex + 1} ({step}) failed: {_executor.FailReason}");
                break;
        }
    }

    private void LogStep(QuestStep step, string outcome, string? reason)
    {
        try
        {
            _stepLog.Record(new StepRecord
            {
                UtcStart = _stepStarted,
                Seconds = Math.Max(0, (_world.UtcNow - _stepStarted).TotalSeconds),
                QuestId = _questId,
                QuestName = _path?.Name ?? string.Empty,
                Sequence = _currentSequence,
                StepIndex = _stepIndex,
                Kind = step.KindName ?? step.Kind.ToString(),
                DataId = step.DataId,
                Outcome = outcome,
                Reason = reason,
                Phase = _executor.PhaseName,
            });
        }
        catch
        {
            // Telemetry must never fault a run.
        }
    }

    /// <summary>After a quest completes: stop, or begin the next one the story allows.</summary>
    /// <summary>The highest crafter or gatherer gearset the character has, or null if there is none.</summary>
    private GearsetInfo? BestHandOrLand()
    {
        GearsetInfo? best = null;
        foreach (var set in _world.Gearsets())
            if (set.Kind is JobKind.Crafter or JobKind.Gatherer && (best is null || set.Level > best.Level))
                best = set;
        return best;
    }

    /// <summary>The run carries on past this quest: nothing asked it to stop here.</summary>
    private bool GoesOn => !StopAfterQuest && _policy.ContinueToNextQuest && StopRequest?.Requested != true
                           && !(_policy.StopAtLevel > 0 && _world.PlayerLevel >= _policy.StopAtLevel);

    /// <summary>
    /// With a stop asked for: true when this tick goes no further — stopped, or holding between steps
    /// for the character to come free. A step in flight runs on, unless it is parked on the player and
    /// the character is free; inside a duty the run's own steps are the way out, so they go on.
    /// </summary>
    private bool StopBetweenSteps()
    {
        var inFlight = _executor.Status == StepStatus.Running;
        if (inFlight && !_executor.WaitingForPlayer)
            return false;
        var verdict = StopRequest!.At(_world.InDuty, _world.InCombat, _world.IsOccupied, _world.UtcNow);
        if (verdict == StopVerdict.Stop)
        {
            StopOnRequest(inFlight ? $"Stopped at step {_stepIndex + 1}, which was waiting for you" : "Stopped between steps");
            return true;
        }
        if (inFlight || verdict == StopVerdict.Carry)
            return false; // the parked step ticks on; or one more step, then ask again
        StatusLine = $"Stopping between steps once the character is free{(_world.InCombat ? " — the fight first" : "")}, as another plugin asked.";
        return true;
    }

    private void StopOnRequest(string what)
    {
        _log($"{what} — another plugin asked for a stop after the run.");
        Stop();
        StatusLine = $"{what}: another plugin asked for a stop. Start picks up from the game's state.";
    }

    private void RollOn(ushort completed)
    {
        var elapsed = _world.UtcNow - _runStarted;
        var count = _questsThisRun;
        void StopWith(string line)
        {
            Stop();
            StatusLine = line;
        }

        // Another plugin asked for a stop: the next quest is the next run. Held until the character is
        // free — the hand-in's cutscene still playing — then stopped, whatever else would have followed.
        if (StopRequest is { Requested: true } stop)
        {
            if (stop.At(_world.InDuty, _world.InCombat, _world.IsOccupied, _world.UtcNow) == StopVerdict.Hold)
            {
                _pendingRollOn = completed; // asked again next tick
                State = RunState.Advance;
                StatusLine = "Quest done — stopping once the character is free, as another plugin asked.";
                return;
            }
            _log("Stopped after the quest — another plugin asked for a stop after the run.");
            StopWith($"Stopped after the quest: another plugin asked — {count} done in {elapsed:h\\:mm}.");
            return;
        }

        if (StopAfterQuest)
        {
            StopWith($"Stopped after the quest, as armed — {count} done in {elapsed:h\\:mm}.");
            return;
        }
        if (!_policy.ContinueToNextQuest)
        {
            StopWith($"Quest complete — {count} done in {elapsed:h\\:mm}.");
            return;
        }
        if (_policy.StopAtLevel > 0 && _world.PlayerLevel >= _policy.StopAtLevel)
        {
            StopWith($"Reached level {_world.PlayerLevel} — stopping as configured ({count} quests, {elapsed:h\\:mm}).");
            return;
        }

        // Priority list first: a ready entry runs before the story continues.
        var wasPriority = _runningPriority;
        _runningPriority = false;
        if (PriorityNext?.Invoke() is { } priority && priority != completed && PathFor(priority) is { } priorityPath)
        {
            _log($"Rolling on to priority quest {priority} ({priorityPath.Name}).");
            _runningPriority = true;
            Begin(priority, priorityPath);
            return;
        }

        // A run that did not start on the story never wanders into it: with nothing on the list ready
        // (the next class quest a few levels off), it stops and says what the list is waiting on.
        if (!_storyRun)
        {
            var waiting = PriorityWaiting?.Invoke();
            StopWith(waiting is null
                ? $"Quest complete — nothing left on the priority list ({count} done in {elapsed:h\\:mm})."
                : $"Quest complete — nothing on the priority list is ready: next is {waiting} ({count} done in {elapsed:h\\:mm}).");
            return;
        }

        // After a story quest, the story continues from it; after a priority quest, from wherever
        // the story actually is.
        var next = wasPriority ? StoryCurrent?.Invoke() : _nextQuest(completed);
        if (next is null)
        {
            StopWith($"No next MSQ quest is available after {completed} — story blocked or finished ({count} quests, {elapsed:h\\:mm}).");
            return;
        }
        var path = PathFor(next.Value);
        if (path is null)
        {
            StopWith($"Next quest {next} has no stored path — do it by hand or record one, then Start.");
            return;
        }
        _log($"Rolling on to {next} ({path.Name}).");
        Begin(next.Value, path); // a level gate inside leaves us stopped with its own reason
    }

    /// <summary>
    /// Run this path on the ground: an allied society circuit in a base-game zone. The daily
    /// rounds are written to fly, and A Realm Reborn's zones were built before flight existed —
    /// a flight through them gets caught on scenery the later ones do not have.
    /// </summary>
    private bool GroundOnly => _path?.IsAlliedSociety == true && _world.InBaseGameZone;

    /// <summary>
    /// Conditions as the run sees them. On a grounded path this reports flight locked, which is
    /// how the data's own mid-air waypoints drop out instead of being walked to.
    /// </summary>
    private IConditionWorld Conditions => GroundOnly ? new GroundedWorld(_conditions) : _conditions;

    /// <summary>
    /// An escort follows you, and the talk with it counts only once it is in the circle: a sequence
    /// that says "talk to the escort, walk to the circle" is walked first and talked after. The
    /// journal data lists the escort before the circle, and Wit as Weaponry (5495) talked to
    /// Loosefrox where he stood, walked off, and needed a replay at every stop. Public and pure.
    /// </summary>
    public static QuestSequence EscortWalksFirst(QuestSequence block, uint escort)
    {
        var talk = block.Steps.FindIndex(s => s.Kind == StepKind.Interact && s.DataId == escort);
        if (talk < 0 || !block.Steps.Skip(talk + 1).Any(s => s.Kind == StepKind.WalkTo))
            return block;
        var walks = block.Steps.Skip(talk + 1).Where(s => s.Kind == StepKind.WalkTo).ToList();
        var steps = block.Steps.Where(s => !walks.Contains(s)).ToList();
        steps.InsertRange(talk, walks);
        return new QuestSequence { Sequence = block.Sequence, Steps = steps };
    }

    private void EnterSequence(int sequence, QuestSnapshot snap)
    {
        _executor.Cancel();
        _activeStepIndex = -1;
        _currentSequence = sequence;
        _block = _path!.Block((byte)sequence);
        if (_block is not null && _executor.EscortOf(_questId) is { } escort)
            _block = EscortWalksFirst(_block, escort);
        _replays = 0;
        _waitingSince = null;
        _stepIndex = _block is null ? 0 : SelectResumeIndex(_block, snap);
        if (_block is not null)
            _stepIndex = SkipStepsAlreadyDealtWith(_block, _stepIndex, MarkerOf);
        WakeNote = _stepIndex > 0 && _block is not null
            ? $"Resumed sequence {sequence} at step {_stepIndex + 1}/{_block.Steps.Count} from the quest's own variables"
            : string.Empty;
        _log($"Sequence {sequence}: {(_block is null ? "no block" : $"{_block.Steps.Count} steps")}, starting at step {_stepIndex}. {snap}");
    }

    /// <summary>What the game's own quest marker says about an NPC we are about to be sent to.</summary>
    public enum Marker
    {
        /// <summary>Too far, or not loaded — the icon proves nothing either way.</summary>
        Unknown,

        /// <summary>Wearing a quest icon: it still has something for us.</summary>
        Marked,

        /// <summary>Stood right there with no icon: whatever this step wanted of it is done.</summary>
        Unmarked,
    }

    /// <summary>Only trust a missing icon on an NPC close enough to be drawn properly.</summary>
    private const float MarkerTrustDistance = 30f;

    private Marker MarkerOf(uint dataId)
    {
        if (_world.HasQuestMarker(dataId))
            return Marker.Marked;
        var distance = _world.DistanceToDataId(dataId);
        return distance is { } d && d <= MarkerTrustDistance ? Marker.Unmarked : Marker.Unknown;
    }

    /// <summary>
    /// Step past the NPCs at the head of a block that visibly have nothing left to say.
    ///
    /// <para>
    /// A "talk to each of these three" sequence carries no completion flags to resume from, so
    /// picking it up part-done starts at the first name again — and that NPC has usually despawned
    /// or gone quiet, which costs the wait and then the whole quest. The icon over their head is
    /// the game answering the question directly.
    /// </para>
    ///
    /// <para>
    /// Only an NPC we can see, close enough for the icon to mean something, is skipped: a missing
    /// icon on someone unloaded or across the zone says nothing, so it stops there and the step runs
    /// as written. And nothing at all is skipped unless some step in the block reads as
    /// <i>marked</i> — a bare icon is also what a client that is not drawing them looks like, and
    /// without one known-good reading the absence of the rest proves nothing. Public and pure so it
    /// can be pinned by tests.
    /// </para>
    /// </summary>
    public static int SkipStepsAlreadyDealtWith(QuestSequence block, int from, Func<uint, Marker> marker)
    {
        var anyMarked = false;
        for (var j = from; j < block.Steps.Count && !anyMarked; j++)
            if (block.Steps[j].DataId is { } id && marker(id) == Marker.Marked)
                anyMarked = true;
        if (!anyMarked)
            return from;

        var i = from;
        while (i < block.Steps.Count - 1)
        {
            var step = block.Steps[i];
            if (step.Kind != StepKind.Interact || step.DataId is not { } id || marker(id) != Marker.Unmarked)
                break;
            i++;
        }
        return i;
    }

    /// <summary>
    /// Where in a block to (re)start, given the live variables. Steps that carry a completion
    /// mask are the landmarks: resume at the first one whose mask is not yet satisfied; if every
    /// tagged step is satisfied, resume just after the last of them; with no tags at all, replay
    /// from the top. A step before that point with no mask of its own can still say it is not done:
    /// its skip-if flags unmet, it is where the run resumes. Public and pure so it can be pinned by tests.
    /// </summary>
    public static int SelectResumeIndex(QuestSequence block, QuestSnapshot snap)
    {
        var firstUnsatisfied = -1;
        var lastSatisfied = -1;
        for (var i = 0; i < block.Steps.Count; i++)
        {
            var flags = block.Steps[i].CompletionQuestVariablesFlags;
            if (flags is null) continue;
            if (snap.Satisfies(flags))
                lastSatisfied = i;
            else if (firstUnsatisfied < 0)
                firstUnsatisfied = i;
        }
        var resume = firstUnsatisfied >= 0 ? firstUnsatisfied
            : lastSatisfied >= 0 ? Math.Min(lastSatisfied + 1, block.Steps.Count)
            : 0;

        // Slings and Arrows (2016): the Fisherman's Bottom talk carries no mask, only "skip once
        // 128 is set", ahead of the Aftcastle talk tagged 64. With nothing set the first tagged
        // step was the Aftcastle, the talk before it was taken as done, and it was never had.
        for (var i = 0; i < resume; i++)
            if (block.Steps[i].SkipConditions?.StepIf?.CompletionQuestVariablesFlags is { } skipWhen && !snap.Satisfies(skipWhen))
                return i;
        return resume;
    }

    private void Fault(string reason)
    {
        if (_runningPriority && State != RunState.Idle && SetAside?.Invoke(_questId, reason) == true)
        {
            _executor.Cancel();
            _world.StopMoving();
            _world.ReleaseDialogue();
            _log($"Setting priority quest {_questId} aside — {reason}. Going on without it.");
            RollOn(_questId);   // the rest of the list, else the story
            return;
        }
        _executor.Cancel();
        _world.StopMoving();
        _world.ReleaseDialogue();
        State = RunState.Faulted;
        StatusLine = reason;
        _log($"FAULT: {reason}");
    }
}
