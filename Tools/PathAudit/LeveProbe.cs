// LeveProbe — what the game's sheets say about crafting leves, before anything is built on it.
//
// Four questions, each of which decides a piece of the leve runner:
//   1. the crafting leves themselves: class, level, allowance cost, hand-ins, items;
//   2. who issues them (the levemete) and which quest opens that levemete's leves;
//   3. who takes the items (the client), and whether the sheets place that NPC;
//   4. the A Realm Reborn unlock quests: what they need and what their scripts mention.
//
//   dotnet run --project Tools/PathAudit -- --leves

using System.Numerics;
using Lumina;
using Lumina.Excel.Sheets;

internal static class LeveProbe
{
    private const uint QuestRowBase = 65536;

    private sealed record Placed(uint Territory, Vector3 Position);

    public static int Run(GameData game)
    {
        var craftSheet = game.GetExcelSheet<CraftLeve>()!;
        var residents = game.GetExcelSheet<ENpcResident>()!;
        var assignments = game.GetExcelSheet<GuildleveAssignment>()!;
        var territories = game.GetExcelSheet<TerritoryType>()!;
        var quests = game.GetExcelSheet<Quest>()!;

        string NpcName(uint id) => residents.GetRowOrDefault(id)?.Singular.ExtractText() is { Length: > 0 } n ? n : $"npc {id}";
        string Zone(uint territory) => territories.GetRowOrDefault(territory)?.PlaceName.ValueNullable?.Name.ExtractText() is { Length: > 0 } n
            ? n : $"territory {territory}";
        bool IsArr(uint territory) => territories.GetRowOrDefault(territory)?.ExVersion.RowId == 0;

        var placed = new Dictionary<uint, Placed>();
        foreach (var level in game.GetExcelSheet<Level>()!)
            if (level.Object.RowId != 0 && level.Territory.RowId != 0)
                placed.TryAdd(level.Object.RowId, new Placed(level.Territory.RowId, new Vector3(level.X, level.Y, level.Z)));

        // ── 1. the crafting leves ──

        var crafts = craftSheet.Where(c => c.Leve.RowId != 0 && c.Leve.ValueNullable?.Name.ExtractText() is { Length: > 0 }).ToList();
        Console.WriteLine($"== 1. Crafting leves: {crafts.Count} (CraftLeve rows {crafts.Min(c => c.RowId)}..{crafts.Max(c => c.RowId)}) ==");
        Console.WriteLine("  Leve.DataId names its CraftLeve row: " +
                          $"{crafts.Count(c => c.Leve.Value.DataId.RowId == c.RowId)} of {crafts.Count}");
        Console.WriteLine("  by class category: " + Tally(crafts, c => c.Leve.Value.ClassJobCategory.ValueNullable?.Name.ExtractText() ?? "?"));
        Console.WriteLine("  by assignment type: " + Tally(crafts, c => c.Leve.Value.LeveAssignmentType.ValueNullable?.Name.ExtractText() ?? "?"));
        Console.WriteLine("  by allowance cost: " + Tally(crafts, c => c.Leve.Value.AllowanceCost.ToString()));
        Console.WriteLine("  by repeats: " + Tally(crafts, c => c.Repeats.ToString()));
        Console.WriteLine("  by distinct items asked: " + Tally(crafts, c => c.Item.Count(i => i.RowId != 0).ToString()));
        Console.WriteLine("  locked leves: " + crafts.Count(c => c.Leve.Value.LockedLeve));
        Console.WriteLine("  levels: " + string.Join(" ", crafts.Select(c => c.Leve.Value.ClassJobLevel).Distinct().Order()));
        foreach (var c in crafts.Where(c => c.Leve.Value.ClassJobLevel is 1 or 20 or 50 or 90).GroupBy(c => (c.Leve.Value.ClassJobLevel, c.Repeats, c.Leve.Value.AllowanceCost)).Select(g => g.First()))
        {
            var leve = c.Leve.Value;
            var items = string.Join(" + ", Enumerable.Range(0, c.Item.Count).Where(i => c.Item[i].RowId != 0)
                .Select(i => $"{c.ItemCount[i]}× {c.Item[i].ValueNullable?.Name.ExtractText()}"));
            Console.WriteLine($"  e.g. Lv {leve.ClassJobLevel} {leve.ClassJobCategory.ValueNullable?.Name.ExtractText()} \"{leve.Name.ExtractText()}\" ({leve.RowId}): " +
                              $"{items}; repeats {c.Repeats}, cost {leve.AllowanceCost}, exp {leve.ExpReward} (factor {leve.ExpFactor}), gil {leve.GilReward}");
        }

        // ── what each NPC carries: the craft leves it takes, the leve assignments it gives ──

        var craftIds = crafts.Select(c => c.RowId).ToHashSet();
        var assignmentIds = assignments.Select(a => a.RowId).Where(id => id != 0).ToHashSet();
        Console.WriteLine($"  GuildleveAssignment rows {assignmentIds.Min()}..{assignmentIds.Max()} ({assignmentIds.Count})");

        var clientsOf = new Dictionary<uint, List<uint>>();      // CraftLeve row → NPCs that carry it
        var assignmentsOf = new Dictionary<uint, List<uint>>();  // NPC → GuildleveAssignment rows
        foreach (var npc in game.GetExcelSheet<ENpcBase>()!)
        {
            foreach (var data in npc.ENpcData)
            {
                if (data.RowId == 0) continue;
                if (craftIds.Contains(data.RowId))
                    (clientsOf.TryGetValue(data.RowId, out var list) ? list : clientsOf[data.RowId] = []).Add(npc.RowId);
                if (assignmentIds.Contains(data.RowId))
                    (assignmentsOf.TryGetValue(npc.RowId, out var list) ? list : assignmentsOf[npc.RowId] = []).Add(data.RowId);
            }
        }

        // ── 2. who takes the items ──
        //
        // On a crafting leve, Leve.LevelLevemete is NOT the levemete: it places the client, the NPC
        // the items are handed to (Maisenta, Fionnuala, ...). First run of this probe, 2026-12-14.

        var leveSheet = game.GetExcelSheet<Leve>()!;
        uint ClientOf(CraftLeve c) => c.Leve.Value.LevelLevemete.ValueNullable?.Object.RowId ?? 0;
        uint ClientZone(CraftLeve c) => c.Leve.Value.LevelLevemete.ValueNullable?.Territory.RowId ?? 0;
        string Place(Lumina.Excel.RowRef<PlaceName> place) => place.ValueNullable?.Name.ExtractText() is { Length: > 0 } n ? n : "-";

        Console.WriteLine();
        Console.WriteLine($"== 2. Clients (Leve.LevelLevemete): {crafts.Select(ClientOf).Distinct().Count()} NPCs, " +
                          $"{crafts.Count(c => ClientOf(c) == 0)} leves name none ==");
        Console.WriteLine($"  an NPC's ENpcData carries the CraftLeve row: {crafts.Count(c => clientsOf.ContainsKey(c.RowId))} of {crafts.Count}");
        Console.WriteLine($"  Leve.LevelStart is set: {crafts.Count(c => c.Leve.Value.LevelStart.RowId != 0)}");

        // ── 3. who gives them out ──
        //
        // Every NPC that carries a GuildleveAssignment row is a levemete; the row names the quests
        // that open it. Which leves a levemete offers is not a column, so it is worked out two ways
        // and both are printed: the place a leve says it is issued at, and — for leves of the other
        // kinds, where LevelLevemete may really be the levemete — who stands behind that place.

        Console.WriteLine();
        Console.WriteLine($"== 3. Levemetes (NPCs carrying a GuildleveAssignment): {assignmentsOf.Count} ==");
        var unlockQuests = new SortedDictionary<uint, List<string>>();
        foreach (var (npc, given) in assignmentsOf.OrderBy(a => placed.TryGetValue(a.Key, out var at) && IsArr(at.Territory) ? 0 : 1).ThenBy(a => a.Key))
        {
            var at = placed.TryGetValue(npc, out var where) ? where : null;
            Console.WriteLine($"  {NpcName(npc)} ({npc}) — {(at is null ? "unplaced" : Zone(at.Territory) + (IsArr(at.Territory) ? " [ARR]" : ""))}");
            foreach (var id in given)
            {
                var row = assignments.GetRow(id);
                var gate = row.Quest.Where(q => q.RowId != 0).Select(q => q.RowId).ToList();
                Console.WriteLine($"      assignment {id} \"{row.Type.ExtractText()}\": " +
                                  (gate.Count == 0 ? "no quest" : string.Join(" + ", gate.Select(QuestLabel))));
                if (at is not null && !IsArr(at.Territory)) continue;
                foreach (var quest in gate)
                    (unlockQuests.TryGetValue(quest, out var who) ? who : unlockQuests[quest] = []).Add(NpcName(npc));
            }
        }

        // Place a leve is issued at → the levemetes that non-crafting leves name for that place.
        var issuersAt = new Dictionary<uint, HashSet<uint>>();
        foreach (var leve in leveSheet)
        {
            if (leve.PlaceNameIssued.RowId == 0 || craftIds.Contains(leve.DataId.RowId)) continue;
            var npc = leve.LevelLevemete.ValueNullable?.Object.RowId ?? 0;
            if (npc == 0 || !assignmentsOf.ContainsKey(npc)) continue;
            (issuersAt.TryGetValue(leve.PlaceNameIssued.RowId, out var set) ? set : issuersAt[leve.PlaceNameIssued.RowId] = []).Add(npc);
        }

        Console.WriteLine();
        Console.WriteLine("== 3b. Crafting leves (fisher left out) by where they are issued ==");
        Console.WriteLine($"  issued-at place has a known levemete: {crafts.Count(c => issuersAt.ContainsKey(c.Leve.Value.PlaceNameIssued.RowId))} of {crafts.Count}");
        foreach (var group in crafts
                     .Where(c => c.Leve.Value.ClassJobCategory.ValueNullable?.Name.ExtractText() != "FSH")
                     .GroupBy(c => (Issued: c.Leve.Value.PlaceNameIssued.RowId, Client: ClientOf(c)))
                     .OrderBy(g => IsArr(ClientZone(g.First())) ? 0 : 1)
                     .ThenBy(g => g.Min(c => c.Leve.Value.ClassJobLevel))
                     .ThenBy(g => g.Key.Issued))
        {
            var first = group.First().Leve.Value;
            // No other leve is issued at a city, so nothing names its levemete: take the levemete
            // standing in a town of the client's region.
            var issuers = issuersAt.TryGetValue(group.Key.Issued, out var set)
                ? string.Join("/", set.Select(NpcName))
                : "town fallback: " + string.Join("/", assignmentsOf.Keys
                    .Where(n => placed.TryGetValue(n, out var at)
                                && territories.GetRowOrDefault(at.Territory) is { } t
                                && t.TerritoryIntendedUse.RowId == 0
                                && t.PlaceNameRegion.RowId == (territories.GetRowOrDefault(ClientZone(group.First()))?.PlaceNameRegion.RowId ?? uint.MaxValue))
                    .Select(NpcName));
            Console.WriteLine($"  Lv {string.Join(",", group.Select(c => c.Leve.Value.ClassJobLevel).Distinct().Order()),-14} " +
                              $"issued at {Place(first.PlaceNameIssued)} (by {issuers}) → {NpcName(group.Key.Client)} in {Zone(ClientZone(group.First()))}" +
                              $" — {group.Count()} leves, repeats {Tally(group, c => c.Repeats.ToString())}, cost {Tally(group, c => c.Leve.Value.AllowanceCost.ToString())}" +
                              $" [start {Place(first.PlaceNameStart)} / {Place(first.PlaceNameStartZone)}, town {first.Town.RowId}]");
        }

        // ── 4. the A Realm Reborn unlock quests ──

        Console.WriteLine();
        Console.WriteLine($"== 4. Quests that open A Realm Reborn (or unplaced) levemetes: {unlockQuests.Count} ==");
        foreach (var (row, who) in unlockQuests)
        {
            if (quests.GetRowOrDefault(row) is not { } quest) { Console.WriteLine($"  quest row {row}: missing"); continue; }
            var previous = quest.PreviousQuest.Where(p => p.RowId != 0).Select(p => QuestLabel(p.RowId)).ToList();
            var issuer = quest.IssuerStart.RowId;
            var issuedIn = quest.IssuerLocation.ValueNullable?.Territory.RowId ?? 0;
            var script = quest.QuestParams
                .Select(p => p.ScriptInstruction.ExtractText())
                .Where(s => s.Length > 0)
                .ToList();
            Console.WriteLine($"  {QuestLabel(row)} — Lv {quest.ClassJobLevel[0]} " +
                              $"{quest.ClassJobCategory0.ValueNullable?.Name.ExtractText() ?? "?"}");
            Console.WriteLine($"      opens: {string.Join(", ", who.Distinct())}");
            Console.WriteLine($"      from {NpcName(issuer)} in {Zone(issuedIn)}, back to {NpcName(quest.TargetEnd.RowId)}; " +
                              $"needs {(previous.Count == 0 ? "nothing" : string.Join(" + ", previous))} (join {quest.PreviousQuestJoin})");
            Console.WriteLine($"      objectives: {quest.TodoParams.Count(t => t.ToDoCompleteSeq != 0)}; script: {string.Join(" ", script)}");

            // The leve a quest's script names, and what kind it is: a quest that wants a leve done
            // can only be run by something that can run that kind.
            foreach (var param in quest.QuestParams.Where(p => p.ScriptInstruction.ExtractText() == "LEVE"))
            {
                if (leveSheet.GetRowOrDefault(param.ScriptArg) is not { } leve) { Console.WriteLine($"      LEVE = {param.ScriptArg}: no such leve"); continue; }
                Console.WriteLine($"      LEVE = {leve.Name.ExtractText()} ({leve.RowId}) — " +
                                  $"{leve.LeveAssignmentType.ValueNullable?.Name.ExtractText() ?? "?"}, Lv {leve.ClassJobLevel}, " +
                                  $"{leve.ClassJobCategory.ValueNullable?.Name.ExtractText() ?? "?"}, data row {leve.DataId.RowId}");
            }
            foreach (var line in JournalObjectives(game, quest))
                Console.WriteLine($"      todo: {line}");
        }
        return 0;

        string QuestLabel(uint row)
            => $"{quests.GetRowOrDefault(row)?.Name.ExtractText() ?? "?"} ({row - QuestRowBase})";
    }

    /// <summary>The journal's objective lines, from the quest's own text sheet (the plugin's DialogueCatalog reads the same one).</summary>
    private static IEnumerable<string> JournalObjectives(GameData game, Quest quest)
    {
        var internalId = quest.Id.ExtractText();
        var underscore = internalId.LastIndexOf('_');
        var number = underscore >= 0 ? internalId[(underscore + 1)..] : string.Empty;
        if (number.Length < 3) yield break;
        var sheet = game.GetExcelSheet<Lumina.Excel.RawRow>(name: $"quest/{number[..3]}/{internalId}");
        if (sheet is null) yield break;
        foreach (var row in sheet)
            if (row.ReadStringColumn(0).ExtractText().Contains("_TODO_", StringComparison.Ordinal)
                && row.ReadStringColumn(1).ExtractText() is { Length: > 0 } text)
                yield return text;
    }

    private static string Tally<T>(IEnumerable<T> rows, Func<T, string> key)
        => string.Join(", ", rows.GroupBy(key).OrderByDescending(g => g.Count()).Select(g => $"{g.Key}×{g.Count()}"));
}
