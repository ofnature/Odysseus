using System.Numerics;
using Odysseus.Services.Deliveries;
using Odysseus.Services.Leves;

namespace Odysseus.Tests;

public class LevePickerTests
{
    private const uint Carpenter = 8;
    private const uint Blacksmith = 9;

    private static readonly Levemete City = new(1, "City levemete", 100, Vector3.Zero, 10, true);
    private static readonly Levemete Camp = new(2, "Camp levemete", 200, Vector3.Zero, 20, true);
    private static readonly LeveNpc CityClient = new(11, "City client", 100, Vector3.Zero);
    private static readonly LeveNpc CampClient = new(12, "Camp client", 200, Vector3.Zero);

    private sealed class Recipes : IRecipeLookup
    {
        private readonly Dictionary<uint, List<RecipeOption>> _options = new();

        public Recipes Add(uint itemId, int craftType, ushort level)
        {
            if (!_options.TryGetValue(itemId, out var list)) _options[itemId] = list = [];
            list.Add(new RecipeOption(itemId * 10, craftType, level));
            return this;
        }

        public IReadOnlyList<RecipeOption> OptionsFor(uint itemId) => _options.TryGetValue(itemId, out var list) ? list : [];
    }

    private static CraftLeveInfo Leve(ushort id, ushort level, uint exp, int handIns = 1, int cost = 1, uint item = 500,
        int count = 1, Levemete? levemete = null, LeveNpc? client = null, uint job = Carpenter)
        => new(id, $"Leve {id}", job, job == Carpenter ? 0 : 1, level, cost, exp, 100, handIns,
            [new LeveItem(item, $"Item {item}", count)], levemete ?? City, client ?? CityClient);

    /// <summary>Every item 500..509 is a level-1 Carpenter recipe unless a test says otherwise.</summary>
    private static Recipes Known()
    {
        var recipes = new Recipes();
        for (uint item = 500; item < 510; item++) recipes.Add(item, 0, 1);
        return recipes;
    }

    private static LevePickRequest Request(int level = 20, long expToNext = 0, int allowances = 10, bool hq = false, uint job = Carpenter)
        => new(job, job == Carpenter ? 0 : 1, level, expToNext, allowances, hq);

    private static LevePickResult Pick(LevePickRequest request, IEnumerable<CraftLeveInfo> leves,
        Func<Levemete, bool>? unlocked = null, IRecipeLookup? recipes = null)
        => LevePicker.Pick(request, leves, unlocked ?? (_ => true), recipes ?? Known());

    [Fact]
    public void The_most_experience_for_an_allowance_wins()
    {
        var result = Pick(Request(), [Leve(1, 20, 1000), Leve(2, 20, 1500), Leve(3, 15, 900)]);

        Assert.Equal(2, result.Pick!.Leve.LeveId);
    }

    [Fact]
    public void Every_hand_in_counts_so_a_triple_beats_a_richer_single()
    {
        var result = Pick(Request(), [Leve(1, 20, 1700), Leve(2, 20, 1300, handIns: 3)]);

        Assert.Equal(2, result.Pick!.Leve.LeveId);
        Assert.Equal(3900, result.Pick.ExpPerRun);
    }

    [Fact]
    public void A_large_leve_is_judged_by_what_each_of_its_ten_allowances_buys()
    {
        var result = Pick(Request(level: 50, allowances: 20), [Leve(1, 50, 100_000), Leve(2, 50, 775_000, cost: 10)]);

        Assert.Equal(1, result.Pick!.Leve.LeveId);
    }

    [Fact]
    public void A_leve_above_the_class_level_or_for_another_class_is_not_offered()
    {
        var result = Pick(Request(level: 19), [Leve(1, 20, 9000), Leve(2, 15, 500), Leve(3, 15, 9000, job: Blacksmith)]);

        Assert.Equal(2, result.Pick!.Leve.LeveId);
    }

    [Fact]
    public void A_leve_whose_item_the_class_cannot_make_yet_is_skipped()
    {
        var recipes = Known().Add(600, 0, 25).Add(601, 1, 1);
        var result = Pick(Request(level: 20),
            [Leve(1, 20, 9000, item: 600), Leve(2, 20, 8000, item: 601), Leve(3, 20, 100)], recipes: recipes);

        Assert.Equal(3, result.Pick!.Leve.LeveId);
    }

    [Fact]
    public void A_locked_levemete_is_passed_over_and_named_when_it_would_have_won()
    {
        var result = Pick(Request(), [Leve(1, 20, 5000, levemete: Camp), Leve(2, 20, 1000)], unlocked: l => l != Camp);

        Assert.Equal(2, result.Pick!.Leve.LeveId);
        Assert.Equal(1, result.LockedBetter!.LeveId);
    }

    [Fact]
    public void With_every_levemete_locked_there_is_no_pick_and_the_reason_names_who_to_unlock()
    {
        var result = Pick(Request(), [Leve(1, 20, 5000, levemete: Camp)], unlocked: _ => false);

        Assert.Null(result.Pick);
        Assert.Contains("Camp levemete", result.Reason);
    }

    [Fact]
    public void With_every_levemete_locked_the_reason_says_where_the_class_can_go_next()
    {
        // A leatherworker at 12 on an Ul'dah character: the Lv 10 leves are Gridania-only, Lv 15 is open.
        var result = Pick(Request(level: 12), [Leve(1, 10, 5000, levemete: Camp), Leve(2, 15, 5000), Leve(3, 20, 5000)],
            unlocked: l => l != Camp);

        Assert.Null(result.Pick);
        Assert.Contains("next open ones are at level 15 (City levemete)", result.Reason);
    }

    [Fact]
    public void Runs_stop_at_the_next_level_up()
    {
        var result = Pick(Request(expToNext: 2500, allowances: 50), [Leve(1, 20, 1000)]);

        Assert.Equal(3, result.Pick!.Runs);
    }

    [Fact]
    public void Runs_never_spend_more_allowances_than_were_given()
    {
        var result = Pick(Request(expToNext: 1_000_000, allowances: 4), [Leve(1, 20, 1000)]);

        Assert.Equal(4, result.Pick!.Runs);
        Assert.Equal(4, result.Pick.AllowancesSpent);
    }

    [Fact]
    public void A_leve_that_costs_more_than_is_left_is_not_taken()
    {
        var result = Pick(Request(level: 50, allowances: 5), [Leve(1, 50, 900_000, cost: 10)]);

        Assert.Null(result.Pick);
        Assert.Contains("costs 10", result.Reason);
    }

    [Fact]
    public void High_quality_doubles_what_a_run_is_worth()
    {
        var result = Pick(Request(expToNext: 4000, allowances: 50, hq: true), [Leve(1, 20, 1000)]);

        Assert.Equal(2000, result.Pick!.ExpPerRun);
        Assert.Equal(2, result.Pick.Runs);
    }

    [Fact]
    public void Equal_experience_goes_to_fewer_crafts_then_to_a_client_in_the_levemetes_zone()
    {
        var fewer = Pick(Request(), [Leve(1, 20, 1000, count: 3), Leve(2, 20, 1000, count: 1)]);
        var nearer = Pick(Request(), [Leve(1, 20, 1000, client: CampClient), Leve(2, 20, 1000)]);

        Assert.Equal(2, fewer.Pick!.Leve.LeveId);
        Assert.Equal(2, nearer.Pick!.Leve.LeveId);
    }

    [Fact]
    public void For_gil_the_best_paid_allowance_wins_a_few_runs_at_a_time()
    {
        var rich = Leve(1, 20, 100) with { Gil = 900 };
        var large = Leve(2, 20, 9000, cost: 10) with { Gil = 5000 };
        var triple = Leve(3, 20, 100, handIns: 3) with { Gil = 400 };
        var result = Pick(Request(allowances: 50) with { ForGil = true }, [rich, large, triple]);

        Assert.Equal(3, result.Pick!.Leve.LeveId);
        Assert.Equal(1200, result.Pick.GilPerAllowance);
        Assert.Equal(LevePicker.GilRuns, result.Pick.Runs);
    }

    [Fact]
    public void For_gil_no_more_is_spent_than_was_given()
    {
        var result = Pick(Request(allowances: 2) with { ForGil = true }, [Leve(1, 20, 1000)]);

        Assert.Equal(2, result.Pick!.Runs);
    }

    [Fact]
    public void With_the_experience_to_the_next_level_unknown_one_run_is_planned()
    {
        var result = Pick(Request(expToNext: 0, allowances: 50), [Leve(1, 20, 1000)]);

        Assert.Equal(1, result.Pick!.Runs);
    }
}
