using System;
using System.Collections.Generic;
using System.Numerics;
using Dalamud.Plugin.Services;
using Lumina.Data.Files;
using Lumina.Data.Parsing.Layer;
using Level = Lumina.Excel.Sheets.Level;
using TerritoryType = Lumina.Excel.Sheets.TerritoryType;

namespace Odysseus.Services.Gear;

/// <summary>
/// Where vendors stand, as Hephaestus works it out (its <c>VendorLocations</c>): the <c>Level</c>
/// sheet, then every zone's <c>planevent.lgb</c>, then a table of the NPCs neither places.
///
/// <para>
/// <b>Never read <c>planner.lgb</c> or <c>bg.lgb</c> here</b>, though the table's NPCs stand in the
/// first: Lumina's parser runs away with memory on some of those files (17 GB before it was killed),
/// and in the game that is a crashed client. The table was read once, outside the game.
/// </para>
/// </summary>
internal static class VendorPlaces
{
    /// <summary>Level.Type of an event NPC placement.</summary>
    private const byte ENpcLevelType = 8;

    private static readonly (uint Npc, uint Territory, float X, float Y, float Z)[] ReadOutOfProcess =
    {
        (1000996u, 128u, -28.13f, 42.47f, 196.7f), // Smydhaemr, Limsa Lominsa Upper Decks
        (1000999u, 128u, -29.47f, 42.5f, 197.95f), // Soemrwyb, Limsa Lominsa Upper Decks
        (1001016u, 128u, -42.66f, 40f, 119.93f), // Holasfhis, Limsa Lominsa Upper Decks
        (1002389u, 128u, 95.84f, 40.25f, 67.63f), // OIC quartermaster, Limsa Lominsa Upper Decks
        (1006005u, 128u, 5.37f, 44.5f, 155.24f), // Calamity salvager, Limsa Lominsa Upper Decks
        (1017614u, 128u, 2.85f, 44.5f, 153.54f), // recompense officer, Limsa Lominsa Upper Decks
        (1003252u, 129u, -139.54f, 18.17f, 32f), // Blue Lily, Limsa Lominsa Lower Decks
        (1003633u, 129u, -259.3f, 16.2f, 37.5f), // scrip exchange, Limsa Lominsa Lower Decks
        (1005422u, 129u, -397.63f, 3.1f, 81.01f), // merchant & mender, Limsa Lominsa Lower Decks
        (1000185u, 132u, -8.59f, -0.02f, -2.21f), // Tanie, New Gridania
        (1000392u, 132u, -17.72f, -3.25f, 43.35f), // Ferreol, New Gridania
        (1000215u, 133u, 155.35f, 15.67f, -70.24f), // Domitien, Old Gridania
        (1000217u, 133u, 170.31f, 15.67f, -73.17f), // Geraint, Old Gridania
        (1000232u, 133u, 164.75f, 16.13f, -133.68f), // Sasamero, Old Gridania
        (1000267u, 133u, 103.92f, 12.95f, -213.02f), // Leopold, Old Gridania
        (1000301u, 133u, -87.17f, 7f, -173.48f), // Littlejohn, Old Gridania
        (1000391u, 133u, 66.82f, 8f, -143.45f), // Osgyth, Old Gridania
        (1003077u, 133u, 145.85f, 13.65f, -106.75f), // scrip exchange, Old Gridania
        (1006004u, 133u, -61.22f, 6.89f, -141.31f), // Calamity salvager, Old Gridania
        (1008145u, 133u, -31.25f, 10.13f, -245.37f), // Jonathas, Old Gridania
        (1017613u, 133u, -58.77f, 6.8f, -142.11f), // recompense officer, Old Gridania
        (1000220u, 148u, 16.2f, -8.04f, -15.61f), // merchant & mender, Central Shroud
        (1000396u, 148u, 82.61f, -7.9f, -103.32f), // merchant & mender, Central Shroud
        (1000717u, 148u, 175.65f, -32f, 319.34f), // merchant & mender, Central Shroud
        (1000222u, 152u, -213.93f, 2.33f, 300.44f), // merchant & mender, East Shroud
        (1000535u, 152u, -579.38f, 12.56f, 104.34f), // merchant & mender, East Shroud
        (1000579u, 152u, 16.04f, -4.59f, 220.51f), // encampment clothier & tailor, East Shroud
        (1002371u, 152u, -480.9f, 8.03f, 201.94f), // merchant & mender, East Shroud
        (1000597u, 153u, -163.07f, 9.84f, -78.63f), // arms supplier & mender, South Shroud
        (1002374u, 153u, 204.4f, 9.74f, -65.73f), // arms supplier, South Shroud
        (1002375u, 153u, 203.77f, 9.72f, -64.55f), // traveling armorer, South Shroud
        (1000230u, 154u, 421.5f, -3.82f, -125.96f), // tool supplier & mender, North Shroud
        (1000234u, 154u, 423.7f, -3.82f, -122.06f), // hamlet smithy, North Shroud
        (1000244u, 154u, 423.18f, -3.82f, -119.95f), // hamlet armorer, North Shroud
        (1000718u, 154u, 332.23f, -5.55f, 332.48f), // merchant & mender, North Shroud
        (1002376u, 154u, 10.64f, -44.73f, 220.22f), // merchant & mender, North Shroud
        (1002377u, 154u, 11.09f, -44.73f, 221.58f), // encampment clothier, North Shroud
    };

    /// <summary>Every NPC's place. About 0.6 s of reading: for a background task.</summary>
    public static Dictionary<uint, (uint TerritoryId, Vector3 Position)> Read(IDataManager data)
    {
        var found = new Dictionary<uint, (uint, Vector3)>();
        foreach (var level in data.GetExcelSheet<Level>())
            if (level.Type == ENpcLevelType && level.Object.RowId != 0 && level.Territory.RowId != 0)
                found.TryAdd(level.Object.RowId, (level.Territory.RowId, new Vector3(level.X, level.Y, level.Z)));

        foreach (var territory in data.GetExcelSheet<TerritoryType>())
        {
            var bg = territory.Bg.ExtractText();
            var cut = bg.IndexOf("/level/", StringComparison.Ordinal);
            if (cut < 0 || data.GetFile<LgbFile>($"bg/{bg[..cut]}/level/planevent.lgb") is not { } layout)
                continue;
            foreach (var layer in layout.Layers)
                foreach (var placed in layer.InstanceObjects)
                    if (placed.AssetType == LayerEntryType.EventNPC && placed.Object is LayerCommon.ENPCInstanceObject npc)
                    {
                        var at = placed.Transform.Translation;
                        found.TryAdd(npc.ParentData.ParentData.BaseId, (territory.RowId, new Vector3(at.X, at.Y, at.Z)));
                    }
        }

        foreach (var (npc, territory, x, y, z) in ReadOutOfProcess)
            found.TryAdd(npc, (territory, new Vector3(x, y, z)));
        return found;
    }
}
