using System.Collections.Generic;
using System.Numerics;

namespace Odysseus.Services.Leves;

/// <summary>
/// A battle leve, as a quest asks for it: the trial leve every A Realm Reborn levemete unlock quest
/// has the character complete ("Leves of Bentbranch" → Too Close to Home).
/// </summary>
/// <param name="Rule">The <c>BattleLeveRule</c> row — what kind of leve it is (see <see cref="RuleName"/>).</param>
/// <param name="TerritoryId">Where the leve starts: <c>Leve.LevelStart</c>, where Initiate is pressed.</param>
/// <param name="LevemeteDataId">Who gives the leve out (<c>Leve.LevelLevemete</c>), 0 when the sheet names nobody.</param>
/// <param name="EscortBaseId">
/// A Guide leve's charge — the first of its <c>BattleLeve</c> entries (the orphaned sylph of The
/// Transporter, BNpcBase 499) — beckoned along to the map's destination. 0 for other leves.
/// </param>
/// <param name="LeveObject">
/// The object the leve is worked at — the <c>BattleLeve</c> entry with an object and no enemy name:
/// a Hunt leve's bait spot (2000610 on Appetite for Abduction and Saving Bessy), where the bait laid
/// lures the target out; a Search leve's stash (2001103 on Where the Fur's At), searched for the
/// leve's items.
/// </param>
/// <param name="HuntItemId">The bait the leve's enemies drop (Pelican Meat), a key item.</param>
/// <param name="HuntItemCount">How many of it the bait spot takes.</param>
/// <param name="Gather">
/// A Miner's or Botanist's leve: what is gathered, from which nodes. Its <paramref name="Rule"/> is
/// then the gathering leve's own (1–4), not a battle leve's. Null for a battle leve.
/// </param>
public sealed record BattleLeveInfo(ushort LeveId, string Name, int Rule, uint TerritoryId, Vector3 Start,
    uint LevemeteDataId = 0, uint LevemeteTerritoryId = 0, Vector3 LevemetePosition = default, uint EscortBaseId = 0,
    uint LeveObject = 0, uint HuntItemId = 0, int HuntItemCount = 0, LeveGather? Gather = null)
{
    public string RuleName => Gather is not null ? "gathering" : Rule switch
    {
        1 => "Sweep",
        2 => "Drop",
        3 => "Pursuit",
        5 => "Conciliate",
        6 => "Search",
        7 => "Detect",
        8 => "Round",
        9 => "Guide",
        10 => "Orb",
        11 => "Hunt",
        _ => $"rule {Rule}",
    };

    /// <summary>
    /// The leve is won by killing what the game marks. Guide, Hunt and Search leves are run too
    /// (<see cref="IsEscort"/>, <see cref="IsHunt"/>, <see cref="IsSearch"/>); the rest need more than
    /// a fight — an item used on a weakened target (Conciliate), a true form revealed (Detect) — and
    /// stay with the player.
    /// </summary>
    public bool KillOnly => Gather is null && Rule is 1 or 2 or 3 or 8 or 10;

    /// <summary>A Guide leve: beckon its charge along to the destination the map marks.</summary>
    public bool IsEscort => Gather is null && Rule == 9 && EscortBaseId != 0;

    /// <summary>A Hunt leve: kill for the bait, lay it at the bait spot, kill what it lures out.</summary>
    public bool IsHunt => Gather is null && Rule == 11 && LeveObject != 0 && HuntItemId != 0;

    /// <summary>A Search leve: search the stashes, fight what turns up, until the items are found.</summary>
    public bool IsSearch => Gather is null && Rule == 6 && LeveObject != 0;

    /// <summary>The quest run can carry this leve out.</summary>
    public bool Runnable => KillOnly || IsEscort || IsHunt || IsSearch || Gather is not null;
}

/// <summary>
/// What a gathering leve has gathered. Its nodes stand only while the leve is under way, and the
/// sheets place none of them: they are found in view, and walked between at the leve's map circles.
/// </summary>
/// <param name="ClassJobId">Miner 16 or Botanist 17.</param>
/// <param name="ItemId">The leve's item — a key item (EventItem).</param>
/// <param name="Count">
/// How many the leve wants. 0 when it counts locations rather than items ("Gather items at all the
/// specified locations", "Survey target areas"): gathered until the leve is complete.
/// </param>
/// <param name="NodeIds">The leve's gathering points, every route's.</param>
public sealed record LeveGather(uint ClassJobId, uint ItemId, string ItemName, int Count, IReadOnlyList<uint> NodeIds);

/// <summary>A leve's entry in the journal (<c>QuestManager.LeveQuests</c>), read for the log.</summary>
public sealed record LeveJournalEntry(byte Sequence, ushort Flags);

/// <summary>What pressing Initiate in the journal came to.</summary>
public enum LeveInitiate
{
    /// <summary>The journal's detail window is not up.</summary>
    NoWindow,
    /// <summary>The window is up and the button greyed out — the character is not where the leve starts.</summary>
    Disabled,
    Pressed,
}
