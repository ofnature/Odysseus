using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Dalamud.Plugin.Services;
using Lumina.Excel.Sheets;
using Odysseus.Services.Run;
using static Odysseus.Services.Leves.ShopWindow;

namespace Odysseus.Services.Leves;

/// <summary>
/// The bicolor gemstone trader of each zone. Who they are, where they stand and their window's clicks are
/// Parcae's, which has traded with them. The traders in the cities are left out: they sell only to
/// a character with every zone's shared FATEs at the top rank.
/// <para>The window is <c>ShopExchangeCurrency</c>: its length is value 4, item ids start at 1066 and the
/// rows' own numbers at 1310. Buy: callback <c>0, number, count</c>, then a yes/no.</para>
/// </summary>
public sealed unsafe class GemstoneTraders(IStepWorld world, IGameGui gameGui, IDataManager data, Action<string> log) : IMaterialShop
{
    private const string Exchange = "ShopExchangeCurrency";
    private const uint Gemstone = 26807;

    /// <param name="Shop">For the Shadowbringers traders, whom the game's FateShop sheet gives no shop.</param>
    private sealed record Trader(Counter At, uint Shop = 0);

    private static readonly Trader[] Traders =
    [
        new(new(1027385, "Siulmet", 813, new Vector3(701.9f, 21.8f, -45.9f)), 1769959),
        new(new(1027497, "Zumutt", 814, new Vector3(-482.9f, 417.2f, -629f)), 1769960),
        new(new(1027892, "Halden", 815, new Vector3(-541.6f, 45.5f, -217.4f)), 1769961),
        new(new(1027665, "Sul Lad", 816, new Vector3(-253.9f, 40.3f, 466f)), 1769962),
        new(new(1027709, "Nacille", 817, new Vector3(323.1f, 33.8f, -162f)), 1769963),
        new(new(1027766, "Goushs Ooan", 818, new Vector3(586.6f, 349f, -173.6f)), 1769964),
        new(new(1037484, "Faezbroes", 956, new Vector3(423.6f, 166.3f, -424f))),
        new(new(1037635, "Mahveydah", 957, new Vector3(218.6f, 4.8f, 658.8f))),
        new(new(1037724, "Zawawa", 958, new Vector3(-426.9f, 22.4f, 430.1f))),
        new(new(1037793, "Tradingway", 959, new Vector3(19.6f, -133f, -460.7f))),
        new(new(1038004, "N-1499", 960, new Vector3(469f, 437f, 330.6f))),
        new(new(1037909, "Aisara", 961, new Vector3(146.9f, 10.4f, 100.7f))),
        new(new(1048628, "Tepli", 1187, new Vector3(301.5f, -172.3f, -484.6f))),
        new(new(1048778, "Kunuhali", 1188, new Vector3(-200.3f, 6.3f, -522.8f))),
        new(new(1048933, "Rral Wuruq", 1189, new Vector3(-381.6f, 23.5f, -436.9f))),
        new(new(1049283, "Mitepe", 1190, new Vector3(357.7f, -1.5f, 469.4f))),
        new(new(1049438, "Toashana", 1191, new Vector3(-258.4f, 30f, -594.2f))),
        new(new(1049528, "Clerk PX-0029", 1192, new Vector3(30.3f, 53.2f, 802.8f))),
    ];

    private Dictionary<uint, (ShopOffer Offer, List<Counter> At)>? _offers;
    private Dictionary<uint, (ShopOffer Offer, List<Counter> At)> Offers => _offers ??= Read();

    public LeveCurrency Currency => LeveCurrency.Gemstones;
    public ShopOffer? Offer(uint itemId) => Offers.GetValueOrDefault(itemId).Offer;
    public int Held(ShopOffer offer) => ShopWindow.Held(Gemstone);

    public string? WhyNot(ShopOffer offer)
        => Counter(offer) is null ? $"takes an aetheryte in {Zone(Offers[offer.ItemId].At[0])}, where a gemstone trader sells it" : null;

    private string Zone(Counter at) => data.GetExcelSheet<TerritoryType>().GetRowOrDefault(at.TerritoryId)?.PlaceName.ValueNullable?.Name.ExtractText() ?? at.Name;

    public Counter? Counter(ShopOffer offer)
    {
        var at = Offers[offer.ItemId].At;
        return at.FirstOrDefault(c => c.TerritoryId == world.TerritoryId) ?? at.FirstOrDefault(c => world.RouteTo(c.TerritoryId, c.Position) is not null);
    }

    private Dictionary<uint, (ShopOffer, List<Counter>)> Read()
    {
        var found = new Dictionary<uint, (ShopOffer Offer, List<Counter> At)>();
        try
        {
            var shops = data.GetExcelSheet<SpecialShop>();
            var stock = data.GetExcelSheet<FateShop>();
            foreach (var trader in Traders)
            {
                var sells = trader.Shop != 0 ? [trader.Shop]
                    : stock.GetRowOrDefault(trader.At.NpcDataId)?.SpecialShop.Select(s => s.RowId).Where(id => id != 0).Distinct().ToArray() ?? [];
                foreach (var id in sells)
                    foreach (var sale in shops.GetRow(id).Item)
                    {
                        var got = sale.ReceiveItems[0];
                        var paid = sale.ItemCosts[0];
                        if (got.Item.RowId == 0 || got.ReceiveCount != 1 || paid.ItemCost.RowId != Gemstone || paid.CurrencyCost == 0) continue;
                        if (!found.TryGetValue(got.Item.RowId, out var offer))
                            found[got.Item.RowId] = offer = (new ShopOffer(got.Item.RowId, got.Item.Value.Name.ExtractText(), (int)paid.CurrencyCost, "bicolor gemstones", Gemstone), []);
                        if (!offer.At.Contains(trader.At)) offer.At.Add(trader.At);
                    }
            }
        }
        catch (Exception ex)
        {
            log($"Reading what the gemstone traders sell failed: {ex.GetType().Name}: {ex.Message}");
        }
        return found;
    }

    public bool IsOpen => Find(gameGui, Exchange) != null;

    public bool Turn(ShopOffer offer, int step) => false;   // one list, no pages

    public bool Ask(ShopOffer offer, int count)
    {
        var unit = Find(gameGui, Exchange);
        if (unit == null) return false;
        var rows = Math.Min(Value(unit, 4), 120u);
        for (var i = 0; i < rows; i++)
        {
            if (Value(unit, 1066 + i) != offer.ItemId) continue;
            Fire(unit, true, Int(0), Int((int)Value(unit, 1310 + i)), Int(count));
            return true;
        }
        log($"{offer.Name} is not among the {rows} things the gemstone trader's window lists.");
        return false;
    }

    public bool AnswerQuantity(int count)
    {
        var unit = Find(gameGui, "ShopExchangeCurrencyDialog");
        if (unit == null) return false;
        Fire(unit, true, Int(0), Int(count), Int(0));
        return true;
    }

    public void Close()
    {
        var unit = Find(gameGui, Exchange);
        if (unit != null) unit->FireCallbackInt(-1);
    }
}
