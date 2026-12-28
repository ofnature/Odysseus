using System.Numerics;
using Odysseus.Services.Deliveries;
using Odysseus.Services.Leves;
using Odysseus.Services.Run;

namespace Odysseus.Tests;

public class SpendRunnerTests
{
    private static readonly ScripOffer Book = new(100, "Master Carpenter III", 2, 100, ScripBook.Recipes);
    private static readonly ScripOffer Second = new(101, "Master Weaver III", 2, 100, ScripBook.Recipes);
    private static readonly ScripOffer Bait = new(200, "Baitbugs", 4, 1);
    private static readonly ScripOffer Tome = new(300, "Tome of Botanical Folklore - Othard", 4, 250, ScripBook.Folklore, Site: 1);

    /// <summary>A counter that opens when spoken to, and hands over what it is asked for.</summary>
    private sealed class Exchange(FakeStepWorld world, uint npc, params ScripOffer[] stock) : IMaterialShop
    {
        public List<(uint Item, int Count)> Asked { get; } = [];
        public int Opened { get; private set; }
        /// <summary>Asked for, but it never comes.</summary>
        public HashSet<uint> Withheld { get; } = [];
        private int _heard;

        public LeveCurrency Currency => LeveCurrency.Scrips;
        public ShopOffer? Offer(uint itemId) => stock.FirstOrDefault(o => o.ItemId == itemId) is { } o ? new(o.ItemId, o.Name, o.Cost, "scrips", 1) : null;
        public string? WhyNot(ShopOffer offer) => null;
        public int Held(ShopOffer offer) => 100_000;
        public Counter? Counter(ShopOffer offer) => new(npc, $"counter {npc}", world.TerritoryId, world.PlayerPosition);
        public bool IsOpen { get; private set; }
        public bool Turn(ShopOffer offer, int step) => false;
        public bool Ask(ShopOffer offer, int count)
        {
            Asked.Add((offer.ItemId, count));
            if (!Withheld.Contains(offer.ItemId)) world.Bag[offer.ItemId] = world.Bag.GetValueOrDefault(offer.ItemId) + count;
            return true;
        }
        public bool AnswerQuantity(int count) => false;
        public void Close() => IsOpen = false;
        public void React()
        {
            for (; _heard < world.Calls.Count; _heard++)
                if (world.Calls[_heard] == $"Interact {npc}") { IsOpen = true; Opened++; }
        }
    }

    private readonly FakeStepWorld _world = new();
    private readonly List<string> _log = [];
    private readonly Exchange _city;
    private readonly Exchange _folklore;
    private readonly SpendRunner _runner;

    public SpendRunnerTests()
    {
        _world.Spawned.Add(1);
        _world.Spawned.Add(2);
        _city = new Exchange(_world, 1, Book, Second, Bait);
        _folklore = new Exchange(_world, 2, Tome);
        var travel = new StepExecutor(_world);
        _runner = new SpendRunner([new MaterialBuyer(_world, _city, travel, _log.Add), new MaterialBuyer(_world, _folklore, travel, _log.Add)],
            _world.ItemCount, _log.Add);
    }

    private static SpendPlan Plan(params SpendLine[] lines) => new(lines, $"{lines.Length} purchase(s).");

    private void Run(int frames = 400)
    {
        for (var i = 0; i < frames && !_runner.IsFinished; i++) { _runner.Tick(); _city.React(); _folklore.React(); _world.Advance(1); }
    }

    [Fact]
    public void Everything_one_counter_sells_is_bought_in_one_visit()
    {
        _world.Bag[Bait.ItemId] = 3;
        Assert.True(_runner.Start(Plan(new(Book, 1), new(Second, 1), new(Bait, 5))));
        Run();
        Assert.Equal(SpendRunState.Done, _runner.State);
        Assert.Equal([(Book.ItemId, 1), (Second.ItemId, 1), (Bait.ItemId, 5)], _city.Asked);   // five on top of the three held
        Assert.Equal(1, _city.Opened);
        Assert.Equal(7, _runner.Bought);
        Assert.False(_city.IsOpen);
    }

    [Fact]
    public void The_older_folklore_is_bought_at_its_own_counter()
    {
        Assert.True(_runner.Start(Plan(new(Tome, 1), new(Bait, 1))));
        Run();
        Assert.Equal(SpendRunState.Done, _runner.State);
        Assert.Equal([(Tome.ItemId, 1)], _folklore.Asked);
        Assert.Equal([(Bait.ItemId, 1)], _city.Asked);
    }

    /// <summary>Korha, 2026-12-28: three tomes read on the way to the next counter, and "Bought 1 item(s)" for four.</summary>
    [Fact]
    public void A_book_read_before_the_run_is_over_still_counts()
    {
        Assert.True(_runner.Start(Plan(new(Tome, 1), new(Book, 1))));
        for (var i = 0; i < 400 && !_runner.IsFinished; i++)
        {
            Run(1);
            if (_city.Opened > 0) _world.Bag.Remove(Tome.ItemId);
        }
        Assert.Equal(SpendRunState.Done, _runner.State);
        Assert.Equal(2, _runner.Bought);
    }

    [Fact]
    public void A_large_amount_goes_on_for_as_long_as_it_keeps_arriving()
    {
        Assert.True(_runner.Start(Plan(new SpendLine(Bait, 3500))));
        Run();
        Assert.Equal(SpendRunState.Done, _runner.State);
        Assert.Equal(3500, _world.ItemCount(Bait.ItemId));
        Assert.All(_city.Asked, a => Assert.True(a.Count <= 99));
    }

    [Fact]
    public void One_that_never_arrives_ends_it_and_nothing_after_it_is_bought()
    {
        _city.Withheld.Add(Second.ItemId);
        Assert.True(_runner.Start(Plan(new(Book, 1), new(Second, 1), new(Tome, 1))));
        Run();
        Assert.Equal(SpendRunState.Blocked, _runner.State);
        Assert.Contains("Bought 1 item(s)", _runner.StatusLine);
        Assert.Contains(Second.Name, _runner.StatusLine);
        Assert.Empty(_folklore.Asked);
        Assert.False(_city.IsOpen);
    }

    [Fact]
    public void Stopped_it_closes_the_window()
    {
        Assert.True(_runner.Start(Plan(new SpendLine(Bait, 3500))));
        Run(20);
        Assert.True(_city.IsOpen);
        _runner.Stop();
        Assert.True(_runner.IsFinished);
        Assert.False(_city.IsOpen);
    }

    [Fact]
    public void An_empty_plan_is_refused_with_its_own_reason()
    {
        Assert.False(_runner.Start(SpendPlan.Nothing("Nothing is ticked to buy.")));
        Assert.Contains("Nothing is ticked", _runner.StatusLine);
    }
}
