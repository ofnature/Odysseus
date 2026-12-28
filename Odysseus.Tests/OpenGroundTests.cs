using System.Numerics;
using Odysseus.Services.Run;

namespace Odysseus.Tests;

public class OpenGroundTests
{
    [Fact]
    public void A_spot_beside_a_rock_is_passed_over_for_one_with_room_around_it()
    {
        // The first spot asked is 8y north; a rock stands a yalm and a half east of it.
        var world = new FakeStepWorld { FloorBelowFn = p => p with { Y = 0f } };
        world.SolidBelowFn = p => p with { Y = p.X > 1f && p.X < 3f && p.Z > 6f ? 4f : 0f };
        var spot = OpenGround.By(world, Vector3.Zero, [8f], 3f, 0)!.Value;
        Assert.True(spot.X > 4f, $"{spot}");
    }
}
