// GatherLeveProbe — what the sheets say about gathering leves (Miner, Botanist) and fishing leves.
//
//   dotnet run --project Tools/PathAudit -- --gatherleves [leveId]

using Lumina;
using Lumina.Excel.Sheets;

internal static class GatherLeveProbe
{
    public static int Run(GameData game, string[] argv)
    {
        var leves = game.GetExcelSheet<Leve>()!;
        var gathering = game.GetExcelSheet<GatheringLeve>()!;
        var craft = game.GetExcelSheet<CraftLeve>()!;
        var exported = game.GetExcelSheet<ExportedGatheringPoint>()!;
        var only = argv.Select(a => uint.TryParse(a, out var v) ? v : 0).FirstOrDefault(v => v > 0);

        var byClass = new SortedDictionary<string, int>();
        var shown = 0;
        var shownRule = new HashSet<(uint, string)>();
        foreach (var leve in leves)
        {
            var cls = leve.ClassJobCategory.ValueNullable?.Name.ExtractText() ?? "";
            if (cls is not ("MIN" or "BTN" or "FSH")) continue;
            byClass[cls] = byClass.GetValueOrDefault(cls) + 1;
            var gr = gathering.GetRowOrDefault(leve.DataId.RowId)?.Rule.RowId ?? 0;
            if (only != 0 ? leve.RowId != only : !shownRule.Add((gr, cls))) continue;
            shown++;
            var start = leve.LevelStart.ValueNullable;
            var mete = leve.LevelLevemete.ValueNullable;
            Console.WriteLine($"== leve {leve.RowId} \"{leve.Name.ExtractText()}\" {cls} Lv {leve.ClassJobLevel}, cost {leve.AllowanceCost}, time {leve.TimeLimit}, DataId {leve.DataId.RowId}, exp {leve.ExpReward}, gil {leve.GilReward}, issued {leve.PlaceNameIssued.ValueNullable?.Name.ExtractText()}");
            Console.WriteLine($"   desc: {leve.Description.ExtractText().Replace("\n", " ")}");
            Console.WriteLine($"   start: {(start is { } s ? $"territory {s.Territory.RowId} <{s.X:F1}, {s.Y:F1}, {s.Z:F1}> radius {s.Radius}" : "none")}; levelLevemete object {mete?.Object.RowId} territory {mete?.Territory.RowId}");
            if (cls == "FSH")
            {
                if (craft.GetRowOrDefault(leve.DataId.RowId) is { } c)
                    Console.WriteLine($"   CraftLeve: repeats {c.Repeats}, items {string.Join(", ", c.Item.Select((it, i) => (it, i)).Where(x => x.it.RowId != 0).Select(x => $"{x.it.RowId} \"{x.it.ValueNullable?.Name.ExtractText()}\"x{c.ItemCount[x.i]}"))}");
                continue;
            }
            if (gathering.GetRowOrDefault(leve.DataId.RowId) is not { } g) { Console.WriteLine("   no GatheringLeve row"); continue; }
            Console.WriteLine($"   rule {g.Rule.RowId} \"{g.Rule.ValueNullable?.Rule.ExtractText()}\", itemNumber {g.ItemNumber}, varient {g.Varient}, secondary tool {g.UseSecondaryTool}, objective [{string.Join(",", g.Objective)}], bnpc entry {g.BNpcEntry.RowId}");
            Console.WriteLine($"   required: {string.Join(", ", g.RequiredItem.Select((it, i) => (it, i)).Where(x => x.it.RowId != 0).Select(x => $"{x.it.RowId} \"{x.it.ValueNullable?.Name.ExtractText()}\"x{g.RequiredItemQuantity[x.i]}"))}");
            foreach (var route in g.Route.Where(r => r.RowId != 0))
            {
                if (route.ValueNullable is not { } r) continue;
                Console.WriteLine($"   route {route.RowId}:");
                for (var i = 0; i < r.GatheringPoint.Count; i++)
                {
                    var gp = r.GatheringPoint[i];
                    if (gp.RowId == 0) continue;
                    var pop = r.PopRange[i].ValueNullable;
                    var p = gp.ValueNullable;
                    var items = p?.GatheringPointBase.ValueNullable is { } b
                        ? string.Join(",", b.Item.Where(x => x.RowId != 0).Select(x => x.RowId)) : "";
                    var ex = exported.GetRowOrDefault(gp.RowId);
                    Console.WriteLine($"     point {gp.RowId} type {p?.Type} territory {p?.TerritoryType.RowId} base {p?.GatheringPointBase.RowId} items [{items}] " +
                                      $"pop {(pop is { } q ? $"<{q.X:F1}, {q.Y:F1}, {q.Z:F1}> r{q.Radius} obj {q.Object.RowId}" : "none")}" +
                                      (ex is { } e ? $" exported <{e.X:F0},{e.Y:F0}> r{e.Radius}" : ""));
                }
            }
        }
        var leveStrings = game.GetExcelSheet<LeveString>()!;
        foreach (var id in new uint[] { 10, 11, 12, 13 })
            if (leveStrings.GetRowOrDefault(id) is { } ls) Console.WriteLine($"LeveString {id}: {ls.Objective.ExtractText()}");
        var rules = game.GetExcelSheet<GatheringLeveRule>()!;
        foreach (var r in rules) Console.WriteLine($"rule {r.RowId}: {r.Rule.ExtractText()}");
        var counts = new Dictionary<uint, int>();
        foreach (var leve in leves)
            if (gathering.GetRowOrDefault(leve.DataId.RowId) is { } g2 && (leve.ClassJobCategory.ValueNullable?.Name.ExtractText() is "MIN" or "BTN"))
                counts[g2.Rule.RowId] = counts.GetValueOrDefault(g2.Rule.RowId) + 1;
        Console.WriteLine("gathering leves by rule: " + string.Join(", ", counts.OrderBy(k => k.Key).Select(k => $"{k.Key}×{k.Value}")));
        var gatherItems = game.GetExcelSheet<GatheringItem>()!;
        foreach (var id in new uint[] { 10001, 10002, 10003 })
            if (gatherItems.GetRowOrDefault(id) is { } gi)
                Console.WriteLine($"gathering item {id}: item {gi.Item.RowId} is Item={gi.Item.Is<Item>()} EventItem={gi.Item.Is<EventItem>()} name \"{(gi.Item.TryGetValue<EventItem>(out var ev) ? ev.Name.ExtractText() : gi.Item.TryGetValue<Item>(out var it) ? it.Name.ExtractText() : "?")}\" hidden {gi.IsHidden}");
        Console.WriteLine("leves by class: " + string.Join(", ", byClass.Select(kv => $"{kv.Key}×{kv.Value}")));
        return 0;
    }
}
