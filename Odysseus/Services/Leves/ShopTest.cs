#if DEBUG
using System;
using Odysseus.Services.Run;

namespace Odysseus.Services.Leves;

/// <summary>
/// Buys one of something from one of the <see cref="IMaterialShop"/>s, with the same buyer a leve uses, to see
/// whether its window takes the clicks. <b>Debug builds only.</b>
/// <para>What every shop window sends is recorded, ours and the player's alike, so a click of ours that did nothing
/// can be held against the player's that did. What the window lists is written down when a purchase is asked for, and
/// when the buyer gives up.</para>
/// </summary>
/// <param name="record">Start or stop recording what these windows send.</param>
/// <param name="describe">Write what a window carries to the log.</param>
public sealed class ShopTest(IStepWorld world, Action<string[], bool> record, Func<string, string> describe, Action<string> log)
{
    private static readonly string[] Lists = ["GrandCompanyExchange", "InclusionShop", "ShopExchangeCurrency"];
    private static readonly string[] Questions = ["ShopExchangeCurrencyDialog", "ShopExchangeDialog", "ShopExchangeItemDialog", "SelectYesno"];
    private static readonly string[] Windows = [.. Lists, .. Questions, "SelectString", "SelectIconString"];

    private MaterialBuyer? _buyer;
    private bool _step;
    private bool _recordHand;
    private bool _recording;
    private bool _asked;
    private bool _gaveUp;
    private DateTime _heldSince;

    public bool Busy => _buyer is not null;

    /// <summary>It has made a click and waits for <see cref="Next"/> before the one after.</summary>
    public bool Held => _heldSince != default;

    /// <summary>The click made last, or how the test ended.</summary>
    public string Status { get; private set; } = string.Empty;

    /// <summary>Record the player's own clicks, with no purchase of ours under way.</summary>
    public bool RecordHand
    {
        get => _recordHand;
        set { _recordHand = value; Recording(value || Busy); }
    }

    public void Begin(MaterialBuyer buyer, ShopOffer offer, bool step)
    {
        if (Busy) return;
        _buyer = buyer;
        _step = step;
        _gaveUp = false;
        _heldSince = default;
        Recording(true);
        log($"Shop test: one {offer.Name} for {offer.Cost:N0} {offer.Money}, {buyer.Shop.Held(offer):N0} held{(step ? ", a click at a time" : "")}.");
        buyer.Clicked = click =>
        {
            Status = click;
            if (_step) _heldSince = world.UtcNow;
        };
        buyer.Begin(offer, world.ItemCount(offer.ItemId) + 1);
        Status = buyer.Status;
    }

    public void Next()
    {
        if (!Held) return;
        _buyer?.Excuse(world.UtcNow - _heldSince);
        _heldSince = default;
    }

    /// <summary>No more holding: the rest of it runs on.</summary>
    public void RunOn()
    {
        _step = false;
        Next();
    }

    public void Stop()
    {
        if (_buyer is not { } buyer) return;
        buyer.Cancel();
        End("stopped");
    }

    public void Tick()
    {
        if (_recording) Look();
        if (_buyer is not { } buyer || Held) return;
        buyer.Tick();
        if (buyer.Failure.Length > 0 && !_gaveUp)
        {
            _gaveUp = true;
            log($"Shop test: giving up, {buyer.Failure}.");
            Describe(Lists);   // before the buyer closes it
        }
        if (!buyer.Busy) End(buyer.Failure.Length > 0 ? $"failed: {buyer.Failure}" : "bought it");
        else if (!Held && buyer.Status.Length > 0) Status = buyer.Status;
    }

    /// <summary>A question has come up: the list behind it is on the page the purchase was made from.</summary>
    private void Look()
    {
        var asked = Array.Exists(Questions, world.IsAddonVisible);
        if (asked && !_asked && Array.Exists(Lists, world.IsAddonVisible)) Describe(Windows);
        _asked = asked;
    }

    private void Describe(string[] windows)
    {
        foreach (var name in windows)
            if (world.IsAddonVisible(name)) log(describe(name));
    }

    private void End(string how)
    {
        _buyer!.Clicked = null;
        _buyer = null;
        _heldSince = default;
        Status = how;
        log($"Shop test: {how}.");
        Recording(_recordHand);
    }

    private void Recording(bool on)
    {
        if (on == _recording) return;
        _recording = on;
        _asked = false;
        record(Windows, on);
    }
}
#endif
