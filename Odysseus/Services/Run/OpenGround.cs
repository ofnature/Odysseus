using System;
using System.Collections.Generic;
using System.Numerics;

namespace Odysseus.Services.Run;

/// <summary>Finds floor a mount can land on or take off from: nothing over it, and even around it.</summary>
public static class OpenGround
{
    private const float Above = 40f;
    private const float Same = 1f;
    private const float Around = 1.5f;

    /// <summary>
    /// A spot around <paramref name="near"/>, about level with it. The game's collision says what is on
    /// top there and the mesh whether that is floor: the mesh leaves out rock no mount lands on and answers
    /// with the floor under it (There Are No Good Answers, 2026-12-21: pressed against the cliff above).
    /// <paramref name="skip"/> passes over the ones a failed try has used. Null when there is none.
    /// </summary>
    public static Vector3? By(IStepWorld world, Vector3 near, IReadOnlyList<float> radii, float level, int skip)
    {
        var started = Environment.TickCount64;
        foreach (var radius in radii)
            for (var i = 0; i < 8; i++)
            {
                if (Environment.TickCount64 - started > 400) return null;   // the frame is waiting
                var (sin, cos) = MathF.SinCos(i * MathF.PI / 4f);
                var from = near + new Vector3(sin * radius, Above, cos * radius);
                if (world.SolidBelow(from) is not { } top || MathF.Abs(top.Y - near.Y) > level || !Even(world, from, top.Y))
                    continue;
                if (world.FloorBelow(top + new Vector3(0, Same, 0)) is not { } floor || Vector3.Distance(floor, top) > Same)
                    continue;
                if (skip-- <= 0) return floor;
            }
        return null;
    }

    private static bool Even(IStepWorld world, Vector3 from, float y)
    {
        foreach (var side in new[] { Vector3.UnitX, -Vector3.UnitX, Vector3.UnitZ, -Vector3.UnitZ })
            if (world.SolidBelow(from + side * Around) is not { } top || MathF.Abs(top.Y - y) > Same)
                return false;
        return true;
    }
}
