using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Dalamud.Plugin.Services;
using Lumina.Excel.Sheets;
using Odysseus.Services.Deliveries;
using Odysseus.Services.Run;
using static Odysseus.Services.Leves.ShopWindow;

namespace Odysseus.Services.Leves;

/// <summary>
/// A scrip exchange: the general one, in the three starting cities, or the counters in the expansions' cities that
/// have the older folklore tomes. Their window (<c>InclusionShop</c>) has two drop-downs, which the sheet of
/// that name lays out: a category, and a shop within it.
/// <list type="bullet">
/// <item>Category: callback <c>12, index</c>. Shop: callback <c>13, index</c>, counted from 1: entry 0 is "Select a subcategory". Buy: <c>14, row, count</c>.</item>
/// <item>The categories' count is value 0 and their names start at value 3; for the shops, 99 and 101.</item>
/// <item>The list's length is value 298, and its item ids start at 300, 18 apart.</item>
/// <item>A purchase is confirmed in <c>ShopExchangeItemDialog</c>: callback <c>0</c>.</item>
/// </list>
/// </summary>
public sealed unsafe class ScripExchange(IStepWorld world, IGameGui gameGui, IDataManager data, IReadOnlyList<ScripKind> scrips,
    Func<ushort, bool> questDone, Action<string> log, bool folklore = false) : IMaterialShop
{
    /// <param name="Quests">What has to be done before the game lists it; 0 for nothing.</param>
    private sealed record Listing(ShopOffer Offer, int Category, string CategoryName, int Shop, string ShopName, int Shops, uint[] Quests);

    private const string Exchange = "InclusionShop";
    private const uint GeneralExchange = 0x3A0006;

    /// <summary>Old Sharlayan's. The other three lay their pages out the same way.</summary>
    private const uint FolkloreExchange = 0x3A000E;

    /// <summary>"Inscrutable Tastes", which opens the exchange.</summary>
    private const uint OpeningQuest = 67631;

    /// <summary>SpecialShop.UseCurrencyType of a shop whose cost is a reward currency's index, not an item.</summary>
    private const byte RewardCurrency = 16;

    /// <summary>Limsa's is on the aetheryte's own side of the city, so it is the first choice from elsewhere.</summary>
    private static readonly Counter[] General =
    [
        new(1003633, "scrip exchange", 129, new Vector3(-259.3f, 16.2f, 37.5f)),
        new(1001617, "scrip exchange", 131, new Vector3(151.4f, 4f, -20.6f)),
        new(1003077, "scrip exchange", 133, new Vector3(145.85f, 13.65f, -106.75f)),
    ];

    private static readonly Counter[] Folklore =
    [
        new(1050993, "Agora merchant", 962, new Vector3(18.7f, 2.8f, 2.4f)),
        new(1033780, "Mowen's merchant", 819, new Vector3(-52f, 2.9f, 31.9f)),
        new(1033778, "Rowena's representative", 418, new Vector3(-33.7f, 5.5f, 28f)),
        new(1033779, "Rowena's representative", 628, new Vector3(51.1f, 4.5f, -20.4f)),
    ];

    private Counter[] Counters => folklore ? Folklore : General;

    private Dictionary<uint, Listing>? _listings;
    private Dictionary<uint, Listing> Listings => _listings ??= Read();

    public LeveCurrency Currency => LeveCurrency.Scrips;
    public IEnumerable<ShopOffer> Offers => Listings.Values.Select(l => l.Offer);
    public ShopOffer? Offer(uint itemId) => Listings.GetValueOrDefault(itemId)?.Offer;
    public int Held(ShopOffer offer) => ShopWindow.Held(offer.MoneyItem);

    public string? WhyNot(ShopOffer offer)
    {
        foreach (var quest in Listings[offer.ItemId].Quests.Prepend(OpeningQuest))
            if (quest != 0 && !questDone((ushort)(quest & 0xFFFF)))
                return $"takes the quest \"{data.GetExcelSheet<Lumina.Excel.Sheets.Quest>().GetRowOrDefault(quest)?.Name.ExtractText()}\" to buy with scrips";
        return Counter(offer) is not null ? null
            : $"takes an aetheryte in {(folklore ? "Old Sharlayan, the Crystarium, Foundation or Kugane" : "Limsa Lominsa, Ul'dah or Gridania")} to buy with scrips";
    }

    public Counter? Counter(ShopOffer offer)
        => Counters.FirstOrDefault(c => c.TerritoryId == world.TerritoryId)
           ?? Counters.FirstOrDefault(c => world.RouteTo(c.TerritoryId, c.Position) is not null);

    private Dictionary<uint, Listing> Read()
    {
        var found = new Dictionary<uint, Listing>();
        try
        {
            var categories = data.GetExcelSheet<InclusionShopCategory>();
            var series = data.GetSubrowExcelSheet<InclusionShopSeries>();
            var category = -1;
            foreach (var shelf in data.GetExcelSheet<InclusionShop>().GetRow(folklore ? FolkloreExchange : GeneralExchange).Category)
            {
                category++;
                if (shelf.RowId == 0 || series.GetRowOrDefault(categories.GetRow(shelf.RowId).InclusionShopSeries.RowId) is not { } shops) continue;
                foreach (var entry in shops)
                {
                    if (entry.SpecialShop.ValueNullable is not { } shop || shop.UseCurrencyType != RewardCurrency) continue;
                    foreach (var sale in shop.Item)
                    {
                        var got = sale.ReceiveItems[0];
                        var paid = sale.ItemCosts[0];
                        if (got.Item.RowId == 0 || got.ReceiveCount != 1 || paid.CurrencyCost == 0 || sale.ItemCosts[1].CurrencyCost != 0
                            || scrips.FirstOrDefault(s => s.RewardCurrency == paid.ItemCost.RowId) is not { } scrip) continue;
                        found.TryAdd(got.Item.RowId, new Listing(
                            new ShopOffer(got.Item.RowId, got.Item.Value.Name.ExtractText(), (int)paid.CurrencyCost, scrip.Name, scrip.ItemId),
                            category, categories.GetRow(shelf.RowId).Name.ExtractText(), entry.SubrowId, shop.Name.ExtractText(), shops.Count,
                            [shop.Quest.RowId, sale.Quest.RowId]));
                    }
                }
            }
        }
        catch (Exception ex)
        {
            log($"Reading what the scrip exchange sells failed: {ex.GetType().Name}: {ex.Message}");
        }
        return found;
    }

    public bool IsOpen => Find(gameGui, Exchange) != null;

    /// <summary>The category, then its shops until one lists the item: the one of its shop's name first, then the rest.</summary>
    public bool Turn(ShopOffer offer, int step)
    {
        var unit = Find(gameGui, Exchange);
        if (unit == null || Row(offer) >= 0) return false;
        var listing = Listings[offer.ItemId];
        if (step == 0)
        {
            Fire(unit, true, Int(12), Int(Entry(unit, 0, 3, listing.CategoryName) ?? listing.Category));
            return true;
        }
        var shops = new[] { Entry(unit, 99, 101, listing.ShopName) ?? listing.Shop + 1 }.Union(Enumerable.Range(1, listing.Shops)).ToList();
        if (step > shops.Count) return false;
        Fire(unit, true, Int(13), Int(shops[step - 1]));
        return true;
    }

    /// <summary>Which entry of a drop-down has this name; null when none does.</summary>
    private static int? Entry(FFXIVClientStructs.FFXIV.Component.GUI.AtkUnitBase* unit, int count, int first, string name)
    {
        var entries = Math.Min(Value(unit, count), 40u);
        for (var i = 0; i < entries; i++)
            if (name.Length > 0 && Text(unit, first + i) == name) return i;
        return null;
    }

    private int Row(ShopOffer offer)
    {
        var unit = Find(gameGui, Exchange);
        if (unit == null) return -1;
        var rows = Math.Min(Value(unit, 298), 100u);
        for (var i = 0; i < rows; i++)
            if (Value(unit, 300 + i * 18) == offer.ItemId) return i;
        return -1;
    }

    public bool Ask(ShopOffer offer, int count)
    {
        var row = Row(offer);
        if (row < 0) { log($"{offer.Name} is on none of the scrip exchange's pages."); return false; }
        Fire(Find(gameGui, Exchange), true, Int(14), Int(row), Int(count));
        return true;
    }

    public bool AnswerQuantity(int count)
    {
        var unit = Find(gameGui, "ShopExchangeItemDialog");
        if (unit == null) return false;
        Fire(unit, true, Int(0));
        return true;
    }

    public void Close()
    {
        var unit = Find(gameGui, Exchange);
        if (unit != null) unit->FireCallbackInt(-1);
    }
}
