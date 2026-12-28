using System;
using System.Collections.Generic;
using Dalamud.Configuration;

namespace Odysseus.Config;

/// <summary>
/// Persisted settings. Deliberately flat and small for the framework cut — sections are added as
/// their phases land (see the plan doc's Phases).
/// </summary>
[Serializable]
/// <summary>What happens to cutscenes during a run.</summary>
public enum CutsceneChoice
{
    /// <summary>Skip them: TextAdvance presses Esc, Odysseus confirms, Charon is leased to skip.</summary>
    Skip,
    /// <summary>Watch them: nobody skips; Esc and Yes are the player's.</summary>
    Watch,
    /// <summary>Odysseus does nothing about them: the box's own Charon toggle decides.</summary>
    LeaveToCharon,
}

public sealed class OdysseusConfig : IPluginConfiguration, Services.Run.IRunPolicy
{
    // IRunPolicy — the controller reads these live.
    bool Services.Run.IRunPolicy.HandOffSoloDuties => HandOffSoloDuties;
    bool Services.Run.IRunPolicy.HandOffDuties => HandOffDutiesToTheseus;
    bool Services.Run.IRunPolicy.ContinueToNextQuest => ContinueToNextQuest;
    int Services.Run.IRunPolicy.StopAtLevel => StopAtLevel;
    bool Services.Run.IRunPolicy.ConfirmBeforeResume => EnableResume && ConfirmBeforeResume;

    /// <summary>Bumped when a migration is needed; migrations live in <c>OdysseusPlugin</c>.</summary>
    public int Version { get; set; } = 1;

    // ── Master ──

    /// <summary>
    /// Master switch. Off means Odysseus never drives movement, dialogue or combat — it only
    /// observes. Default OFF: a quest runner that starts walking the moment it is installed is a
    /// bad neighbour.
    /// </summary>
    public bool Enabled { get; set; }

    // ── Run ──

    /// <summary>
    /// Keep going into the next MSQ quest once the current one completes. Off means one quest at
    /// a time and stop, which is what you want while a path is still being proven.
    /// </summary>
    public bool ContinueToNextQuest { get; set; } = true;

    /// <summary>
    /// Between quests, in a zone where flying is not yet unlocked: queue its aether current quests
    /// that can be taken now, and collect its loose currents once. Off by default.
    /// </summary>
    public bool AutoAetherCurrents { get; set; }

    /// <summary>Flight window: the zone's aether currents still to get, and their quests' givers, on the map and minimap.</summary>
    public bool CurrentsOnMap { get; set; }

    /// <summary>With <see cref="CurrentsOnMap"/>: the ones already held as well, ticked — flying zones included.</summary>
    public bool CollectedCurrentsOnMap { get; set; }

    /// <summary>
    /// Stop when the character reaches this level. 0 = no level stop. Useful for keeping an alt
    /// under a duty's sync level, or parking a trial account before its cap.
    /// </summary>
    public int StopAtLevel { get; set; }

    /// <summary>
    /// Which Grand Company to join when the story asks (The Company You Keep). 0 = not chosen —
    /// the run stops at that fork and says so. 1 Maelstrom, 2 Twin Adder, 3 Immortal Flames.
    /// Ignored once the character has joined one.
    /// </summary>
    public byte PreferredGrandCompany { get; set; }

    /// <summary>
    /// Choose optional quest rewards by <see cref="RewardPickOrder"/>. Off means the reward window
    /// waits for you — the run pauses there and says so.
    /// </summary>
    public bool PickQuestRewards { get; set; } = true;

    /// <summary>
    /// The v0.2.21 watch toggle, replaced by <see cref="Cutscenes"/>. Kept only so a saved true is
    /// carried over once at load (<see cref="MigrateCutscenes"/>), then cleared.
    /// </summary>
    public bool WatchCutscenes { get; set; }

    /// <summary>
    /// Cutscenes during runs: skipped (the default), watched — the roleplay choice — or left to Charon's
    /// own toggle. Watching tells TextAdvance and Charon not to skip and leaves "Skip cutscene?" to the
    /// player (Esc, then Yes, skips the one in front of you).
    /// </summary>
    public CutsceneChoice Cutscenes { get; set; } = CutsceneChoice.Skip;

    /// <summary>Carries the old watch toggle over to <see cref="Cutscenes"/>. True if it changed anything.</summary>
    public bool MigrateCutscenes()
    {
        if (!WatchCutscenes)
            return false;
        Cutscenes = CutsceneChoice.Watch;
        WatchCutscenes = false;
        return true;
    }

    /// <summary>
    /// Press Accept, choose the reward and press Complete on quest windows when no run is going — for
    /// questing by hand. Off by default.
    /// </summary>
    public bool QuestWindowsOutsideRuns { get; set; }

    /// <summary>A marker and a line to every object showing a quest icon. Off by default.</summary>
    public bool QuestTargetIndicators { get; set; }

    /// <summary>
    /// The rules for an optional reward, first that matches wins. Empty is the default order
    /// (gear coffer, HQ gear, vendor value, gil, gear for the job); read through RewardPicker.Normalise.
    /// </summary>
    public List<Services.Run.RewardRule> RewardPickOrder { get; set; } = [];

    /// <summary>Answer the "you will not be able to receive all the…" warning with Yes and keep going.</summary>
    public bool AcceptRewardOvercap { get; set; } = true;

    /// <summary>
    /// Leave the side quests a path picks up on the way — The Key to Victory's detour into The Peaks
    /// for two of them — unless the story or the priority list needs one. Off by default: the
    /// paths were written to collect them, and a later side chain may be glad of them.
    /// </summary>
    public bool SkipOptionalPickups { get; set; }

    /// <summary>
    /// Run a quest with no recorded path off the game's own journal data — where the quest giver
    /// stands, where each objective points, and who takes it back. It walks, talks and interacts
    /// and nothing else; a quest that wants an emote, an item or a duty stops and says so.
    /// </summary>
    public bool DeriveMissingPaths { get; set; } = true;

    /// <summary>Advance subtitle boxes and confirm cutscene skips ourselves — works without TextAdvance.</summary>
    public bool AutoAdvanceDialogue { get; set; } = true;

    /// <summary>Draw the route to the active step in the world — vnavmesh's live waypoints, or a straight line to the mark.</summary>
    public bool ShowQuestLine { get; set; } = true;

    /// <summary>
    /// Gather with Demeter — quest gathers and gathered deliveries — rather than handing to
    /// GatherBuddy's auto-gather lists. Off, or Demeter not installed, everything falls back to the
    /// handoff. (The name is from when the gatherer was Odysseus's own; kept so the saved choice holds.)
    /// </summary>
    public bool OwnGathering { get; set; } = true;

    /// <summary>
    /// Legacy: the gather lists live in Demeter now, which brings these over once on its first load.
    /// Kept, unread, so they survive until it has; drop in a later release.
    /// </summary>
    public List<Services.Gathering.GatherList> GatherLists { get; set; } = [];

    /// <summary>Which plugin paths and moves the character: "vnavmesh" (default) or "Ariadne".</summary>
    public string PathingProvider { get; set; } = Services.Ipc.VnavIpc.VnavmeshProvider;

    /// <summary>Which plugin crafts for Craft steps and deliveries: "Artisan" (default) or "Hephaestus".</summary>
    public string CraftProvider { get; set; } = Services.Ipc.CrafterChoice.ArtisanProvider;

    /// <summary>Which plugin fights a solo duty: "BossMod Reborn" (default) or "Minerva".</summary>
    public string DutyAiProvider { get; set; } = Services.Ipc.PluginPresence.BossModRebornProvider;

    /// <summary>
    /// The Minerva preset to hold a fight under. Empty just switches its dodging on, which is what
    /// a duty runner with no opinion about clearance wants; a name lets the preset decide how it
    /// fights. Only read when Minerva is the chosen duty AI.
    /// </summary>
    public string MinervaPreset { get; set; } = string.Empty;

    /// <summary>Legacy, as <see cref="GatherLists"/>: Demeter's own setting now, brought over once.</summary>
    public int RepairAtPercent { get; set; } = 30;

    /// <summary>Legacy, as <see cref="GatherLists"/>: Demeter's own setting now, brought over once.</summary>
    public Services.Gathering.GatherHome GatherHome { get; set; } = Services.Gathering.GatherHome.Stay;

    // ── Priority quests ──

    /// <summary>The list, in priority order. Only meaningful while <see cref="PersistPriorityList"/> is on.</summary>
    public List<ushort> PriorityQuests { get; set; } = [];

    /// <summary>
    /// Which crafting job makes delivery items: 0..7 for CRP, BSM, ARM, GSM, LTW, WVR, ALC, CUL,
    /// or -1 to stay on whatever job you are already on when it can make the item.
    ///
    /// <para>
    /// It matters because Artisan switches the character to the recipe's job. Picking the first
    /// recipe in the sheet meant being pulled onto Carpenter mid-run with no say in it.
    /// </para>
    /// </summary>
    public int DeliveryCraftJob { get; set; } = -1;

    /// <summary>
    /// Sell what crafter and gatherer quests hand over, at the next vendor a run opens.
    ///
    /// <para>
    /// Off by default — it disposes of your things, and an opt-out would be the wrong way round for
    /// that. Only what a quest measurably added to the bag is ever offered, capped at that many, so
    /// a reward of one Venture cannot reach the stack behind it. A vendor sale is recoverable from
    /// the buyback list; that is why this sells rather than discards.
    /// </para>
    /// </summary>
    public bool SellQuestRewards { get; set; }

    /// <summary>
    /// What is banked and not yet sold. Persisted because the vendor is rarely the next thing a run
    /// reaches, and a hand-in should still be swept up after a restart.
    /// </summary>
    public List<Services.Quest.PendingSale> PendingRewardSales { get; set; } = [];

    /// <summary>
    /// Spend scrips without being asked, when a turn-in would otherwise overcap. Off by default:
    /// spending is irreversible and the cap guard already stops the waste, so this only exists to
    /// keep a long run from stalling.
    /// </summary>
    public bool AutoSpendScrips { get; set; }

    /// <summary>Crafters' scrips go on the master recipe books this character does not know.</summary>
    public bool SpendOnRecipeBooks { get; set; } = true;

    /// <summary>Gatherers' scrips go on the regional folklore tomes this character does not know.</summary>
    public bool SpendOnFolklore { get; set; } = true;

    /// <summary>Items opted into buying with scrips, in preference order. Empty until you tick some.</summary>
    public List<Services.Deliveries.SpendEntry> SpendList { get; set; } = [];

    /// <summary>Scrips left untouched when spending, so it makes room rather than stripping the balance.</summary>
    public int SpendReserve { get; set; } = 500;

    /// <summary>
    /// Where the quest paths live. Empty means the plugin's own config folder.
    ///
    /// <para>
    /// Point several installs at one folder and they share the paths saved there. Only paths of
    /// your own need it: the converted library ships with every build (see NOTICE.md).
    /// </para>
    /// </summary>
    public string PathsDirectory { get; set; } = string.Empty;

    /// <summary>
    /// Where Path Editor saves go: the central fixes folder every character reads (the repo's
    /// Assets/PathFixes on a dev machine, so fixes ship). Blank: this install's own paths folder.
    /// </summary>
    public string PathEditsDirectory { get; set; } = string.Empty;

    /// <summary>
    /// Aetherytes the game would not attune, per character (content id → aetheryte → the scenario quest
    /// the story stood at then). Skipped while the story stands there; tried again once it has moved.
    /// </summary>
    public Dictionary<ulong, Dictionary<uint, ushort>> RefusedAttunes { get; set; } = new();

    /// <summary>
    /// Leve levelling, per character (content id): which crafters to level and how far. Per character
    /// because every client launched from one XIVLauncher shares this file.
    /// </summary>
    public Dictionary<ulong, LeveLevelingSettings> LeveLeveling { get; set; } = new();

    /// <summary>
    /// What each levemete's list was seen to hold (levemete ENpc id → leve ids). The sheets do not
    /// say which levemete gives a crafting leve out; the run learns it here, for every character.
    /// </summary>
    public Dictionary<uint, List<ushort>> LeveOffers { get; set; } = new();

    /// <summary>
    /// Keep the chocobo companion summoned while running, feeding it a Gysahl Green whenever the
    /// timer runs low. Does nothing until "My Little Chocobo" is done, and never spends a green in
    /// a city or a duty, where the companion is not allowed anyway.
    /// </summary>
    public bool KeepChocoboOut { get; set; }

    /// <summary>Keep the priority list across sessions. Off = it lasts until the client closes.</summary>
    public bool PersistPriorityList { get; set; } = true;

    /// <summary>Drop priority entries automatically once the game says the quest is complete.</summary>
    public bool AutoRemoveCompletedPriority { get; set; } = true;

    // ── The Wake (resume) ──

    /// <summary>
    /// Pick up an interrupted quest where the game says it stopped, rather than restarting the
    /// quest. The whole point of the Wake — on by default, with the prompt below as the valve.
    /// </summary>
    public bool EnableResume { get; set; } = true;

    /// <summary>
    /// Ask before resuming instead of resuming automatically. Off = auto-resume; game state is
    /// authoritative so confidence is not the question it was for dungeons.
    /// </summary>
    public bool ConfirmBeforeResume { get; set; }

    // ── Handoffs ──

    /// <summary>Hand solo instanced duties to BossMod Reborn's AI. Off = stop at the entrance and wait for you.</summary>
    public bool HandOffSoloDuties { get; set; } = true;

    /// <summary>Hand full duties (dungeons, trials) inside a quest to Theseus. Off = stop at the entrance and wait for you.</summary>
    public bool HandOffDutiesToTheseus { get; set; } = true;

    // ── Fleet ──

    /// <summary>
    /// Publish this character's quest position on the Daedalus relay so the fleet window on any
    /// box can show it. Read-only: nothing on the wire changes what this box does.
    /// </summary>
    public bool PublishFleetStatus { get; set; } = true;

    /// <summary>A peer unheard from for this long is drawn as stale in the fleet window.</summary>
    public float PeerStaleSeconds { get; set; } = 10f;

    // ── Look ──

    /// <summary>Day (light blue) or Dusk (slate). Applied to every Odysseus window.</summary>
    public Windows.ThemeMode Theme { get; set; } = Windows.ThemeMode.Day;

    /// <summary>
    /// Main window shows only the essentials — state, quest, step, progress, one control row — and
    /// folds everything else away. For running in the corner of the screen.
    /// </summary>
    public bool CompactMode { get; set; }

    /// <summary>The main window is minimized to its edge tab (it pops out while pointed at).</summary>
    public bool MinimizedToTab { get; set; }

    /// <summary>
    /// The v0.2.19 "Right edge" setting, replaced by <see cref="EdgeTabEdge"/>. Kept only so a saved true
    /// is carried over once at load (<see cref="MigrateEdgeTab"/>), then cleared.
    /// </summary>
    public bool EdgeTabRightSide { get; set; }

    /// <summary>Which screen edge the edge tab sits on — set by dragging the tab there.</summary>
    public Windows.Dock.DockEdge EdgeTabEdge { get; set; } = Windows.Dock.DockEdge.Left;

    /// <summary>Where along its edge the tab's centre sits, as a fraction (0.5 = the middle).</summary>
    public float EdgeTabAlong { get; set; } = 0.5f;

    /// <summary>Carries the old Right edge setting over to <see cref="EdgeTabEdge"/>. True if it changed anything.</summary>
    public bool MigrateEdgeTab()
    {
        if (!EdgeTabRightSide)
            return false;
        EdgeTabEdge = Windows.Dock.DockEdge.Right;
        EdgeTabRightSide = false;
        return true;
    }

    // ── Diagnostics ──

    /// <summary>Show the debug section and verbose step logging.</summary>
    public bool DebugMode { get; set; }
}

/// <summary>What one character levels with crafting leves.</summary>
public sealed class LeveLevelingSettings
{
    /// <summary>ClassJob rows of the crafters to level.</summary>
    public List<uint> Jobs { get; set; } = [];

    /// <summary>Stop levelling a class once it reaches this.</summary>
    public int TargetLevel { get; set; } = 50;

    /// <summary>Go on doing leves, for gil, with classes that have reached the target.</summary>
    public bool KeepGoing { get; set; }

    /// <summary>Allowances never to spend.</summary>
    public int AllowanceReserve { get; set; }

    /// <summary>The items are made and handed in high quality, which pays double.</summary>
    public bool HighQuality { get; set; } = true;

    /// <summary>Buy better crafting and gathering gear from gil vendors between leves; Charon puts it on.</summary>
    public bool BuyGear { get; set; }

    /// <summary>With <see cref="BuyGear"/>: sell the main-hand and off-hand tools that were replaced.</summary>
    public bool SellOldTools { get; set; }

    /// <summary>Gil that buying gear never takes the character under.</summary>
    public int GilToKeep { get; set; } = 20_000;

    /// <summary>What crafting materials that cannot be gathered, hunted or bought for gil may be paid for with. None until the player says so.</summary>
    public Services.Leves.LeveCurrency Spend { get; set; }
}
