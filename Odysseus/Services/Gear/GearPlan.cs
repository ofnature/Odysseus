using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;

namespace Odysseus.Services.Gear;

/// <summary>A piece of a crafter's or gatherer's gear a vendor sells for gil.</summary>
/// <param name="Slot">Its <c>EquipSlotCategory</c> row: 1 main tool, 2 off-hand tool, 3 head … 12 ring.</param>
/// <param name="Stat">What the class works with: Gathering, or a crafter's Craftsmanship and Control added up.</param>
public sealed record GearOffer(uint ItemId, string Name, int Slot, int EquipLevel, int ItemLevel, int Stat, uint Cost);

/// <summary>What is worn in a slot.</summary>
public sealed record WornPiece(uint ItemId, int EquipLevel, int ItemLevel, int Stat);

/// <summary>Someone who sells a piece, and where they stand.</summary>
public sealed record GearVendor(uint NpcDataId, uint ShopId, string Name, uint TerritoryId, Vector3 Position);

/// <summary>What the vendors stock, from the sheets.</summary>
public interface IGearShelf
{
    /// <summary>The sheets are read; the first asking starts the reading.</summary>
    bool Ready { get; }
    IReadOnlyList<GearOffer> For(uint classJobId);
    IReadOnlyList<GearVendor> VendorsFor(uint itemId);
}

/// <summary>What the character has on.</summary>
public interface IWornGear
{
    /// <summary>By slot, <see cref="WornPiece.Stat"/> as the class counts it; an empty slot is missing. Null when it cannot be read.</summary>
    IReadOnlyDictionary<int, WornPiece>? Read(uint classJobId);
}

/// <summary>Charon's Gear Equipper: the best of what is owned goes on, and the gearset is saved.</summary>
public interface IGearEquipper
{
    bool Available { get; }
    /// <summary>Start; also true when there is nothing to put on. False when it refuses.</summary>
    bool Equip();
    bool Busy { get; }
}

/// <summary>Which vendor pieces are worth buying.</summary>
public static class GearPlan
{
    /// <summary>Tools first, they carry the most; then by how much the slot carries.</summary>
    private static readonly int[] Order = [1, 2, 4, 5, 7, 3, 8, 9, 10, 11, 12];

    /// <summary>How far behind a piece that is not a tool has to be.</summary>
    public const int LevelsBehind = 5;

    /// <summary>
    /// The best piece for each slot that should be replaced, in the order to buy them, within the gil
    /// above <paramref name="keep"/>. A piece must beat the worn one on item level too: that is what
    /// Charon goes by, and it would leave anything else in the bags.
    /// </summary>
    public static IReadOnlyList<GearOffer> Choose(IReadOnlyDictionary<int, WornPiece> worn, IEnumerable<GearOffer> offers,
        int level, int gil, int keep, Func<uint, bool> canBuy, out IReadOnlyList<GearOffer> tooDear)
    {
        var buy = new List<GearOffer>();
        var dear = new List<GearOffer>();
        var bySlot = offers.Where(o => o.EquipLevel <= level).ToLookup(o => o.Slot);
        long left = (long)gil - keep;
        foreach (var slot in Order)
        {
            var on = worn.GetValueOrDefault(slot);
            var best = bySlot[slot]
                .Where(o => on is null || (o.ItemLevel > on.ItemLevel && o.Stat > on.Stat
                                           && (slot <= 2 || o.EquipLevel - on.EquipLevel >= LevelsBehind)))
                .OrderByDescending(o => o.ItemLevel).ThenByDescending(o => o.Stat)
                .FirstOrDefault(o => canBuy(o.ItemId));
            if (best is null) continue;
            if (best.Cost > left) { dear.Add(best); continue; }
            left -= best.Cost;
            buy.Add(best);
        }
        tooDear = dear;
        return buy;
    }
}
