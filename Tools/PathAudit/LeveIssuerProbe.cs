// LeveIssuerProbe — the columns that might say which levemete gives a crafting leve.
//
//   dotnet run --project Tools/PathAudit -- --leveissuer GSM 15

using Lumina;
using Lumina.Excel.Sheets;

internal static class LeveIssuerProbe
{
    public static int Run(GameData game, string[] argv)
    {
        var rest = argv.Where(a => !a.StartsWith("--")).ToList();
        var cls = rest.ElementAtOrDefault(0) ?? "GSM";
        var level = rest.Count > 1 ? int.Parse(rest[1]) : 15;
        var craft = game.GetExcelSheet<CraftLeve>()!;
        var residents = game.GetExcelSheet<ENpcResident>()!;
        foreach (var leve in game.GetExcelSheet<Leve>()!)
        {
            if (leve.ClassJobCategory.ValueNullable?.Name.ExtractText() != cls || leve.ClassJobLevel != level) continue;
            if (craft.GetRowOrDefault(leve.DataId.RowId) is null) continue;
            var at = leve.LevelLevemete.ValueNullable;
            Console.WriteLine($"{leve.RowId,5} {leve.Name.ExtractText(),-28} town {leve.Town.RowId} issued {leve.PlaceNameIssued.ValueNullable?.Name.ExtractText(),-14} start {leve.PlaceNameStart.ValueNullable?.Name.ExtractText(),-14} zone {leve.PlaceNameStartZone.ValueNullable?.Name.ExtractText(),-18} iconIssuer {leve.IconIssuer} client {residents.GetRowOrDefault(at?.Object.RowId ?? 0)?.Singular.ExtractText()} @{at?.Territory.RowId} vfx {leve.LeveVfx.RowId}/{leve.LeveVfxFrame.RowId} genre {leve.JournalGenre.RowId} u1 {leve.Unknown1} u2 {leve.Unknown2} reward {leve.LeveRewardItem.RowId}");
        }
        return 0;
    }
}
