// BattleLeveProbe — what the sheets say about the trial battle leves the levemete unlock quests ask for.
//
//   dotnet run --project Tools/PathAudit -- --battleleves

using System.Numerics;
using System.Reflection;
using Lumina;
using Lumina.Excel.Sheets;

internal static class BattleLeveProbe
{
    private const uint QuestRowBase = 65536;

    public static int Run(GameData game)
    {
        var quests = game.GetExcelSheet<Quest>()!;
        var leves = game.GetExcelSheet<Leve>()!;
        var battle = game.GetExcelSheet<BattleLeve>()!;
        var territories = game.GetExcelSheet<TerritoryType>()!;

        foreach (var quest in quests)
        {
            if (!quest.Name.ExtractText().StartsWith("Leves of", StringComparison.Ordinal)) continue;
            foreach (var param in quest.QuestParams)
            {
                if (param.ScriptInstruction.ExtractText() != "LEVE" || leves.GetRowOrDefault(param.ScriptArg) is not { } leve) continue;
                Console.WriteLine($"== quest {quest.RowId - QuestRowBase} \"{quest.Name.ExtractText()}\" → leve {leve.RowId} \"{leve.Name.ExtractText()}\"");
                Console.WriteLine($"   previous: {string.Join(quest.PreviousQuestJoin == 1 ? " AND " : " OR ", quest.PreviousQuest.Where(q => q.RowId != 0).Select(q => $"{q.RowId - QuestRowBase} \"{q.ValueNullable?.Name.ExtractText()}\""))} (join {quest.PreviousQuestJoin}); GC {quest.GrandCompany.RowId}");
                Console.WriteLine($"   type {leve.LeveAssignmentType.ValueNullable?.Name.ExtractText()}, class {leve.ClassJobCategory.ValueNullable?.Name.ExtractText()}, Lv {leve.ClassJobLevel}, time {leve.TimeLimit}, cost {leve.AllowanceCost}, DataId {leve.DataId.RowId}");
                if (leve.LevelStart.ValueNullable is { } start)
                    Console.WriteLine($"   start: territory {start.Territory.RowId} ({territories.GetRowOrDefault(start.Territory.RowId)?.PlaceName.ValueNullable?.Name.ExtractText()}) " +
                                      $"<{start.X:F1}, {start.Y:F1}, {start.Z:F1}> radius {start.Radius}");
                if (leve.LevelLevemete.ValueNullable is { } mete)
                    Console.WriteLine($"   levemete: object {mete.Object.RowId} territory {mete.Territory.RowId} <{mete.X:F1}, {mete.Y:F1}, {mete.Z:F1}>");
                Console.WriteLine($"   desc: {leve.Description.ExtractText().Replace('\n', ' ')}");
                if (battle.GetRowOrDefault(leve.DataId.RowId) is { } b)
                {
                    Console.WriteLine($"   rule {b.Rule.RowId} \"{Text(b.Rule.ValueNullable)}\", objectives " + string.Join(" | ", b.Objectives.Where(o => o.RowId != 0).Select(o => Text(o.ValueNullable))));
                    var levels = game.GetExcelSheet<Level>()!;
                    foreach (var d in b.LeveData.Where(d => d.ToDoParam[1] != 0))
                        if (levels.GetRowOrDefault(d.ToDoParam[1]) is { } lv)
                            Console.WriteLine($"     param {d.ToDoParam[1]} as Level: territory {lv.Territory.RowId} <{lv.X:F1}, {lv.Y:F1}, {lv.Z:F1}> radius {lv.Radius} type {lv.Type} object {lv.Object.RowId}");
                        else Console.WriteLine($"     param {d.ToDoParam[1]}: no Level row");
                    foreach (var d in b.LeveData.Where(d => d.BNpcName.RowId != 0 || d.BaseID.RowId != 0))
                        Console.WriteLine($"     npc {d.BNpcName.RowId} \"{d.BNpcName.ValueNullable?.Singular.ExtractText()}\" base {d.BaseID.RowId} todo#{d.ToDoNumberInvolved} param [{string.Join(",", d.ToDoParam)}] item {d.ItemsInvolved.RowId} \"{d.ItemsInvolved.ValueNullable?.Name.ExtractText()}\"x{d.ItemsInvolvedQty} drop {d.ItemDropRate} appear [{string.Join(",", d.NumOfAppearance)}]");
                }
            }
            foreach (var param in quest.QuestParams)
                if (param.ScriptInstruction.ExtractText() is { Length: > 0 } ins)
                    Console.Write($"{ins}={param.ScriptArg} ");
            Console.WriteLine();
        }
        return 0;
    }

    private static string Text(object? row)
    {
        if (row is null) return "";
        foreach (var p in row.GetType().GetProperties())
            if (p.GetValue(row) is { } v && v is Lumina.Text.ReadOnly.ReadOnlySeString se && se.ExtractText() is { Length: > 0 } s) return s;
        return "";
    }

    private static void Dump(string label, object row)
    {
        Console.WriteLine(label + ":");
        foreach (var p in row.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            object? v;
            try { v = p.GetValue(row); } catch { continue; }
            Console.WriteLine($"     {p.Name} = {Show(v)}");
        }
    }

    private static string Show(object? v)
    {
        if (v is null) return "null";
        var t = v.GetType();
        if (t.GetProperty("RowId") is { } rid && t.Name.StartsWith("RowRef", StringComparison.Ordinal)) return $"#{rid.GetValue(v)}";
        if (v is System.Collections.IEnumerable e and not string)
        {
            var items = new List<string>();
            foreach (var x in e) { items.Add(Show(x)); if (items.Count > 16) break; }
            return "[" + string.Join(", ", items) + "]";
        }
        if (t.GetMethod("ExtractText") is { } ext) return "\"" + ext.Invoke(v, null) + "\"";
        var props = t.GetProperties(BindingFlags.Public | BindingFlags.Instance);
        if (!t.IsPrimitive && props.Length is > 0 and < 12 && t.Namespace?.StartsWith("Lumina") == true)
            return "{" + string.Join(" ", props.Select(p => { try { return p.Name + ":" + Show(p.GetValue(v)); } catch { return p.Name + ":?"; } })) + "}";
        return v.ToString() ?? "";
    }
}
