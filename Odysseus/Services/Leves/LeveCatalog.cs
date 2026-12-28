using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading.Tasks;
using Dalamud.Plugin.Services;
using Lumina.Excel.Sheets;

namespace Odysseus.Services.Leves;

/// <summary>An NPC and where the sheets put it.</summary>
public sealed record LeveNpc(uint NpcDataId, string Name, uint TerritoryId, Vector3 Position);

/// <summary>
/// An NPC who gives leves out.
/// </summary>
/// <param name="UnlockQuestId">The quest that opens this levemete's leves; 0 when the sheet names none.</param>
/// <param name="IsArr">Stands in an A Realm Reborn zone.</param>
/// <param name="TrialLeveName">
/// The battle leve the unlock quest has the character complete, or empty. Every A Realm Reborn
/// unlock quest has one. The quest run fights it when it is won by killing what it marks
/// (<see cref="BattleLeveInfo.KillOnly"/>); the others hold the run for the player.
/// </param>
/// <param name="Zone">The zone's name, for showing.</param>
public sealed record Levemete(uint NpcDataId, string Name, uint TerritoryId, Vector3 Position,
    ushort UnlockQuestId, bool IsArr, string TrialLeveName = "", string Zone = "");

public sealed record LeveItem(uint ItemId, string Name, int Count);

/// <summary>A crafter class as the leves know it.</summary>
/// <param name="CraftType">0..7 — CRP, BSM, ARM, GSM, LTW, WVR, ALC, CUL, as the Recipe sheet counts them.</param>
public sealed record LeveJob(uint ClassJobId, string Abbreviation, string Name, int CraftType);

/// <summary>What the levemete's list, the class change and the walk there need of a leve.</summary>
public interface ILeveTaken
{
    ushort LeveId { get; }
    string Name { get; }
    uint ClassJobId { get; }
    ushort Level { get; }
    Levemete? Levemete { get; }
}

/// <summary>
/// One Miner or Botanist leve: taken from its levemete, initiated where it starts, and gathered
/// at the nodes it raises. There is no client — it is complete where it is gathered.
/// </summary>
/// <param name="Rule">The <c>GatheringLeveRule</c> row (1 Search, 2 Procurance, 3 Search and Procurance, 4 Execution).</param>
public sealed record GatherLeveInfo(ushort LeveId, string Name, uint ClassJobId, ushort Level, int AllowanceCost, int Rule,
    Levemete? Levemete, uint TerritoryId, Vector3 Start, LeveGather Gather) : ILeveTaken
{
    /// <summary>As the step executor runs a leve.</summary>
    public BattleLeveInfo Run => new(LeveId, Name, Rule, TerritoryId, Start, Levemete?.NpcDataId ?? 0,
        Levemete?.TerritoryId ?? 0, Levemete?.Position ?? default, Gather: Gather);
}

/// <summary>
/// One crafting leve, or a Fisher's: that one too is items handed to a client.
/// </summary>
/// <param name="CraftType">As <see cref="LeveJob.CraftType"/>; -1 for a Fisher's.</param>
/// <param name="HandIns">How many times the items are handed over for the one allowance spent (the sheet's Repeats + 1).</param>
/// <param name="Items">What one hand-in takes.</param>
/// <param name="Levemete">Who gives it out; null when that could not be worked out, and the leve cannot be run.</param>
/// <param name="Client">Who takes the items.</param>
public sealed record CraftLeveInfo(ushort LeveId, string Name, uint ClassJobId, int CraftType, ushort Level,
    int AllowanceCost, uint Exp, uint Gil, int HandIns, IReadOnlyList<LeveItem> Items, Levemete? Levemete, LeveNpc Client,
    IReadOnlyList<Levemete>? OtherLevemetes = null) : ILeveTaken
{
    /// <summary>
    /// Who might give the leve out, likeliest first: <see cref="Levemete"/>, then
    /// <see cref="OtherLevemetes"/>. The sheets do not say — Bad to the Bone is "issued" at Camp
    /// Drybone and Poponagu, the levemete there, does not offer it — so the catalogue guesses, and
    /// what a levemete's list is seen to hold corrects the guess (<see cref="LeveCatalog.Learn"/>).
    /// </summary>
    public IEnumerable<Levemete> Candidates
        => Levemete is null ? OtherLevemetes ?? [] : new[] { Levemete }.Concat(OtherLevemetes ?? []);

    /// <summary>Items to make for one whole run of the leve, every hand-in counted.</summary>
    public int CraftsPerRun => Items.Sum(i => i.Count) * HandIns;

    /// <summary>A Fisher's leve: handed in like the crafters', its items caught.</summary>
    public bool Fished => ClassJobId == LeveCatalog.Fisher;
}

/// <summary>
/// The crafting leves, who gives them out and who takes the items, read from the sheets.
///
/// <para>
/// What the sheets say, measured with <c>Tools/PathAudit --leves</c> on 2026-12-14:
/// </para>
/// <list type="bullet">
/// <item>1,240 <c>CraftLeve</c> rows: 140 for each of the eight crafters and 120 for Fisher.
/// <c>Leve.DataId</c> names the <c>CraftLeve</c> row for all of them.</item>
/// <item><b><c>Leve.LevelLevemete</c> is the client, not the levemete</b>, on a crafting leve: it
/// places the NPC the items are handed to (Maisenta, Bango Zango, Fionnuala…). No NPC's data
/// carries a <c>CraftLeve</c> row.</item>
/// <item>A levemete is an NPC whose <c>ENpcBase</c> data carries a <c>GuildleveAssignment</c> row
/// (36 of them); the row's <c>Quest</c> columns name the quest that opens it.</item>
/// <item>Which leves a levemete offers is not a column. <c>Leve.PlaceNameIssued</c> is: the
/// levemete is whoever the battle and gathering leves issued at the same place name (1,040 of
/// 1,240). The other 200 are issued in the three starting cities, where no other leve is; there
/// it is the levemete standing in a town of the client's region (T'mokkri, Gontrant, Eustace).</item>
/// <item>Allowance cost is 1, or 10 for the 135 large leves; Repeats is 0, 2 or 5.</item>
/// <item>The A Realm Reborn levemetes wait on 16 quests ("Leves of Bentbranch" and the like, quest
/// levels 10 to 45, Disciples of War or Magic). The three level-10 ones each need their own city's
/// story quest; every later one needs any one of those three. <b>Each has the character complete a
/// named battle leve</b> ("Complete Tierney's trial guildleve") before it can be handed in. Their
/// recorded paths carry that as an Instruction step; the quest run fights the kill leves in its
/// place and holds on the rest until Skip is pressed.</item>
/// </list>
///
/// <para>
/// The NPC scan reads every <c>ENpcBase</c> row, so the catalogue is built on a background task
/// and is empty until <see cref="Loaded"/>.
/// </para>
/// </summary>
public sealed class LeveCatalog
{
    private sealed record Contents(IReadOnlyList<CraftLeveInfo> Leves, IReadOnlyList<Levemete> Levemetes, IReadOnlyList<LeveJob> Jobs,
        IReadOnlyList<GatherLeveInfo> GatherLeves, IReadOnlyList<LeveJob> GatherJobs);

    private static readonly Contents Nothing = new([], [], [], [], []);

    /// <summary>Miner and Botanist, the classes with gathering leves; and Fisher, whose leves are among the crafting ones.</summary>
    public const uint Miner = 16, Botanist = 17, Fisher = 18;

    private volatile Contents _contents = Nothing;
    private volatile bool _loaded;

    /// <summary>What each levemete's list was seen to offer, by levemete: every tab and level seen, added up.</summary>
    private readonly Dictionary<uint, HashSet<ushort>> _offers = new();
    private readonly object _offersLock = new();
    private volatile IReadOnlyList<CraftLeveInfo>? _resolved;

    /// <summary>Called after a levemete's offer is learned, with the levemete and everything it offers — to keep it.</summary>
    public Action<uint, IReadOnlyCollection<ushort>>? Learned { get; set; }

    public LeveCatalog(IDataManager data, IReadOnlyDictionary<uint, List<ushort>>? offers = null)
    {
        Seed(offers);
        Task.Run(() =>
        {
            try
            {
                _contents = Read(data);
            }
            catch (Exception ex)
            {
                Failure = $"Leve catalogue failed to load: {ex.GetType().Name}: {ex.Message}";
            }
            finally
            {
                _loaded = true;
            }
        });
    }

    /// <summary>Test constructor.</summary>
    public LeveCatalog(IEnumerable<CraftLeveInfo> leves, IEnumerable<Levemete> levemetes, IEnumerable<LeveJob> jobs,
        IEnumerable<GatherLeveInfo>? gatherLeves = null, IEnumerable<LeveJob>? gatherJobs = null)
    {
        _contents = new Contents(leves.ToList(), levemetes.ToList(), jobs.ToList(), (gatherLeves ?? []).ToList(), (gatherJobs ?? []).ToList());
        _loaded = true;
    }

    private void Seed(IReadOnlyDictionary<uint, List<ushort>>? offers)
    {
        if (offers is null) return;
        lock (_offersLock)
            foreach (var (levemete, leves) in offers)
                _offers[levemete] = [.. leves];
    }

    /// <summary>
    /// A levemete's list, as seen. It holds one class's tab at a time (Eustace's Goldsmith tab: fifteen
    /// leves, three to a level), so what is seen is added to what was seen before. A crafting leve it
    /// holds is its; one it does not, at a class and level its list shows, is someone else's, and goes
    /// to the next likeliest levemete. True when this added something.
    /// </summary>
    public bool Learn(uint levemete, IReadOnlyCollection<ushort> offered)
    {
        if (offered.Count == 0) return false;
        HashSet<ushort> now;
        lock (_offersLock)
        {
            if (!_offers.TryGetValue(levemete, out var known))
                _offers[levemete] = known = [];
            if (offered.All(known.Contains)) return false;
            known.UnionWith(offered);
            now = [.. known];
        }
        _resolved = null;
        Learned?.Invoke(levemete, now);
        return true;
    }

    /// <summary>Who gives the leve out, by what the levemetes' lists were seen to hold, else the likeliest guess not ruled out.</summary>
    private Levemete? Resolve(CraftLeveInfo leve, IReadOnlyList<CraftLeveInfo> all, IReadOnlyDictionary<uint, Levemete> levemetes,
        Dictionary<uint, HashSet<ushort>> offers)
    {
        foreach (var (npc, leves) in offers)
            if (leves.Contains(leve.LeveId)
                && (levemetes.GetValueOrDefault(npc) ?? leve.Candidates.FirstOrDefault(c => c.NpcDataId == npc)) is { } seen)
                return seen;
        // Ruled out: a levemete whose list showed this class at this level, without this leve.
        bool RuledOut(Levemete candidate)
            => offers.TryGetValue(candidate.NpcDataId, out var leves)
               && all.Any(l => l.ClassJobId == leve.ClassJobId && l.Level == leve.Level && leves.Contains(l.LeveId));
        return leve.Candidates.FirstOrDefault(c => !RuledOut(c));
    }

    public bool Loaded => _loaded;

    /// <summary>Why the catalogue is empty although loaded, or empty.</summary>
    public string Failure { get; private set; } = string.Empty;

    /// <summary>Every crafting and Fisher leve, its <see cref="CraftLeveInfo.Levemete"/> the one it is known or guessed to come from — null when every guess is ruled out.</summary>
    public IReadOnlyList<CraftLeveInfo> Leves
    {
        get
        {
            if (_resolved is { } resolved) return resolved;
            var contents = _contents;
            var levemetes = contents.Levemetes.ToDictionary(l => l.NpcDataId);
            Dictionary<uint, HashSet<ushort>> offers;
            lock (_offersLock)
                offers = _offers.ToDictionary(kv => kv.Key, kv => kv.Value);
            if (offers.Count == 0) return contents.Leves;
            var list = contents.Leves
                .Select(l => Resolve(l, contents.Leves, levemetes, offers) is var at && at == l.Levemete ? l : l with { Levemete = at })
                .ToList();
            if (_loaded) _resolved = list;
            return list;
        }
    }

    /// <summary>Every levemete the sheets place, A Realm Reborn first.</summary>
    public IReadOnlyList<Levemete> Levemetes => _contents.Levemetes;

    /// <summary>The eight crafters, in craft-type order.</summary>
    public IReadOnlyList<LeveJob> Jobs => _contents.Jobs;

    /// <summary>Every Miner and Botanist leve with a levemete and something to gather.</summary>
    public IReadOnlyList<GatherLeveInfo> GatherLeves => _contents.GatherLeves;

    /// <summary>Miner, Botanist, Fisher.</summary>
    public IReadOnlyList<LeveJob> GatherJobs => _contents.GatherJobs;

    public IEnumerable<CraftLeveInfo> ForJob(uint classJobId) => Leves.Where(l => l.ClassJobId == classJobId);

    /// <summary>The levemetes that give out at least one crafting leve.</summary>
    public IEnumerable<Levemete> CraftLevemetes
        => Leves.Where(l => l.Levemete is not null).Select(l => l.Levemete!).Distinct();

    private static Contents Read(IDataManager data)
    {
        var territories = data.GetExcelSheet<TerritoryType>();
        var residents = data.GetExcelSheet<ENpcResident>();
        var leveSheet = data.GetExcelSheet<Leve>();
        var questSheet = data.GetExcelSheet<Lumina.Excel.Sheets.Quest>();

        string NpcName(uint id)
        {
            var name = residents.GetRowOrDefault(id)?.Singular.ExtractText() ?? string.Empty;
            return name.Length == 0 ? $"NPC {id}" : char.ToUpperInvariant(name[0]) + name[1..];
        }

        // The crafters, by the abbreviation the leve's class category is named with. Both names
        // come from the client's own language, so they match in any of them.
        var jobs = new Dictionary<string, LeveJob>(StringComparer.Ordinal);
        var gatherJobs = new Dictionary<string, LeveJob>(StringComparer.Ordinal);
        foreach (var job in data.GetExcelSheet<ClassJob>())
        {
            if (job.RowId is Miner or Botanist or Fisher && job.Abbreviation.ExtractText() is { Length: > 0 } gatherer)
            {
                var gathererName = job.Name.ExtractText();
                gatherJobs[gatherer] = new LeveJob(job.RowId, gatherer,
                    gathererName.Length == 0 ? gatherer : char.ToUpperInvariant(gathererName[0]) + gathererName[1..], -1);
                continue;
            }
            // The index alone does not tell: the gatherers count from 0 too.
            if (job.RowId is < 8 or > 15) continue;
            var abbreviation = job.Abbreviation.ExtractText();
            var name = job.Name.ExtractText();
            if (abbreviation.Length == 0) continue;
            jobs[abbreviation] = new LeveJob(job.RowId, abbreviation,
                name.Length == 0 ? abbreviation : char.ToUpperInvariant(name[0]) + name[1..], job.DohDolJobIndex);
        }

        // Levemetes: whoever carries a leve assignment, and the quest that assignment waits on.
        var gateOfAssignment = new Dictionary<uint, ushort>();
        foreach (var assignment in data.GetExcelSheet<GuildleveAssignment>())
        {
            var quest = assignment.Quest.Select(q => q.RowId).FirstOrDefault(id => id > Quest.QuestCatalog.RowIdBase);
            gateOfAssignment[assignment.RowId] = quest == 0 ? (ushort)0 : (ushort)(quest - Quest.QuestCatalog.RowIdBase);
        }
        var gateOfNpc = new Dictionary<uint, ushort>();
        foreach (var npc in data.GetExcelSheet<ENpcBase>())
        {
            foreach (var entry in npc.ENpcData)
            {
                if (entry.RowId == 0 || !gateOfAssignment.TryGetValue(entry.RowId, out var gate)) continue;
                gateOfNpc[npc.RowId] = gate;
                break;
            }
        }

        var trialLeve = new Dictionary<ushort, string>();
        string TrialOf(ushort questId)
        {
            if (questId == 0) return string.Empty;
            if (trialLeve.TryGetValue(questId, out var known)) return known;
            var name = string.Empty;
            if (questSheet.GetRowOrDefault(Quest.QuestCatalog.RowIdBase + questId) is { } quest)
                foreach (var param in quest.QuestParams)
                    if (param.ScriptInstruction.ExtractText() == "LEVE" && leveSheet.GetRowOrDefault(param.ScriptArg) is { } leve)
                    {
                        name = leve.Name.ExtractText();
                        break;
                    }
            return trialLeve[questId] = name;
        }

        bool IsArr(uint territory) => territories.GetRowOrDefault(territory)?.ExVersion.RowId == 0;

        var levemetes = new Dictionary<uint, Levemete>();
        void Place(uint npc, uint territory, Vector3 position)
        {
            if (levemetes.ContainsKey(npc) || territory == 0 || !gateOfNpc.TryGetValue(npc, out var gate)) return;
            levemetes[npc] = new Levemete(npc, NpcName(npc), territory, position, gate, IsArr(territory), TrialOf(gate),
                territories.GetRowOrDefault(territory)?.PlaceName.ValueNullable?.Name.ExtractText() ?? string.Empty);
        }

        // Battle and gathering leves place their levemete themselves, and say where they are issued.
        // Grand Company leves are left out: their officers stand at the same places and give out no
        // crafting leve.
        var craftRows = data.GetExcelSheet<CraftLeve>().Select(c => c.RowId).ToHashSet();
        var companyRows = data.GetExcelSheet<CompanyLeve>().Select(c => c.RowId).ToHashSet();
        var issuersAt = new Dictionary<uint, SortedSet<uint>>();
        foreach (var leve in leveSheet)
        {
            if (craftRows.Contains(leve.DataId.RowId) || companyRows.Contains(leve.DataId.RowId)) continue;
            if (leve.LevelLevemete.ValueNullable is not { } at || !gateOfNpc.ContainsKey(at.Object.RowId)) continue;
            Place(at.Object.RowId, at.Territory.RowId, new Vector3(at.X, at.Y, at.Z));
            if (leve.PlaceNameIssued.RowId == 0 || !levemetes.ContainsKey(at.Object.RowId)) continue;
            if (!issuersAt.TryGetValue(leve.PlaceNameIssued.RowId, out var set))
                issuersAt[leve.PlaceNameIssued.RowId] = set = [];
            set.Add(at.Object.RowId);
        }

        // The city levemetes give out no such leve; the quest each of them starts places them.
        foreach (var (npc, gate) in gateOfNpc)
        {
            if (levemetes.ContainsKey(npc) || gate == 0) continue;
            if (questSheet.GetRowOrDefault(Quest.QuestCatalog.RowIdBase + gate) is { } quest
                && quest.IssuerStart.RowId == npc && quest.IssuerLocation.ValueNullable is { } at)
                Place(npc, at.Territory.RowId, new Vector3(at.X, at.Y, at.Z));
        }

        // Likeliest first: whoever gives battle and gathering leves where it is "issued", then the
        // region's city levemetes, then the region's others. The sheets name none for certain.
        List<Levemete> IssuersOf(Leve leve, uint clientTerritory)
        {
            var found = new List<Levemete>();
            if (issuersAt.TryGetValue(leve.PlaceNameIssued.RowId, out var set))
                found.AddRange(set.Select(id => levemetes[id]));
            var region = territories.GetRowOrDefault(clientTerritory)?.PlaceNameRegion.RowId ?? 0;
            if (region != 0)
                found.AddRange(levemetes.Values
                    .Where(l => territories.GetRowOrDefault(l.TerritoryId)?.PlaceNameRegion.RowId == region)
                    .OrderBy(l => territories.GetRowOrDefault(l.TerritoryId)!.Value.TerritoryIntendedUse.RowId == 0 ? 0 : 1)
                    .ThenBy(l => l.NpcDataId));
            return found.Distinct().ToList();
        }

        var leves = new List<CraftLeveInfo>();
        foreach (var craft in data.GetExcelSheet<CraftLeve>())
        {
            if (craft.Leve.ValueNullable is not { } leve) continue;
            var name = leve.Name.ExtractText();
            if (name.Length == 0) continue;
            // Fisher leves share the sheet; anything not one crafter's or a Fisher's is skipped.
            var category = leve.ClassJobCategory.ValueNullable?.Name.ExtractText() ?? string.Empty;
            if (!jobs.TryGetValue(category, out var job) && !gatherJobs.TryGetValue(category, out job)) continue;
            if (leve.LevelLevemete.ValueNullable is not { } clientAt || clientAt.Object.RowId == 0) continue;

            var items = new List<LeveItem>();
            for (var i = 0; i < craft.Item.Count && i < craft.ItemCount.Count; i++)
            {
                if (craft.Item[i].RowId == 0 || craft.ItemCount[i] == 0) continue;
                items.Add(new LeveItem(craft.Item[i].RowId,
                    craft.Item[i].ValueNullable?.Name.ExtractText() ?? $"item {craft.Item[i].RowId}", craft.ItemCount[i]));
            }
            if (items.Count == 0) continue;

            var client = new LeveNpc(clientAt.Object.RowId, NpcName(clientAt.Object.RowId), clientAt.Territory.RowId,
                new Vector3(clientAt.X, clientAt.Y, clientAt.Z));
            var issuers = IssuersOf(leve, client.TerritoryId);
            leves.Add(new CraftLeveInfo((ushort)leve.RowId, name, job.ClassJobId, job.CraftType, leve.ClassJobLevel,
                Math.Max(1, (int)leve.AllowanceCost), leve.ExpReward, leve.GilReward, craft.Repeats + 1, items,
                issuers.FirstOrDefault(), client, issuers.Skip(1).ToList()));
        }

        // Gathering leves: the item the leve counts, or — where it counts locations — what its nodes give.
        var gatheringLeves = data.GetExcelSheet<GatheringLeve>();
        var eventItems = data.GetExcelSheet<EventItem>();
        var gatherLeves = new List<GatherLeveInfo>();
        foreach (var leve in leveSheet)
        {
            if (gatheringLeves.GetRowOrDefault(leve.DataId.RowId) is not { } gathering) continue;
            if (!gatherJobs.TryGetValue(leve.ClassJobCategory.ValueNullable?.Name.ExtractText() ?? string.Empty, out var job)) continue;
            var name = leve.Name.ExtractText();
            if (name.Length == 0 || leve.LevelStart.ValueNullable is not { } start || start.Territory.RowId == 0) continue;
            if (leve.LevelLevemete.ValueNullable is not { } at || !levemetes.TryGetValue(at.Object.RowId, out var levemete)) continue;

            var nodes = new List<uint>();
            uint nodeItem = 0;
            foreach (var route in gathering.Route)
            {
                if (route.ValueNullable is not { } r) continue;
                foreach (var point in r.GatheringPoint)
                {
                    if (point.RowId == 0 || nodes.Contains(point.RowId)) continue;
                    nodes.Add(point.RowId);
                    if (nodeItem == 0 && point.ValueNullable?.GatheringPointBase.ValueNullable is { } pointBase)
                        nodeItem = pointBase.Item.Select(i => i.RowId == 0 ? 0 : data.GetExcelSheet<GatheringItem>().GetRowOrDefault(i.RowId)?.Item.RowId ?? 0)
                            .FirstOrDefault(i => i != 0);
                }
            }
            if (nodes.Count == 0) continue;

            uint item = 0;
            var count = 0;
            for (var i = 0; i < gathering.RequiredItem.Count && i < gathering.RequiredItemQuantity.Count; i++)
                if (gathering.RequiredItem[i].RowId != 0 && gathering.RequiredItemQuantity[i] > 0)
                {
                    item = gathering.RequiredItem[i].RowId;
                    count = gathering.RequiredItemQuantity[i];
                    break;
                }
            if (item == 0) item = nodeItem;
            if (item == 0) continue;

            var itemName = eventItems.GetRowOrDefault(item)?.Name.ExtractText() is { Length: > 0 } n ? n : $"item {item}";
            gatherLeves.Add(new GatherLeveInfo((ushort)leve.RowId, name, job.ClassJobId, leve.ClassJobLevel,
                Math.Max(1, (int)leve.AllowanceCost), (int)gathering.Rule.RowId, levemete, start.Territory.RowId,
                new Vector3(start.X, start.Y, start.Z), new LeveGather(job.ClassJobId, item, itemName, count, nodes)));
        }

        return new Contents(
            leves,
            levemetes.Values.OrderBy(l => l.IsArr ? 0 : 1).ThenBy(l => l.NpcDataId).ToList(),
            jobs.Values.OrderBy(j => j.CraftType).ToList(),
            gatherLeves,
            gatherJobs.Values.OrderBy(j => j.ClassJobId).ToList());
    }
}
