using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;

namespace Odysseus.Services.Travel;

/// <summary>Whether a mark across the city is quicker by its aethernet, and to which stop.</summary>
public static class CityHops
{
    /// <summary>A hop costs a cast and a loading screen: worth this much walking.</summary>
    private const float Cost = 60f;
    private const float WorthAsking = 100f;

    /// <param name="stops">The zone's stops as its map draws them, the city aetheryte among them.</param>
    public static string? Pick(
        IReadOnlyList<(uint Id, string Name, Vector2 At)> stops, Vector3 from, Vector3 to, Func<uint, bool> attuned)
    {
        if (stops.Count < 2) return null;
        static float Flat(Vector3 a, Vector2 b) => Vector2.Distance(new Vector2(a.X, a.Z), b);
        var direct = Flat(from, new Vector2(to.X, to.Z));
        if (direct < WorthAsking) return null;
        var nearHere = stops.MinBy(s => Flat(from, s.At));
        var nearGoal = stops.MinBy(s => Flat(to, s.At));
        if (nearHere.Id == nearGoal.Id || !attuned(nearGoal.Id)) return null;
        var via = Flat(from, nearHere.At) + Flat(to, nearGoal.At) + Cost;
        return via < direct * 0.75f ? nearGoal.Name : null;
    }
}
