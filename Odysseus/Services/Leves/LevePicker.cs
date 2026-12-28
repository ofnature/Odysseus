using System;
using System.Collections.Generic;
using System.Linq;
using Odysseus.Services.Deliveries;

namespace Odysseus.Services.Leves;

/// <summary>What the picker is choosing for: one crafter, as it stands now.</summary>
/// <param name="ExpToNextLevel">0 when unknown; the pick is then for a single run.</param>
/// <param name="Allowances">What may be spent — the allowances in hand less the reserve.</param>
/// <param name="HighQuality">The items will be handed in high quality, which pays double.</param>
/// <param name="ForGil">The class is past levelling: choose by gil, not experience.</param>
public sealed record LevePickRequest(uint ClassJobId, int CraftType, int Level, long ExpToNextLevel, int Allowances, bool HighQuality,
    bool ForGil = false);

/// <summary>The leve to run next and how many times.</summary>
/// <param name="Recipes">One recipe per item the leve asks for, in the leve's item order.</param>
/// <param name="Runs">How many times to take it before choosing again.</param>
/// <param name="ExpPerRun">Experience for one run, every hand-in counted.</param>
/// <param name="GilPerRun">Gil for one run, every hand-in counted.</param>
public sealed record LevePick(CraftLeveInfo Leve, IReadOnlyList<RecipeOption> Recipes, int Runs, long ExpPerRun, long GilPerRun)
{
    public int AllowancesSpent => Runs * Leve.AllowanceCost;
    public long ExpPerAllowance => ExpPerRun / Leve.AllowanceCost;
    public long GilPerAllowance => GilPerRun / Leve.AllowanceCost;
}

/// <summary>A pick, or why there is none.</summary>
/// <param name="LockedBetter">A leve that would have been chosen over the pick were its levemete unlocked.</param>
public sealed record LevePickResult(LevePick? Pick, string Reason, CraftLeveInfo? LockedBetter);

/// <summary>The gathering leve to run next, or why there is none.</summary>
public sealed record GatherLevePickResult(GatherLeveInfo? Leve, string Reason);

/// <summary>
/// Chooses the crafting leve that levels a class fastest for the allowances it costs.
///
/// <para>
/// A leve can be taken when it is for the class, at or under its level, given out by a levemete
/// that is unlocked, affordable, and every item it asks for has a recipe the class can make at its
/// level. Among those the most experience per allowance wins — every hand-in counted, doubled for
/// high quality; ties go to the leve that needs fewer items made, then to one whose client stands
/// in the levemete's own zone.
/// </para>
///
/// <para>
/// The number of runs never reaches past the next level-up: a level gained can open a better leve,
/// so the choice is made again there (the delivery runner stops at a rank-up for the same reason).
/// </para>
///
/// <para>
/// A class past levelling (<see cref="LevePickRequest.ForGil"/>) is chosen for by gil per allowance
/// instead, a few runs at a time: there is no level-up to stop at, and every item is made up front.
/// </para>
///
/// <para>
/// Not known from the sheets and still to be seen in game: that a leve's reward is paid per
/// hand-in, and that high quality doubles it. Both only move the ordering.
/// </para>
/// </summary>
public static class LevePicker
{
    /// <summary>The most runs planned at once for gil, so the items made ahead still fit the bags.</summary>
    internal const int GilRuns = 5;

    public static LevePickResult Pick(LevePickRequest request, IEnumerable<CraftLeveInfo> leves,
        Func<Levemete, bool> unlocked, IRecipeLookup recipes)
    {
        var all = leves as IReadOnlyCollection<CraftLeveInfo> ?? leves.ToList();
        var forClass = all.Where(l => l.ClassJobId == request.ClassJobId && l.Level <= request.Level && l.Levemete is not null).ToList();
        if (forClass.Count == 0)
            return new LevePickResult(null, $"No crafting leve for this class at level {request.Level}.", null);

        var makeable = new List<(CraftLeveInfo Leve, IReadOnlyList<RecipeOption> Recipes)>();
        foreach (var leve in forClass)
            if (RecipesFor(leve, request.Level, recipes) is { } found)
                makeable.Add((leve, found));
        if (makeable.Count == 0)
            return new LevePickResult(null, $"No level {request.Level} leve whose items this class has a recipe for.", null);

        var ranked = makeable
            .OrderByDescending(m => (request.ForGil ? GilPerRun(m.Leve, request.HighQuality) : ExpPerRun(m.Leve, request.HighQuality)) / m.Leve.AllowanceCost)
            .ThenBy(m => m.Leve.CraftsPerRun)
            .ThenBy(m => m.Leve.Client.TerritoryId == m.Leve.Levemete!.TerritoryId ? 0 : 1)
            .ThenBy(m => m.Leve.LeveId)
            .ToList();

        var open = ranked.Where(m => unlocked(m.Leve.Levemete!)).ToList();
        if (open.Count == 0)
        {
            var names = string.Join(", ", ranked.Select(m => m.Leve.Levemete!.Name).Distinct().Take(3));
            // Some locked levemetes never open (another starting city's): say where the class can go next.
            var later = all.Where(l => l.ClassJobId == request.ClassJobId && l.Level > request.Level && l.Levemete is { } m && unlocked(m)).ToList();
            var next = later.Count == 0 ? string.Empty
                : $" The next open ones are at level {later.Min(l => l.Level)} ({string.Join(", ", later.Where(l => l.Level == later.Min(x => x.Level)).Select(l => l.Levemete!.Name).Distinct())}).";
            return new LevePickResult(null, $"Every leve for this class is behind a locked levemete — unlock {names}.{next}", ranked[0].Leve);
        }

        var affordable = open.Where(m => m.Leve.AllowanceCost <= request.Allowances).ToList();
        if (affordable.Count == 0)
            return new LevePickResult(null,
                $"{request.Allowances} allowance(s) to spend; the cheapest leve costs {open.Min(m => m.Leve.AllowanceCost)}.", null);

        var (best, bestRecipes) = affordable[0];
        var perRun = ExpPerRun(best, request.HighQuality);
        var byAllowance = request.Allowances / best.AllowanceCost;
        var toLevel = request.ForGil ? GilRuns
            : request.ExpToNextLevel > 0 && perRun > 0
            ? (int)Math.Min(int.MaxValue, (request.ExpToNextLevel + perRun - 1) / perRun)
            : 1;
        var runs = Math.Max(1, Math.Min(byAllowance, toLevel));

        // Only a locked leve that beats the pick is worth mentioning.
        var top = ranked[0].Leve;
        var lockedBetter = !unlocked(top.Levemete!) ? top : null;
        return new LevePickResult(new LevePick(best, bestRecipes, runs, perRun, GilPerRun(best, request.HighQuality)), string.Empty, lockedBetter);
    }

    /// <summary>Experience for one run of the leve: every hand-in, doubled when handed in high quality.</summary>
    public static long ExpPerRun(CraftLeveInfo leve, bool highQuality)
        => (long)leve.Exp * leve.HandIns * (highQuality ? 2 : 1);

    /// <summary>Gil for one run of the leve, counted the same way.</summary>
    public static long GilPerRun(CraftLeveInfo leve, bool highQuality)
        => (long)leve.Gil * leve.HandIns * (highQuality ? 2 : 1);

    /// <summary>One recipe per item the leve asks for, as its class can make them at this level; null when one has none.</summary>
    public static IReadOnlyList<RecipeOption>? RecipesFor(CraftLeveInfo leve, int level, IRecipeLookup recipes)
    {
        var found = new List<RecipeOption>(leve.Items.Count);
        foreach (var item in leve.Items)
        {
            var recipe = recipes.OptionsFor(item.ItemId)
                .FirstOrDefault(o => o.CraftType == leve.CraftType && o.Level <= level);
            if (recipe is null) return null;
            found.Add(recipe);
        }
        return found;
    }

    /// <summary>
    /// A Fisher's leve: the best paid for each allowance, as a crafter's, whose fish can be caught now.
    /// One run at a time; it is taken before it is fished for.
    /// </summary>
    /// <param name="whyNot">Why a leve's fish cannot be caught now; empty when they can. Asked best leve first, until one can.</param>
    public static LevePickResult PickFish(int level, int allowances, bool forGil, IEnumerable<CraftLeveInfo> leves,
        Func<Levemete, bool> unlocked, Func<CraftLeveInfo, string> whyNot)
    {
        var known = leves.Where(l => l.Fished && l.Level <= level && l.Levemete is not null).ToList();
        if (known.Count == 0)
            return new LevePickResult(null, $"No fishing leve to take at level {level} or below.", null);
        var open = known.Where(l => unlocked(l.Levemete!)).ToList();
        if (open.Count == 0)
        {
            var names = string.Join(", ", known.OrderByDescending(l => l.Level).Select(l => l.Levemete!.Name).Distinct().Take(3));
            return new LevePickResult(null, $"Every leve for this class is behind a locked levemete — unlock {names}.", null);
        }
        var affordable = open.Where(l => l.AllowanceCost <= allowances).ToList();
        if (affordable.Count == 0)
            return new LevePickResult(null, $"{allowances} allowance(s) to spend; the cheapest leve costs {open.Min(l => l.AllowanceCost)}.", null);

        string? refusal = null;
        foreach (var leve in affordable
                     .OrderByDescending(l => (forGil ? GilPerRun(l, false) : ExpPerRun(l, false)) / l.AllowanceCost)
                     .ThenBy(l => l.CraftsPerRun).ThenBy(l => l.LeveId))
        {
            var why = whyNot(leve);
            if (why.Length == 0)
                return new LevePickResult(new LevePick(leve, [], 1, ExpPerRun(leve, false), GilPerRun(leve, false)), string.Empty, null);
            refusal ??= $"{leve.Name}: {why}";
        }
        return new LevePickResult(null, $"No fishing leve whose fish can be caught now — {refusal}.", null);
    }

    /// <summary>
    /// A Miner's or Botanist's leve: the highest-level one the class can take from a levemete that is
    /// open to it. The sheets give gathering leves no experience — the game reckons it from the
    /// level — so the highest pays best. At one level, a leve that only counts items (rule 2) comes
    /// first, its nodes coming back until there are enough; then one that only counts places (1); one
    /// that wants its items out of a set number of places (3) can run out of places first.
    /// </summary>
    public static GatherLevePickResult PickGather(uint classJobId, int level, IEnumerable<GatherLeveInfo> leves, Func<Levemete, bool> unlocked)
    {
        var forClass = leves.Where(l => l.ClassJobId == classJobId && l.Level <= level && l.Levemete is not null).ToList();
        if (forClass.Count == 0)
            return new GatherLevePickResult(null, $"No gathering leve at level {level} or below.");
        var open = forClass.Where(l => unlocked(l.Levemete!)).ToList();
        if (open.Count == 0)
        {
            var names = string.Join(", ", forClass.OrderByDescending(l => l.Level).Select(l => l.Levemete!.Name).Distinct().Take(3));
            return new GatherLevePickResult(null, $"Every leve for this class is behind a locked levemete — unlock {names}.");
        }
        var best = open
            .OrderByDescending(l => l.Level)
            .ThenBy(l => l.Rule switch { 2 => 0, 1 => 1, _ => 2 })
            .ThenBy(l => l.LeveId)
            .First();
        return new GatherLevePickResult(best, string.Empty);
    }
}
