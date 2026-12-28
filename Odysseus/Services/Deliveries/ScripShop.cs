using System;
using System.Collections.Generic;
using System.Linq;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game.UI;
using Lumina.Excel.Sheets;
using Odysseus.Services.Leves;

namespace Odysseus.Services.Deliveries;

/// <summary>A book is read once, and worth nothing after.</summary>
public enum ScripBook { None, Recipes, Folklore }

/// <summary>Something sold for scrips.</summary>
/// <param name="Currency">Reward-currency index of the scrip it costs — matches <see cref="ScripKind.RewardCurrency"/>.</param>
/// <param name="Cost">Scrips per unit.</param>
/// <param name="Site">Which of the exchanges sells it: an index into what the shop was given.</param>
public sealed record ScripOffer(uint ItemId, string Name, int Currency, int Cost, ScripBook Book = ScripBook.None, int Site = 0)
{
    public override string ToString() => $"{Name} ({Cost:N0})";
}

/// <summary>What the scrip exchanges stock.</summary>
public interface IScripShop
{
    IReadOnlyList<ScripOffer> Offers { get; }
    /// <summary>The character already knows what the book teaches — buying it again would be waste.</summary>
    bool IsLearned(ScripOffer offer);
    /// <summary>This character can buy it: the quests it takes are done, and a counter can be reached.</summary>
    bool CanBuy(ScripOffer offer);
}

/// <summary>
/// The stock of the scrip exchanges, with the books singled out. Whether a book is known is asked twice, and it is
/// bought only when both say it is not: what the item's tooltip goes by for "Obtained/Registered", and the record the game keeps
/// for it: <c>SecretRecipeBook</c> for master recipes, and for folklore the bit <c>GatheringSubCategory</c> names in
/// the class's list of tomes read (Demeter's finding). <c>IsFolkloreBookUnlocked</c> is not used: it takes a number the Northern tomes share
/// across the three classes, and that the older fishing tomes do not have.
/// </summary>
public sealed unsafe class ScripShop(IDataManager data, IReadOnlyList<ScripKind> scrips, IReadOnlyList<ScripExchange> exchanges, Action<string> log) : IScripShop
{
    private Dictionary<uint, uint>? _recipes;
    private Dictionary<uint, (uint Class, uint Bit)>? _tomes;
    private IReadOnlyList<ScripOffer>? _offers;

    public IReadOnlyList<ScripOffer> Offers => _offers ??= Read();

    private List<ScripOffer> Read()
    {
        _recipes = new();
        _tomes = new();
        try
        {
            foreach (var book in data.GetExcelSheet<SecretRecipeBook>())
                if (book.Item.RowId != 0) _recipes.TryAdd(book.Item.RowId, book.RowId);
            foreach (var tome in data.GetExcelSheet<GatheringSubCategory>())
                if (tome.Item.RowId != 0 && tome.ClassJob.RowId != 0) _tomes.TryAdd(tome.Item.RowId, (tome.ClassJob.RowId, tome.Quest.RowId));
        }
        catch (Exception ex)
        {
            log($"Reading which books there are failed: {ex.GetType().Name}: {ex.Message}");
        }

        var offers = new Dictionary<uint, ScripOffer>();
        for (var site = 0; site < exchanges.Count; site++)
            foreach (var sale in exchanges[site].Offers)
                if (scrips.FirstOrDefault(s => s.ItemId == sale.MoneyItem) is { } scrip)
                    offers.TryAdd(sale.ItemId, new ScripOffer(sale.ItemId, sale.Name, scrip.RewardCurrency, sale.Cost,
                        _recipes.ContainsKey(sale.ItemId) ? ScripBook.Recipes : _tomes.ContainsKey(sale.ItemId) ? ScripBook.Folklore : ScripBook.None, site));
        return offers.Values.ToList();
    }

    public bool CanBuy(ScripOffer offer) => exchanges[offer.Site].Offer(offer.ItemId) is { } sale && exchanges[offer.Site].WhyNot(sale) is null;

    /// <summary>What <c>IsItemActionUnlocked</c> says of an item: registered, and not registered but it can be.</summary>
    private const long Registered = 1, NotRegistered = 2;

    /// <summary>
    /// The clear tooltip answers so far, and whose they are. The game loads an item's row only once it is asked for, so the
    /// first answer for a book is an unclear one. A kept "not registered" cannot go stale unseen: reading the
    /// book sets the record.
    /// </summary>
    private readonly Dictionary<uint, long> _answers = new();
    private ulong _answersOf;

    /// <summary>The books the two answers differ on, each said once.</summary>
    private readonly HashSet<uint> _disputed = [];

    /// <summary>
    /// Unreadable counts as <b>learned</b> on purpose: refusing to buy something you might already
    /// know wastes nothing, while the opposite wastes scrips.
    /// </summary>
    public bool IsLearned(ScripOffer offer)
    {
        if (offer.Book == ScripBook.None) return false;
        var recorded = IsRecorded(offer);
        if (recorded && _answers.GetValueOrDefault(offer.ItemId) == NotRegistered) _answers.Remove(offer.ItemId);   // read since: ask anew
        var tooltip = Tooltip(offer);
        if (tooltip is Registered or NotRegistered && tooltip == Registered != recorded && _disputed.Add(offer.ItemId))
            log($"{offer.Name}: its tooltip says {(tooltip == Registered ? "registered" : "not registered")}, the character's record the opposite. It is not bought.");
        return recorded || tooltip != NotRegistered;
    }

    /// <summary>
    /// Ask about the books that have no clear answer yet, so there is one by the time a run plans its spending.
    /// </summary>
    public void Warm()
    {
        foreach (var book in Offers)
            if (book.Book != ScripBook.None) Tooltip(book);
    }

    private long Tooltip(ScripOffer offer)
    {
        try
        {
            var player = PlayerState.Instance();
            var state = UIState.Instance();
            if (player == null || state == null || player->ContentId == 0) return 0;
            if (_answersOf != player->ContentId)
            {
                _answers.Clear();
                _disputed.Clear();
                _answersOf = player->ContentId;
            }
            if (_answers.TryGetValue(offer.ItemId, out var known)) return known;
            var row = FFXIVClientStructs.FFXIV.Component.Exd.ExdModule.GetItemRowById(offer.ItemId);
            var answer = row == null ? 0 : (long)state->IsItemActionUnlocked(row);
            if (answer is Registered or NotRegistered) _answers[offer.ItemId] = answer;
            return answer;
        }
        catch (Exception ex)
        {
            log($"Could not tell whether {offer.Name} is registered: {ex.Message}");
            return 0;
        }
    }

    private bool IsRecorded(ScripOffer offer)
    {
        try
        {
            var state = PlayerState.Instance();
            if (state == null) return true;
            if (offer.Book == ScripBook.Recipes) return state->IsSecretRecipeBookUnlocked(_recipes![offer.ItemId]);
            var (job, bit) = _tomes![offer.ItemId];
            var read = job switch
            {
                16 => state->UnlockedMinerFolkloreTomes,
                17 => state->UnlockedBotanistFolkloreTomes,
                18 => state->UnlockedFishingFolkloreTomes,
                _ => default,
            };
            var at = (int)(bit >> 3);
            return at >= read.Length || (read[at] & (1 << (int)(bit & 7))) != 0;
        }
        catch (Exception ex)
        {
            log($"Could not tell whether {offer.Name} is known: {ex.Message}");
            return true;
        }
    }
}
