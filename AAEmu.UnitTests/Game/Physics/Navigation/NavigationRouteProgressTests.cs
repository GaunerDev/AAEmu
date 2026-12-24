using System.Numerics;
using System.Reflection;
using AAEmu.Game.Models.Game.NPChar;
using AAEmu.Game.Physics.Navigation;
using Jitter2.LinearMath;

namespace AAEmu.UnitTests.Game.Physics.Navigation;

public class NavigationRouteProgressTests
{
    private sealed class Ramp(float slope) : INavigationWorld
    {
        private readonly NavigationGeometry _wall = new(
        [
            new(new(2, -1, 8), new(2, 1, 8), new(2, 1, 16)),
            new(new(2, -1, 8), new(2, 1, 16), new(2, -1, 16))
        ]);

        public bool Floor(float x, float y, float bottom, float top, out Vector3 position, out float normalZ, out float depth)
        {
            position = new(x, y, 10 + slope * y);
            normalZ = 1 / MathF.Sqrt(1 + slope * slope);
            depth = 0;
            return position.Z >= bottom && position.Z <= top;
        }

        public bool Clear(Vector3 from, Vector3 to, NavigationBody body)
        {
            return !_wall.Query(from, to, body.Radius)
                .Any(t => t.NearSegment(from + Vector3.UnitZ, to + Vector3.UnitZ, body.Radius));
        }

        public bool Visible(Vector3 from, Vector3 to)
        {
            return !_wall.Query(from, to).Any(t => t.Ray(from + Vector3.UnitZ, to + Vector3.UnitZ, out _));
        }
    }

    private static Vector3 Position(Npc npc)
    {
        var p = npc.Transform.World.Position;
        return new(p.X, p.Y, p.Z);
    }

    private static bool CachedRoute(Npc npc, out Queue<Vector3> route, out Vector3 start)
    {
        var table = typeof(NpcNavigation).GetField("s_chases", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
        object[] args = [npc, null!];
        var found = (bool)table.GetType().GetMethod("TryGetValue")!.Invoke(table, args)!;
        route = [];
        start = default;
        if (found)
        {
            var state = args[1];
            route = (Queue<Vector3>)state.GetType().GetField("Route")!.GetValue(state)!;
            start = (Vector3)state.GetType().GetField("Start")!.GetValue(state)!;
        }

        return found;
    }

    [Test]
    [Arguments(1u, 1f)]
    [Arguments(1u, -1f)]
    [Arguments(2u, 1f)]
    [Arguments(2u, -1f)]
    public async Task QueryRoute_ClippedSlopeMovement_RetainsDetourUntilArrival(uint mode, float slope)
    {
        var npc = new Npc();
        npc.Transform.Local.SetPosition(0, 0, 10);
        var scene = new Ramp(slope);
        var nav = new LocalNavigator(scene, new());
        var goal = new JVector(4, 0, 10);
        const float budget = 0.54f;
        var checkedClippedRoute = false;
        var arrived = false;

        for (var tick = 0; tick < 200; tick++)
        {
            var result = (NavigationResult)NpcNavigation.QueryRoute(npc, mode, goal, budget, 0.5f, nav, scene.Visible, out var next);
            if (result == NavigationResult.Arrived)
            {
                arrived = true;
                break;
            }
            await Assert.That(result != NavigationResult.Blocked).IsTrue();
            if (result != NavigationResult.Step)
            {
                continue;
            }

            var from = Position(npc);
            var proposed = new Vector3(next.X, next.Y, next.Z);
            var length = Vector3.Distance(from, proposed);
            // Model the real MoveTowards 3D budget, including its clipping on a ramp.
            var actual = Vector3.Lerp(from, proposed, length > 0 ? Math.Min(1, budget / length) : 0);
            npc.Transform.Local.SetPosition(actual.X, actual.Y, actual.Z);
            NpcNavigation.RecordMovement(npc);

            if (Vector3.Distance(actual, new(4, 0, 10)) > (mode == 1 ? 0.5f : 0.05f) &&
                Vector3.Distance(actual, proposed) > 0.05f &&
                CachedRoute(npc, out var retained, out var origin) && retained.Count > 0)
            {
                checkedClippedRoute = true;
                var count = retained.Count;
                var corner = retained.Peek();
                await Assert.That(Vector3.Distance(origin, actual) < 0.001f).IsTrue();

                // A second planning read must retain the route and keep its origin
                // at the actual position rather than another predicted endpoint.
                var following = (NavigationResult)NpcNavigation.QueryRoute(npc, mode, goal, budget, 0.5f, nav, scene.Visible, out _);
                await Assert.That(following).IsEqualTo(NavigationResult.Step);
                await Assert.That(CachedRoute(npc, out var sameRoute, out origin)).IsTrue();
                await Assert.That(ReferenceEquals(retained, sameRoute)).IsTrue();
                await Assert.That(sameRoute.Count).IsEqualTo(count);
                await Assert.That(sameRoute.Peek()).IsEqualTo(corner);
                await Assert.That(Vector3.Distance(origin, actual) < 0.001f).IsTrue();
            }
        }

        await Assert.That(checkedClippedRoute).IsTrue();
        await Assert.That(arrived).IsTrue();
        await Assert.That(Vector3.Distance(Position(npc), new(4, 0, 10)) <= (mode == 1 ? 0.51f : 0.11f)).IsTrue();
    }

    [Test]
    [Arguments(1u)]
    [Arguments(2u)]
    public async Task QueryRoute_ExternalDisplacement_InvalidatesRetainedDetour(uint mode)
    {
        var npc = new Npc();
        npc.Transform.Local.SetPosition(1.5f, 0, 10);
        var scene = new Ramp(1);
        var nav = new LocalNavigator(scene, new());
        var goal = new JVector(4, 0, 10);
        Queue<Vector3> retained = [];
        for (var tick = 0; tick < 100; tick++)
        {
            NpcNavigation.QueryRoute(npc, mode, goal, 0.54f, 0.5f, nav, scene.Visible, out _);
            if (CachedRoute(npc, out retained, out _) && retained.Count > 0)
            {
                break;
            }
        }
        await Assert.That(retained.Count > 0).IsTrue();

        // This move does not belong to route execution, so it must force a replan.
        npc.Transform.Local.SetPosition(1.5f, 3, 13);
        NpcNavigation.QueryRoute(npc, mode, goal, 0.54f, 0.5f, nav, scene.Visible, out _);

        await Assert.That(retained.Count).IsEqualTo(0);
    }
}
