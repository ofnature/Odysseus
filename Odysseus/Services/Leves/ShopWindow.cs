using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Component.GUI;

namespace Odysseus.Services.Leves;

/// <summary>What the exchange windows share: finding one, and sending it a click.</summary>
internal static unsafe class ShopWindow
{
    public static AtkUnitBase* Find(IGameGui gameGui, string name)
    {
        var addon = gameGui.GetAddonByName(name);
        return addon.IsNull || !addon.IsVisible ? null : (AtkUnitBase*)addon.Address;
    }

    public static uint Value(AtkUnitBase* unit, int index) => index < unit->AtkValuesCount ? unit->AtkValues[index].UInt : 0;

    public static string Text(AtkUnitBase* unit, int index)
    {
        if (index >= unit->AtkValuesCount) return "";
        var value = unit->AtkValues[index];
        return (value.Type & (AtkValueType)0xF) is AtkValueType.String or AtkValueType.ManagedString ? value.GetValueAsString() ?? "" : "";
    }

    public static AtkValue Int(int value) => new() { Type = AtkValueType.Int, Int = value };
    public static AtkValue Bool(bool value) => new() { Type = AtkValueType.Bool, Byte = (byte)(value ? 1 : 0) };

    public static void Fire(AtkUnitBase* unit, bool update, params AtkValue[] values)
    {
        fixed (AtkValue* first = values) unit->FireCallback((uint)values.Length, first, update);
    }

    public static int Held(uint itemId)
    {
        var bags = InventoryManager.Instance();
        return bags == null ? 0 : bags->GetInventoryItemCount(itemId);
    }
}
