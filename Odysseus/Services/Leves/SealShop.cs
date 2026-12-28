using System;
using System.Collections.Generic;
using System.Numerics;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game.UI;
using FFXIVClientStructs.FFXIV.Component.GUI;
using Lumina.Excel.Sheets;
using static Odysseus.Services.Leves.ShopWindow;

namespace Odysseus.Services.Leves;

/// <summary>
/// The Grand Company's seal exchange (the <c>GrandCompanyExchange</c> window), for materials. The node ids, what each click sends and where to stand are SealBreaker's,
/// which has bought from all three companies with them:
/// <list type="bullet">
/// <item>Rank tabs are radio nodes 37, 38, 39; callback <c>1, tab</c>.</item>
/// <item>The Materials tab is radio node 47; callback <c>2, 4</c> (the sheet's SubCategory).</item>
/// <item>The list is node 57; its length is value 1 and its names start at value 17.</item>
/// <item>Buy: callback <c>0, row, count, 0, true, false</c>, then a "how many" window (<c>0, count, 0</c>) or a yes/no.</item>
/// </list>
/// </summary>
public sealed unsafe class SealShop : IMaterialShop
{
    private const string Exchange = "GrandCompanyExchange";
    private static readonly string[] QuantityWindows = ["ShopExchangeCurrencyDialog", "ShopExchangeDialog"];
    private static readonly uint[] RankTabs = [37, 38, 39];
    private const uint MaterialsTab = 47;
    private const int MaterialsTabIndex = 3;
    private const int MaterialsCategory = 4;
    private const uint ListNode = 57;
    private const int FirstName = 17;

    /// <summary>The Storm Seal; the Serpent and the Flame Seal follow it.</summary>
    private const uint FirstSeal = 20;

    /// <param name="Rank">The company rank it takes.</param>
    /// <param name="RankTab">Which of the window's three rank tabs lists it, from 0.</param>
    private sealed record Listing(ShopOffer Offer, int Rank, int RankTab);

    /// <summary>By GrandCompany row, less one. The places are open floor in front of the counters.</summary>
    private static readonly Counter[] Quartermasters =
    [
        new(1002387, "Storm Quartermaster", 128, new Vector3(93f, 40f, 72f), 1f),
        new(1002393, "Serpent Quartermaster", 132, new Vector3(-67f, -0.5f, -8f), 1f),
        new(1002390, "Flame Quartermaster", 130, new Vector3(-141f, 4f, -106f), 1f),
    ];

    private readonly IGameGui _gameGui;
    private readonly IDataManager _data;
    private readonly Action<string> _log;
    private Dictionary<(int Company, uint ItemId), Listing>? _listings;

    public SealShop(IGameGui gameGui, IDataManager data, Action<string> log)
    {
        _gameGui = gameGui;
        _data = data;
        _log = log;
    }

    /// <summary>1 Maelstrom, 2 Twin Adder, 3 Immortal Flames; 0 for none.</summary>
    private static int Company
    {
        get
        {
            var player = PlayerState.Instance();
            return player == null ? 0 : player->GrandCompany;
        }
    }

    public LeveCurrency Currency => LeveCurrency.Seals;

    public Counter? Counter(ShopOffer offer) => Company is var c and >= 1 and <= 3 ? Quartermasters[c - 1] : null;

    private static int Rank
    {
        get
        {
            var player = PlayerState.Instance();
            return player == null ? 0 : player->GetGrandCompanyRank();
        }
    }

    public int Held(ShopOffer offer) => ShopWindow.Held(offer.MoneyItem);

    /// <summary>In the character's own company; null for a character in none.</summary>
    private Listing? Find(uint itemId) => (_listings ??= Read()).GetValueOrDefault((Company, itemId));

    public ShopOffer? Offer(uint itemId) => Find(itemId)?.Offer;

    public string? WhyNot(ShopOffer offer) => Rank < Find(offer.ItemId)?.Rank ? "takes a higher Grand Company rank to buy" : null;

    private Dictionary<(int, uint), Listing> Read()
    {
        var offers = new Dictionary<(int, uint), Listing>();
        try
        {
            var categories = _data.GetExcelSheet<GCScripShopCategory>();
            foreach (var shelf in _data.GetSubrowExcelSheet<GCScripShopItem>())
            {
                if (categories.GetRowOrDefault(shelf.RowId) is not { } category || category.SubCategory != MaterialsCategory) continue;
                foreach (var entry in shelf)
                    if (entry.Item.RowId != 0 && entry.CostGCSeals > 0 && entry.Item.ValueNullable is { } item)
                        offers.TryAdd(((int)category.GrandCompany.RowId, entry.Item.RowId),
                            new Listing(new ShopOffer(entry.Item.RowId, item.Name.ExtractText(), (int)entry.CostGCSeals, "company seals", FirstSeal + category.GrandCompany.RowId - 1),
                                (int)entry.RequiredGrandCompanyRank.RowId, category.Tier - 1));
            }
        }
        catch (Exception ex)
        {
            _log($"Reading what the quartermasters sell failed: {ex.GetType().Name}: {ex.Message}");
        }
        return offers;
    }

    public bool IsOpen => Window(Exchange) != null;

    /// <summary>The rank tab, then Materials.</summary>
    public bool Turn(ShopOffer offer, int step)
    {
        if (step == 0) ShowRankTab(Find(offer.ItemId)?.RankTab ?? 0);
        else if (step == 1) ShowMaterials();
        else return false;
        return true;
    }

    private void ShowRankTab(int tab)
    {
        var unit = Window(Exchange);
        if (unit == null || tab < 0 || tab >= RankTabs.Length) return;
        for (var i = 0; i < RankTabs.Length; i++) Select(unit, RankTabs[i], i, i == tab);
        Fire(unit, true, Int(1), Int(tab));
    }

    private void ShowMaterials()
    {
        var unit = Window(Exchange);
        if (unit == null) return;
        Fire(unit, true, Int(2), Int(MaterialsCategory));
        foreach (var other in (uint[])[46, 44, 45]) Select(unit, other, 0, false);
        Select(unit, MaterialsTab, MaterialsTabIndex, true);
    }

    public bool Ask(ShopOffer offer, int count)
    {
        var unit = Window(Exchange);
        if (unit == null) return false;
        var names = new List<string>();
        var rows = unit->AtkValuesCount > 1 ? Math.Min(unit->AtkValues[1].UInt, 100u) : 0;
        for (var i = 0; i < rows; i++) names.Add(Text(unit, FirstName + i));
        var row = names.FindIndex(n => n.Contains(offer.Name, StringComparison.OrdinalIgnoreCase));
        var node = unit->GetNodeById(ListNode);
        var list = node == null ? null : node->GetAsAtkComponentList();
        if (row < 0 || list == null)
        {
            _log($"{offer.Name} is not in the quartermaster's list: {string.Join(", ", names)}.");
            return false;
        }
        list->ScrollToItem((short)row);
        list->UpdateListItems();
        list->SelectItem(row, dispatchEvent: false);
        list->SetItemHighlightedState(row, highlighted: true, triggerUpdate: true);
        list->SelectItem(row, dispatchEvent: true);
        Fire(unit, false, Int(0), Int(row), Int(count), Int(0), Bool(true), Bool(false));
        return true;
    }

    public bool AnswerQuantity(int count)
    {
        foreach (var name in QuantityWindows)
        {
            var unit = Window(name);
            if (unit == null) continue;
            Fire(unit, true, Int(0), Int(count), Int(0));
            return true;
        }
        return false;
    }

    public void Close()
    {
        var unit = Window(Exchange);
        if (unit != null) unit->FireCallbackInt(-1);
    }

    private AtkUnitBase* Window(string name) => ShopWindow.Find(_gameGui, name);

    /// <summary>Mark a tab as chosen or not, and click the chosen one.</summary>
    private static void Select(AtkUnitBase* unit, uint nodeId, int index, bool chosen)
    {
        var node = unit->GetNodeById(nodeId);
        var radio = node == null ? null : node->GetAsAtkComponentRadioButton();
        if (radio == null) return;
        radio->IsSelected = chosen;
        radio->IsChecked = chosen;
        if (!chosen) return;

        var component = (AtkComponentBase*)radio;
        var evt = default(AtkEvent);
        var data = default(AtkEventData);
        evt.Node = (AtkResNode*)component->OwnerNode;
        evt.Target = (AtkEventTarget*)unit;
        evt.Listener = (AtkEventListener*)component;
        component->ReceiveEvent(AtkEventType.ButtonClick, index, &evt, &data);
    }
}
