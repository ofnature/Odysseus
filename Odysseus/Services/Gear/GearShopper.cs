using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Odysseus.Services.Paths;
using Odysseus.Services.Quest;
using Odysseus.Services.Run;

namespace Odysseus.Services.Gear;

/// <summary>
/// Buys a crafter or a gatherer better gear from gil vendors and has Charon put it on. What is owned already is
/// put on first, so nothing is bought that the bags or the Armoury Chest hold. Nothing here stops
/// the run that asked: what cannot be bought or worn is said, and not tried again until the next Start.
/// The tools that were replaced can be sold to a vendor afterwards (<see cref="Chest"/>).
/// </summary>
public sealed class GearShopper
{
    private enum Phase { Idle, Owned, Plan, Approach, Buy, Wear, Unload, Sell }

    /// <summary>How long Charon may refuse (a menu still closing), and take over a pass.</summary>
    private static readonly TimeSpan EquipRefusedMax = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan EquipRetry = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan EquipSettle = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan EquipMax = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan ShelfWait = TimeSpan.FromSeconds(30);

    /// <summary>Failures before a vendor is left alone. One can be the landing, or the mesh reloading.</summary>
    private const int VendorTries = 2;

    /// <summary>Near enough to a vendor, and level with them, to walk up and buy.</summary>
    private const float BesideVendor = 10f;
    private const float LevelWithVendor = 1.5f;

    /// <summary>Near enough that the buildings around a vendor are loaded. From across the zone only the ground is.</summary>
    private const float SeesVendor = 50f;

    /// <summary>A tool showing in the bags; the shop opening; and between asks for it.</summary>
    private static readonly TimeSpan UnloadWait = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan ShopWait = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan ShopRetry = TimeSpan.FromSeconds(1);

    private readonly IStepWorld _world;
    private readonly IGearShelf _shelf;
    private readonly IWornGear _worn;
    private readonly IGearEquipper _equipper;
    private readonly StepExecutor _travel;
    private readonly Action<string> _log;

    private Phase _phase;
    private DateTime _phaseStart;
    private DateTime _equipAsked;
    private DateTime _equipStarted;
    private uint _job;
    private int _level;
    private int _keep;
    private List<GearOffer> _list = [];
    private readonly List<GearOffer> _bought = [];
    private GearOffer? _buying;
    private GearVendor? _vendor;
    private readonly HashSet<uint> _refused = [];
    private readonly Dictionary<uint, int> _vendorFailures = [];
    private bool _spotChosen;

    /// <summary>The spot when it was chosen from too far off to see what stands over it: chosen again on the way in.</summary>
    private Vector3? _spotFromAfar;
    private readonly HashSet<string> _said = [];
    private IReadOnlyDictionary<int, WornPiece> _wornBefore = new Dictionary<int, WornPiece>();
    private bool _sellOld;
    private readonly Queue<GearOffer> _old = [];
    private GearOffer? _unloading;
    private readonly List<GearOffer> _selling = [];
    private RewardLedger _owed = new();
    private RewardSeller? _seller;
    private DateTime _shopAsked;

    /// <summary>With both set, replaced tools can be sold.</summary>
    public IToolChest? Chest { get; set; }
    public ISellWorld? SellWorld { get; set; }

    public GearShopper(IStepWorld world, IGearShelf shelf, IWornGear worn, IGearEquipper equipper, StepExecutor travel, Action<string> log)
    {
        _world = world;
        _shelf = shelf;
        _worn = worn;
        _equipper = equipper;
        _travel = travel;
        _log = log;
    }

    public bool Busy => _phase != Phase.Idle;
    public string Status { get; private set; } = string.Empty;

    /// <summary>A new run: what was given up on may be tried again.</summary>
    public void Reset()
    {
        _phase = Phase.Idle;
        _refused.Clear();
        _vendorFailures.Clear();
        _said.Clear();
    }

    /// <summary>Look over the gear of the class being worn, and shop for it.</summary>
    /// <param name="sellOld">Afterwards, sell the class's vendor-bought tools that are worse than the ones worn.</param>
    public void Begin(uint classJobId, int level, int keepGil, bool sellOld = false)
    {
        _sellOld = sellOld;
        _job = classJobId;
        _level = level;
        _keep = keepGil;
        _bought.Clear();
        _buying = null;
        _vendor = null;
        Status = "Checking the gear";
        if (!_equipper.Available)
        {
            SayOnce("Gear: Charon is not loaded, and it is what puts new gear on — not buying any.");
            _phase = Phase.Idle;
            return;
        }
        Enter(Phase.Owned);
    }

    public void Tick()
    {
        switch (_phase)
        {
            case Phase.Owned:
                if (Equipped() is not { } owned) return;
                if (owned) Enter(Phase.Plan);
                else _phase = Phase.Idle;
                return;
            case Phase.Plan: TickPlan(); return;
            case Phase.Approach: TickApproach(); return;
            case Phase.Buy: TickBuy(); return;
            case Phase.Wear:
                if (Equipped() is not { } worn) return;
                if (worn) SayWorn();
                SellOld();
                return;
            case Phase.Unload: TickUnload(); return;
            case Phase.Sell: TickSell(); return;
        }
    }

    /// <summary>Have Charon put on the best of what is owned: true once done, false when it will not.</summary>
    private bool? Equipped()
    {
        var now = _world.UtcNow;
        if (_equipStarted == default)
        {
            if (now - _equipAsked < EquipRetry) return null;
            _equipAsked = now;
            if (_equipper.Equip()) { _equipStarted = now; return null; }
            if (now - _phaseStart < EquipRefusedMax) return null;
            SayOnce("Gear: Charon would not put gear on — is its Gear Equipper allowed to act for other plugins? Carrying on as dressed.");
            return false;
        }
        if (now - _equipStarted < EquipSettle || (_equipper.Busy && now - _equipStarted < EquipMax)) return null;
        return true;
    }

    private void TickPlan()
    {
        if (!_shelf.Ready)
        {
            Status = "Reading what the vendors sell";
            if (_world.UtcNow - _phaseStart > ShelfWait) _phase = Phase.Idle;
            return;
        }
        if (_worn.Read(_job) is not { } worn) { _phase = Phase.Idle; return; }

        _wornBefore = worn;
        _list = GearPlan.Choose(worn, _shelf.For(_job).Where(o => !_refused.Contains(o.ItemId)), _level, _world.Gil, _keep,
            id => Reachable(id).Any(), out var tooDear).ToList();
        foreach (var piece in tooDear)
            SayOnce($"Gear: {piece.Name} costs {piece.Cost:N0} gil, and that would leave less than the {_keep:N0} to keep.");
        if (_list.Count == 0) { SellOld(); return; }
        _log($"Gear: buying {string.Join(", ", _list.Select(p => $"{p.Name} (Lv {p.EquipLevel}, {p.Cost:N0} gil)"))}.");
        NextPiece();
    }

    /// <summary>
    /// The next piece, from the vendor just bought from while they sell another; otherwise from
    /// whoever sells the most of what is left.
    /// </summary>
    private void NextPiece()
    {
        while (_list.Count > 0)
        {
            _buying = _list.FirstOrDefault(p => _vendor is { } v && Reachable(p.ItemId).Any(o => o.NpcDataId == v.NpcDataId)) ?? _list[0];
            _vendor = Reachable(_buying.ItemId)
                .OrderByDescending(v => v.NpcDataId == _vendor?.NpcDataId)
                .ThenByDescending(v => _list.Count(p => _shelf.VendorsFor(p.ItemId).Any(o => o.NpcDataId == v.NpcDataId)))
                .ThenByDescending(v => v.TerritoryId == _world.TerritoryId)
                .FirstOrDefault();
            if (_vendor is not null)
            {
                Status = $"Buying {_buying.Name} from {_vendor.Name}";
                _spotChosen = false;
                _spotFromAfar = null;
                Enter(Phase.Approach);
                return;
            }
            _log($"Gear: going without {_buying.Name} — nobody left to buy it from.");
            _refused.Add(_buying.ItemId);
            _list.Remove(_buying);
        }
        if (_bought.Count > 0) Enter(Phase.Wear);
        else SellOld();
    }

    /// <summary>
    /// To open ground beside the vendor. Flying to the vendor's own spot came down on the roof of
    /// their stall, where the shop does not open (Whitebrim, 2026-12-21). So did a spot chosen from
    /// across the zone, before the roof over it was loaded (Wineport, 2026-12-24).
    /// </summary>
    private void TickApproach()
    {
        var vendor = _vendor!;
        var near = Vector3.Distance(_world.PlayerPosition, vendor.Position) <= SeesVendor;
        if (_spotFromAfar is { } blind && near && !_world.IsOccupied)
        {
            _spotFromAfar = null;
            if (Spot(vendor) is not { } seen || Vector3.Distance(seen, blind) > 1f)
            {
                _travel.Cancel();
                _spotChosen = false;
            }
        }
        if (!_spotChosen && _world.TerritoryId == vendor.TerritoryId && _world.NavmeshReady)
        {
            _spotChosen = true;
            var here = _world.PlayerPosition;
            var beside = !_world.IsMounted && Vector3.Distance(here, vendor.Position) <= BesideVendor
                         && Math.Abs(here.Y - vendor.Position.Y) <= LevelWithVendor;
            if (beside || Spot(vendor) is not { } spot)
            {
                BeginBuying();
                return;
            }
            _spotFromAfar = near ? null : spot;
            WalkTo(vendor.TerritoryId, spot);
        }
        else if (_travel.Status != StepStatus.Running)
            WalkTo(vendor.TerritoryId, vendor.Position);   // the zone first; its ground is asked about there

        var status = _travel.Tick();
        if (status == StepStatus.Failed) VendorFailed();
        else if (status == StepStatus.Done && _spotChosen) BeginBuying();
    }

    private Vector3? Spot(GearVendor vendor)
        => OpenGround.By(_world, vendor.Position, [5f, 8f], LevelWithVendor, _vendorFailures.GetValueOrDefault(vendor.NpcDataId));

    private void WalkTo(uint territory, Vector3 position)
        => _travel.Begin(new QuestStep { Kind = StepKind.WalkTo, KindName = "WalkTo", TerritoryId = territory, Position = position, Land = true });

    private void BeginBuying()
    {
        if (_buying is null) { Enter(Phase.Unload); return; }   // here to sell
        Enter(Phase.Buy);
        _travel.Begin(new QuestStep
        {
            Kind = StepKind.PurchaseItem,
            KindName = "PurchaseItem",
            TerritoryId = _vendor!.TerritoryId,
            Position = _vendor.Position,
            DataId = _vendor.NpcDataId,
            ItemId = _buying.ItemId,
            ItemCount = 1,
            PurchaseShopId = _vendor.ShopId,
        });
    }

    private void TickBuy()
    {
        var status = _travel.Tick();
        if (status == StepStatus.Failed) VendorFailed();
        if (status != StepStatus.Done) return;
        _log($"Gear: bought {_buying!.Name} from {_vendor!.Name}.");
        _vendorFailures.Remove(_vendor.NpcDataId);
        _bought.Add(_buying);
        _list.Remove(_buying);
        NextPiece();
    }

    private void VendorFailed()
    {
        if (_buying is null)
        {
            _log($"Gear: could not get to {_vendor!.Name} to sell the old tools — {_travel.FailReason}");
            _vendorFailures[_vendor.NpcDataId] = VendorTries;
            _phase = Phase.Idle;
            return;
        }
        _log($"Gear: could not buy {_buying.Name} from {_vendor!.Name} — {_travel.FailReason}");
        _vendorFailures[_vendor.NpcDataId] = _vendorFailures.GetValueOrDefault(_vendor.NpcDataId) + 1;
        NextPiece();
    }

    /// <summary>
    /// The tools of this class that were replaced, to a vendor in the zone. Only what a gil vendor
    /// sells, so nothing that cannot be bought again, and only what the chest says nothing speaks for.
    /// </summary>
    private void SellOld()
    {
        _phase = Phase.Idle;
        if (!_sellOld || Chest is null || SellWorld is null || _worn.Read(_job) is not { } worn) return;
        var unused = Chest.Unused();
        _old.Clear();
        _selling.Clear();
        foreach (var tool in _shelf.For(_job).Where(o => o.Slot <= 2 && unused.Contains(o.ItemId) && !_refused.Contains(o.ItemId)
                     && worn.TryGetValue(o.Slot, out var on) && o.ItemLevel < on.ItemLevel
                     && SellWorld.Stacks(o.ItemId).Count == 0))   // one already in the bags could be a better copy, and be the one sold
            _old.Enqueue(tool);
        if (_old.Count == 0) return;

        _vendor = _shelf.For(_job).SelectMany(o => Reachable(o.ItemId)).Where(v => v.TerritoryId == _world.TerritoryId)
            .OrderBy(v => Vector3.Distance(v.Position, _world.PlayerPosition)).FirstOrDefault();
        if (_vendor is null) return;         // the next vendor visited will do
        _log($"Gear: selling the old {string.Join(", ", _old.Select(t => t.Name))} to {_vendor.Name}.");
        Status = $"Selling old tools to {_vendor.Name}";
        _buying = null;
        _unloading = null;
        _spotChosen = false;
        _spotFromAfar = null;
        Enter(Phase.Approach);
    }

    /// <summary>Out of the Armoury Chest and into the bags, one at a time.</summary>
    private void TickUnload()
    {
        if (_unloading is { } tool)
        {
            var landed = SellWorld!.Stacks(tool.ItemId).Count > 0;
            if (!landed && _world.UtcNow - _phaseStart < UnloadWait) return;
            if (landed) _selling.Add(tool);
            else _refused.Add(tool.ItemId);
            _unloading = null;
        }
        if (_old.TryDequeue(out var next))
        {
            if (Chest!.ToBags(next.ItemId)) { _unloading = next; _phaseStart = _world.UtcNow; }
            else SayOnce($"Gear: no room in the bags to take the old {next.Name} out and sell it.");
            return;
        }
        if (_selling.Count == 0) { _phase = Phase.Idle; return; }
        _owed = new RewardLedger(_selling.Select(t => new PendingSale(t.ItemId, 1)));
        _seller = new RewardSeller(SellWorld!, _owed, () => true, () => { });
        _shopAsked = default;
        Enter(Phase.Sell);
    }

    private void TickSell()
    {
        var now = _world.UtcNow;
        if (!_seller!.Finished)
        {
            if (_world.IsShopOpen(_vendor!.ShopId)) { _seller.Tick(); _phaseStart = now; return; }
            if (now - _phaseStart < ShopWait)
            {
                if (now - _shopAsked < ShopRetry) return;
                _shopAsked = now;
                _world.OpenShop(_vendor.NpcDataId, _vendor.ShopId);
                return;
            }
        }
        _world.CloseShop();
        var left = _owed.Pending.Select(p => p.ItemId).ToHashSet();
        var sold = _selling.Where(t => !left.Contains(t.ItemId)).ToList();
        if (sold.Count > 0) _log($"Gear: sold the old {string.Join(", ", sold.Select(t => t.Name))}.");
        if (left.Count > 0)
            _log($"Gear: could not sell the old {string.Join(", ", _selling.Except(sold).Select(t => t.Name))} — left in the bags ({_seller.Status}).");
        _phase = Phase.Idle;
    }

    private IEnumerable<GearVendor> Reachable(uint itemId)
        => _shelf.VendorsFor(itemId).Where(v => _vendorFailures.GetValueOrDefault(v.NpcDataId) < VendorTries
                                                && (v.TerritoryId == _world.TerritoryId || _world.RouteTo(v.TerritoryId, v.Position) is not null));

    private void SayWorn()
    {
        var on = _worn.Read(_job)?.Values.Select(w => w.ItemId).ToHashSet() ?? [];
        var left = _bought.Where(b => !on.Contains(b.ItemId)).ToList();
        if (left.Count < _bought.Count)
            _log($"Gear: now wearing {string.Join(", ", _bought.Except(left).Select(b => b.Name + InPlaceOf(b)))}.");
        if (left.Count == 0) return;
        _log($"Gear: bought but not put on: {string.Join(", ", left.Select(b => b.Name))}.");
        _refused.UnionWith(left.Select(b => b.ItemId));
    }

    /// <summary>The tool Charon took off for this one, where a vendor sells that too (its name is known).</summary>
    private string InPlaceOf(GearOffer piece)
        => piece.Slot <= 2 && _wornBefore.TryGetValue(piece.Slot, out var was)
           && _shelf.For(_job).FirstOrDefault(o => o.ItemId == was.ItemId) is { } old ? $" (in place of {old.Name})" : string.Empty;

    private void SayOnce(string line)
    {
        if (_said.Add(line)) _log(line);
    }

    private void Enter(Phase phase)
    {
        _phase = phase;
        _phaseStart = _world.UtcNow;
        _equipAsked = default;
        _equipStarted = default;
    }
}
