using System;
using System.Collections.Generic;
using System.Linq;
using Odysseus.Services.Deliveries;

namespace Odysseus.Services.Leves;

/// <summary>Hunts monsters for what they drop: Orion, asked over IPC.</summary>
public interface IHunter
{
    string Name { get; }

    /// <summary>Loaded, and new enough to take a request.</summary>
    bool Available { get; }

    /// <summary>A monster is known to drop the item.</summary>
    bool IsDrop(uint itemId);

    /// <summary>Why this character cannot hunt it now; empty when it can.</summary>
    string WhyNot(uint itemId);

    /// <summary>Hunt until the bags hold <paramref name="count"/>. Empty when it began, else why not.</summary>
    string Start(uint itemId, int count);

    bool IsHunting { get; }

    /// <summary>What it is doing; once over, why it stopped short.</summary>
    string Status { get; }

    void Stop();
}

/// <summary>A material the bags are short of that nobody sells and this character cannot craft.</summary>
/// <param name="Needed">The count the bags have to hold, what they hold now included.</param>
public sealed record LeveMaterial(uint ItemId, string Name, int Needed);

/// <summary>
/// What crafting some items comes down to once everything craftable on the way is crafted: the
/// skin for the leather for the boots. The tree is walked the way Hephaestus walks it — a missing
/// ingredient this character can make is made, sold or not, by the parent's class where it can —
/// so what is found short here is what it stops for.
/// </summary>
public static class LeveDrops
{
    private const int MaxDepth = 4;

    /// <param name="wanted">Each recipe, and how many of its item are still to make.</param>
    /// <param name="canMake">The character has the class and the level for a recipe.</param>
    public static IReadOnlyList<LeveMaterial> Short(IEnumerable<(RecipeOption Recipe, int Items)> wanted,
        IIngredientSource ingredients, IRecipeLookup recipes, Func<RecipeOption, bool> canMake, Func<uint, int> held)
    {
        // One bag count serves every branch: a skin counted for the boots is not there for the belt.
        var left = new Dictionary<uint, int>();
        var missing = new Dictionary<uint, (string Name, int Count)>();
        foreach (var (recipe, items) in wanted)
            Walk(recipe, items, 0);
        return missing.Select(m => new LeveMaterial(m.Key, m.Value.Name, held(m.Key) + m.Value.Count)).ToList();

        void Walk(RecipeOption recipe, int items, int depth)
        {
            if (items <= 0) return;
            var crafts = (items + recipe.Yield - 1) / recipe.Yield;
            foreach (var need in ingredients.Plan(recipe.RecipeId, crafts, held))
            {
                if (!left.TryGetValue(need.ItemId, out var have)) have = held(need.ItemId);
                var taken = Math.Min(have, need.Needed);
                left[need.ItemId] = have - taken;
                var short_ = need.Needed - taken;
                if (short_ <= 0) continue;

                var options = recipes.OptionsFor(need.ItemId).Where(canMake).ToList();
                var made = options.FirstOrDefault(o => o.CraftType == recipe.CraftType) ?? options.FirstOrDefault();
                if (made is not null && depth < MaxDepth)
                    Walk(made, short_, depth + 1);
                else if (need.VendorDataId == 0)
                    missing[need.ItemId] = (need.Name, missing.GetValueOrDefault(need.ItemId).Count + short_);
            }
        }
    }
}
