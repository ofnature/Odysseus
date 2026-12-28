#if DEBUG
using System;
using System.Collections.Generic;
using System.Linq;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;
using Odysseus.Services.Leves;

namespace Odysseus.Windows;

/// <summary>One purchase from each of the shops a leve's materials come from. <b>Debug builds only.</b></summary>
/// <param name="items">Every item there is, for each shop to say whether it sells it.</param>
/// <param name="character">What a company sells depends on the character.</param>
/// <param name="unready">Why nothing can be started now; null when it can.</param>
public sealed class ShopTestPanel(ShopTest test, IReadOnlyList<MaterialBuyer> buyers, Func<IEnumerable<uint>> items, Func<ulong> character, Func<string?> unready)
{
    private readonly Dictionary<MaterialBuyer, List<ShopOffer>> _stock = [];
    private readonly Dictionary<MaterialBuyer, ShopOffer?> _chosen = [];
    private ulong _stockOf;
    private string _filter = string.Empty;
    private bool _step = true;

    public void Draw()
    {
        OdysseusTheme.SectionHeader("SHOP TEST (debug)");
        if (character() is var now && now != _stockOf)
        {
            _stockOf = now;
            _stock.Clear();
            _chosen.Clear();
        }
        if (now == 0) { ImGui.TextColored(OdysseusTheme.TextDisabled, "Log in first."); return; }

        var why = unready();
        for (var i = 0; i < buyers.Count; i++) DrawShop(buyers[i], i, why);

        ImGui.Checkbox("Stop after each click", ref _step);
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Waits for Next after every click it makes. If a click did nothing, make it yourself, then press Next:\nthe log then has both.");
        ImGui.SameLine();
        var hand = test.RecordHand;
        if (ImGui.Checkbox("Record my clicks", ref hand)) test.RecordHand = hand;
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Writes what you click in a seal, scrip or gemstone shop to the log. Buy one by hand with this on.\nA test records by itself.");

        using (ImRaii.Disabled(!test.Held))
        {
            if (ImGui.Button("Next")) test.Next();
            ImGui.SameLine();
            if (ImGui.Button("Run the rest")) test.RunOn();
        }
        ImGui.SameLine();
        using (ImRaii.Disabled(!test.Busy))
            if (ImGui.Button("Stop##shoptest")) test.Stop();
        if (test.Status.Length > 0)
            ImGui.TextColored(test.Held ? OdysseusTheme.StatusYellow : OdysseusTheme.TextSecondary, test.Held ? $"{test.Status} (waiting for Next)" : test.Status);
        else if (why is not null)
            ImGui.TextColored(OdysseusTheme.TextDisabled, why);
        ImGui.Separator();
    }

    private void DrawShop(MaterialBuyer buyer, int number, string? why)
    {
        var shop = buyer.Shop;
        using var id = Dalamud.Interface.Utility.Raii.ImRaii.PushId(number);
        if (!_stock.TryGetValue(buyer, out var stock))
        {
            stock = _stock[buyer] = items().Select(shop.Offer).OfType<ShopOffer>().OrderBy(o => o.Cost).ThenBy(o => o.Name).ToList();
            _chosen[buyer] = stock.FirstOrDefault(o => shop.WhyNot(o) is null) ?? stock.FirstOrDefault();
        }
        if (_chosen[buyer] is not { } offer) { ImGui.TextColored(OdysseusTheme.TextDisabled, $"{shop.Currency}: nothing is sold to this character."); return; }

        ImGui.SetNextItemWidth(280f);
        if (ImGui.BeginCombo("##item", $"{offer.Name} ({offer.Cost:N0})"))
        {
            ImGui.InputTextWithHint("##filter", "name", ref _filter, 64);
            foreach (var other in stock.Where(o => o.Name.Contains(_filter, StringComparison.OrdinalIgnoreCase)).Take(60))
                if (ImGui.Selectable($"{other.Name} ({other.Cost:N0} {other.Money})##{other.ItemId}", other == offer))
                    _chosen[buyer] = offer = other;
            ImGui.EndCombo();
        }
        var held = shop.Held(offer);
        var no = why ?? shop.WhyNot(offer) ?? (held < offer.Cost ? "takes more than is held" : null);
        ImGui.SameLine();
        using (ImRaii.Disabled(no is not null))
            if (ImGui.Button("Buy 1")) test.Begin(buyer, offer, _step);
        ImGui.SameLine();
        ImGui.TextColored(no is null ? OdysseusTheme.TextSecondary : OdysseusTheme.TextDisabled,
            $"{held:N0} {offer.Money} held{(no is null || no == why ? "" : $"; {no}")}");
    }
}
#endif
