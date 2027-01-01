using System.Numerics;
using System.Reflection;
using Dalamud.Game.ClientState.Objects.SubKinds;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using Emptor.Buying;
using Emptor.GameData;
using Emptor.Testing;

namespace Emptor.Tests.General;

/// <summary>The walker's recovery (map rebuild, stuck) against a fake vnavmesh whose map changes on every rebuild.</summary>
internal static class WalkerRecoveryTests
{
    private const BindingFlags Any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance;

    public static IEnumerable<SelfTest> Tests()
    {
        yield return GeneralTests.T("Walk", "After a map rebuild the walker only heads for a spot found on the new map", ctx =>
        {
            var saved = new[] { "PluginInterface", "ObjectTable", "Log" }.ToDictionary(p => p, p => Prop(p).GetValue(null));
            try
            {
                var rng = new Random(9137);
                int rebuilds = 0, stuck = 0, noSpotAfter = 0;
                for (var c = 0; c < 3000; c++)
                {
                    var nav = new FakeNav(rng, c);
                    Install(nav.Player, nav.Call);
                    var walker = new BoardWalker();
                    typeof(BoardWalker).GetField("progress", Any)!.SetValue(walker, new WalkProgress { Window = TimeSpan.FromMilliseconds(1) });
                    var reach = 2f + (float)rng.NextDouble() * 20f;
                    walker.Start(nav.Target, reach, "the target");
                    var status = BoardWalker.Status.Working;
                    for (var n = 0; n < 400 && status == BoardWalker.Status.Working && !nav.Done; n++)
                    {
                        if (nav.Walking)
                            Thread.Sleep(2);
                        status = walker.Update(1000f);
                    }
                    ctx.Check(status != BoardWalker.Status.Working || nav.Done, $"case {c}: the walk neither ended nor walked after 400 updates ({nav.Story})");
                    foreach (var bad in nav.BadPathRequests)
                        ctx.Check(false, $"case {c}: {bad} ({nav.Story})");
                    if (status == BoardWalker.Status.Failed && nav.LastSearchFound == false && nav.Generation > 0)
                    {
                        noSpotAfter++;
                        ctx.Check(walker.FailReason?.Contains("no standing spot", StringComparison.Ordinal) == true,
                            $"case {c}: no standing spot on the rebuilt map, but the walk failed with: {walker.FailReason} ({nav.Story})");
                    }
                    rebuilds += nav.Generation;
                    stuck += nav.StuckWalks;
                }
                ctx.Check(rebuilds > 500 && stuck > 50 && noSpotAfter > 50, $"too few recoveries exercised: {rebuilds} rebuilds, {stuck} stuck walks, {noSpotAfter} without a spot after a rebuild");
                ctx.Note($"{rebuilds} rebuilds, {stuck} stuck walks, {noSpotAfter} without a spot after a rebuild");
            }
            finally
            {
                foreach (var (p, v) in saved)
                    Prop(p).SetValue(null, v);
            }
        }, "3,000 seeded walks against a fake vnavmesh: standing spot or none, no path, a path ending short, or a walk that gets stuck, each "
           + "before and after the map rebuild, with the map changing on rebuild. Every path request goes to a spot found on the current "
           + "map after its rebuild finished, and a walk with no spot on the rebuilt map fails saying so.");

        yield return GeneralTests.T("Walk", "A route that leaves the map counts only before the walk is within reach", ctx =>
        {
            var saved = new[] { "PluginInterface", "ObjectTable", "Log" }.ToDictionary(p => p, p => Prop(p).GetValue(null));
            try
            {
                var rng = new Random(9241);
                int accepted = 0, refused = 0;
                for (var c = 0; c < 4000; c++)
                {
                    var player = new Vector3((float)rng.NextDouble() * 400 - 200, (float)rng.NextDouble() * 40, (float)rng.NextDouble() * 400 - 200);
                    var reach = 2f + (float)rng.NextDouble() * 25f;
                    var length = reach + 5f + (float)rng.NextDouble() * 80f;
                    var dir = Vector3.Normalize(new Vector3((float)rng.NextDouble() - 0.5f, ((float)rng.NextDouble() - 0.5f) * 0.4f, (float)rng.NextDouble() - 0.5f));
                    var target = player + dir * length;
                    var spot = target - dir * (float)rng.NextDouble() * 0.5f;
                    // The route's last leg leaves the walkable map this far from the target (0: it never does).
                    var offFrom = rng.Next(5) == 0 ? 0f : (float)rng.NextDouble() * (length - 1f);
                    if (offFrom > 0 && MathF.Abs(offFrom - reach) < SampleSlack)
                        continue;
                    var bends = rng.Next(3);
                    var mid = player + dir * (length - offFrom - 1f) * 0.5f;
                    var path = bends == 0 ? new List<Vector3> { spot } : new List<Vector3> { mid, spot };
                    var asked = false;
                    Install(player, (gate, a) => gate switch
                    {
                        "vnavmesh.Nav.IsReady" => true,
                        "vnavmesh.Nav.BuildProgress" => -1f,
                        "vnavmesh.Nav.Rebuild" => false,
                        "vnavmesh.Query.Mesh.NearestPoint" => (Vector3?)spot,
                        "vnavmesh.Query.Mesh.IsPointOnMesh" => offFrom == 0 || Vector3.Distance((Vector3)a[0]!, target) > offFrom,
                        "vnavmesh.Nav.Pathfind" => Task.FromResult(path),
                        "vnavmesh.Path.MoveTo" => Moved(ref asked),
                        _ => null,
                    });
                    var walker = new BoardWalker();
                    walker.Start(target, reach, "the target");
                    var status = BoardWalker.Status.Working;
                    for (var n = 0; n < 20 && status == BoardWalker.Status.Working && !asked; n++)
                        status = walker.Update(length);
                    var expect = offFrom <= reach;
                    if (asked) accepted++; else refused++;
                    ctx.Check(asked == expect,
                        $"case {c}: a route leaving the map {offFrom:0.0} y from the target with a {reach:0.0} y reach was "
                        + (asked ? "walked" : $"refused ({walker.FailReason})") + $", {length:0} y long, {path.Count} waypoint(s)");
                }
                ctx.Check(accepted > 500 && refused > 500, $"both sides exercised: {accepted} walked, {refused} refused");
                ctx.Note($"{accepted} routes walked, {refused} refused");
            }
            finally
            {
                foreach (var (p, v) in saved)
                    Prop(p).SetValue(null, v);
            }
        }, "4,000 seeded routes whose last leg leaves the walkable map at a random distance from the target (or never), "
           + "with random reaches: walked exactly when the map runs out only within the walk's reach (where the walker stops "
           + "anyway), refused when it runs out before (a garden behind a wall, a shard on another level).");
    }

    /// <summary>Distances this close to the reach are left out: the route is sampled every half yalm.</summary>
    private const float SampleSlack = 0.6f;

    private static object? Moved(ref bool asked)
    {
        asked = true;
        return null;
    }

    internal static PropertyInfo Prop(string name) => typeof(Plugin).GetProperty(name, Any)!;

    /// <summary>Fake Dalamud services: the player stands at <paramref name="at"/>; every IPC gate goes to <paramref name="gates"/>.</summary>
    internal static void Install(Vector3 at, Func<string, object?[], object?> gates, Action<string, Type[]>? asked = null)
    {
        Prop("Log").SetValue(null, IpcFakeService.Create(typeof(IPluginLog), (_, _) => null));
        var player = IpcFakeService.Create(typeof(IPlayerCharacter), (m, _) => m.Name == "get_Position" ? at : null);
        Prop("ObjectTable").SetValue(null, IpcFakeService.Create(typeof(IObjectTable), (m, _) => m.Name == "get_LocalPlayer" ? player : null));
        var vnavmesh = (IExposedPlugin)IpcFakeService.Create(typeof(IExposedPlugin), (m, _) => m.Name switch
        {
            "get_InternalName" => "vnavmesh",
            "get_IsLoaded" => true,
            _ => null,
        });
        Prop("PluginInterface").SetValue(null, IpcFakeService.Create(typeof(IDalamudPluginInterface), (m, a) =>
        {
            if (m.Name == "get_InstalledPlugins")
                return new[] { vnavmesh };
            if (!m.Name.StartsWith("GetIpcSubscriber", StringComparison.Ordinal))
                return null;
            asked?.Invoke((string)a[0]!, m.GetGenericArguments());
            return IpcFakeService.Create(m.ReturnType, (_, ga) => gates((string)a[0]!, ga));
        }));
    }

    /// <summary>
    /// vnavmesh with a map that is replaced on every rebuild: each map has its own standing spot (or none) and its own
    /// path answer. Records path requests that target anything but a spot found on the current, finished map.
    /// </summary>
    private sealed class FakeNav
    {
        private readonly Random rng;
        private Vector3? mapSpot;
        private int pathAnswer;
        private bool building;
        private int buildTicks;
        private readonly HashSet<Vector3> foundOnThisMap = new();
        private readonly bool stuckCase;
        private int moves;

        public FakeNav(Random rng, int c)
        {
            this.rng = rng;
            Player = new Vector3(Coord(), 0, Coord());
            Target = Player + new Vector3(20 + Coord() / 10, (float)rng.NextDouble() * 6, 20);
            stuckCase = c % 4 == 0;
            NewMap();
        }

        public Vector3 Player { get; }
        public Vector3 Target { get; }
        public int Generation { get; private set; }
        public bool? LastSearchFound { get; private set; }
        public bool Walking { get; private set; }
        public bool Done { get; private set; }
        public int StuckWalks { get; private set; }
        public List<string> BadPathRequests { get; } = new();
        public string Story { get; private set; } = "";

        private float Coord() => (float)(rng.NextDouble() * 400 - 200);

        private void NewMap()
        {
            // A spot near the target (sometimes a different one after a rebuild), or none on this map.
            mapSpot = rng.Next(3) == 0 ? null : Target + new Vector3((float)rng.NextDouble() - 0.5f, 0, (float)rng.NextDouble() - 0.5f);
            pathAnswer = rng.Next(3); // 0 none, 1 ends short, 2 reaches the spot
            foundOnThisMap.Clear();
            Story += $" map{Generation}:{(mapSpot is null ? "no-spot" : "spot")}/{(pathAnswer == 0 ? "no-path" : pathAnswer == 1 ? "short" : "ok")}";
        }

        public object? Call(string gate, object?[] a)
        {
            switch (gate)
            {
                case "vnavmesh.Nav.IsReady":
                    return !building;
                case "vnavmesh.Nav.BuildProgress":
                    if (!building)
                        return -1f;
                    if (--buildTicks <= 0)
                    {
                        building = false;
                        NewMap();
                    }
                    return 0.5f;
                case "vnavmesh.Nav.Rebuild":
                    building = true;
                    buildTicks = rng.Next(1, 4);
                    Generation++;
                    Walking = false;
                    Story += " rebuild";
                    return true;
                case "vnavmesh.Query.Mesh.NearestPoint":
                {
                    var p = building ? null : mapSpot;
                    LastSearchFound = p is not null;
                    if (p is { } s)
                        foundOnThisMap.Add(s);
                    return p;
                }
                case "vnavmesh.Query.Mesh.IsPointOnMesh":
                    return true;
                case "vnavmesh.Nav.Pathfind":
                {
                    var to = (Vector3)a[1]!;
                    if (building || !foundOnThisMap.Contains(to))
                        BadPathRequests.Add($"path requested to {to} on map {Generation}{(building ? " while it was rebuilding" : "")}, "
                                            + $"not a spot found on that map ({(mapSpot is { } m ? m.ToString() : "it has none")})");
                    List<Vector3> path = pathAnswer switch
                    {
                        0 => new(),
                        1 => new() { Player, to + new Vector3(8, 0, 0) },
                        _ => new() { Player, to },
                    };
                    return Task.FromResult(path);
                }
                case "vnavmesh.Path.MoveTo":
                    moves++;
                    // A stuck walk (only before any rebuild: a second recovery would jump); otherwise the case ends here.
                    if (stuckCase && moves == 1 && Generation == 0)
                    {
                        Walking = true;
                        StuckWalks++;
                        Story += " stuck";
                    }
                    else
                    {
                        Done = true;
                    }
                    return null;
                case "vnavmesh.Path.NumWaypoints":
                    return -1;
                default:
                    return null;
            }
        }
    }
}
