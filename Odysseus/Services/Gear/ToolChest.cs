using System;
using System.Collections.Generic;
using System.Linq;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.UI.Misc;
using Odysseus.Services.Quest;

namespace Odysseus.Services.Gear;

/// <summary>The main-hand and off-hand pages of the Armoury Chest.</summary>
public interface IToolChest
{
    /// <summary>
    /// What lies there that nothing speaks for: plain quality, no materia, and in no saved gearset.
    /// Empty too when the gearsets cannot be read.
    /// </summary>
    IReadOnlyList<uint> Unused();

    /// <summary>Move one of those into the bags. False when there is no room.</summary>
    bool ToBags(uint itemId);
}

public sealed unsafe class ToolChest(Action<string> log) : IToolChest
{
    private static readonly InventoryType[] Pages = [InventoryType.ArmoryMainHand, InventoryType.ArmoryOffHand];

    public IReadOnlyList<uint> Unused()
    {
        try
        {
            return Find().Select(f => f.ItemId).Distinct().ToList();
        }
        catch (Exception ex)
        {
            log($"Reading the Armoury Chest failed: {ex.GetType().Name}: {ex.Message}");
            return [];
        }
    }

    public bool ToBags(uint itemId)
    {
        try
        {
            var tool = Find().FirstOrDefault(f => f.ItemId == itemId);
            if (tool.ItemId == 0) return false;
            var manager = InventoryManager.Instance();
            foreach (var bag in InventoryMenu.PlayerBags)
            {
                var container = manager->GetInventoryContainer(bag);
                if (container == null || !container->IsLoaded) continue;
                for (var i = 0; i < container->Size; i++)
                {
                    var slot = container->GetInventorySlot(i);
                    if (slot == null || slot->ItemId != 0) continue;
                    manager->MoveItemSlot(tool.Page, (ushort)tool.Slot, bag, (ushort)i, true);
                    return true;
                }
            }
        }
        catch (Exception ex)
        {
            log($"Moving item {itemId} out of the Armoury Chest failed: {ex.GetType().Name}: {ex.Message}");
        }
        return false;
    }

    private static List<(uint ItemId, InventoryType Page, int Slot)> Find()
    {
        var found = new List<(uint, InventoryType, int)>();
        var kept = InGearsets();
        if (kept.Count == 0) return found;   // not loaded yet, far more often than a character without any
        foreach (var page in Pages)
        {
            var container = InventoryManager.Instance()->GetInventoryContainer(page);
            if (container == null || !container->IsLoaded) continue;
            for (var i = 0; i < container->Size; i++)
            {
                var slot = container->GetInventorySlot(i);
                if (slot == null || slot->ItemId == 0 || kept.Contains(slot->ItemId)
                    || slot->Flags.HasFlag(InventoryItem.ItemFlags.HighQuality) || slot->Materia.ToArray().Any(m => m != 0))
                    continue;
                found.Add((slot->ItemId, page, i));
            }
        }
        return found;
    }

    private static HashSet<uint> InGearsets()
    {
        var ids = new HashSet<uint>();
        var module = RaptureGearsetModule.Instance();
        if (module == null) return ids;
        for (var i = 0; i < 100; i++)
        {
            if (!module->IsValidGearset(i)) continue;
            foreach (var item in module->GetGearset(i)->Items)
                if (item.ItemId % 1_000_000 is not 0 and var id) ids.Add(id);   // the high digits say high quality
        }
        return ids;
    }
}
