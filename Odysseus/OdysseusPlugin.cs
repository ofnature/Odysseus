using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using Dalamud.Game.Command;
using Dalamud.Interface.Windowing;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using Odysseus.Config;
using Odysseus.Services.Fleet;
using Odysseus.Services.Ipc;
using Odysseus.Services.Paths;
using Odysseus.Services.Quest;
using Odysseus.Services.Run;
using Odysseus.Windows;
using static Odysseus.Service;

namespace Odysseus;

/// <summary>
/// Odysseus — automated Main Scenario questing.
///
/// <para>
/// He took the long way home and it took ten years. This plugin walks the Main Scenario the same
/// way — quest by quest, zone by zone — and treats the wake behind the ship as the feature that
/// matters: an interrupted quest resumes where the game says it stopped.
/// </para>
///
/// <para>Design and phased scope live in <c>odysseus-plan.md</c> at the repo root (local-only).</para>
/// </summary>
public sealed class OdysseusPlugin : IDalamudPlugin
{
    private const string CommandMain = "/odysseus";
    private const string CommandShort = "/od";

    public static string PluginVersion { get; } =
        Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "0.0.0";

    private readonly WindowSystem _windowSystem = new("Odysseus");
    private readonly OdysseusConfig _config;
    private readonly PluginPresence _presence;
    private readonly IQuestStateReader _quests;
    private readonly QuestCatalog _catalog;
    private readonly PathStore _pathStore;
    private Services.Quest.QuestGateway _questGateway = null!;
    private Services.Quest.DerivedPaths _derived = null!;
    private readonly GameStepWorld _world;
    private readonly QuestController _controller;
    private readonly StoryFrontier _frontier;
    private readonly PriorityList _priority;
    private readonly PriorityWorld _priorityWorld;
    private readonly Services.Tribes.TribeCatalog _tribes;
    private readonly Services.Tribes.TribeState _tribeState;
    private readonly Services.Tribes.TribeRunner _tribeRunner;
    private readonly Services.Deliveries.DeliveryRunner _deliveryRunner;
    private readonly Services.Leves.LeveRunner _leveRunner;
    private readonly Services.Deliveries.SpendRunner _spender;
    private readonly Services.Deliveries.ScripShop _scripShop;
    private System.DateTime _booksAsked;
    private readonly RewardLedger _rewardLedger;
    private readonly RewardSeller _seller;
    private readonly GameChestWorld _chestWorld;
    private readonly ChestWithdrawer _withdrawer;
    private readonly Services.Flight.CurrentCollector _collector;
    private readonly Services.Travel.AttuneRunner _attuner;
    private readonly FlightWindow _flightWindow;
    private readonly Services.Flight.AetherCurrentCatalog _currents;
    private readonly Services.Flight.FlightState _flight;
    private readonly Services.Flight.GameMapMarkers _mapMarkers;
    private readonly Services.Travel.AetheryteCatalog _aetherytes;
    private uint _heldForStory;
    private readonly JournalWindow _journalWindow;
    private readonly System.Collections.Generic.Queue<byte> _tribeQueue = new();
    private System.DateTime _lastQueueNote;
    private readonly TribesWindow _tribesWindow;
    private readonly Services.Deliveries.DeliveryCatalog _deliveries;
    private readonly DeliveriesWindow _deliveriesWindow;
    private readonly LevesWindow _levesWindow;
    private System.DateTime _lastPrune;
    private readonly RunLog _runLog;
    private readonly FleetPublisher _fleet;
    // Whole runs that end (story run, society dailies, deliveries) go to Charon, which passes them to
    // Styx for Discord.
    private readonly Services.Report.RunReportWatch _runReports = new();
    private readonly Services.Ipc.CharonReport _charonReport;
    private readonly Services.Run.ChocoboKeeper _chocobo;
    private readonly OdysseusIpc _ipc;
    private readonly ConfigWindow _configWindow;
    private readonly MainWindow _mainWindow;
    private readonly Windows.Dock.DockLayoutShare _dockLayout;
    private readonly QuestLineOverlay _questLine;
    private readonly VnavIpc _vnav;
    private readonly Services.Quest.QuestObjectives _objectives = new();
    private readonly DebugWindow _debugWindow;
    private readonly Services.Gathering.DemeterGatherer _ownGatherer;
#if DEBUG
    // The work-list bench: debug builds only, so a release carries no half-finished feature.
    private readonly Services.Work.WorkList _workList = new();
    private readonly Services.Work.WorkRunner _workRunner;
    private readonly WorkbenchWindow _workbenchWindow;
    private readonly Services.Leves.ShopTest _shopTest;
#endif
    private readonly FleetWindow _fleetWindow;
    private readonly PathEditorWindow _pathEditorWindow;
    private readonly LogWindow _logWindow;
    private readonly PathRecorder _recorder = new();
    private readonly Services.Run.DialogueStagehand _stagehand = new();
    /// <summary>Dialogue and hand-over lent to another plugin over IPC (Parcae), while nothing of ours runs.</summary>
    private readonly Services.Run.AssistLease _assist = new();
    /// <summary>Another plugin's stop after the run in hand (Argus, before it moves the character), over IPC.</summary>
    private readonly Services.Run.StopRequest _stopRequest = new();
    private Services.Ipc.CharonCutsceneIpc _charonCutscenes = null!;
    private Services.Ipc.CharonTurnInIpc _charonTurnIns = null!;
    private Services.Run.QuestWindowHelper _questWindows = null!;
    private Windows.QuestTargetOverlay _questTargets = null!;
    private readonly RecorderFeed _recorderFeed;

    public OdysseusPlugin(IDalamudPluginInterface pluginInterface)
    {
        // Create<T> constructs a T. It must be given the service holder, never this plugin —
        // see Service for why that distinction silently kills the client.
        pluginInterface.Create<Service>();
        OpenOwnLog(); // needs the services above; before them it is a load error

        // Everything below is wrapped so a construction failure lands in a file we control —
        // Dalamud's own log stops writing once it hits its size cap, and "failed to load" is all
        // the installer says.
        try
        {
        _config = PluginInterface.GetPluginConfig() as OdysseusConfig ?? new OdysseusConfig();
        OdysseusTheme.SetMode(_config.Theme);
        _presence = new PluginPresence(PluginInterface);
        _quests = new QuestStateReader(fault => Log.Warning($"Quest state read failed. {fault}"));
        _catalog = new QuestCatalog(DataManager, message => Warn(message));

        // Several installs can share one folder — that is the multi-account answer, and it needs
        // nobody to redistribute anybody's data. A pack put beside the DLL by hand is still read
        // under it; none is shipped.
        _pathStore = new PathStore(
            _config.PathsDirectory.Length > 0
                ? _config.PathsDirectory
                : System.IO.Path.Combine(PluginInterface.ConfigDirectory.FullName, "paths"),
            message => Say(message),
            Services.Paths.PathPack.ShippedPath(PluginInterface.AssemblyLocation.DirectoryName),
            System.IO.Path.Combine(PluginInterface.AssemblyLocation.DirectoryName ?? string.Empty,
                Services.Paths.PathPack.AssetFolder, "PathFixes"),
            _config.PathEditsDirectory);

        var aetherytes = _aetherytes = new Services.Travel.AetheryteCatalog(DataManager, message => Warn(message));
        var duties = new DutyCatalog(DataManager, message => Warn(message));
        // Built here rather than with the rest of the delivery services: the step world buys through
        // the shop half for PurchaseItem steps and hands Craft/Gather steps to the same Artisan and
        // GatherBuddy the deliveries use, so all of it has to exist first.
        var deliveryWorld = new Services.Deliveries.GameDeliveryWorld(DataManager, message => Warn(message));
        // Artisan or Hephaestus, as Settings says — read on every call, so a switch is immediate.
        var artisan = new CrafterChoice(
            new ArtisanIpc(PluginInterface, message => Warn(message)),
            new HephaestusIpc(PluginInterface, message => Warn(message)),
            () => _config.CraftProvider);
        var gatherBuddy = new GatherBuddyIpc(PluginInterface, message => Warn(message));
        var recipes = new Services.Deliveries.RecipeLookup(DataManager, message => Warn(message));
        var ingredients = new Services.Deliveries.IngredientSource(DataManager, quest => _quests.IsComplete((ushort)quest), message => Warn(message));
        var making = new ItemMaking(artisan, gatherBuddy, recipes, ingredients,
            () => _config.DeliveryCraftJob, () => deliveryWorld.CurrentCraftType, id => deliveryWorld.ItemCount(id));
        var vnav = new VnavIpc(PluginInterface, message => Warn(message)) { Provider = _config.PathingProvider };
        _vnav = vnav;
        _world = new GameStepWorld(
            ClientState, ObjectTable, Condition, GameGui, TargetManager, DataManager,
            vnav,
            new DaedalusIpc(PluginInterface, message => Warn(message)),
            // Odysseus picks optional rewards itself now (RewardPicker): TextAdvance is told not to, so
            // the two never act on the same window.
            new TextAdvanceIpc(PluginInterface, () => false, message => Warn(message), () => _config.Cutscenes == CutsceneChoice.Skip),
            new LifestreamIpc(PluginInterface, message => Warn(message)),
            aetherytes,
            new TheseusIpc(PluginInterface, message => Warn(message)),
            new ChatCommandSender(message => Warn(message)),
            duties,
            _quests, deliveryWorld, making, message => Say(message),
            // A path note is for the player: chat is where they are looking, and it stays put.
            message => { try { Service.ChatGui.Print(message); } catch { /* chat is never worth a fault */ } });
        _world.Minerva = new MinervaIpc(PluginInterface, message => Warn(message));
        _world.Snipe = new SnipeSkipper(GameInterop, message => Warn(message));
        _world.Doors = new Services.Travel.Doorways(() => _pathStore.All);
        _world.SavedRefusals = _config.RefusedAttunes;
        _world.PickRewards = () => _config.PickQuestRewards;
        _stagehand.SkipCutscenes = () => _config.Cutscenes == CutsceneChoice.Skip;
        if (_config.MigrateCutscenes())
            SaveConfig();
        _questWindows = new Services.Run.QuestWindowHelper(_world);
        _charonCutscenes = new Services.Ipc.CharonCutsceneIpc(PluginInterface);
        _charonTurnIns = new Services.Ipc.CharonTurnInIpc(PluginInterface);
        _world.RewardOrder = () => Services.Run.RewardPicker.Normalise(_config.RewardPickOrder);
        _world.SaveRefusals = SaveConfig;
        Service.ChatGui.ChatMessage += OnChatMessage;
        _battlehorn = new BattlehornAssigner(_world, DataManager, message => Say(message));
        _world.Battlehorn = _battlehorn;
        _recorderFeed = new RecorderFeed(_world, _quests, aetherytes, duties);
        var dialogue = new DialogueCatalog(DataManager, message => Warn(message));
        _runLog = new RunLog(
            System.IO.Path.Combine(PluginInterface.ConfigDirectory.FullName, "runlog.jsonl"),
            message => Warn(message));
        _frontier = new StoryFrontier(_quests, _catalog, () => _config.PreferredGrandCompany);
        // The 1,030 quests nobody has recorded: walked, talked and interacted from what the game's
        // own journal data says, when the store has nothing.
        _derived = new Services.Quest.DerivedPaths(
            new Services.Quest.GameQuestGeometry(DataManager, message => Warn(message)),
            () => _config.DeriveMissingPaths);
        var questExecutor = new StepExecutor(_world, dialogue, () => _config.AcceptRewardOvercap);
        _controller = new QuestController(_quests, _pathStore, questExecutor, _world, _world, _config,
            _frontier.Next,
            id => _catalog.ById(id)?.ClassJobLevel ?? 0,
            _runLog, message => Say(message),
            // Lets a purchase step see whether the craft it feeds is already made.
            itemId => making.Ingredients(itemId, 1).Select(i => i.ItemId).ToList(),
            // Custom delivery unlocks can only be taken as a crafter or gatherer.
            id => _catalog.ById(id)?.NeedsHandOrLand ?? false,
            id => _catalog.ById(id)?.NeedsCombat ?? false,
            id => _catalog.ById(id)?.NeedsGatherer ?? false,
            _derived,
            // A pick-up is optional unless the story needs it, or something on the priority list
            // does — followed back through the sheet's own prerequisite links. The list is built a
            // few lines below; this only runs once the plugin is up.
            id => _catalog.StoryNeeds(id) || _priority!.Contains(id) || _catalog.PrerequisitesOf(_priority!.Ids).Contains(id));

        // Priority list: saved in config only while the persist toggle is on.
        _priority = new PriorityList(_catalog, _config.PriorityQuests, _config.PersistPriorityList, ids =>
        {
            _config.PriorityQuests = new System.Collections.Generic.List<ushort>(ids);
            PluginInterface.SavePluginConfig(_config);
        })
        { AutoRemoveCompleted = _config.AutoRemoveCompletedPriority };
        _priorityWorld = new PriorityWorld(_quests, _pathStore, () => _world.PlayerLevel, _derived);
        _controller.PriorityNext = () => _priority.NextReady(_priorityWorld);
        _controller.StoryCurrent = () => _frontier.Current()?.QuestId;
        _controller.IsMainScenario = IsStoryQuest;
        _controller.PriorityWaiting = () => _priority.Entries(_priorityWorld)
            .Where(e => e.Status != Services.Quest.PriorityStatus.Complete)
            .Select(e => $"{e.Name} ({e.Detail})")
            .FirstOrDefault();
        _controller.StopRequest = _stopRequest;

        // Reward sweep. The ledger measures across the hand-in — counted as the CompleteQuest step
        // begins and again when the quest is confirmed complete — so only what the quest actually
        // added is ever offered to a vendor.
        var rewards = new QuestRewards(DataManager, message => Warn(message));
        _rewardLedger = new RewardLedger(_config.PendingRewardSales);
        _controller.QuestCompleting += id => _rewardLedger.Before(id, rewards.Candidates(id), itemId => deliveryWorld.ItemCount(itemId));
        _controller.QuestCompleted += id =>
        {
            var gained = _rewardLedger.After(id, itemId => deliveryWorld.ItemCount(itemId));
            if (gained.Count == 0) return;
            Log.Information($"Quest {id} rewards banked for selling: " +
                            string.Join(", ", gained.Select(g => $"{g.Quantity} × {g.ItemId}")));
            SaveRewardLedger();
        };
        _seller = new RewardSeller(
            new GameSellWorld(DataManager, () => deliveryWorld.IsShopOpen(0), itemId => deliveryWorld.ItemCount(itemId),
                message => Say(message)),
            _rewardLedger, () => _config.SellQuestRewards, SaveRewardLedger);

        // Fetching from the FC chest. Manual only, and gated on the chest window being open — that
        // window is the transfer session, so there is no version of this that works from anywhere.
        _chestWorld = new GameChestWorld(GameGui, DataManager, id => deliveryWorld.ItemCount(id), message => Say(message));
        _withdrawer = new ChestWithdrawer(_chestWorld);

        _tribes = new Services.Tribes.TribeCatalog(DataManager, message => Warn(message));
        _tribeState = new Services.Tribes.TribeState(_tribes, message => Warn(message));
        _tribeRunner = new Services.Tribes.TribeRunner(_world, _tribeState, _controller,
            new StepExecutor(_world, dialogue, () => _config.AcceptRewardOvercap), message => Say(message))
        {
            StopRequest = _stopRequest,
        };

        _chocobo = new Services.Run.ChocoboKeeper(_world, () => _config.KeepChocoboOut && BusyForOthers(), ChocoboUnlocked);

        _charonReport = new Services.Ipc.CharonReport(pluginInterface);
        _fleet = new FleetPublisher(
            new RelayIpc(PluginInterface, message => Warn(message)),
            BuildFleetStatus,
            () => _config.PublishFleetStatus);

        _configWindow = new ConfigWindow(_config, SaveConfig, _presence, _pathStore,
            _priority, _priorityWorld, _catalog,
            () => _rewardLedger.Pending.Sum(p => p.Quantity));
        _configWindow.OpenLogFolder = OpenLogFolder;
        _configWindow.SendTestReport = () =>
        {
            _charonReport.Send($"TEST - quest run ended: Reached level 50 ({DateTime.Now:HH:mm:ss})");
            Say($"Discord report (test): {_charonReport.LastResult}");
            return _charonReport.LastResult;
        };
#if DEBUG
        // Importing and exporting are the developer's: a release ships what they produce instead.
        _configWindow.DrawPathImport = new PathImportPanel(_pathStore,
            QuestionableImporter.DefaultBundlePath(PluginInterface.ConfigDirectory.Parent?.FullName ?? string.Empty),
            Services.Paths.PathPack.SourceAssetPath(PluginInterface.AssemblyLocation.DirectoryName)).Draw;
#endif
        _configWindow.QuestWindowsStatus = () => QuestWindowsStatus;
        _configWindow.QuestTargetsDrawn = () => QuestTargetsDrawn;
        _pathEditorWindow = new PathEditorWindow(
            _pathStore, _catalog, _controller, _recorder,
            () => ClientState.TerritoryType,
            () => ObjectTable.LocalPlayer?.Position ?? System.Numerics.Vector3.Zero,
            () => TargetManager.Target?.BaseId);
        _logWindow = new LogWindow(_runLog);
        _debugWindow = new DebugWindow(_quests, _catalog,
            needs => _withdrawer.Start(needs) is var queued && queued > 0
                ? $"Fetching {queued} {(queued == 1 ? "kind" : "kinds")} of item from the FC chest — keep it open."
                : _withdrawer.Status,
            () => _withdrawer.Status);
        _fleetWindow = new FleetWindow(_config, _fleet);

        // A path worked out from the journal data counts: Start runs one, so queueing one is fair
        // (the Beastmaster line past Hearts Aligned has no recorded paths and would not queue).
        var unlockPlanner = new UnlockPlanner(_catalog, _quests, _priority,
            id => _pathStore.Has(id) || _derived.Has(id), message => Say(message));
        _tribesWindow = new TribesWindow(_config, _tribes, _tribeState, _tribeRunner, unlockPlanner, new GameIcons(TextureProvider),
            id =>
            {
                _stopRequest.Clear(); // Run pressed: a fresh start supersedes a stop asked for earlier
                if (!_tribeQueue.Contains(id)) _tribeQueue.Enqueue(id);
            },
            () => { _tribeQueue.Clear(); _tribeRunner.Stop(); });
        _deliveries = new Services.Deliveries.DeliveryCatalog(DataManager, message => Warn(message));
        var deliveryState = new Services.Deliveries.DeliveryState(_quests, DataManager, message => Warn(message));
        var deliveryBonus = new Services.Deliveries.DeliveryBonus(DataManager, message => Warn(message));
        var deliveryRewards = new Services.Deliveries.DeliveryRewards(DataManager, message => Warn(message));
        var scrips = new Services.Deliveries.ScripLedger(DataManager, new Services.Deliveries.InventoryCurrencyReader(),
            _deliveries, deliveryState, deliveryRewards, deliveryBonus, message => Warn(message));
        var deliveryRequests = new Services.Deliveries.DeliveryRequests(DataManager, message => Warn(message), deliveryBonus);
        var gatheringSource = new Services.Deliveries.GatheringSource(DataManager, message => Warn(message));

        // Gathering is Demeter's: quest gathers and gathered deliveries ask it over IPC. On by default;
        // the config toggle — or Demeter not being installed — falls back to the GatherBuddy handoff.
        _ownGatherer = new Services.Gathering.DemeterGatherer(PluginInterface, message => Say(message))
        {
            Enabled = _config.OwnGathering,
        };
        questExecutor.OwnGatherer = _ownGatherer;

        _deliveryRunner = new Services.Deliveries.DeliveryRunner(
            _world,
            deliveryWorld,
            deliveryState,
            deliveryRequests,
            scrips,
            artisan,
            recipes,
            ingredients,
            gatheringSource,
            gatherBuddy,
            // Never through the overcap warning here: the delivery runner plans its scrip payouts
            // and stops short of the cap on purpose — a Yes at this window throws scrips away.
            new StepExecutor(_world, dialogue, () => false),
            () => _config.DeliveryCraftJob,
            message => Say(message)
            , _ownGatherer
            );

        // A quest asked for by another plugin — Calypso, for the Island Sanctuary quests.
        _questGateway = new Services.Quest.QuestGateway(_controller,
            () => _config.Enabled,
            // The collector and attuner are built below; this is only asked once the plugin is up.
            () => !_deliveryRunner.IsFinished || !_leveRunner!.IsFinished || !_collector!.IsFinished || !_attuner!.IsFinished,
            _controller.HasPathFor,
            _quests.IsComplete,
            id => _quests.IsAccepted(id) || unlockPlanner.Plan(id).Steps.All(s => s.QuestId == id),
            message => Say(message));

        // Published once the controller and the quest gateway exist, so no gate reports on a
        // half-built run. (The Gather.* gates moved to Demeter with the gatherer.)
        _ipc = new OdysseusIpc(PluginInterface,
            BusyForOthers,
            _questGateway,
            _assist,
            RequestStopAfterRun);
#if DEBUG
        // After the catalogues and both runners exist — it takes all four, and a debug-only window
        // is exactly the sort of thing that gets built too early and hands itself nulls.
        _workRunner = new Services.Work.WorkRunner(
            new WorkEngines(_tribes, _deliveries, _tribeRunner, _deliveryRunner),
            message => Say(message));
        _workbenchWindow = new WorkbenchWindow(_tribes, _deliveries, _workList, _workRunner, _world);
#endif

        var scripExchange = new Services.Leves.ScripExchange(_world, GameGui, DataManager, scrips.Kinds, _quests.IsComplete, message => Warn(message));
        var folkloreExchange = new Services.Leves.ScripExchange(_world, GameGui, DataManager, scrips.Kinds, _quests.IsComplete, message => Warn(message), folklore: true);
        var spendTravel = new StepExecutor(_world, dialogue, () => _config.AcceptRewardOvercap);
        var spendBuyers = new[] { scripExchange, folkloreExchange }
            .Select(shop => new Services.Leves.MaterialBuyer(_world, shop, spendTravel, message => Say(message))).ToList();
        _scripShop = new Services.Deliveries.ScripShop(DataManager, scrips.Kinds, [scripExchange, folkloreExchange], message => Warn(message));
        var spending = new Services.Deliveries.SpendPlanner(_scripShop, scrips, id => deliveryWorld.ItemCount(id), () => _world.FreeBagSlots);
        _spender = new Services.Deliveries.SpendRunner(spendBuyers, id => deliveryWorld.ItemCount(id), message => Say(message));
        _deliveryRunner.Spender = _spender;
        _deliveryRunner.PlanSpending = only => _config.AutoSpendScrips
            ? spending.Plan(_config.SpendOnRecipeBooks, _config.SpendOnFolklore, _config.SpendList, _config.SpendReserve, only) : null;
        _deliveriesWindow = new DeliveriesWindow(_deliveries, deliveryState, deliveryBonus, scrips,
            artisan, unlockPlanner, _deliveryRunner, deliveryRequests, _config, SaveConfig, gatherBuddy, _ownGatherer,
            _scripShop, spending, _spender, message => Say(message));

        // Crafting and gathering leves: the levelling run, and the levemetes' unlock quests. Gathering
        // leves are gathered by Demeter. The catalogue reads every NPC once, on a background task; the
        // window and the runner wait for it.
        var leveState = new Services.Leves.LeveState(_quests);
        var leveCatalog = new Services.Leves.LeveCatalog(DataManager, _config.LeveOffers)
        {
            Learned = (levemete, leves) =>
            {
                _config.LeveOffers[levemete] = leves.OrderBy(id => id).ToList();
                SaveConfig();
            },
        };
        var leveTravel = new StepExecutor(_world, dialogue, () => _config.AcceptRewardOvercap) { OwnGatherer = _ownGatherer };
        _leveRunner = new Services.Leves.LeveRunner(_world,
            new Services.Leves.LeveWorld(GameGui, DataManager, message => Warn(message)),
            leveState, leveCatalog, artisan, recipes, ingredients, leveTravel, message => Say(message))
        {
            StopRequest = _stopRequest,
            Warn = message => { try { Service.ChatGui.PrintError($"[Odysseus] {message}"); } catch { /* chat is never worth a fault */ } },
            Hunter = new Services.Ipc.OrionIpc(PluginInterface, message => Warn(message)),
            IsFish = DataManager.GetExcelSheet<Lumina.Excel.Sheets.FishParameter>().Select(f => f.Item.RowId).Where(id => id != 0).ToHashSet().Contains,
            Buyers = new Services.Leves.IMaterialShop[]
            {
                new Services.Leves.SealShop(GameGui, DataManager, message => Warn(message)),
                scripExchange,
                new Services.Leves.GemstoneTraders(_world, GameGui, DataManager, message => Warn(message)),
            }.Select(shop => new Services.Leves.MaterialBuyer(_world, shop, leveTravel, message => Say(message))).ToList(),
            Shopper = new Services.Gear.GearShopper(_world, new Services.Gear.GearShelf(DataManager, ingredients, message => Warn(message)),
                new Services.Gear.WornGear(DataManager), new Services.Gear.CharonGearIpc(PluginInterface), leveTravel, message => Say(message))
            {
                Chest = new Services.Gear.ToolChest(message => Warn(message)),
                // It says itself what was sold, by name.
                SellWorld = new GameSellWorld(DataManager, () => deliveryWorld.IsShopOpen(0), itemId => deliveryWorld.ItemCount(itemId), _ => { }),
            },
        };
        _levesWindow = new LevesWindow(_config, SaveConfig, leveCatalog, leveState, recipes,
            unlockPlanner, _leveRunner, () => leveState.CharacterId);
#if DEBUG
        _shopTest = new Services.Leves.ShopTest(_world,
            (windows, on) => (_clickRecorder ??= new CallbackRecorder(GameInterop, message => Say(message))).Set(windows, on),
            _world.DescribeAddonValues, message => Say(message));
        _workbenchWindow.DrawShopTest = new ShopTestPanel(_shopTest, [.. _leveRunner.Buyers, spendBuyers[1]],
            () => DataManager.GetExcelSheet<Lumina.Excel.Sheets.Item>().Select(i => i.RowId),
            () => leveState.CharacterId,
            () => !_config.Enabled ? "Odysseus is switched off." : AnythingOfOursRunning() ? "Something of Odysseus's is running." : null).Draw;
#endif

        var currents = _currents = new Services.Flight.AetherCurrentCatalog(DataManager, _pathStore, message => Warn(message));
        var flightState = _flight = new Services.Flight.FlightState(message => Warn(message));
        _collector = new Services.Flight.CurrentCollector(_world, flightState,
            new StepExecutor(_world, dialogue, () => _config.AcceptRewardOvercap), message => Say(message))
        {
            StopRequest = _stopRequest,
        };
        _attuner = new Services.Travel.AttuneRunner(_world,
            new StepExecutor(_world, dialogue, () => _config.AcceptRewardOvercap), message => Say(message))
        {
            StopRequest = _stopRequest,
        };
        _mapMarkers = new Services.Flight.GameMapMarkers(GameInterop,
            territory => _config.CurrentsOnMap ? PinsFor(territory, _config.CollectedCurrentsOnMap) : [],
            message => WriteOwn("INF", message));
        _flightWindow = new FlightWindow(currents, flightState, _collector, _priority, _catalog, unlockPlanner,
            () => ClientState.TerritoryType, _attuner, _config, SaveConfig, FlagNearest);
        _controller.BetweenQuests = () => CurrentsBetweenQuests(currents, flightState, unlockPlanner);
        // The story moving is an MSQ quest completing: then whatever was set aside gets another try.
        // (Read off the scenario guide, a side quest finishing had counted, and Closing Up Shop was
        // set aside and re-queued in a loop.)
        _controller.QuestCompleted += id =>
        {
            if (_catalog.ById(id)?.IsMainScenario == true)
                _currentsSetAside.Clear();
        };
        _collector.StoryHasBeen = StoryHasBeen;
        _controller.SetAside = (questId, reason) =>
        {
            // Only what this setting queued: a current quest whose ground the story has not opened
            // (Kholusia keeps parts shut for a while). Off the list until the story moves on.
            if (!_autoQueuedCurrents.Remove(questId))
                return false;
            _priority.Remove(questId);
            _currentsSetAside[questId] = _quests.CurrentScenarioQuest() ?? 0;
            Say($"{_catalog.NameOf(questId)}: set aside for now ({reason}) — tried again once the story moves on.");
            return true;
        };

        // The bill of materials for a queued line: its own steps, read against the bags and the FC
        // chest, with crafts expanded through the same recipe and ingredient lookups the deliveries
        // use. Assembled here so the window stays presentation and the maths stays testable.
        var itemNames = new Dictionary<uint, string>();
        string ItemName(uint id)
        {
            if (itemNames.TryGetValue(id, out var cached)) return cached;
            var name = DataManager.GetExcelSheet<Lumina.Excel.Sheets.Item>().GetRowOrDefault(id)?.Name.ExtractText();
            return itemNames[id] = string.IsNullOrEmpty(name) ? $"item {id}" : name;
        }
        IReadOnlyList<MaterialNeed> Bill(IEnumerable<Services.Paths.QuestPath> paths, bool inStepOrder)
            => ChainMaterials.For(paths, ItemName, id => deliveryWorld.ItemCount(id),
                _world.FreeCompanyChestCount, making.Ingredients, inStepOrder);

        _journalWindow = new JournalWindow(_catalog, _quests, unlockPlanner, _priority, _pathStore.Has,
            questIds => Bill(questIds.Select(_pathStore.ForQuest).OfType<Services.Paths.QuestPath>(), inStepOrder: false),
            questId => _pathStore.ForQuest(questId) is { } path ? Bill([path], inStepOrder: true) : [],
            questId => _pathStore.ForQuest(questId) is { } path && ChainMaterials.NamesItems(path),
            () => _pathStore.OutdatedCount,
            () => _chestWorld.ChestOpen,
            needs => _withdrawer.Start(needs) is var queued && queued > 0
                ? $"Fetching {queued} {(queued == 1 ? "kind" : "kinds")} of item from the FC chest — keep it open."
                : _withdrawer.Status);
        _journalWindow.HasDerivedPath = _derived.Has;

        // Built after the windows it can open: the deps record captures them, and the
        // nullable analysis is right that a field assigned later is null at this point.
        _mainWindow = new MainWindow(new MainWindowDeps(
            _config, SaveConfig, _presence, _quests, _catalog, _pathStore, _derived, _controller, _frontier, _fleet, _priority, _priorityWorld,
            OpenConfig,
            () => _fleetWindow.IsOpen = true,
            () => _logWindow.IsOpen = true,
            () => _debugWindow.IsOpen = true,
            () => _tribesWindow.IsOpen = true,
            () => _deliveriesWindow.IsOpen = true,
            () => _levesWindow.IsOpen = true,
            () => _journalWindow.IsOpen = true,
            questId => _pathEditorWindow.Open(questId),
            () => TargetManager.Target?.BaseId,
            () => TargetManager.Target?.Position,
            () => ObjectTable.LocalPlayer?.Position ?? System.Numerics.Vector3.Zero,
            () => ClientState.TerritoryType,
            () => ObjectTable.LocalPlayer?.ClassJob.ValueNullable?.Abbreviation.ExtractText() ?? "—",
            () => _ownGatherer.ToggleLists(),
            () => _ownGatherer.Present,
            () => _objectives.Read(),
            _attuner,
            () => _flightWindow.IsOpen = true,
            _collector));

        _windowSystem.AddWindow(_configWindow);
        _windowSystem.AddWindow(_mainWindow);
        // Minimized, the main window is a tab on the screen edge, stacked with Daedalus's and Charon's.
        // Any edge, any spot along it: dragging the tab there stores both. Odysseus orders after
        // Daedalus (10) and Charon (20) when tabs would overlap.
        if (_config.MigrateEdgeTab())
            SaveConfig();
        _dockLayout = new Windows.Dock.DockLayoutShare(PluginInterface, "Odysseus", order: 30);
        _windowSystem.AddWindow(new Windows.Dock.EdgeDockWindow(
        [
            new Windows.Dock.EdgeDockWindow.Tab("main", "Odysseus", () => true, _mainWindow.DrawDocked, 460f, OpenMain),
        ],
            _ => (_config.EdgeTabEdge, _config.EdgeTabAlong),
            (_, edge, along) =>
            {
                _config.EdgeTabEdge = edge;
                _config.EdgeTabAlong = along;
                SaveConfig();
            },
            _dockLayout,
            () => _config.MinimizedToTab && ClientState.IsLoggedIn));
        if (_config.MinimizedToTab)
            _mainWindow.IsOpen = false;
        // Quest target indicators: off by default; hidden in cutscenes and loading screens.
        _questTargets = new Windows.QuestTargetOverlay(ObjectTable, GameGui, () => _config.QuestTargetIndicators
            && ClientState.IsLoggedIn
            && !Condition[Dalamud.Game.ClientState.Conditions.ConditionFlag.OccupiedInCutSceneEvent]
            && !Condition[Dalamud.Game.ClientState.Conditions.ConditionFlag.WatchingCutscene]
            && !Condition[Dalamud.Game.ClientState.Conditions.ConditionFlag.WatchingCutscene78]
            && !Condition[Dalamud.Game.ClientState.Conditions.ConditionFlag.BetweenAreas]
            && !Condition[Dalamud.Game.ClientState.Conditions.ConditionFlag.BetweenAreas51]);
        _windowSystem.AddWindow(_questTargets);
        _windowSystem.AddWindow(_tribesWindow);
        _windowSystem.AddWindow(_deliveriesWindow);
        _windowSystem.AddWindow(_levesWindow);
        _windowSystem.AddWindow(_flightWindow);
        _windowSystem.AddWindow(_journalWindow);
        _windowSystem.AddWindow(_debugWindow);
#if DEBUG
        _windowSystem.AddWindow(_workbenchWindow);
#endif
        _windowSystem.AddWindow(_fleetWindow);
        _windowSystem.AddWindow(_pathEditorWindow);
        _windowSystem.AddWindow(_logWindow);

        _questLine = new QuestLineOverlay(_controller, vnav, () => _config.ShowQuestLine);
        PluginInterface.UiBuilder.Draw += _questLine.Draw;
        PluginInterface.UiBuilder.Draw += _windowSystem.Draw;
        PluginInterface.UiBuilder.OpenConfigUi += OpenConfig;
        PluginInterface.UiBuilder.OpenMainUi += OpenMain;
        Framework.Update += OnFrameworkUpdate;

        CommandManager.AddHandler(CommandMain, new CommandInfo(OnCommand)
        {
            HelpMessage = "Open Odysseus. \"/odysseus config\" settings, \"/odysseus tribes\" allied societies, \"/odysseus deliveries\" custom deliveries, \"/odysseus leves\" crafting leves, \"/odysseus fleet\" dashboard, \"/odysseus log\" step log, \"/odysseus paths\" step editor, \"/odysseus debug\" quest-state dump, \"/odysseus stop\" stops the run.",
        });
        CommandManager.AddHandler(CommandShort, new CommandInfo(OnCommand)
        {
            HelpMessage = "Short alias for /odysseus.",
        });

        Log.Information($"Odysseus v{PluginVersion} loaded.");
        }
        catch (System.Exception ex)
        {
            WriteStartupError(pluginInterface, ex);
            throw;
        }
    }

    /// <summary>Full exception to <c>startup-error.txt</c> in the plugin's config directory, and to the log.</summary>
    private static void WriteStartupError(IDalamudPluginInterface pluginInterface, System.Exception ex)
    {
        try
        {
            Log.Error(ex, "Odysseus failed to construct.");
            var dir = pluginInterface.ConfigDirectory.FullName;
            System.IO.Directory.CreateDirectory(dir);
            System.IO.File.WriteAllText(System.IO.Path.Combine(dir, "startup-error.txt"),
                $"{System.DateTime.Now:O}\nOdysseus v{PluginVersion}\n\n{ex}\n");
        }
        catch
        {
            // Nothing left to report to.
        }
    }

    // ── Odysseus's own log file ──
    // Dalamud's log stops writing at its size cap (100 MB on the korha client, mid-afternoon),
    // and a run's own narration is the one thing worth having when something goes wrong. So it
    // also goes to odysseus.log beside the config, trimmed at start when it grows past a few MB.
    private StreamWriter? _ownLog;

    private void Say(string message) { Log.Information(message); WriteOwn("INF", message); }
    private void Warn(string message) { Log.Warning(message); WriteOwn("WRN", message); }

    private void OpenOwnLog()
    {
        try
        {
            var file = System.IO.Path.Combine(PluginInterface.ConfigDirectory.FullName, "odysseus.log");
            if (File.Exists(file) && new FileInfo(file).Length > 8_000_000)
                File.Move(file, System.IO.Path.ChangeExtension(file, ".old.log"), overwrite: true);
            _ownLog = new StreamWriter(file, append: true) { AutoFlush = true };
            WriteOwn("INF", $"— Odysseus v{typeof(OdysseusPlugin).Assembly.GetName().Version} —");
        }
        catch (Exception ex)
        {
            Log.Warning($"Own log file unavailable ({ex.GetType().Name}: {ex.Message}); Dalamud's log only.");
        }
    }

    /// <summary>Explorer on the log's folder, the log selected (just the folder while there is none yet).</summary>
    private void OpenLogFolder()
    {
        var folder = PluginInterface.ConfigDirectory.FullName;
        var file = System.IO.Path.Combine(folder, "odysseus.log");
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe",
                File.Exists(file) ? $"/select,\"{file}\"" : $"\"{folder}\"") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Warn($"Could not open the log folder ({ex.GetType().Name}: {ex.Message}) — it is {folder}.");
        }
    }

    private void WriteOwn(string level, string message)
    {
        try { _ownLog?.WriteLine($"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} [{level}] {message}"); }
        catch { /* a log line is never worth a fault */ }
    }

    /// <summary>The click recorder, made the first time a recording is asked for.</summary>
    private CallbackRecorder? _clickRecorder;
    private BattlehornAssigner? _battlehorn;

    /// <summary>Current quests this setting put on the priority list — the only ones it may set aside.</summary>
    private readonly HashSet<ushort> _autoQueuedCurrents = [];

    /// <summary>Current quests that failed, with the scenario quest the story stood at; skipped until it moves.</summary>
    private readonly Dictionary<ushort, ushort> _currentsSetAside = new();

    /// <summary>Set aside until an MSQ quest completes — side quests finishing are not the story moving.</summary>
    private bool SetAsideStill(ushort questId) => _currentsSetAside.ContainsKey(questId);

    /// <summary>Where the story's own steps stand, per territory, and in which MSQ quest — built once.</summary>
    private Dictionary<uint, List<(System.Numerics.Vector2 At, ushort Quest)>>? _storySteps;

    /// <summary>
    /// Has the story brought this character near that spot? The MSQ paths say where it goes and in
    /// which quest: a spot only later MSQ quests come near is on the side of the zone the story has not
    /// opened (Shadowbringers zones are split that way). No MSQ step near it at all: unknown, so yes.
    /// </summary>
    private bool StoryHasBeen(uint territory, System.Numerics.Vector3 at)
    {
        _storySteps ??= _pathStore.All.Where(p => p.IsMainScenario)
            .SelectMany(p => p.Sequences.SelectMany(s => s.Steps)
                .Where(st => st.Position is not null && st.TerritoryId != 0)
                .Select(st => (st.TerritoryId, At: new System.Numerics.Vector2(st.Position!.Value.X, st.Position.Value.Z), p.QuestId)))
            .GroupBy(x => x.TerritoryId)
            .ToDictionary(g => g.Key, g => g.Select(x => (x.At, x.QuestId)).ToList());
        if (!_storySteps.TryGetValue(territory, out var steps))
            return true;
        var spot = new System.Numerics.Vector2(at.X, at.Z);
        var near = steps.Where(s => System.Numerics.Vector2.Distance(s.At, spot) <= 150f).Select(s => s.Quest).Distinct().ToList();
        if (near.Count == 0)
            return true;
        var current = _quests.CurrentScenarioQuest();
        return near.Any(q => _quests.IsComplete(q) || q == current);
    }

    private System.Collections.Generic.IReadOnlyList<Services.Flight.MapPin> PinsFor(uint territory, bool showAll)
        => Services.Flight.CurrentMapPins.For(_currents.Zones, territory, _flight.IsUnlocked, showAll,
            id => _catalog.NameOf(id), StoryHasBeen);

    /// <summary>Flight window's "Flag nearest": the map flag on the nearest current still to get, map opened.</summary>
    private string FlagNearest(Services.Flight.ZoneFlight zone)
    {
        var here = zone.TerritoryId == ClientState.TerritoryType;
        var me = ObjectTable.LocalPlayer?.Position ?? System.Numerics.Vector3.Zero;
        var pin = Services.Flight.CurrentMapPins.Nearest(PinsFor(zone.TerritoryId, showAll: false), me);
        if (pin is null)
            return $"{zone.Name}: nothing still to get on this map (a current quest's giver may stand in another zone).";
        var mapId = DataManager.GetExcelSheet<Lumina.Excel.Sheets.TerritoryType>().GetRowOrDefault(zone.TerritoryId)?.Map.RowId ?? 0;
        Services.Flight.GameMapMarkers.Flag(zone.TerritoryId, mapId, pin.At, zone.Name);
        var what = pin.Icon == Services.Flight.CurrentMapPins.QuestIcon ? $"the giver of {pin.Label}" : "an aether current";
        var far = here ? $", {System.Numerics.Vector3.Distance(me, pin.At):F0} y away" : "";
        return $"{zone.Name}: flag on {what}{far}" + (pin.Later ? " — on ground the story has not opened yet." : ".");
    }

    /// <summary>Zones whose loose aether currents were collected (or tried) this session.</summary>
    private readonly HashSet<uint> _currentZonesDone = [];

    /// <summary>
    /// "Pick up aether currents while doing the story": at each quest boundary in a zone that cannot
    /// be flown yet, queue its current quests that can be taken right now (the priority list runs
    /// them before the story goes on), and collect its loose currents once. True while collecting.
    /// </summary>
    private bool CurrentsBetweenQuests(Services.Flight.AetherCurrentCatalog currents, Services.Flight.IFlightState flight,
        UnlockPlanner unlock)
    {
        if (!_config.AutoAetherCurrents)
            return false;

        // Currents are the story's errand. A run started off it (a Miner's class quests) gets none:
        // nothing queued, nothing collected, and the current quests this setting queued come off the
        // list — one in the journal ran ahead of the class quests, off to Lakeland after every turn-in.
        if (!_controller.IsStoryRun)
        {
            foreach (var id in _autoQueuedCurrents.Where(_priority.Contains).ToList())
                _priority.Remove(id);
            return false;
        }
        if (!_collector.IsFinished)
            return true;

        // Eulmore early in Shadowbringers: the story goes on here, and its aetheryte will not attune
        // yet. Leave for a current and the only way back is the walk — a roommate's character left
        // after every MSQ quest and faulted, unable to get back. So nothing leaves: the current
        // quests this setting queued come off the list (queued again once the story moves on).
        var here = ClientState.TerritoryType;
        if (StoryHoldsHere(here))
        {
            foreach (var id in _autoQueuedCurrents.Where(_priority.Contains).ToList())
                _priority.Remove(id);
            if (_heldForStory != here)
            {
                _heldForStory = here;
                Say($"{DataManager.GetExcelSheet<Lumina.Excel.Sheets.TerritoryType>().GetRowOrDefault(here)?.PlaceName.ValueNullable?.Name.ExtractText() ?? $"Territory {here}"}: the story goes on here and there is no aetheryte to teleport back to, so aether currents wait.");
            }
            return false;
        }
        _heldForStory = 0;

        // Current quests already in the journal, wherever they are: the story's own paths pick them up
        // as they pass the giver (City of Final Pleasures takes A Plankless Task and Village of Woe in
        // Kholusia) and never come back for them. Queued here, the priority list runs them — travel
        // and all — before the story goes on. Never a story quest: the story does those in its own
        // order, and a queued one would run ahead of everything else on the list (a Miner's class quests).
        var accepted = _quests.ReadAccepted().Select(q => q.QuestId).ToHashSet();
        foreach (var held in currents.Zones.SelectMany(z => z.Currents.Select(c => (Zone: z, Current: c)))
                     .Where(x => x.Current.FromQuest && accepted.Contains(x.Current.QuestId) && !IsStoryQuest(x.Current.QuestId)
                                 && !flight.IsUnlocked(x.Current.Id) && !_priority.Contains(x.Current.QuestId)
                                 && !SetAsideStill(x.Current.QuestId)))
        {
            if (_priority.Add(held.Current.QuestId) && _autoQueuedCurrents.Add(held.Current.QuestId))
                Say($"{held.Zone.Name}: queued {_catalog.NameOf(held.Current.QuestId)} (in your journal) for its aether current.");
        }

        if (currents.ForTerritory(here) is not { } zone)
            return false;
        var missing = zone.Missing(flight.IsUnlocked).ToList();
        if (missing.Count == 0)
            return false;

        // Quest currents: only one that is takeable now, nothing else needed first — anything
        // longer would pull the story out of order. Asked again at every boundary, so they are
        // queued as the story opens them.
        foreach (var current in missing.Where(c => c.FromQuest))
        {
            if (_quests.IsComplete(current.QuestId) || _priority.Contains(current.QuestId) || SetAsideStill(current.QuestId)
                || IsStoryQuest(current.QuestId))
                continue;
            var plan = unlock.Plan(current.QuestId);
            if (plan.IsRunnable && plan.Steps.Count == 1 && _priority.Add(current.QuestId) && _autoQueuedCurrents.Add(current.QuestId))
                Say($"{zone.Name}: queued {plan.Steps[0].Name} for its aether current.");
        }

        // Loose currents: once per zone per session.
        if (!_currentZonesDone.Add(here) || !missing.Any(c => c.IsReachable))
            return false;
        Say($"{zone.Name}: collecting its loose aether currents before the next quest.");
        return _collector.Start(zone);
    }

    private bool IsStoryQuest(ushort id) => _catalog.ById(id)?.IsMainScenario == true;

    /// <summary>
    /// The story's next step is in this zone, and no aetheryte in it is one this character can
    /// teleport to: leaving would strand the story behind a walk.
    /// </summary>
    private bool StoryHoldsHere(uint here)
        => StoryTerritoryNext() == here && !_aetherytes.InTerritory(here).Any(_world.IsAttuned);

    /// <summary>Where the story goes next: the zone of the scenario quest's next step (its first, when not taken).</summary>
    private uint? StoryTerritoryNext()
    {
        if (_quests.CurrentScenarioQuest() is not { } id || _pathStore.ForQuest(id) is not { } path)
            return null;
        var sequence = _quests.IsAccepted(id) ? _quests.Read(id).Sequence : (byte)0;
        var steps = (path.Sequences.FirstOrDefault(s => s.Sequence == sequence) ?? path.Sequences.FirstOrDefault())?.Steps;
        return steps?.FirstOrDefault(st => st.TerritoryId != 0)?.TerritoryId;
    }

    /// <summary>Chat the run listens for — today only the aetheryte's "special permission is required".</summary>
    private void OnChatMessage(Dalamud.Game.Chat.IHandleableChatMessage message)
    {
        try
        {
            _world.NoteChat(message.Message?.TextValue ?? string.Empty);
        }
        catch
        {
            // chat is never worth a fault
        }
    }

    public void Dispose()
    {
        try { Service.ChatGui.ChatMessage -= OnChatMessage; } catch { }
        _clickRecorder?.Dispose();
        try { _mapMarkers.Dispose(); } catch { }
        _world.Snipe?.Dispose();
        _ownLog?.Dispose();
        CommandManager.RemoveHandler(CommandMain);
        CommandManager.RemoveHandler(CommandShort);

        Framework.Update -= OnFrameworkUpdate;
        PluginInterface.UiBuilder.Draw -= _questLine.Draw;
        PluginInterface.UiBuilder.Draw -= _windowSystem.Draw;
        PluginInterface.UiBuilder.OpenConfigUi -= OpenConfig;
        PluginInterface.UiBuilder.OpenMainUi -= OpenMain;

        _controller.Stop();
        _windowSystem.RemoveAllWindows();
        _fleet.Dispose();
        _ipc.Dispose();
        try { _dockLayout.Dispose(); } catch { }
    }

    /// <summary>
    /// "My Little Chocobo" is three quests, one per Grand Company. Nothing to summon before one of
    /// them is done, and which one depends on who you signed with.
    /// </summary>
    private bool ChocoboUnlocked()
    {
        var quest = Services.Run.ChocoboKeeper.UnlockQuestFor(_quests.Character().GrandCompany);
        return quest != 0 && _quests.IsComplete(quest);
    }

    /// <summary>
    /// Say who is eating the frames while something is queued behind them. Five runners take the
    /// frame with a bare return, and a stuck one is invisible: a Run click enqueues, the queue is
    /// never reached, and nothing anywhere says why. Once every ten seconds, this does.
    /// </summary>
    private void NameFrameOwner(string owner)
    {
        if (_tribeQueue.Count == 0) return;
        if (System.DateTime.UtcNow - _lastQueueNote < System.TimeSpan.FromSeconds(10)) return;
        _lastQueueNote = System.DateTime.UtcNow;
        Log.Information($"A society run is queued, but {owner} owns the frame.");
    }

    private void OnFrameworkUpdate(IFramework framework)
    {
        // The dashboard is useful even with the runner off: it says who is where.
        _fleet.Tick();

        _chocobo.Tick();
        _battlehorn?.Tick();
        // Charon skips or holds cutscenes for the run, as chosen; released when the run ends.
        // "Leave it to Charon" holds no lease: the box's own toggle decides.
        _charonCutscenes.Tick(_config.Enabled && _controller.State.IsDriving() && _config.Cutscenes != CutsceneChoice.LeaveToCharon,
            _config.Cutscenes == CutsceneChoice.Skip, System.DateTime.UtcNow);
        // Hand-over windows are filled here during a run (or for a plugin that leased it): never by both.
        _charonTurnIns.Tick(_config.Enabled && (AnythingOfOursRunning() || _assist.IsActive(System.DateTime.UtcNow)), System.DateTime.UtcNow);
        // Quest windows when questing by hand: only while nothing of ours is driving.
        _questWindows.Tick(_config.Enabled && _config.QuestWindowsOutsideRuns, AnythingOfOursRunning(), System.DateTime.UtcNow);
        // Another plugin's lease (Parcae's turn-ins): asked for explicitly, so not behind our own switches.
        _assist.Tick(_world, _config.Enabled && AnythingOfOursRunning(), System.DateTime.UtcNow);
        // Before the stop request settles: a run another plugin stopped is that plugin's to report.
        ReportFinishedRuns();
        // Another plugin's stop after the run is spent once nothing of ours is busy — stopped as asked,
        // faulted, stopped by hand or switched off. Level-triggered, so nothing is left to stop the next start.
        if (_stopRequest.Settle(BusyForOthers()))
            Say("Another plugin's stop after the run is done: nothing of Odysseus's is running now.");

        // Auto-remove completed priority entries — quests finished by hand count too, so poll.
        var now = System.DateTime.UtcNow;
        if (now - _lastPrune > System.TimeSpan.FromSeconds(5))
        {
            _lastPrune = now;
            _priority.AutoRemoveCompleted = _config.AutoRemoveCompletedPriority;
            var pruned = _priority.Prune(_quests.IsComplete);
            if (pruned > 0)
                Log.Information($"Priority list: removed {pruned} completed quest(s).");
        }

        if (_recorder.IsRecording)
        {
            try
            {
                _recorder.Observe(_recorderFeed.Next(_pathEditorWindow.RecordingQuestId));
            }
            catch (System.Exception ex)
            {
                Log.Warning($"Recorder tick failed: {ex.Message}");
            }
        }

        if (!_config.Enabled)
        {
            if (_controller.State.IsDriving())
                _controller.Stop();
            return;
        }

        // Automatic spending plans without warning, and the game's first answer about a book is not a clear one.
        if (_config.AutoSpendScrips && ClientState.IsLoggedIn && System.DateTime.UtcNow - _booksAsked > System.TimeSpan.FromSeconds(2))
        {
            _booksAsked = System.DateTime.UtcNow;
            _scripShop.Warm();
        }

        // The dialogue chores every run needs each frame, whoever owns it below: the subtitle
        // box advanced, the skip-cutscene prompt answered. Built-in, so a client without
        // TextAdvance still talks its way through.
        if (_config.AutoAdvanceDialogue
            && (_controller.State.IsDriving()
                || _tribeRunner.State is not (Services.Tribes.TribeRunState.Idle or Services.Tribes.TribeRunState.Done or Services.Tribes.TribeRunState.Faulted)
                || _deliveryRunner.State is not (Services.Deliveries.DeliveryRunState.Idle or Services.Deliveries.DeliveryRunState.Done
                    or Services.Deliveries.DeliveryRunState.Faulted or Services.Deliveries.DeliveryRunState.Blocked)
                || !_leveRunner.IsFinished))
            _stagehand.Tick(_world);

        // Fetching from the chest is something you asked for by pressing a button, so it runs
        // whatever else is going on and owns the frame until it is done.
        if (_withdrawer.Busy) { NameFrameOwner("the chest withdrawal"); _withdrawer.Tick(); return; }

        // Collecting currents owns the frame; it drives its own executor, not the controller.
        if (!_collector.IsFinished) { NameFrameOwner($"the current collector ({_collector.State})"); _collector.Tick(); return; }

        // Attuning a zone owns the frame while it runs, the same way.
        if (!_attuner.IsFinished) { NameFrameOwner($"attuning ({_attuner.StatusLine})"); _attuner.Tick(); return; }

        // Spending owns the frame while it runs; it is short and never touches the controller.
        // A delivery run that is making room under the cap ticks it itself.
        if (!_spender.IsFinished && _deliveryRunner.IsFinished) { NameFrameOwner($"scrip spending ({_spender.State}: {_spender.StatusLine})"); _spender.Tick(); return; }

        _ownGatherer.Enabled = _config.OwnGathering;
        _vnav.Provider = _config.PathingProvider;
        _presence.PathingProvider = _config.PathingProvider;
        _presence.DutyAiProvider = _config.DutyAiProvider;
        _world.DutyAiProvider = _config.DutyAiProvider;
        _world.MinervaPreset = _config.MinervaPreset;

#if DEBUG
        // The shop test drives the leves' own buyers. Its recorder also looks while nothing is being bought.
        _shopTest.Tick();
        if (_shopTest.Busy) { NameFrameOwner($"the shop test ({_shopTest.Status})"); return; }
#endif

        // A delivery run owns the frame outright — it never uses the quest controller.
        if (_deliveryRunner.State is not (Services.Deliveries.DeliveryRunState.Idle or Services.Deliveries.DeliveryRunState.Done
            or Services.Deliveries.DeliveryRunState.Faulted or Services.Deliveries.DeliveryRunState.Blocked))
        {
            NameFrameOwner($"the delivery runner ({_deliveryRunner.State}: {_deliveryRunner.StatusLine})");
            _deliveryRunner.Tick();
            return;
        }

        // So does a leve run.
        if (!_leveRunner.IsFinished)
        {
            NameFrameOwner($"the leve runner ({_leveRunner.State}: {_leveRunner.StatusLine})");
            _leveRunner.Tick();
            return;
        }

        // Tribe dailies own the controller while a run is active; otherwise the MSQ controller does.
        if (_tribeRunner.State is not (Services.Tribes.TribeRunState.Idle or Services.Tribes.TribeRunState.Done or Services.Tribes.TribeRunState.Faulted))
        {
            NameFrameOwner($"the tribe runner ({_tribeRunner.State}: {_tribeRunner.StatusLine})");
            _tribeRunner.Tick();
            return;
        }
        // The reward sweep runs off whatever vendor window happens to be open — a run's own
        // PurchaseItem step, or one you opened yourself. It ticks only once every other runner has
        // declined the frame, and never while a purchase is in flight: both drive the same shop,
        // and a sale landing between our buy and its verification would read as the buy failing.
        if (!_controller.Phase.StartsWith("Shop", System.StringComparison.Ordinal))
            _seller.Tick();

#if DEBUG
        // The work list starts its next job by itself; with a stop asked for, it does not.
        if (_stopRequest.Requested && _workRunner.State == Services.Work.WorkRunState.Starting)
            _workRunner.Stop();
        _workRunner.Tick();
#endif

        // A stop asked for by another plugin: the societies queued behind the run are the next run.
        if (_tribeQueue.Count > 0 && _stopRequest.Requested)
        {
            Say($"Dropped {_tribeQueue.Count} queued society run(s): another plugin asked for a stop after the run.");
            _tribeQueue.Clear();
        }

        if (_tribeQueue.Count > 0)
        {
            if (_controller.State != RunState.Idle)
            {
                // Not silently: a queued society waiting on a busy controller looked, from the
                // window, like a click that did nothing.
                if (System.DateTime.UtcNow - _lastQueueNote > System.TimeSpan.FromSeconds(10))
                {
                    _lastQueueNote = System.DateTime.UtcNow;
                    Log.Information($"Tribe queue waiting: the quest controller is {_controller.State} ({_controller.StatusLine}).");
                }
            }
            else
            {
                var next = _tribeQueue.Dequeue();
                if (_tribes.ById(next) is not { } tribe)
                    Log.Information($"Tribe queue: id {next} is not in the catalogue — dropped.");
                else if (_tribeRunner.Start(tribe))
                    return;
                else
                    // The refusal was being discarded with the queue entry, which made every
                    // failure here read as a click that did nothing.
                    Log.Information($"{tribe.Name}: not started — {_tribeRunner.StatusLine}");
            }
        }

        _controller.Tick();
    }

    /// <summary>What the priority list needs from the game, adapted from the pieces we already have.</summary>
    private sealed class PriorityWorld : IPriorityWorld
    {
        private readonly IQuestStateReader _quests;
        private readonly PathStore _paths;
        private readonly System.Func<int> _level;

        private readonly Services.Quest.DerivedPaths? _derived;

        public PriorityWorld(IQuestStateReader quests, PathStore paths, System.Func<int> level,
            Services.Quest.DerivedPaths? derived = null)
        {
            _quests = quests;
            _paths = paths;
            _level = level;
            _derived = derived;
        }

        public bool IsComplete(ushort questId) => _quests.IsComplete(questId);
        public bool IsAccepted(ushort questId) => _quests.IsAccepted(questId);
        /// <summary>A path to run: the recorded one, or one worked out from the game's journal data.</summary>
        public bool HasPath(ushort questId) => _paths.Has(questId) || _derived?.Has(questId) == true;
        public int PlayerLevel => _level();
        public CharacterFacts Character => _quests.Character();
    }

    /// <summary>This box's line for the fleet, or null before login.</summary>
    private FleetStatus? BuildFleetStatus()
    {
        var player = ObjectTable.LocalPlayer;
        if (player is null)
            return null;

        var name = player.Name.TextValue;
        var world = player.HomeWorld.ValueNullable?.Name.ExtractText() ?? string.Empty;
        var questId = _controller.QuestId;
        var running = _controller.State != RunState.Idle;
        return new FleetStatus
        {
            SenderId = $"{name}@{world}",
            Character = name,
            World = world,
            Level = player.Level,
            QuestId = running ? questId : (ushort)0,
            QuestName = running ? _catalog.NameOf(questId) : string.Empty,
            Sequence = running ? _controller.Sequence : 0,
            State = _controller.State.ToString(),
            StatusLine = _controller.StatusLine,
            SentUnixMs = System.DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
        };
    }

    private void OnCommand(string command, string args)
    {
        var trimmed = args.Trim();

        // "/od values JournalResult" — the addon probe's values dump, without needing to see the
        // window it is in. On four clients at once the one you want is often the one you cannot
        // read, and a window's values are the only way to learn what it carries.
        if (trimmed.StartsWith("values ", StringComparison.OrdinalIgnoreCase))
        {
            Say(_world.DescribeAddonValues(trimmed[7..].Trim()));
            return;
        }

        // "/od record MateriaAttach" — what a window sends when you click in it, for automating a
        // click from the game's own values rather than a guess. Again to stop.
        // "/od battlehorn 1 Cu Sith" — a Bestiary pet onto a battlehorn; bare, lists them.
        if (trimmed.Equals("battlehorn", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("battlehorn ", StringComparison.OrdinalIgnoreCase))
        {
            _battlehorn ??= new BattlehornAssigner(_world, DataManager, message => Say(message));
            Say(_battlehorn.Busy ? "Still assigning the last one." : _battlehorn.Start(trimmed["battlehorn".Length..].Trim()));
            return;
        }
        if (trimmed.StartsWith("record agentof ", StringComparison.OrdinalIgnoreCase))
        {
            _clickRecorder ??= new CallbackRecorder(GameInterop, message => Say(message));
            Say(_clickRecorder.ToggleAgentOf(trimmed["record agentof ".Length..].Trim(), GameGui));
            return;
        }
        if (trimmed.StartsWith("record ", StringComparison.OrdinalIgnoreCase))
        {
            _clickRecorder ??= new CallbackRecorder(GameInterop, message => Say(message));
            Say(_clickRecorder.Toggle(trimmed[7..].Trim()));
            return;
        }

        switch (trimmed.ToLowerInvariant())
        {
            case "config":
            case "settings":
                OpenConfig();
                break;
            case "debug":
                _debugWindow.IsOpen = true;
                break;
#if DEBUG
            case "work":
                _workbenchWindow.IsOpen = true;
                break;
#endif
            case "fleet":
                _fleetWindow.IsOpen = true;
                break;
            case "tribes":
                _tribesWindow.IsOpen = true;
                break;
            case "deliveries":
                _deliveriesWindow.IsOpen = true;
                break;
            case "leves":
                _levesWindow.IsOpen = true;
                break;
            case "flight":
            case "currents":
                _flightWindow.IsOpen = true;
                break;
            case "journal":
            case "quests":
                _journalWindow.IsOpen = true;
                break;
            case "log":
                _logWindow.IsOpen = true;
                break;
            case "paths":
            case "edit":
                if (_controller.QuestId != 0) _pathEditorWindow.Open(_controller.QuestId);
                else _pathEditorWindow.IsOpen = true;
                break;
            case "stop":
                _tribeQueue.Clear();
                _tribeRunner.Stop();
                _leveRunner.Stop();
                _spender.Stop();
#if DEBUG
                _shopTest.Stop();
#endif
                _controller.Stop();
                break;
            default:
                OpenMain();
                break;
        }
    }

    private void ReportFinishedRuns()
    {
        var workPhase = Services.Report.RunPhase.Idle;
        var workStatus = string.Empty;
#if DEBUG
        workPhase = _workRunner.State switch
        {
            Services.Work.WorkRunState.Starting or Services.Work.WorkRunState.Running => Services.Report.RunPhase.Active,
            Services.Work.WorkRunState.Done => Services.Report.RunPhase.Done,
            _ => Services.Report.RunPhase.Idle,
        };
        workStatus = _workRunner.Status;
#endif
        var society = _tribeRunner.State switch
        {
            Services.Tribes.TribeRunState.Idle => Services.Report.RunPhase.Idle,
            Services.Tribes.TribeRunState.Done => Services.Report.RunPhase.Done,
            Services.Tribes.TribeRunState.Faulted => Services.Report.RunPhase.Faulted,
            _ => Services.Report.RunPhase.Active,
        };
        var delivery = _deliveryRunner.State switch
        {
            Services.Deliveries.DeliveryRunState.Idle => Services.Report.RunPhase.Idle,
            Services.Deliveries.DeliveryRunState.Done => Services.Report.RunPhase.Done,
            Services.Deliveries.DeliveryRunState.Blocked => Services.Report.RunPhase.Blocked,
            Services.Deliveries.DeliveryRunState.Faulted => Services.Report.RunPhase.Faulted,
            _ => Services.Report.RunPhase.Active,
        };

        var reports = _runReports.Observe(new Services.Report.RunSnapshot(
            _controller.State.IsDriving(), _controller.State == RunState.Faulted, _controller.StatusLine, _questGateway.IsRunning,
            society, _tribeRunner.StatusLine,
            delivery, _deliveryRunner.StatusLine,
            workPhase, workStatus,
            _stopRequest.Requested));
        foreach (var text in reports)
        {
            _charonReport.Send(text);
            Say($"Discord report: {_charonReport.LastResult}");
        }
    }

    /// <summary>A run, or any other job of Odysseus's, is driving the character.</summary>
    private bool AnythingOfOursRunning()
        => _controller.State.IsDriving() || !_collector.IsFinished || !_attuner.IsFinished || !_spender.IsFinished
           || _withdrawer.Busy
           || !_deliveryRunner.IsFinished
           || !_leveRunner.IsFinished
#if DEBUG
           || _shopTest.Busy
#endif
           || _tribeRunner.State is not (Services.Tribes.TribeRunState.Idle or Services.Tribes.TribeRunState.Done
               or Services.Tribes.TribeRunState.Faulted);

    /// <summary>
    /// What <c>Odysseus.IsBusy</c> publishes: a run or job of ours is driving the character, or will start
    /// without anyone asking — a society queued behind the one running, the work list between jobs.
    /// Switched off, nothing runs.
    /// </summary>
    private bool BusyForOthers()
        => _config.Enabled && (AnythingOfOursRunning() || _tribeQueue.Count > 0
#if DEBUG
            || _workRunner.State is Services.Work.WorkRunState.Starting or Services.Work.WorkRunState.Running
#endif
            );

    /// <summary><c>Odysseus.RequestStopAfterRun</c>: sets the request when busy; idle, nothing changes.</summary>
    private bool RequestStopAfterRun()
    {
        var already = _stopRequest.Requested;
        if (!_stopRequest.Request(BusyForOthers()))
            return false;
        if (!already)
            Say("Another plugin asked for a stop after the run: finishing the step in hand, then stopping where the character is free.");
        return true;
    }

    /// <summary>What the outside-runs quest window helper last did, for the settings line.</summary>
    internal string QuestWindowsStatus => _questWindows?.Status ?? "off";

    /// <summary>How many quest targets the overlay drew last frame, for the settings line.</summary>
    internal int QuestTargetsDrawn => _questTargets?.Drawn ?? 0;

    /// <summary>The ordinary window — out of the edge tab, if it was minimized there.</summary>
    private void OpenMain()
    {
        if (_config.MinimizedToTab)
        {
            _config.MinimizedToTab = false;
            SaveConfig();
        }
        _mainWindow.IsOpen = true;
    }

    private void OpenConfig() => _configWindow.IsOpen = true;

    private void SaveConfig()
    {
        OdysseusTheme.SetMode(_config.Theme);
        PluginInterface.SavePluginConfig(_config);
    }

    /// <summary>Persist what is banked, so a hand-in is still swept up after a restart.</summary>
    private void SaveRewardLedger()
    {
        _config.PendingRewardSales = _rewardLedger.Pending.ToList();
        PluginInterface.SavePluginConfig(_config);
    }
}
