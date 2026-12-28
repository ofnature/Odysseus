using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading.Tasks;
using Dalamud.Plugin;
using Dalamud.Plugin.Ipc;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;
using Lumina.Excel.Sheets;
using Odysseus.Services.Deliveries;

namespace Odysseus.Services.Gear;

/// <summary>What an item gives a class to work with, plain or high quality: a gatherer's Gathering, a crafter's Craftsmanship and Control.</summary>
internal static class GearStats
{
    /// <summary>BaseParam rows. A crafter's head, hands, legs and feet carry Control alone.</summary>
    private const uint Craftsmanship = 70, Control = 71, Gathering = 72;

    public static int Of(Item item, bool hq, bool crafter)
    {
        bool Counts(uint param) => crafter ? param is Craftsmanship or Control : param == Gathering;
        var total = 0;
        for (var i = 0; i < item.BaseParam.Count; i++)
            if (Counts(item.BaseParam[i].RowId)) total += item.BaseParamValue[i];
        if (hq)
            for (var i = 0; i < item.BaseParamSpecial.Count; i++)
                if (Counts(item.BaseParamSpecial[i].RowId)) total += item.BaseParamValueSpecial[i];
        return total;
    }

    /// <summary>ClassJob 8 to 15, Carpenter to Culinarian.</summary>
    public static bool IsCrafter(uint classJobId) => classJobId is >= 8 and <= 15;
}

/// <summary>Crafters' and gatherers' gear sold for gil, and who sells it. Read once, in the background.</summary>
public sealed class GearShelf : IGearShelf
{
    private readonly IDataManager _data;
    private readonly IIngredientSource _vendors;
    private readonly Action<string> _log;
    private Task? _reading;
    private volatile Dictionary<uint, List<GearOffer>>? _offers;
    private Dictionary<uint, (uint TerritoryId, Vector3 Position)> _places = [];

    public GearShelf(IDataManager data, IIngredientSource vendors, Action<string> log)
    {
        _data = data;
        _vendors = vendors;
        _log = log;
    }

    public bool Ready
    {
        get
        {
            _reading ??= Task.Run(Read);
            return _offers is not null;
        }
    }

    public IReadOnlyList<GearOffer> For(uint classJobId) => _offers?.GetValueOrDefault(classJobId) ?? [];

    public IReadOnlyList<GearVendor> VendorsFor(uint itemId)
        => _vendors.VendorsFor(itemId)
            .Where(v => _places.ContainsKey(v.VendorDataId))
            .Select(v => new GearVendor(v.VendorDataId, v.ShopId, v.VendorName, _places[v.VendorDataId].TerritoryId, _places[v.VendorDataId].Position))
            .ToList();

    private void Read()
    {
        var offers = new Dictionary<uint, List<GearOffer>>();
        try
        {
            _places = VendorPlaces.Read(_data);
            var sold = _data.GetSubrowExcelSheet<GilShopItem>().SelectMany(shop => shop).Select(entry => entry.Item.RowId).ToHashSet();
            foreach (var item in _data.GetExcelSheet<Item>())
            {
                // Untradable pieces in a gil shop are replacements for a relic or a reward once earned.
                if (!sold.Contains(item.RowId) || item.IsUntradable || item.IsUnique || item.EquipRestriction.RowId > 1
                    || item.EquipSlotCategory.RowId is 0 or 6 or > 12 || item.ClassJobCategory.ValueNullable is not { } jobs)
                    continue;
                // Carpenter, ClassJob 8, to Fisher, 18.
                bool[] wears = [jobs.CRP, jobs.BSM, jobs.ARM, jobs.GSM, jobs.LTW, jobs.WVR, jobs.ALC, jobs.CUL, jobs.MIN, jobs.BTN, jobs.FSH];
                for (var i = 0; i < wears.Length; i++)
                {
                    var job = (uint)i + 8;
                    var stat = wears[i] ? GearStats.Of(item, hq: false, GearStats.IsCrafter(job)) : 0;
                    if (stat <= 0) continue;
                    if (!offers.TryGetValue(job, out var sells)) offers[job] = sells = [];
                    sells.Add(new GearOffer(item.RowId, item.Name.ExtractText(), (int)item.EquipSlotCategory.RowId, item.LevelEquip,
                        (int)item.LevelItem.RowId, stat, item.PriceMid));
                }
            }
        }
        catch (Exception ex)
        {
            _log($"Reading the vendors' gear failed: {ex.GetType().Name}: {ex.Message}");
        }
        _offers = offers;
    }
}

/// <summary>What is worn, from the equipped container.</summary>
public sealed unsafe class WornGear(IDataManager data) : IWornGear
{
    /// <summary>EquipSlotCategory row for each place in the container; 0 for the belt and the soul crystal.</summary>
    private static readonly int[] Slots = [1, 2, 3, 4, 5, 0, 7, 8, 9, 10, 11, 12, 12];

    public IReadOnlyDictionary<int, WornPiece>? Read(uint classJobId)
    {
        var manager = InventoryManager.Instance();
        var container = manager == null ? null : manager->GetInventoryContainer(InventoryType.EquippedItems);
        if (container == null || !container->IsLoaded) return null;

        var worn = new Dictionary<int, WornPiece>();
        var items = data.GetExcelSheet<Item>();
        var ringMissing = false;
        for (var i = 0; i < Slots.Length; i++)
        {
            var slot = Slots[i];
            if (slot == 0) continue;
            var held = container->GetInventorySlot(i);
            if (held == null || held->ItemId == 0 || items.GetRowOrDefault(held->ItemId) is not { } item)
            {
                ringMissing |= slot == 12;
                continue;
            }
            var piece = new WornPiece(held->ItemId, item.LevelEquip, (int)item.LevelItem.RowId,
                GearStats.Of(item, held->Flags.HasFlag(InventoryItem.ItemFlags.HighQuality), GearStats.IsCrafter(classJobId)));
            // Of the two rings the weaker one is what a new one would replace.
            if (!worn.TryGetValue(slot, out var other) || piece.ItemLevel < other.ItemLevel) worn[slot] = piece;
            // A piece that covers other slots fills them.
            if (item.EquipSlotCategory.ValueNullable is not { } cover) continue;
            if (cover.Head < 0) worn[3] = piece;
            if (cover.Gloves < 0) worn[5] = piece;
            if (cover.Legs < 0) worn[7] = piece;
            if (cover.Feet < 0) worn[8] = piece;
        }
        if (ringMissing) worn.Remove(12);
        return worn;
    }
}

/// <summary>Charon's Gear Equipper gates.</summary>
public sealed class CharonGearIpc(IDalamudPluginInterface pluginInterface) : IGearEquipper
{
    private readonly ICallGateSubscriber<bool> _equip = pluginInterface.GetIpcSubscriber<bool>("Charon.EquipUpgrades");
    private readonly ICallGateSubscriber<bool> _busy = pluginInterface.GetIpcSubscriber<bool>("Charon.EquipUpgradesBusy");

    public bool Available => Ask(_busy) is not null;
    public bool Equip() => Ask(_equip) ?? false;
    public bool Busy => Ask(_busy) ?? false;

    private static bool? Ask(ICallGateSubscriber<bool> gate)
    {
        try { return gate.InvokeFunc(); }
        catch { return null; } // Charon not loaded, or too old to have the gate
    }
}
