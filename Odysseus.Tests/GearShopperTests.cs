using System.Numerics;
using Odysseus.Services.Gear;
using Odysseus.Services.Quest;
using Odysseus.Services.Run;
using Xunit;

namespace Odysseus.Tests;

public class GearShopperTests
{
    private const uint Botanist = 17;
    private const uint Town = 130, Far = 131;

    private static readonly GearOffer Hatchet = new(2554, "Mythril Hatchet", 1, 39, 39, 72, 4_758);
    private static readonly GearOffer Scythe = new(2568, "Mythril Scythe", 2, 43, 43, 44, 4_639);
    private static readonly GearOffer Doublet = new(3163, "Linen Doublet", 4, 41, 41, 43, 5_487);
    private static readonly GearOffer Coatee = new(3162, "Linen Coatee of Gathering", 4, 38, 38, 41, 3_862);

    private static WornPiece Worn(int level, int gathering) => new(1, level, level, gathering);
    private static IReadOnlyList<uint> Choose(Dictionary<int, WornPiece> worn, int level, int gil, int keep = 20_000, Func<uint, bool>? canBuy = null)
        => GearPlan.Choose(worn, [Coatee, Hatchet, Scythe, Doublet], level, gil, keep, canBuy ?? (_ => true), out _).Select(o => o.ItemId).ToList();

    [Fact]
    public void A_better_tool_is_bought_at_once_and_other_pieces_only_when_five_levels_behind()
    {
        Assert.Equal([2554u], Choose(new() { [1] = Worn(38, 70), [2] = Worn(43, 44), [4] = Worn(37, 40) }, 41, 100_000));
        Assert.Equal([2554u, 3163u], Choose(new() { [1] = Worn(38, 70), [2] = Worn(43, 44), [4] = Worn(36, 40) }, 41, 100_000));
    }

    [Fact]
    public void Nothing_over_the_class_level_or_no_better_than_what_is_worn_is_bought()
    {
        Assert.Equal([3162u], Choose(new() { [1] = Worn(39, 72) }, 40, 100_000));                         // the scythe and the doublet are for later
        Assert.Empty(Choose(new() { [1] = Worn(30, 90), [2] = Worn(43, 44), [4] = Worn(50, 0) }, 50, 100_000)); // more Gathering, or a higher item level Charon would keep
    }

    [Theory]
    [InlineData(24_757, 0)]     // one gil short of keeping 20,000
    [InlineData(24_758, 1)]
    [InlineData(30_245, 2)]
    public void The_gil_to_keep_is_never_spent(int gil, int pieces)
        => Assert.Equal(pieces, Choose(new() { [2] = Worn(43, 44) }, 41, gil).Count(id => id is 2554 or 3163));

    [Fact]
    public void A_piece_nobody_in_reach_sells_gives_way_to_the_next_best()
        => Assert.Equal([3162u], Choose(new() { [1] = Worn(39, 72), [2] = Worn(43, 44) }, 41, 100_000, canBuy: id => id != 3163));

    // ── The shopping itself ──

    private sealed class Shelf : IGearShelf
    {
        public Dictionary<uint, List<GearVendor>> Sellers { get; } = [];
        public List<GearOffer> Offers { get; } = [];
        public bool Ready { get; set; } = true;
        public IReadOnlyList<GearOffer> For(uint classJobId) => classJobId == Botanist ? Offers : [];
        public IReadOnlyList<GearVendor> VendorsFor(uint itemId) => Sellers.GetValueOrDefault(itemId) ?? [];
    }

    /// <summary>Charon and the body in one: a pass wears whatever the bags hold.</summary>
    private sealed class Charon(FakeStepWorld world, Shelf shelf) : IGearEquipper, IWornGear
    {
        public Dictionary<int, WornPiece> On { get; } = [];
        public bool Available { get; set; } = true;
        public bool Refuses { get; set; }
        public bool Works { get; set; } = true;
        public int Passes { get; private set; }
        public bool Busy => false;
        public bool Equip()
        {
            if (Refuses) return false;
            Passes++;
            if (Works)
                foreach (var o in shelf.Offers.Where(o => world.Bag.GetValueOrDefault(o.ItemId) > 0))
                    On[o.Slot] = new WornPiece(o.ItemId, o.EquipLevel, o.ItemLevel, o.Stat);
            return true;
        }
        public IReadOnlyDictionary<int, WornPiece>? Read(uint classJobId) => new Dictionary<int, WornPiece>(On);
    }

    private readonly FakeStepWorld _world = new() { ArriveOnMove = true, TerritoryId = Town, CurrentClassJob = Botanist };
    private readonly Shelf _shelf = new();
    private readonly Charon _charon;
    private readonly List<string> _log = [];
    private readonly GearShopper _shopper;

    public GearShopperTests()
    {
        _charon = new Charon(_world, _shelf) { On = { [2] = Worn(43, 44), [4] = Worn(30, 20) } };
        _shopper = new GearShopper(_world, _shelf, _charon, _charon, new StepExecutor(_world), _log.Add);
        _shelf.Offers.AddRange([Hatchet, Doublet]);
    }

    private GearVendor Seller(uint npc, uint territory, params GearOffer[] sells)
    {
        var vendor = new GearVendor(npc, npc + 100, $"Vendor {npc}", territory, new Vector3(npc % 50, 0, 0));
        _world.Spawned.Add(npc);
        foreach (var piece in sells)
            (_shelf.Sellers.TryGetValue(piece.ItemId, out var all) ? all : _shelf.Sellers[piece.ItemId] = []).Add(vendor);
        return vendor;
    }

    private void Shop()
    {
        _shopper.Begin(Botanist, 41, 20_000);
        for (var i = 0; i < 600 && _shopper.Busy; i++)
        {
            _world.BuyAccepted = !_soldOut.Contains(_world.OpenShopId);
            _shopper.Tick();
            _world.Advance(0.5);
        }
        Assert.False(_shopper.Busy);
    }

    private readonly HashSet<uint> _soldOut = [];
    private IEnumerable<string> Buys => _world.Calls.Where(c => c.StartsWith("Buy "));

    [Fact]
    public void Everything_is_bought_from_the_vendor_who_sells_the_most_of_it_and_put_on()
    {
        Seller(11, Town, Hatchet);
        Seller(12, Town, Hatchet, Doublet);
        Shop();
        Assert.Equal(["Buy 1 x 2554 from 112", "Buy 1 x 3163 from 112"], Buys);
        Assert.Equal(2554u, _charon.On[1].ItemId);
        Assert.Contains(_log, l => l.Contains("now wearing Mythril Hatchet, Linen Doublet"));
    }

    [Fact]
    public void What_the_bags_hold_already_is_worn_and_not_bought_again()
    {
        Seller(12, Town, Hatchet, Doublet);
        _world.Bag[2554] = 1;
        _world.Bag[3163] = 1;
        Shop();
        Assert.Empty(Buys);
        Assert.Equal(2554u, _charon.On[1].ItemId);
    }

    [Theory]
    [InlineData(false, false)]      // not loaded
    [InlineData(true, true)]        // loaded, and not letting other plugins act
    public void Without_Charon_to_put_it_on_nothing_is_bought(bool available, bool refuses)
    {
        Seller(12, Town, Hatchet, Doublet);
        _charon.Available = available;
        _charon.Refuses = refuses;
        Shop();
        Assert.Empty(Buys);
        Assert.Single(_log);
    }

    [Fact]
    public void A_vendor_who_will_not_sell_is_passed_over_for_the_next_and_a_zone_out_of_reach_is_not_tried()
    {
        Seller(10, Far, Hatchet);       // no way there
        Seller(11, Town, Hatchet);
        Seller(12, Town, Hatchet);
        _soldOut.Add(111);
        Shop();
        Assert.Equal(["Buy 1 x 2554 from 111", "Buy 1 x 2554 from 111", "Buy 1 x 2554 from 112"], Buys);   // each gets a second try
        Assert.Equal(2554u, _charon.On[1].ItemId);
        Assert.DoesNotContain(_log, l => l.Contains("Vendor 10"));
    }

    [Fact]
    public void All_a_vendor_sells_is_bought_before_going_to_another()
    {
        // Whitebrim: the scythe, second on the list, is sold elsewhere, and he left with the armour unbought.
        _shelf.Offers.Add(Scythe);
        _charon.On.Remove(2);
        Seller(11, Town, Scythe);
        Seller(12, Town, Hatchet, Doublet);
        _shopper.Begin(Botanist, 43, 20_000);
        for (var i = 0; i < 600 && _shopper.Busy; i++) { _shopper.Tick(); _world.Advance(0.5); }
        Assert.Equal(["Buy 1 x 2554 from 112", "Buy 1 x 3163 from 112", "Buy 1 x 2568 from 111"], Buys);
    }

    [Fact]
    public void It_lands_on_open_ground_beside_the_vendor_not_on_the_roof_over_them()
    {
        var vendor = Seller(12, Town, Hatchet).Position;
        // The stall's roof is over the vendor and everything north of them.
        _world.FloorBelowFn = p => p with { Y = p.Z >= vendor.Z - 1f ? 3f : 0f };
        _world.PlayerPosition = vendor + new Vector3(60, 0, 0);
        _shopper.Begin(Botanist, 41, 20_000);
        for (var i = 0; i < 60 && _world.LastMoveTarget is null; i++) { _shopper.Tick(); _world.Advance(0.5); }
        var landing = Assert.NotNull(_world.LastMoveTarget);
        Assert.True(landing.Z < vendor.Z - 1f);
        Assert.InRange(Vector3.Distance(landing, vendor), 4f, 9f);
        for (var i = 0; i < 600 && _shopper.Busy; i++) { _shopper.Tick(); _world.Advance(0.5); }
        Assert.Single(Buys);
    }

    [Fact]
    public void A_landing_spot_chosen_from_across_the_zone_is_chosen_again_once_the_roofs_are_loaded()
    {
        var vendor = Seller(12, Town, Hatchet).Position;
        // From far off only the ground is there; the roof is loaded once the character is near.
        bool Near() => Vector3.Distance(_world.PlayerPosition, vendor) < 60f;
        _world.FloorBelowFn = p => p with { Y = Near() && p.Z >= vendor.Z - 1f ? 3f : 0f };
        _world.PlayerPosition = vendor + new Vector3(0, 0, 200);
        _world.ArriveOnMove = false;
        _shopper.Begin(Botanist, 41, 20_000);
        for (var i = 0; i < 60 && _world.LastMoveTarget is null; i++) { _shopper.Tick(); _world.Advance(0.5); }
        Assert.True(Assert.NotNull(_world.LastMoveTarget).Z >= vendor.Z - 1f);   // under the roof it cannot see yet

        _world.PlayerPosition = vendor + new Vector3(0, 0, 45);                 // on the way in
        _world.ArriveOnMove = true;
        for (var i = 0; i < 10 && _world.LastMoveTarget!.Value.Z >= vendor.Z - 1f; i++) { _shopper.Tick(); _world.Advance(0.5); }
        Assert.True(_world.LastMoveTarget!.Value.Z < vendor.Z - 1f);
        for (var i = 0; i < 600 && _shopper.Busy; i++) { _shopper.Tick(); _world.Advance(0.5); }
        Assert.Single(Buys);
    }

    // ── Selling what was replaced ──

    private static readonly GearOffer OldHatchet = new(2550, "Iron Hatchet", 1, 30, 30, 50, 2_000);
    private static readonly GearOffer OldScythe = new(2560, "Iron Scythe", 2, 30, 30, 30, 2_000);

    /// <summary>The Armoury Chest and a vendor's sell menu, over the same bags.</summary>
    private sealed class Chest(FakeStepWorld world) : IToolChest, ISellWorld
    {
        public List<uint> Holds { get; } = [];
        public List<uint> Moved { get; } = [];
        public bool BagsFull { get; set; }
        public bool VendorTakes { get; set; } = true;
        private uint _menu;
        public IReadOnlyList<uint> Unused() => Holds;
        public bool ToBags(uint itemId)
        {
            if (BagsFull) return false;
            Assert.True(Holds.Remove(itemId));
            Moved.Add(itemId);
            world.Bag[itemId] = 1;
            return true;
        }
        public DateTime UtcNow => world.UtcNow;
        public bool ShopOpen => world.IsShopOpen(0);
        public int Held(uint itemId) => world.Bag.GetValueOrDefault(itemId);
        public IReadOnlyList<BagStack> Stacks(uint itemId) => Held(itemId) > 0 ? [new BagStack(default, (int)itemId, Held(itemId))] : [];
        public bool Split(BagStack stack, int quantity) => false;
        public bool OpenMenu(BagStack stack) { _menu = (uint)stack.Slot; return true; }
        public InventoryMenu.ClickResult ClickSell()
        {
            Assert.True(ShopOpen);
            if (!VendorTakes) return InventoryMenu.ClickResult.EntryMissing;
            world.Bag[_menu]--;
            return InventoryMenu.ClickResult.Clicked;
        }
        public void Log(string message) { }
    }

    private Chest WithOldTools(params GearOffer[] held)
    {
        var chest = new Chest(_world);
        chest.Holds.AddRange(held.Select(h => h.ItemId));
        _shopper.Chest = chest;
        _shopper.SellWorld = chest;
        _shelf.Offers.InsertRange(0, [OldHatchet, OldScythe]);
        return chest;
    }

    private void ShopAndSell()
    {
        _shopper.Begin(Botanist, 41, 20_000, sellOld: true);
        for (var i = 0; i < 600 && _shopper.Busy; i++) { _shopper.Tick(); _world.Advance(0.5); }
        Assert.False(_shopper.Busy);
    }

    [Fact]
    public void The_tools_replaced_are_named_taken_out_and_sold_to_the_vendor_at_hand()
    {
        Seller(12, Town, Hatchet, Doublet);
        _charon.On[1] = new WornPiece(OldHatchet.ItemId, 30, 30, 50);
        var chest = WithOldTools(OldHatchet, OldScythe);
        ShopAndSell();
        Assert.Contains(_log, l => l.Contains("now wearing Mythril Hatchet (in place of Iron Hatchet), Linen Doublet"));
        Assert.Contains("Gear: sold the old Iron Hatchet, Iron Scythe.", _log);
        Assert.Empty(chest.Holds);
        Assert.Equal(0, chest.Held(OldHatchet.ItemId) + chest.Held(OldScythe.ItemId));
        Assert.Equal(0u, _world.OpenShopId);
        Assert.Equal(1, _world.Bag[Hatchet.ItemId]);
    }

    [Fact]
    public void Old_tools_are_sold_with_nothing_to_buy_too_but_only_when_asked()
    {
        Seller(12, Town, Hatchet);
        _charon.On[1] = new WornPiece(Hatchet.ItemId, 39, 39, 72);
        _shelf.Offers.Remove(Doublet);
        var chest = WithOldTools(OldHatchet);
        Shop();
        Assert.Single(chest.Holds);
        ShopAndSell();
        Assert.Empty(chest.Holds);
        Assert.Empty(Buys);
    }

    [Fact]
    public void What_is_no_worse_than_worn_not_a_tool_or_not_from_a_vendor_stays()
    {
        Seller(12, Town, Hatchet);
        _charon.On[1] = new WornPiece(9999, 30, 30, 90);        // level with the old hatchet
        _charon.On[4] = Worn(50, 90);
        var chest = WithOldTools(OldHatchet, Doublet, OldScythe);
        chest.Holds.Add(777);
        ShopAndSell();
        Assert.Equal([OldScythe.ItemId], chest.Moved);          // the one that is worse, so the vendor was there for the rest
    }

    [Fact]
    public void A_copy_already_in_the_bags_is_never_risked()
    {
        Seller(12, Town, Hatchet);
        _charon.On[1] = new WornPiece(Hatchet.ItemId, 39, 39, 72);
        var chest = WithOldTools(OldHatchet);
        _world.Bag[OldHatchet.ItemId] = 1;
        _charon.Works = false;
        ShopAndSell();
        Assert.Empty(chest.Moved);
        Assert.Equal(1, _world.Bag[OldHatchet.ItemId]);
    }

    [Theory]
    [InlineData(true, true, "no room in the bags")]
    [InlineData(false, false, "could not sell the old Iron Hatchet")]
    public void A_sale_that_cannot_be_made_is_said_and_the_run_goes_on(bool full, bool takes, string why)
    {
        Seller(12, Town, Hatchet);
        _charon.On[1] = new WornPiece(Hatchet.ItemId, 39, 39, 72);
        _shelf.Offers.Remove(Doublet);
        var chest = WithOldTools(OldHatchet);
        chest.BagsFull = full;
        chest.VendorTakes = takes;
        ShopAndSell();
        Assert.Contains(_log, l => l.Contains(why));
        Assert.Equal(0u, _world.OpenShopId);
    }

    [Fact]
    public void A_piece_that_will_not_go_on_is_bought_once_and_left_at_that()
    {
        Seller(11, Town, Hatchet);
        _charon.Works = false;
        Shop();
        Shop();
        Assert.Single(Buys);
        Assert.Contains(_log, l => l.Contains("bought but not put on: Mythril Hatchet"));
    }
}
