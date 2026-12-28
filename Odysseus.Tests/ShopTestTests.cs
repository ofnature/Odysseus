#if DEBUG
using System.Numerics;
using Odysseus.Services.Leves;
using Odysseus.Services.Run;
using Xunit;

namespace Odysseus.Tests;

/// <summary>The debug build's one-shot purchase.</summary>
public class ShopTestTests
{
    private const uint Flesh = 5; // any item

    /// <summary>One page to turn, a yes/no, and the item is in the bags.</summary>
    private sealed class Counterman(FakeStepWorld world) : IMaterialShop
    {
        public bool Lists { get; set; } = true;
        public int Asked { get; private set; }
        private int _heard;

        public LeveCurrency Currency => LeveCurrency.Scrips;
        public ShopOffer? Offer(uint itemId) => itemId == Flesh ? new ShopOffer(Flesh, "Flesh", 4, "scrips", 33913) : null;
        public string? WhyNot(ShopOffer offer) => null;
        public int Held(ShopOffer offer) => 100;
        public Counter? Counter(ShopOffer offer) => new(1002, "scrip exchange", world.TerritoryId, world.PlayerPosition);
        public bool IsOpen => world.VisibleAddons.Contains("InclusionShop");
        public bool Turn(ShopOffer offer, int step) => step == 0;
        public bool Ask(ShopOffer offer, int count)
        {
            if (!Lists) return false;
            Asked += count;
            world.VisibleAddons.Add("SelectYesno");
            return true;
        }
        public bool AnswerQuantity(int count) => false;
        public void Close() => world.VisibleAddons.Remove("InclusionShop");

        public void React()
        {
            for (; _heard < world.Calls.Count; _heard++)
            {
                if (world.Calls[_heard] == "Interact 1002") world.VisibleAddons.Add("InclusionShop");
                if (world.Calls[_heard].StartsWith("YesNo") && world.VisibleAddons.Remove("SelectYesno"))
                    world.Bag[Flesh] = world.Bag.GetValueOrDefault(Flesh) + Asked;
            }
        }
    }

    private readonly FakeStepWorld _world = new();
    private readonly List<string> _log = [];
    private readonly List<string> _described = [];
    private readonly Counterman _shop;
    private readonly MaterialBuyer _buyer;
    private readonly ShopTest _test;
    private bool _recording;

    public ShopTestTests()
    {
        _world.Spawned.Add(1002);
        _world.Bag[Flesh] = 7;
        _shop = new Counterman(_world);
        _buyer = new MaterialBuyer(_world, _shop, new StepExecutor(_world), _log.Add);
        _test = new ShopTest(_world, (_, on) => _recording = on, name => { _described.Add(name); return name; }, _log.Add);
    }

    private void Run(int frames = 100)
    {
        for (var i = 0; i < frames && _test.Busy && !_test.Held; i++) { _test.Tick(); _shop.React(); _world.Advance(1); }
    }

    [Fact]
    public void One_is_bought_on_top_of_what_is_held()
    {
        _test.Begin(_buyer, _shop.Offer(Flesh)!, step: false);
        Assert.True(_recording);
        Run();
        Assert.False(_test.Busy);
        Assert.Equal("bought it", _test.Status);
        Assert.Equal(1, _shop.Asked);
        Assert.Equal(8, _world.ItemCount(Flesh));
        Assert.Contains("InclusionShop", _described);            // the list, as it stood when the purchase was asked for
        Assert.False(_shop.IsOpen);
        Assert.False(_recording);
    }

    [Fact]
    public void A_click_at_a_time_waits_for_as_long_as_the_player_takes()
    {
        _test.Begin(_buyer, _shop.Offer(Flesh)!, step: true);
        var clicks = 0;
        for (; clicks < 10 && _test.Busy; clicks++)
        {
            Run();
            if (!_test.Held) break;
            var calls = _world.Calls.Count;
            _world.Advance(300);                                 // well past every limit of the buyer's
            _test.Tick();
            Assert.Equal(calls, _world.Calls.Count);             // nothing until Next
            _test.Next();
        }
        Assert.Equal("bought it", _test.Status);
        Assert.Equal(4, clicks);                                 // spoke, turned, asked, answered
        Assert.Equal(1, _shop.Asked);
    }

    [Fact]
    public void Running_the_rest_holds_no_more()
    {
        _test.Begin(_buyer, _shop.Offer(Flesh)!, step: true);
        Run();
        Assert.True(_test.Held);
        _test.RunOn();
        Run();
        Assert.Equal("bought it", _test.Status);
    }

    [Fact]
    public void When_it_gives_up_what_the_window_lists_is_written_down_before_it_closes()
    {
        _shop.Lists = false;
        _test.Begin(_buyer, _shop.Offer(Flesh)!, step: false);
        Run();
        Assert.StartsWith("failed: Flesh is not in", _test.Status);
        Assert.Equal(["InclusionShop"], _described);
        Assert.Equal(7, _world.ItemCount(Flesh));
    }

    [Fact]
    public void Stopped_it_closes_the_window_and_records_on_only_when_the_player_asked_for_that()
    {
        _test.RecordHand = true;
        _test.Begin(_buyer, _shop.Offer(Flesh)!, step: true);
        Run();
        _shop.React();
        Assert.True(_shop.IsOpen);
        _test.Stop();
        Assert.False(_test.Busy);
        Assert.False(_shop.IsOpen);
        Assert.True(_recording);
        _test.RecordHand = false;
        Assert.False(_recording);
    }
}
#endif
