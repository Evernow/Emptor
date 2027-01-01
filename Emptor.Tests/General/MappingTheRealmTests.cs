using System.Numerics;
using System.Reflection;
using Emptor.Buying;
using Emptor.GameData;
using Emptor.Testing;

namespace Emptor.Tests.General;

using MeshStatus = (uint, bool, bool, bool, bool, float);

/// <summary>Walking through MappingTheRealm, vnavmesh's successor: which plugin is asked, how, and the walker's recovery with it.</summary>
internal static class MappingTheRealmTests
{
    private const BindingFlags Any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance;

    /// <summary>The published types of each call (arguments, then result), from both plugins' own sources.</summary>
    private static readonly Dictionary<string, Type[]> Published = new()
    {
        ["MappingTheRealm.ApiVersion"] = [typeof(int)],
        ["MappingTheRealm.IsReady"] = [typeof(bool)],
        ["MappingTheRealm.GetMeshStatus"] = [typeof(MeshStatus)],
        ["MappingTheRealm.GetNearestPointOnMesh"] = [typeof(Vector3), typeof(float), typeof(float), typeof(Vector3?)],
        ["MappingTheRealm.CalculatePath"] = [typeof(Vector3), typeof(Vector3), typeof(bool), typeof(CancellationToken), typeof(Task<Vector3[]>)],
        // MovementOptions is MappingTheRealm's own type; Dalamud converts ours by property name.
        ["MappingTheRealm.MoveToWithOptions"] = [typeof(Vector3), typeof(bool), typeof(MappingTheRealm.MoveOptions), typeof(Task)],
        ["MappingTheRealm.Stop"] = [typeof(object)],
        ["vnavmesh.Nav.IsReady"] = [typeof(bool)],
        ["vnavmesh.Nav.BuildProgress"] = [typeof(float)],
        ["vnavmesh.Nav.Rebuild"] = [typeof(bool)],
        ["vnavmesh.Nav.Pathfind"] = [typeof(Vector3), typeof(Vector3), typeof(bool), typeof(Task<List<Vector3>>)],
        ["vnavmesh.Query.Mesh.NearestPoint"] = [typeof(Vector3), typeof(float), typeof(float), typeof(Vector3?)],
        ["vnavmesh.Query.Mesh.IsPointOnMesh"] = [typeof(Vector3), typeof(float), typeof(bool), typeof(bool)],
        ["vnavmesh.Path.MoveTo"] = [typeof(List<Vector3>), typeof(bool), typeof(object)],
        ["vnavmesh.Path.Stop"] = [typeof(object)],
        ["vnavmesh.Path.IsRunning"] = [typeof(bool)],
        ["vnavmesh.Path.NumWaypoints"] = [typeof(int)],
        ["vnavmesh.SimpleMove.PathfindAndMoveCloseTo"] = [typeof(Vector3), typeof(bool), typeof(float), typeof(bool)],
    };

    public static IEnumerable<SelfTest> Tests()
    {
        yield return GeneralTests.T("Walk", "Every navigation call goes to the plugin that is loaded, as that plugin declares it", ctx => WithServices(() =>
        {
            foreach (var mtr in new[] { true, false })
            {
                var asked = new HashSet<string>();
                WalkerRecoveryTests.Install(Vector3.Zero, (gate, _) => gate switch
                {
                    "MappingTheRealm.ApiVersion" => mtr,
                    "MappingTheRealm.IsReady" => true,
                    "MappingTheRealm.GetMeshStatus" => (1u, true, true, true, false, 1f),
                    "MappingTheRealm.CalculatePath" => Task.FromResult(new[] { Vector3.One }),
                    "MappingTheRealm.MoveToWithOptions" => new TaskCompletionSource().Task,
                    "vnavmesh.Nav.Pathfind" => Task.FromResult(new List<Vector3> { Vector3.One }),
                    _ => null,
                }, (gate, types) =>
                {
                    asked.Add(gate);
                    ctx.Check(Published.TryGetValue(gate, out var want) && want.SequenceEqual(types),
                        $"{gate} is asked for as <{string.Join(", ", types.Select(t => t.Name))}>");
                });
                // Twice: Stop has something to stop only after a move.
                for (var round = 0; round < 2; round++)
                    foreach (var m in typeof(Navigation).GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly)
                                 .Where(m => !m.IsSpecialName).OrderBy(m => m.Name == "Stop"))
                        m.Invoke(null, m.GetParameters().Select(p => p.ParameterType == typeof(List<Vector3>) ? new List<Vector3> { Vector3.One }
                            : Activator.CreateInstance(p.ParameterType)).ToArray());
                var theirs = mtr ? "MappingTheRealm." : "vnavmesh.";
                foreach (var gate in asked.Where(g => g != "MappingTheRealm.ApiVersion"))
                    ctx.Check(gate.StartsWith(theirs, StringComparison.Ordinal), $"with {(mtr ? "MappingTheRealm" : "only vnavmesh")} loaded, {gate} was called");
                foreach (var gate in Published.Keys.Where(g => g.StartsWith(theirs, StringComparison.Ordinal)))
                    ctx.Check(asked.Contains(gate), $"{gate} was never called");
            }
        }), "Reflection over every public Navigation method, with MappingTheRealm loaded and without: only that plugin's IPC calls are made, "
            + "each with the argument and result types the plugin publishes, and every call in the table is used.");

        yield return GeneralTests.T("Walk", "With MappingTheRealm a walk waits for the finished map and for the character to be let go", ctx => WithServices(() =>
        {
            int arrived = 0, failed = 0, retried = 0, stoppedLate = 0;
            for (var c = 0; c < 3000; c++)
            {
                var nav = new FakeMtr(new Random(77000 + c));
                WalkerRecoveryTests.Install(nav.Player, nav.Call);
                var log = new List<string>();
                var walker = new BoardWalker { Log = log.Add };
                walker.Start(nav.Target, FakeMtr.Reach, "the target");
                var status = BoardWalker.Status.Working;
                for (var n = 0; n < 400 && status == BoardWalker.Status.Working; n++)
                {
                    nav.Tick();
                    status = walker.Update(nav.Distance);
                }
                var what = $"case {c} ({nav.Story})";
                foreach (var bad in nav.Problems)
                    ctx.Check(false, $"{what}: {bad}");
                ctx.Check(status != BoardWalker.Status.Working, $"{what}: the walk never ended");
                ctx.Check(!nav.Walking, $"{what}: {status} while MappingTheRealm still moves the character");
                ctx.Check((status == BoardWalker.Status.Arrived) == nav.ShouldArrive, $"{what}: {status} ({walker.FailReason})");
                ctx.Check(!log.Append(walker.FailReason ?? "").Any(s => s.Contains("vnavmesh", StringComparison.OrdinalIgnoreCase)),
                    $"{what}: a message names vnavmesh: {string.Join(" / ", log)} {walker.FailReason}");
                if (status == BoardWalker.Status.Arrived) arrived++; else failed++;
                if (log.Count > 0) retried++;
                if (nav.StopWaits > 0) stoppedLate++;
            }
            ctx.Check(arrived > 500 && failed > 300 && retried > 300 && stoppedLate > 300,
                $"too little exercised: {arrived} arrived, {failed} failed, {retried} retried, {stoppedLate} stopped late");
            ctx.Note($"{arrived} arrived, {failed} failed, {retried} retried on the finished map, {stoppedLate} waited for the stop");
        }), "3,000 seeded walks against a fake MappingTheRealm: a map that is finished or still being built (without the spot, the route, or "
            + "breaking off the walk until it's done), a stop that takes some frames, a walk the player stops. The walk arrives exactly when the "
            + "finished map allows it, only once the character is let go, and no message blames vnavmesh.");

        yield return GeneralTests.T("Walk", "A walk gets there when only some standing spots within reach have a route", ctx => WithServices(() =>
        {
            int first = 0, other = 0, none = 0;
            for (var c = 0; c < 3000; c++)
            {
                var rng = new Random(91000 + c);
                var player = new Vector3(rng.Next(-200, 200), 0, rng.Next(-200, 200));
                var angle = rng.NextDouble() * Math.PI * 2;
                var target = player + new Vector3((float)Math.Cos(angle), 0, (float)Math.Sin(angle)) * rng.Next(40, 80) + new Vector3(0, 1.5f, 0);
                var reach = 3f + (float)rng.NextDouble() * 19f;
                // A raised base nothing leads to, round the target; the ground beyond it is reachable, or isn't either.
                var island = rng.Next(4) == 0 ? 0f : reach * 0.45f * (float)rng.NextDouble();
                var ground = rng.Next(5) != 0;
                bool Raised(Vector3 p) => Flat(p, target) < island;
                Vector3 OnMap(Vector3 p) => p with { Y = Raised(p) ? 1f : 0f };
                var asked = new List<Vector3>();
                var at = player;
                WalkerRecoveryTests.Install(player, (gate, a) =>
                {
                    switch (gate)
                    {
                        case "MappingTheRealm.ApiVersion" or "MappingTheRealm.IsReady": return true;
                        case "MappingTheRealm.GetMeshStatus": return (1u, true, true, true, false, 1f);
                        case "MappingTheRealm.GetNearestPointOnMesh": return OnMap((Vector3)a[0]!);
                        case "MappingTheRealm.CalculatePath":
                            var to = (Vector3)a[1]!;
                            asked.Add(to);
                            return Task.FromResult(ground && !Raised(to) ? new[] { player, to } : Array.Empty<Vector3>());
                        case "MappingTheRealm.MoveToWithOptions":
                            at = (Vector3)a[0]!;
                            return Task.CompletedTask;
                        default: return null;
                    }
                });
                var walker = new BoardWalker();
                walker.Start(target, reach, "the target");
                var status = BoardWalker.Status.Working;
                for (var n = 0; n < 200 && status == BoardWalker.Status.Working; n++)
                    status = walker.Update(Vector3.Distance(at, target));
                var what = $"case {c} (reach {reach:0.0}, base {island:0.0}, ground reachable {ground})";
                ctx.Check(status == (ground ? BoardWalker.Status.Arrived : BoardWalker.Status.Failed), $"{what}: {status} ({walker.FailReason})");
                if (ground) ctx.Check(Flat(at, target) <= reach, $"{what}: stopped {Flat(at, target):0.0} y away");
                ctx.Check(asked.Count <= 8 && asked.Distinct().Count() == asked.Count, $"{what}: {asked.Count} routes asked for, {asked.Distinct().Count()} different");
                if (!ground) none++; else if (asked.Count == 1) first++; else other++;
            }
            ctx.Check(first > 300 && other > 300 && none > 300, $"too little exercised: {first} at the nearest spot, {other} at another, {none} with no route");
            ctx.Note($"{first} arrived at the nearest spot, {other} at another, {none} had no route");
        }), "3,000 seeded targets of any reach, most on a raised base nothing leads to: the walk arrives whenever ground within reach has a "
            + "route, asks for at most 8 different routes, and fails when there is none.");

        yield return GeneralTests.T("Walk", "A slow route is waited for, and dropped when the walk is", ctx => WithServices(() =>
        {
            var started = typeof(BoardWalker).GetField("stepStartedUtc", Any)!;
            foreach (var stop in new[] { false, true })
                for (var waited = 1; waited < 100; waited += 3)
                {
                    var answer = new TaskCompletionSource<Vector3[]>();
                    CancellationToken token = default;
                    var target = new Vector3(30, 0, 0);
                    var left = 30f;
                    WalkerRecoveryTests.Install(Vector3.Zero, (gate, a) =>
                    {
                        if (gate == "MappingTheRealm.CalculatePath")
                            token = (CancellationToken)a[3]!;
                        return gate switch
                        {
                            "MappingTheRealm.ApiVersion" or "MappingTheRealm.IsReady" => true,
                            "MappingTheRealm.GetMeshStatus" => (1u, true, true, true, false, 1f),
                            "MappingTheRealm.GetNearestPointOnMesh" => target,
                            "MappingTheRealm.CalculatePath" => answer.Task,
                            "MappingTheRealm.MoveToWithOptions" => Arrive(),
                            _ => null,
                        };
                    });
                    Task Arrive()
                    {
                        left = 0f;
                        return Task.CompletedTask;
                    }
                    var walker = new BoardWalker();
                    walker.Start(target, 4f, "the target");
                    walker.Update(left);
                    walker.Update(left);
                    started.SetValue(walker, DateTime.UtcNow - TimeSpan.FromSeconds(waited));
                    var status = walker.Update(left);
                    var inTime = waited < BoardWalker.PathfindTimeout.TotalSeconds;
                    ctx.Equal(inTime ? BoardWalker.Status.Working : BoardWalker.Status.Failed, status, $"after {waited} s without an answer");
                    if (stop)
                        walker.Stop();
                    ctx.Equal(stop || !inTime, token.IsCancellationRequested, $"route query dropped after {waited} s, walk stopped {stop}");
                    if (stop || !inTime)
                        continue;
                    answer.SetResult([target]);
                    for (var n = 0; n < 200 && status == BoardWalker.Status.Working; n++, Thread.Sleep(1))
                        status = walker.Update(left);
                    ctx.Equal(BoardWalker.Status.Arrived, status, $"answered after {waited} s");
                }
            ctx.Check(BoardWalker.PathfindTimeout >= MappingTheRealm.QueryLimit, "the walker gives up before the query does");
        }), "An unanswered route query of every age up to 100 s: the walk goes on until the limit, still arrives when the answer comes, and a "
            + "walk that ends first drops its query.");

        yield return GeneralTests.T("Walk", "A zone map is waited for as long as it is being built", ctx =>
        {
            var rng = new Random(512);
            for (var c = 0; c < 5000; c++)
            {
                var waited = TimeSpan.FromSeconds(rng.NextDouble() * 400);
                var since = TimeSpan.FromSeconds(rng.NextDouble() * waited.TotalSeconds * 1.2);
                var over = MarketBuyRunner.MapWaitOver(waited, since);
                if (waited.TotalSeconds <= 30)
                    ctx.Check(!over, $"gave up after {waited.TotalSeconds:0}s");
                else if (waited.TotalMinutes > 5)
                    ctx.Check(over, $"still waiting after {waited.TotalSeconds:0}s");
                else
                    ctx.Equal(since.TotalSeconds > 30, over, $"{waited.TotalSeconds:0}s in, last seen building {since.TotalSeconds:0}s ago");
            }
            ctx.Check(MarketBuyRunner.MapWaitOver(TimeSpan.FromSeconds(31), DateTime.UtcNow - default(DateTime)), "never seen building: 30 s, as with vnavmesh");
        }, "5,000 random waits: never under 30 s, always over after 5 minutes, and between them only when nothing has been building for 30 s.");
    }

    private static float Flat(Vector3 a, Vector3 b) => Vector2.Distance(new(a.X, a.Z), new(b.X, b.Z));

    private static void WithServices(Action body)
    {
        var saved = new[] { "PluginInterface", "ObjectTable", "Log" }.ToDictionary(p => p, p => WalkerRecoveryTests.Prop(p).GetValue(null));
        try { body(); }
        finally
        {
            foreach (var f in new[] { "walk", "query", "stopAsked" })
                typeof(MappingTheRealm).GetField(f, Any)!.SetValue(null, f == "stopAsked" ? false : null);
            foreach (var (p, v) in saved)
                WalkerRecoveryTests.Prop(p).SetValue(null, v);
        }
    }

    /// <summary>MappingTheRealm with a map that may still be building, and walks that end as the case says.</summary>
    private sealed class FakeMtr
    {
        public const float Reach = 4f;
        private readonly int buildTicks, stopTicks;
        private readonly bool spotEarly, routeEarly, walkEarly, spotLater, routeLater, playerStops;
        private readonly Vector3 spot;
        private int tick, stopAt = -1, walkedTicks;
        private TaskCompletionSource? walk;

        public FakeMtr(Random rng)
        {
            Player = new Vector3(rng.Next(-200, 200), 0, rng.Next(-200, 200));
            Target = Player + new Vector3(30, 1, 20);
            spot = Target + new Vector3(1, -1, 0);
            buildTicks = rng.Next(2) == 0 ? 0 : rng.Next(1, 30);
            stopTicks = rng.Next(4);
            (spotEarly, routeEarly, walkEarly) = (rng.Next(2) == 0, rng.Next(2) == 0, rng.Next(2) == 0);
            (spotLater, routeLater) = (rng.Next(5) != 0, rng.Next(5) != 0);
            playerStops = rng.Next(8) == 0;
        }

        public Vector3 Player { get; }
        public Vector3 Target { get; }
        public List<string> Problems { get; } = new();
        public string Story => $"building {buildTicks} ticks, early spot/route/walk {spotEarly}/{routeEarly}/{walkEarly}, later spot/route {spotLater}/{routeLater}, "
                               + $"stop takes {stopTicks}, player stops {playerStops}";
        public int StopWaits { get; private set; }
        public float Distance { get; private set; } = 40f;
        public bool Walking => walk is { Task.IsCompleted: false };
        public bool ShouldArrive => arrivedOnce;
        private bool arrivedOnce;
        private bool Building => tick < buildTicks;
        private bool HasSpot => Building ? spotEarly && spotLater : spotLater;
        private bool HasRoute => Building ? routeEarly && routeLater : routeLater;

        public void Tick()
        {
            tick++;
            if (!Walking)
            {
                // What the finished map allows; a stop by the player ends the walk.
                arrivedOnce = arrivedOnce || (spotLater && routeLater && !playerStops);
                return;
            }
            if (stopAt >= 0)
            {
                StopWaits++;
                if (tick >= stopAt)
                    walk!.SetCanceled();
                return;
            }
            walkedTicks++;
            if (playerStops)
                walk!.SetCanceled();
            else if (Building && !walkEarly)
                walk!.SetException(new InvalidOperationException("Local movement ended before arrival."));
            else if (walkedTicks > 3)
                Distance = Reach - 1f;
        }

        public object? Call(string gate, object?[] a)
        {
            switch (gate)
            {
                case "MappingTheRealm.ApiVersion":
                case "MappingTheRealm.IsReady":
                    return true;
                case "MappingTheRealm.GetMeshStatus":
                    return (1u, true, true, !Building, Building, Building ? 0.5f : 1f);
                case "MappingTheRealm.GetNearestPointOnMesh":
                    return HasSpot ? spot : null;
                case "MappingTheRealm.CalculatePath":
                    if ((Vector3)a[1]! != spot)
                        Problems.Add($"route asked to {a[1]}, not the spot on the map");
                    return Task.FromResult(HasRoute ? new[] { Player, spot } : Array.Empty<Vector3>());
                case "MappingTheRealm.MoveToWithOptions":
                    if ((Vector3)a[0]! != spot || (bool)a[1]! || a[2] is not MappingTheRealm.MoveOptions { ReplaceOwnRoute: true })
                        Problems.Add($"walk asked to {a[0]}, flying {a[1]}, options {a[2]}");
                    walk = new TaskCompletionSource();
                    (stopAt, walkedTicks) = (-1, 0);
                    return walk.Task;
                case "MappingTheRealm.Stop":
                    if (Walking && stopTicks == 0)
                        walk!.SetCanceled();
                    else if (Walking)
                        stopAt = tick + stopTicks;
                    return null;
                default:
                    Problems.Add($"{gate} called");
                    return null;
            }
        }
    }
}
