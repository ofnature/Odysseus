using System.Numerics;
using Odysseus.Services.Run;

namespace Odysseus.Tests;

/// <summary>Scriptable world for executor and controller tests. Everything is a plain field the test pokes.</summary>
public sealed class FakeStepWorld : IStepWorld, IConditionWorld
{
    public DateTime UtcNow { get; set; } = new(2026, 8, 15, 12, 0, 0, DateTimeKind.Utc);
    public Vector3 PlayerPosition { get; set; }
    public uint TerritoryId { get; set; } = 400;
    public bool NavmeshReady { get; set; } = true;
    public bool PathingAnswers { get; set; } = true;
    public bool IsPathfinding { get; set; }
    /// <summary>Null = everything is on the mesh (the point itself comes back); otherwise answers per point.</summary>
    public Func<Vector3, float, Vector3?>? NearestReachableFn { get; set; }
    public Vector3? NearestReachablePoint(Vector3 near, float within) => NearestReachableFn is { } f ? f(near, within) : near;
    public Func<Vector3, Vector3?>? FloorBelowFn { get; set; }
    public Vector3? FloorBelow(Vector3 from) => FloorBelowFn?.Invoke(from);
    /// <summary>Null = the floor is on top everywhere.</summary>
    public Func<Vector3, Vector3?>? SolidBelowFn { get; set; }
    public Vector3? SolidBelow(Vector3 from) => SolidBelowFn is { } f ? f(from) : FloorBelow(from);
    public bool RebuildAccepted { get; set; } = true;
    public bool RebuildNavmesh() { Calls.Add("RebuildNavmesh"); return RebuildAccepted; }
    public bool InCutscene { get; set; }
    public bool IsDiving { get; set; }
    public bool IsSwimming { get; set; }
    public bool IsJumping { get; set; }
    /// <summary>Presses until this many calls, then the water accepts us.</summary>
    public int DivePressesNeeded { get; set; } = 3;
    private int _divePresses;
    /// <summary>True from a press until the release — the game's view of the Descend key.</summary>
    public bool DescentHeld { get; private set; }
    public void PressDescent()
    {
        Calls.Add("Descend");
        DescentHeld = true;
        if (++_divePresses >= DivePressesNeeded) IsDiving = true;
    }
    public void ReleaseDescent()
    {
        if (DescentHeld) Calls.Add("ReleaseDescend");
        DescentHeld = false;
    }
    public void AdvanceTalk() { if (VisibleAddons.Contains("Talk")) Calls.Add("AdvanceTalk"); }
    public bool AcceptOfferedQuest()
    {
        if (!VisibleAddons.Contains("JournalAccept")) return false;
        Calls.Add("AcceptQuestOffer");
        VisibleAddons.Remove("JournalAccept");
        return true;
    }
    /// <summary>True models the overcap warning being the open yes/no.</summary>
    public bool OvercapDialogUp { get; set; }
    public bool ConfirmOvercapDialog()
    {
        if (!OvercapDialogUp) return false;
        Calls.Add("OvercapYes");
        OvercapDialogUp = false;
        VisibleAddons.Remove("SelectYesno");
        return true;
    }
    /// <summary>0..1 while the mesh builds; negative means it is not building.</summary>
    public float NavmeshBuildProgress { get; set; } = -1f;
    public bool IsMoving { get; set; }
    public int PathWaypointCount { get; set; } = 5;
    public bool IsMounted { get; set; }
    public bool IsInFlight { get; set; }
    public bool CanFlyHere { get; set; }
    public bool OnQuestMount { get; set; }
    public string? RewardPick { get; set; }
    /// <summary>What the picker says it chose; null = nothing picked. A pick enables Complete, as the game does.</summary>
    public string? PickBestReward()
    {
        if (RewardPick is null) return null;
        Calls.Add("PickReward");
        RewardCompleteEnabled = true;
        return RewardPick;
    }
    public HashSet<ushort> MinervaSoloDuties { get; } = [];
    public bool MinervaCoversSoloDuty(ushort questId) => MinervaSoloDuties.Contains(questId);
    public void AbortTravel() => Calls.Add("AbortTravel");
    public bool InBaseGameZone { get; set; }
    /// <summary>Cities forbid mounts; the sheet says which.</summary>
    public bool CanMountHere { get; set; } = true;
    public int PlayerLevel { get; set; } = 54;
    public bool IsCasting { get; set; }
    public bool IsCombatJob { get; set; } = true;
    public List<int> CombatGearsetIds { get; } = [0];
    public bool EquipGearset(int id)
    {
        Calls.Add($"Gearset {id}");
        IsCombatJob = true;
        if (EquipLands && SavedGearsets.FirstOrDefault(g => g.Id == id) is { } set)
            CurrentClassJob = set.ClassJobId;
        return CombatGearsetIds.Contains(id) || SavedGearsets.Any(g => g.Id == id);
    }
    public IReadOnlyList<int> CombatGearsets() => CombatGearsetIds;

    // ── Class and job ──
    /// <summary>What <c>Gearsets()</c> reports; separate from the plain id list the tribe runner uses.</summary>
    public List<GearsetInfo> SavedGearsets { get; } = [];
    /// <summary>Equipping a gearset moves the class immediately; clear it to test the wait.</summary>
    public bool EquipLands { get; set; } = true;
    public uint CurrentClassJob { get; set; }
    public JobKind CurrentJobKind { get; set; } = JobKind.Combat;
    public Dictionary<string, uint> ClassJobs { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<ushort, uint> QuestStartJobs { get; } = new();
    public IReadOnlyList<GearsetInfo> Gearsets() => SavedGearsets;
    public uint? ResolveClassJob(string name)
        => ClassJobs.TryGetValue(name.Replace(" ", string.Empty), out var id) ? id : null;
    public uint? QuestStartClassJob(ushort questId)
        => QuestStartJobs.TryGetValue(questId, out var job) ? job : null;

    // ── Equipment ──
    public HashSet<uint> Equipped { get; } = [];
    /// <summary>Items the character actually holds; anything else cannot be equipped.</summary>
    public HashSet<uint> Equippable { get; } = [];
    /// <summary>Equipping lands immediately; clear it to test the wait.</summary>
    public bool EquipLandsNow { get; set; } = true;
    public bool GearsetSlotFree { get; set; } = true;
    public bool HasActiveGearset { get; set; } = true;
    /// <summary>Item → the single class its main hand makes you; absent means "not a class tool".</summary>
    public Dictionary<uint, uint> ToolClasses { get; } = new();
    public bool IsEquipped(uint itemId) => Equipped.Contains(itemId);
    public uint? EquipClassOf(uint itemId) => ToolClasses.TryGetValue(itemId, out var job) ? job : null;
    public bool EquipItem(uint itemId)
    {
        Calls.Add($"Equip {itemId}");
        if (!Equippable.Contains(itemId)) return false;
        if (EquipLandsNow) Equipped.Add(itemId);
        return true;
    }
    public bool CreateGearset() { Calls.Add("CreateGearset"); return GearsetSlotFree; }
    public bool UpdateGearset() { Calls.Add("UpdateGearset"); return HasActiveGearset; }
    public List<string> IconEntries { get; } = [];
    public IReadOnlyList<string> SelectIconStringEntries() => VisibleAddons.Contains("SelectIconString") ? IconEntries : [];
    public void SelectIconStringIndex(int index) => Calls.Add($"IconSelect {index}");
    public bool InCombat { get; set; }
    public bool InSanctuary { get; set; } = true;
    public bool DaedalusDisabledByUser { get; set; }
    public bool IsReady { get; set; } = true;
    private bool _occupied;
    private DateTime _talkingUntil;

    /// <summary>
    /// Interacting opens a conversation, the way it does in game. Without this the fake models an
    /// interaction that produces nothing at all — which is the one case the executor now treats as
    /// a failed interaction and asks again, so a fake that never talks makes every route test look
    /// like a sprint keybind eating the keypress. Tests that drive the dialogue themselves turn it
    /// off and set <see cref="IsOccupied"/> by hand.
    /// </summary>
    public bool TalksWhenInteracted { get; set; } = true;

    /// <summary>Long enough to still be talking on the next tick, whatever a test's tick size is.</summary>
    public TimeSpan TalkLength { get; set; } = TimeSpan.FromSeconds(2);

    public bool IsOccupied
    {
        get => _occupied || UtcNow < _talkingUntil;
        set
        {
            _occupied = value;
            if (!value) _talkingUntil = default;
        }
    }
    public bool IsDead { get; set; }

    public HashSet<uint> Spawned { get; } = [];
    public HashSet<ushort> CompletedQuests { get; } = [];
    public HashSet<ushort> AcceptedQuests { get; } = [];
    public HashSet<string> VisibleAddons { get; } = [];
    public Queue<bool> AttackResults { get; } = new();

    public List<string> Calls { get; } = [];
    public Vector3? LastMoveTarget { get; private set; }
    public bool MoveAccepted { get; set; } = true;
    /// <summary>When set, a MoveTo teleports the player there on the next tick (arrival shortcut).</summary>
    public bool ArriveOnMove { get; set; }

    public void Advance(double seconds) => UtcNow = UtcNow.AddSeconds(seconds);

    public bool MoveTo(Vector3 destination, bool fly) => Move(destination, fly);
    public bool MoveCloseTo(Vector3 destination, float tolerance, bool fly) => Move(destination, fly);
    public bool MoveDirectTo(Vector3 destination, bool fly) => Move(destination, fly, direct: true);

    private bool Move(Vector3 destination, bool fly, bool direct = false)
    {
        Calls.Add($"Move{(direct ? "Direct" : "")} {destination.X:F0},{destination.Y:F0},{destination.Z:F0} fly={fly}");
        LastMoveTarget = destination;
        if (!MoveAccepted) return false;
        // A pathfind that finds nothing leaves you standing still — that is what zero waypoints
        // means, and modelling it is what lets the executor's retry-then-give-up be tested.
        IsMoving = PathWaypointCount != 0;
        if (ArriveOnMove) { PlayerPosition = destination; IsMoving = false; }
        return true;
    }

    public void StopMoving() { Calls.Add("Stop"); IsMoving = false; }

    // ── Travel ──
    public Dictionary<string, uint> Aetherytes { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<uint, uint> AetheryteTerritories { get; } = new();
    public bool TeleportAccepted { get; set; } = true;
    public bool IsTravelBusy { get; set; }
    public bool IsRidingVehicle { get; set; }
    public void RefreshAetheryteList() => Calls.Add("RefreshAetherytes");
    /// <summary>Seconds left on an action's recast, by action id.</summary>
    public Dictionary<uint, float> Recasts { get; } = new();
    public float ActionRecastSeconds(uint actionId) => Recasts.GetValueOrDefault(actionId);
    public void Notify(string message) => Calls.Add($"Notify {message}");
    public int LowestGearConditionPercent { get; set; } = 100;
    public int FreeBagSlots { get; set; } = 50;
    public bool RepairWindowOpens { get; set; } = true;
    public bool RepairAllMends { get; set; } = true;
    public void OpenRepairWindow() { Calls.Add("OpenRepair"); if (RepairWindowOpens) VisibleAddons.Add("Repair"); }
    public bool PressRepairAll()
    {
        if (!VisibleAddons.Contains("Repair")) return false;
        Calls.Add("RepairAll");
        VisibleAddons.Add("SelectYesno");   // the game asks before spending dark matter
        if (RepairAllMends) LowestGearConditionPercent = 100;
        return true;
    }
    public void CloseRepairWindow() { Calls.Add("CloseRepair"); VisibleAddons.Remove("Repair"); }
    /// <summary>The game says we are at a shard, whatever the distance says.</summary>
    public bool AtAethernetShard { get; set; }
    /// <summary>When set, a Teleport lands the player in the aetheryte's territory immediately.</summary>
    public bool ArriveOnTeleport { get; set; } = true;
    public uint? ResolveAetheryte(string name) => Aetherytes.TryGetValue(name, out var id) ? id : null;
    public uint? AetheryteTerritory(uint aetheryteId) => AetheryteTerritories.TryGetValue(aetheryteId, out var t) ? t : null;
    /// <summary>Attuned aetherytes with a spot in the world: id → (territory, position).</summary>
    public Dictionary<uint, (uint Territory, Vector3 Position)> AttunedAetherytesAt { get; } = new();
    public Vector3? AetherytePosition(uint aetheryteId)
        => AttunedAetherytesAt.TryGetValue(aetheryteId, out var v) ? v.Position : null;
    public uint? NearestAttunedAetheryte(uint territoryId, Vector3 near, float maxDistance)
    {
        (uint Id, float D)? best = null;
        foreach (var (id, v) in AttunedAetherytesAt)
        {
            if (v.Territory != territoryId) continue;
            var d = Vector3.Distance(v.Position, near);
            if (d <= maxDistance && (best is null || d < best.Value.D)) best = (id, d);
        }
        return best?.Id;
    }
    /// <summary>Territory → an aetheryte in it the character has attuned. Absent means no way in.</summary>
    public Dictionary<uint, uint> AttunedByTerritory { get; } = new();
    /// <summary>Territory → the aethernet hop that reaches it, for a zone with no aetheryte of its own.</summary>
    public Dictionary<uint, (uint? Aetheryte, string Hop, uint Lands)> AethernetByTerritory { get; } = new();
    /// <summary>Battlehorn (1–3) → the pet on it.</summary>
    public Dictionary<int, string> BattlehornPets { get; } = new();
    public bool BattlehornLands { get; set; } = true;
    public string? BattlehornPet(int slot) => BattlehornPets.GetValueOrDefault(slot);
    public string AssignBattlehorn(int slot, string pet)
    {
        Calls.Add($"Battlehorn {slot} {pet}");
        if (BattlehornLands) BattlehornPets[slot] = pet;
        return BattlehornLands ? "assigned" : "did not land";
    }
    public bool BattlehornBusy => false;
    public string BattlehornMessage => BattlehornLands ? "assigned" : "did not land";
    /// <summary>Territory → the doors into it, most used first.</summary>
    public Dictionary<uint, List<Odysseus.Services.Travel.Doorways.Door>> Doors { get; } = new();
    public IReadOnlyList<Odysseus.Services.Travel.Doorways.Door> DoorsInto(uint territoryId) => Doors.GetValueOrDefault(territoryId) ?? [];
    public List<Odysseus.Services.Travel.Doorways.Door> Gates { get; } = [];
    public IReadOnlyList<Odysseus.Services.Travel.Doorways.Door> GatesIn(uint territoryId) => Gates.Where(g => g.From == territoryId).ToList();
    public TravelRoute? RouteTo(uint territoryId, Vector3? near)
    {
        if (AttunedByTerritory.TryGetValue(territoryId, out var id))
            return new TravelRoute(id, null, territoryId);
        if (AethernetByTerritory.TryGetValue(territoryId, out var v))
            return new TravelRoute(v.Aetheryte, v.Hop, v.Lands);
        return null;
    }
    public bool Teleport(uint aetheryteId)
    {
        Calls.Add($"Teleport {aetheryteId}");
        if (!TeleportAccepted) return false;
        if (ArriveOnTeleport && AetheryteTerritories.TryGetValue(aetheryteId, out var t)) TerritoryId = t;
        return true;
    }
    /// <summary>Aethernet destination → the zone it lands in, and where the fake puts you.</summary>
    public Dictionary<string, uint> AethernetTerritories { get; } = new(StringComparer.OrdinalIgnoreCase);
    public uint? AethernetTerritoryOf(string destination)
        => AethernetTerritories.TryGetValue(destination, out var t) ? t : null;
    /// <summary>Territory → where its aethernet access point stands. Absent means none placed.</summary>
    public Dictionary<uint, Vector3> AethernetAccess { get; } = new();
    public Vector3? NearestAethernetAccess(uint territoryId, Vector3 near)
        => AethernetAccess.TryGetValue(territoryId, out var p) ? p : null;
    /// <summary>Territory → the shard its map shows, for when none is loaded around the player.</summary>
    public Dictionary<uint, (string Name, Vector3 At)> MappedAccess { get; } = new();
    public (string Name, Vector3 At)? MappedAethernetAccess(uint territoryId, Vector3 near)
        => MappedAccess.TryGetValue(territoryId, out var m) ? m : null;
    public bool AethernetTeleport(string destination, bool byNameOnly = false)
    {
        Calls.Add($"Aethernet {destination}{(byNameOnly ? " byname" : "")}");
        if (!TeleportAccepted) return false;
        if (ArriveOnTeleport && AethernetTerritories.TryGetValue(destination, out var t)) TerritoryId = t;
        return true;
    }
    /// <summary>True models a dismount from the air: asked for, but still coming down.</summary>
    public bool HoldsMount { get; set; }

    public void Dismount()
    {
        Calls.Add("Dismount");
        if (!HoldsMount) IsMounted = false;
    }

    public void Mount() { Calls.Add("Mount"); IsMounted = true; }
    public bool IsQuestComplete(ushort questId) => CompletedQuests.Contains(questId);
    public bool IsQuestAccepted(ushort questId) => AcceptedQuests.Contains(questId);
    /// <summary>Both qualities together, as the real reader counts them.</summary>
    public Dictionary<uint, int> Bag { get; } = new();
    public int ItemCount(uint itemId) => Bag.GetValueOrDefault(itemId);
    /// <summary>The FC chest pages the client has loaded; never counted as held.</summary>
    public Dictionary<uint, int> FcChest { get; } = new();
    public int FreeCompanyChestCount(uint itemId) => FcChest.GetValueOrDefault(itemId);
    public bool IsDataIdSpawned(uint dataId) => Spawned.Contains(dataId);
    /// <summary>Read off the same placement as <see cref="PositionOfDataId"/>, so the two agree.</summary>
    public float? DistanceToDataId(uint dataId)
        => PositionOfDataId(dataId) is { } where ? Vector3.Distance(where, PlayerPosition) : null;

    public HashSet<uint> QuestMarked { get; } = new();

    public bool HasQuestMarker(uint dataId) => QuestMarked.Contains(dataId);
    /// <summary>Spawned objects sit on the player unless a test places them somewhere.</summary>
    public Dictionary<uint, Vector3> Positions { get; } = new();
    public Vector3? PositionOfDataId(uint dataId)
        => Spawned.Contains(dataId) ? Positions.GetValueOrDefault(dataId, PlayerPosition) : null;
    public Dictionary<ushort, string> QuestNames { get; } = new();
    public string? QuestName(ushort questId) => QuestNames.GetValueOrDefault(questId);

    public void FaceDataId(uint dataId) => Calls.Add($"Face {dataId}");

    /// <summary>Extra objects of one data id beyond the one in <see cref="Positions"/>.</summary>
    public Dictionary<uint, List<Vector3>> MorePositions { get; } = new();
    public IReadOnlyList<Vector3> PositionsOfDataId(uint dataId)
        => !Spawned.Contains(dataId) ? []
            : [Positions.GetValueOrDefault(dataId, PlayerPosition), .. MorePositions.GetValueOrDefault(dataId, [])];
    public bool TryTargetDataIdAt(uint dataId, Vector3 near)
    {
        Calls.Add($"TargetAt {dataId} {near.X:F0},{near.Z:F0}");
        return Spawned.Contains(dataId);
    }
    public bool TryInteractWithDataId(uint dataId)
    {
        Calls.Add($"Interact {dataId}");
        if (!Spawned.Contains(dataId))
            return false;
        if (TalksWhenInteracted)
            _talkingUntil = UtcNow + TalkLength;
        return true;
    }
    /// <summary>Enemies by name the fake can see: name → base id.</summary>
    public Dictionary<string, uint> NamedEnemies { get; } = new(StringComparer.OrdinalIgnoreCase);
    public uint? NearestEnemyNamed(string name, float radius) => NamedEnemies.TryGetValue(name, out var id) ? id : null;
    /// <summary>Objects by name and how far they are: name → distance.</summary>
    public Dictionary<string, float> NamedDistances { get; } = new(StringComparer.OrdinalIgnoreCase);
    public float? DistanceToNamed(string name) => NamedDistances.TryGetValue(name, out var d) ? d : null;
    public float LastAttackRadius { get; private set; }
    public bool AttackNearestEnemy(IReadOnlyCollection<uint> dataIds, float radius)
    {
        Calls.Add("Attack");
        LastAttackRadius = radius;
        return AttackResults.Count > 0 && AttackResults.Dequeue();
    }
    // ── Instances and handoffs ──
    public bool InDuty { get; set; }
    public bool BossModAi { get; private set; }
    /// <summary>Stage the user's own AI-on state before the executor runs.</summary>
    public bool BossModAiInitially { set => BossModAi = value; }
    public Dictionary<uint, Odysseus.Services.Quest.DutyDescription> Duties { get; } = new();
    public Odysseus.Services.Quest.DutyDescription? DescribeDuty(uint cfc) => Duties.TryGetValue(cfc, out var d) ? d : null;
    public bool TheseusCanEnterDuty { get; set; }
    public bool TheseusEnterAccepted { get; set; } = true;
    public bool TheseusBusy { get; set; }
    public void SetBossModAi(bool enabled) { BossModAi = enabled; Calls.Add($"BmrAi {enabled}"); }
    public bool TheseusEnterDuty(uint cfc) { Calls.Add($"TheseusEnter {cfc}"); if (TheseusEnterAccepted) TheseusBusy = true; return TheseusEnterAccepted; }

    // ── Making things ──
    public bool CrafterReady { get; set; } = true;
    public string CrafterName { get; set; } = "Artisan";
    public Dictionary<ushort, List<(uint ItemId, int Count, bool HighQuality)>> HandIns { get; } = new();
    public IReadOnlyList<(uint ItemId, int Count, bool HighQuality)> QuestHandInCrafts(ushort questId, string? note)
        => HandIns.TryGetValue(questId, out var items) ? items : [];
    /// <summary>Items the path's note marks HQ.</summary>
    public HashSet<uint> NoteHq { get; } = [];
    public bool NoteWantsHighQuality(uint itemId, string? note) => NoteHq.Contains(itemId);
    /// <summary>Aetherytes and shards by id: name, where, and whether attuned.</summary>
    public Dictionary<uint, (string Name, Vector3 At)> Attunables { get; } = new();
    public HashSet<uint> AttunedIds { get; } = [];
    /// <summary>Interacting at an aetheryte attunes it, as the game does.</summary>
    public bool InteractAttunes { get; set; } = true;
    public uint? AttunableId(string name) => Attunables.FirstOrDefault(kv => kv.Value.Name == name).Key is var k && k != 0 ? k : null;
    public bool IsAttuned(uint aetheryteId) => !Attunables.ContainsKey(aetheryteId) || AttunedIds.Contains(aetheryteId);
    /// <summary>Id → the height the map marker gets guessed at, when it differs from the object's.</summary>
    public Dictionary<uint, float> MarkerHeight { get; } = new();
    public (string Name, uint TerritoryId, Vector3 At)? AttunableAt(uint aetheryteId)
        => Attunables.TryGetValue(aetheryteId, out var a)
            ? (a.Name, TerritoryId, MarkerHeight.TryGetValue(aetheryteId, out var y) ? a.At with { Y = y } : a.At)
            : null;
    public (uint Id, string Name, Vector3 At)? UnattunedNear(Vector3 near, float within)
    {
        foreach (var (id, a) in Attunables)
            if (!AttunedIds.Contains(id) && !RefusedAttunes.Contains(id) && Vector3.Distance(near, a.At) <= within) return (id, a.Name, a.At);
        return null;
    }
    /// <summary>Which of <see cref="Attunables"/> are shards (the rest are aetherytes).</summary>
    public HashSet<uint> ShardIds { get; } = [];
    public IReadOnlyList<(uint Id, string Name, bool IsShard)> UnattunedHere()
        => Attunables.Where(kv => !AttunedIds.Contains(kv.Key) && !RefusedAttunes.Contains(kv.Key))
            .Select(kv => (kv.Key, kv.Value.Name, ShardIds.Contains(kv.Key))).ToList();
    public HashSet<uint> RefusedAttunes { get; } = [];
    public void AttuneRefused(uint aetheryteId) => RefusedAttunes.Add(aetheryteId);
    public DateTime LastAttuneRefusal { get; set; }
    public Vector3? AttuneObjectFor(uint aetheryteId, Vector3 near, float within)
        => Attunables.TryGetValue(aetheryteId, out var a) ? a.At : NearestAttuneObject(near, within);
    public Vector3? NearestAttuneObject(Vector3 near, float within)
    {
        float Across(Vector3 at) => Vector2.Distance(new Vector2(at.X, at.Z), new Vector2(near.X, near.Z));
        var closest = Attunables.Values.Select(a => a.At).Where(at => Across(at) <= within).OrderBy(Across).ToList();
        return closest.Count == 0 ? null : closest[0];   // the nearest, as the game's lookup does
    }
    public bool InteractAttuneObject(Vector3 at)
    {
        Calls.Add("InteractAetheryte");
        foreach (var (id, a) in Attunables)
            if (Vector3.Distance(a.At, at) < 2f && InteractAttunes) AttunedIds.Add(id);
        return true;
    }
    public void CloseTravelMenus() => Calls.Add("CloseMenus");
    public HashSet<string> UnattunedHops { get; } = [];
    public bool AethernetAttuned(string destination) => !UnattunedHops.Contains(destination);
    public int Sprints { get; private set; }
    public bool Sprint() { Sprints++; Calls.Add("Sprint"); return true; }
    /// <summary>What a city hop would answer.</summary>
    public string? CityHopTo { get; set; }
    public string? CityHop(uint territoryId, Vector3 from, Vector3 to) => CityHopTo;
    public bool? AutoSnipeEnabled { get; set; }
    public void SetAutoSnipe(bool on) { Calls.Add($"AutoSnipe {on}"); AutoSnipeEnabled = on; }
    /// <summary>Item → the materia the path's note wants melded into it.</summary>
    public Dictionary<uint, CraftNote.Meld> NoteMeld { get; } = new();
    public CraftNote.Meld? NoteWantsMeld(uint itemId, string? note) => NoteMeld.TryGetValue(itemId, out var m) ? m : null;
    /// <summary>Items a melded copy of is held.</summary>
    public HashSet<uint> Melded { get; } = [];
    public bool HoldsMelded(uint itemId, CraftNote.Meld meld) => Melded.Contains(itemId);
    public bool HoldsForCraft(uint itemId, int count, string? note)
        => (NoteHq.Contains(itemId) ? ItemCountHq(itemId) : ItemCount(itemId)) >= count
           && (!NoteMeld.ContainsKey(itemId) || Melded.Contains(itemId));
    public bool MeldingUnlocked { get; set; } = true;
    public bool MeldingOpen { get; set; }
    /// <summary>The window's lists, by item id and by materia name.</summary>
    public List<uint> MeldItems { get; } = [];
    public List<string> MeldMaterias { get; } = [];
    private int _meldPickedItem = -1;
    /// <summary>The confirmation: the item and materia it names, when up.</summary>
    public (uint Item, string Materia)? MeldDialog { get; set; }
    public void OpenMelding() { Calls.Add("OpenMelding"); MeldingOpen = true; }
    public int MeldItemIndex(uint itemId) => MeldingOpen ? MeldItems.IndexOf(itemId) : -1;
    public int MeldMateriaIndex(CraftNote.Meld meld) => MeldingOpen ? CraftNote.Pick(MeldMaterias, meld) : -1;
    public void MeldSelectItem(int index) { Calls.Add($"MeldItem {index}"); _meldPickedItem = index; }
    public void MeldSelectMateria(int index)
    {
        Calls.Add($"MeldMateria {index}");
        if (_meldPickedItem >= 0) MeldDialog = (MeldItems[_meldPickedItem], MeldMaterias[index]);
    }
    public bool? MeldDialogIsFor(uint itemId, CraftNote.Meld meld)
        => MeldDialog is { } d ? d.Item == itemId && CraftNote.Fits(d.Materia, meld) : null;
    public void ConfirmMeld()
    {
        Calls.Add("ConfirmMeld");
        if (MeldDialog is { } d) Melded.Add(d.Item);
        MeldDialog = null;
    }
    public void CloseMelding() { if (MeldingOpen) Calls.Add("CloseMelding"); MeldingOpen = false; MeldDialog = null; }
    /// <summary>High-quality copies in the bag — a part of <see cref="Bag"/>, never more.</summary>
    public Dictionary<uint, int> BagHq { get; } = new();
    public int ItemCountHq(uint itemId) => Math.Min(BagHq.GetValueOrDefault(itemId), ItemCount(itemId));
    /// <summary>Whether a craft comes out HQ; each craft takes the next answer, then the last one repeats.</summary>
    public Queue<bool> CraftsHq { get; } = new();
    private bool _lastCraftHq = true;
    public bool IsCrafting { get; set; }
    /// <summary>How many a craft actually delivers before Artisan stops; the default makes the whole order.</summary>
    public int CraftDelivers { get; set; } = int.MaxValue;
    /// <summary>Leave Artisan's loop running after the order, to exercise the waiting path.</summary>
    public bool CraftKeepsRunning { get; set; }
    /// <summary>The job it would craft as; null stands for "no recipe, or Artisan refused".</summary>
    public string? CraftJob { get; set; } = "BSM";
    /// <summary>What a craft is short of, once the tree is walked; the fake states it directly.</summary>
    public List<MaterialShortfall> Shortfall { get; } = [];
    /// <summary>Item → a merchant standing here who sells it.</summary>
    public Dictionary<uint, VendorOffer> Vendors { get; } = new();
    public VendorOffer? VendorNearbyFor(uint itemId) => Vendors.TryGetValue(itemId, out var v) ? v : null;
    /// <summary>Item → what one of it is made from, so the fake can model a recipe tree.</summary>
    public Dictionary<uint, uint> MadeFrom { get; } = new();
    /// <summary>How many of the ingredient one of the product needs.</summary>
    public int PerCraft { get; set; } = 1;
    public (uint ItemId, int Count)? NextCraft(uint itemId, int count)
    {
        var missing = count - ItemCount(itemId);
        if (missing <= 0) return null;
        if (MadeFrom.TryGetValue(itemId, out var ingredient))
        {
            var deeper = NextCraft(ingredient, missing * PerCraft);
            if (deeper is { } d) return d;
        }
        else if (!Craftable.Contains(itemId))
        {
            return null;   // a leaf: bought or gathered, never made
        }
        return (itemId, missing);
    }
    /// <summary>Items with a recipe. Anything in MadeFrom is craftable implicitly.</summary>
    public HashSet<uint> Craftable { get; } = [];

    public string? StartCraft(uint itemId, int count)
    {
        Calls.Add($"Craft {count} x {itemId}");
        if (CraftJob is null) return null;
        // Artisan makes nothing it has no materials for — which is the whole reason a missing
        // sub-component has to be crafted first.
        var made = MadeFrom.TryGetValue(itemId, out var ingredient)
            ? Math.Min(count, ItemCount(ingredient) / Math.Max(1, PerCraft))
            : count;
        if (made > 0)
        {
            if (MadeFrom.ContainsKey(itemId)) Bag[ingredient] = ItemCount(ingredient) - made * PerCraft;
            var delivered = Math.Min(CraftDelivers, made);
            Bag[itemId] = Bag.GetValueOrDefault(itemId) + delivered;
            if (CraftsHq.TryDequeue(out var hq)) _lastCraftHq = hq;
            if (_lastCraftHq) BagHq[itemId] = BagHq.GetValueOrDefault(itemId) + delivered;
        }
        IsCrafting = CraftKeepsRunning;
        return CraftJob;
    }
    public void StopCrafting() { Calls.Add("StopCraft"); IsCrafting = false; }
    public IReadOnlyList<MaterialShortfall> CraftShortfall(uint itemId, int count) => Shortfall;

    public bool GathererReady { get; set; } = true;
    public bool IsGathering { get; set; }
    public bool GathererIdle { get; set; }
    public string GathererStatus { get; set; } = string.Empty;
    public bool GatherStarts { get; set; } = true;
    /// <summary>Item → how many starting the gatherer puts in the bag; nothing by default.</summary>
    public Dictionary<uint, int> GatherDelivers { get; } = new();
    public bool StartGathering()
    {
        Calls.Add("StartGather");
        if (!GatherStarts) return false;
        IsGathering = true;
        foreach (var (id, n) in GatherDelivers) Bag[id] = Bag.GetValueOrDefault(id) + n;
        return true;
    }
    public void StopGathering() { Calls.Add("StopGather"); IsGathering = false; }

    // ── Actions ──
    public bool TryTargetDataId(uint dataId) { Calls.Add($"Target {dataId}"); return Spawned.Contains(dataId); }
    public void SendChatCommand(string command) => Calls.Add($"Chat {command}");
    public bool UseItemAccepted { get; set; } = true;
    public bool UseItem(uint itemId) { Calls.Add($"UseItem {itemId}"); return UseItemAccepted; }
    public bool UseItemOnGround(uint itemId, Vector3 position)
    {
        Calls.Add($"ThrowItem {itemId} @{position.X:F0},{position.Y:F0},{position.Z:F0}");
        return UseItemAccepted;
    }
    public Dictionary<string, uint> Actions { get; } = new(StringComparer.OrdinalIgnoreCase);
    public uint? ResolveAction(string name) => Actions.TryGetValue(name, out var id) ? id : null;
    public bool UseActionAccepted { get; set; } = true;
    public bool UseAction(uint actionId, Vector3? ground) { Calls.Add($"UseAction {actionId}{(ground is { } g ? $" @({g.X:F0},{g.Y:F0},{g.Z:F0})" : "")}"); return UseActionAccepted; }
    // ── Vendors ──
    /// <summary>The shop the window is showing, or 0 for none. Tests set it or let OpenShop set it.</summary>
    public uint OpenShopId { get; set; }
    /// <summary>What OpenShop lands on; 0 means "whatever was asked for".</summary>
    public uint ShopOpensAs { get; set; }
    public bool OpenShopAccepted { get; set; } = true;
    public bool BuyAccepted { get; set; } = true;
    public bool ShopIsBusy { get; set; }
    /// <summary>How many a buy actually delivers; null means "everything asked for", 0 means a shop that takes the order and does nothing.</summary>
    public int? BuyDelivers { get; set; }
    public bool IsShopOpen(uint shopId) => OpenShopId != 0 && (shopId == 0 || shopId == OpenShopId);
    public bool OpenShop(uint vendorDataId, uint shopId)
    {
        Calls.Add($"OpenShop {vendorDataId}/{shopId}");
        if (!OpenShopAccepted) return false;
        OpenShopId = ShopOpensAs != 0 ? ShopOpensAs : shopId;
        return true;
    }
    public bool BuyFromShop(uint shopId, uint itemId, int count)
    {
        Calls.Add($"Buy {count} x {itemId} from {shopId}");
        if (!BuyAccepted) return false;
        Bag[itemId] = Bag.GetValueOrDefault(itemId) + (BuyDelivers is { } d ? Math.Min(d, count) : count);
        return true;
    }
    public bool ShopBusy(uint shopId) => ShopIsBusy;
    public void CloseShop() { Calls.Add("CloseShop"); OpenShopId = 0; }
    public int Gil { get; set; } = 100_000;

    // ── The Request window ──
    public List<HandOverRequest> Requests { get; } = [];
    public bool CanSatisfyHandOver { get; set; } = true;
    public bool HandOverAccepted { get; set; } = true;
    public IReadOnlyList<HandOverRequest> HandOverRequests
        => VisibleAddons.Contains("Request") ? Requests : [];
    /// <summary>Set when the HQ-trade confirmation is on screen; it takes two passes, as the real one does.</summary>
    public bool TradeConfirmUp { get; set; }
    public bool TradeConfirmTicked { get; private set; }
    public bool ConfirmTradeDialog()
    {
        if (!TradeConfirmUp) return false;
        if (!TradeConfirmTicked) { TradeConfirmTicked = true; Calls.Add("TickConfirm"); return true; }
        Calls.Add("ConfirmYes");
        TradeConfirmUp = false;
        return true;
    }
    public bool CompleteHandOverWindow()
    {
        Calls.Add("HandOver");
        if (!VisibleAddons.Contains("Request") || !HandOverAccepted) return false;
        VisibleAddons.Remove("Request");
        IsOccupied = false;
        return true;
    }

    public bool RecommendedGearReady { get; set; } = true;
    public bool PrepareRecommendedGear() { Calls.Add("PrepareGear"); return true; }
    public void EquipRecommendedGear() => Calls.Add("EquipGear");

    public bool IsAddonVisible(string name) => VisibleAddons.Contains(name);

    // ── Battle leves ──
    public Dictionary<ushort, Odysseus.Services.Leves.BattleLeveInfo> TrialLeves { get; } = new();
    public Odysseus.Services.Leves.BattleLeveInfo? TrialLeveOf(ushort questId) => TrialLeves.TryGetValue(questId, out var leve) ? leve : null;
    public Dictionary<ushort, Odysseus.Services.Leves.LeveJournalEntry> LeveJournal { get; } = new();
    public Odysseus.Services.Leves.LeveJournalEntry? LeveInJournal(ushort leveId) => LeveJournal.TryGetValue(leveId, out var entry) ? entry : null;
    public HashSet<ushort> CompletedLeves { get; } = [];
    public bool IsLeveComplete(ushort leveId) => CompletedLeves.Contains(leveId);
    public bool OpenLeveInJournal(ushort leveId)
    {
        Calls.Add($"OpenLeve {leveId}");
        VisibleAddons.Add("JournalDetail");
        return true;
    }
    /// <summary>Whether Initiate is pressable — false is standing outside the leve's start.</summary>
    public bool InitiateEnabled { get; set; } = true;
    public Odysseus.Services.Leves.LeveInitiate PressLeveInitiate()
    {
        if (!VisibleAddons.Contains("JournalDetail")) return Odysseus.Services.Leves.LeveInitiate.NoWindow;
        if (!InitiateEnabled) return Odysseus.Services.Leves.LeveInitiate.Disabled;
        Calls.Add("Initiate");
        VisibleAddons.Remove("JournalDetail");
        VisibleAddons.Add("GuildLeveDifficulty");
        return Odysseus.Services.Leves.LeveInitiate.Pressed;
    }
    public bool ConfirmLeveDifficulty()
    {
        if (!VisibleAddons.Remove("GuildLeveDifficulty")) return false;
        Calls.Add("LeveDifficulty");
        return true;
    }
    public List<Vector3> LeveMarkerSpots { get; } = [];
    public IReadOnlyList<Vector3> LeveMarkers(ushort leveId) => LeveMarkerSpots;
    /// <summary>One answer per look: whether something was going for the escort's charge.</summary>
    public Queue<bool> ChargeAttackers { get; } = new();
    public bool AttackEnemyTargeting(uint baseId, float radius)
    {
        Calls.Add($"DefendCharge {baseId}");
        return ChargeAttackers.Count > 0 && ChargeAttackers.Dequeue();
    }
    public bool IsLeveListOpen { get; set; }
    public ushort LeveShownInList { get; set; }
    public void SelectLeveInList(ushort leveId) { Calls.Add($"SelectLeve {leveId}"); LeveShownInList = leveId; }
    public void AcceptLeveInList(ushort leveId)
    {
        Calls.Add($"AcceptLeve {leveId}");
        LeveJournal[leveId] = new Odysseus.Services.Leves.LeveJournalEntry(0, 0);
    }
    public void CloseLeveList() { Calls.Add("CloseLeveList"); IsLeveListOpen = false; IsOccupied = false; }
    /// <summary>One answer per attack: whether a marked target was there to engage.</summary>
    public Queue<bool> LeveTargets { get; } = new();
    public bool AttackNearestLeveTarget(float radius, uint except = 0)
    {
        Calls.Add("AttackLeveTarget");
        return LeveTargets.Count > 0 && LeveTargets.Dequeue();
    }
    public void SelectYesNo(bool yes) => Calls.Add($"YesNo {yes}");
    public string YesNoPromptText { get; set; } = string.Empty;
    public string YesNoPrompt() => YesNoPromptText;
    public Dictionary<uint, List<string>> Warps { get; } = new();
    public IReadOnlyCollection<string> TravelPrompts(uint territoryId)
        => Warps.TryGetValue(territoryId, out var prompts) ? prompts : [];
    public Dictionary<ushort, Odysseus.Services.Quest.QuestSnapshot> QuestStates { get; } = new();
    public Odysseus.Services.Quest.QuestSnapshot QuestState(ushort questId)
        => QuestStates.TryGetValue(questId, out var s) ? s : Odysseus.Services.Quest.QuestSnapshot.Unavailable;
    public CombatTargetReading? Target { get; set; }
    public CombatTargetReading? CombatTarget(IReadOnlyCollection<uint> dataIds)
        => Target is { } t && (dataIds.Count == 0 || dataIds.Contains(t.DataId)) ? t : null;
    public bool ActionsHeld { get; private set; }
    public bool HoldAccepted { get; set; } = true;
    public bool HoldCombatActions(bool hold)
    {
        if (hold != ActionsHeld) Calls.Add($"Hold {hold}");
        ActionsHeld = hold && HoldAccepted;
        return HoldAccepted;
    }
    public void SelectStringIndex(int index) => Calls.Add($"Select {index}");
    public bool RewardCompleteEnabled { get; set; } = true;
    public bool CompleteQuestRewardWindow()
    {
        Calls.Add("CompleteReward");
        if (!VisibleAddons.Contains("JournalResult") || !RewardCompleteEnabled) return false;
        VisibleAddons.Remove("JournalResult");
        IsOccupied = false;
        return true;
    }
    public List<string> ListEntries { get; } = [];
    public IReadOnlyList<string> SelectStringEntries() => VisibleAddons.Contains("SelectString") ? ListEntries : [];
    public void HoldDialogue() => Calls.Add("HoldDialogue");
    public void ReleaseDialogue() => Calls.Add("ReleaseDialogue");
    public void Log(string message) => Calls.Add("Log " + message);
}
