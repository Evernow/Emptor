using System.Collections;
using System.Numerics;
using System.Reflection;
using System.Reflection.Emit;
using System.Text.RegularExpressions;
using Emptor.Buying;
using Emptor.GameData;
using Emptor.Planning;
using Emptor.Testing;

namespace Emptor.Tests.General;

/// <summary>Walking (progress, arrival, stuck messages), the plugin's static place tables, and the way back to a housing start.</summary>
internal static class WalkTests
{
    private const float Dt = 1f / 30f;

    public static IEnumerable<SelfTest> Tests()
    {
        yield return GeneralTests.T("Walk", "Steady progress along a winding path is never judged stuck", ctx =>
        {
            var rng = new Random(2020);
            for (var c = 0; c < 400; c++)
            {
                var path = RandomPath(rng, c % 3 == 0);
                var speed = 1f + (float)rng.NextDouble() * 7f;
                var w = new WalkProgress();
                var now = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
                var start = path[0] + Jitter(rng, 0.4f);
                w.Reset(WalkMath.Remaining(start, path, path.Count), now);
                var length = WalkMath.Length(path);
                var t = 0f;
                foreach (var (pos, left) in Follow(path, speed, rng))
                {
                    t += Dt;
                    var remaining = WalkMath.Remaining(pos, path, left);
                    var stuck = w.Update(remaining, now.AddSeconds(t));
                    ctx.Check(!stuck, $"case {c}: judged stuck at {t:0.0}s walking {speed:0.0} y/s, {remaining:0.0}y of a {length:0}y path left ({left} waypoints), " +
                                      $"{Vector3.Distance(pos, path[^1]):0.0}y from its end; path {Show(path)}");
                }
            }
        }, "400 seeded paths (a third of them first leading 60+ y away from where they end), walked at 1-8 y/s with the follower dropping waypoints and the player a little off the line: WalkProgress fed WalkMath.Remaining never reports stuck.");

        yield return GeneralTests.T("Walk", "A walk that stops is judged stuck within the window", ctx =>
        {
            var rng = new Random(2021);
            for (var c = 0; c < 300; c++)
            {
                var path = RandomPath(rng, c % 2 == 0);
                var speed = 1f + (float)rng.NextDouble() * 7f;
                var w = new WalkProgress();
                var now = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
                w.Reset(WalkMath.Remaining(path[0], path, path.Count), now);
                var stopAt = (float)rng.NextDouble() * WalkMath.Length(path) * 0.9f / speed;
                var t = 0f;
                Vector3 pos = path[0];
                var left = path.Count;
                foreach (var (p, l) in Follow(path, speed, rng))
                {
                    if (t >= stopAt)
                        break;
                    t += Dt;
                    (pos, left) = (p, l);
                    ctx.Check(!w.Update(WalkMath.Remaining(pos, path, left), now.AddSeconds(t)), $"case {c}: stuck while still walking at {t:0.0}s");
                }
                var stoppedAt = t;
                var reported = float.NaN;
                for (; t < stoppedAt + (float)w.Window.TotalSeconds + 2; t += Dt)
                {
                    if (w.Update(WalkMath.Remaining(pos, path, left), now.AddSeconds(t)))
                    {
                        reported = t;
                        break;
                    }
                }
                var window = (float)w.Window.TotalSeconds;
                ctx.Check(!float.IsNaN(reported), $"case {c}: stopped at {stoppedAt:0.0}s, never judged stuck");
                ctx.Check(reported <= stoppedAt + window + 3 * Dt, $"case {c}: stopped at {stoppedAt:0.0}s, judged stuck only at {reported:0.0}s (window {window}s)");
                ctx.Check(reported >= stoppedAt + window - (w.MinProgress + 1) / speed - 3 * Dt, $"case {c}: stopped at {stoppedAt:0.0}s, judged stuck already at {reported:0.0}s");
            }
        }, "300 seeded walks that stop part-way (standing still): stuck is reported once the progress window has passed since the last real progress, not before and not much after.");

        yield return GeneralTests.T("Walk", "Progress along a path can be followed from the position alone", ctx =>
        {
            var rng = new Random(2121);
            for (var c = 0; c < 400; c++)
            {
                var path = RandomPath(rng, c % 3 == 0);
                var speed = 1f + (float)rng.NextDouble() * 7f;
                var tracker = new PathTracker(path);
                var w = new WalkProgress();
                var now = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
                var length = WalkMath.Length(path);
                w.Reset(length, now);
                var stopAt = c % 2 == 0 ? float.MaxValue : (float)rng.NextDouble() * length * 0.9f / speed;
                var (t, last, pos) = (0f, length, path[0]);
                foreach (var (p, _) in Follow(path, speed, rng))
                {
                    if (t >= stopAt)
                        break;
                    t += Dt;
                    pos = p;
                    var left = tracker.Remaining(pos);
                    ctx.Check(left <= last + 0.01f, $"case {c}: {left:0.0}y left at {t:0.0}s, more than the {last:0.0}y before");
                    ctx.Check(!w.Update(left, now.AddSeconds(t)), $"case {c}: judged stuck at {t:0.0}s walking {speed:0.0} y/s, {left:0.0}y of {length:0}y left; path {Show(path)}");
                    last = left;
                }
                if (stopAt == float.MaxValue)
                {
                    ctx.Check(last <= BoardWalker.AtSpotSlack, $"case {c}: at the end of a {length:0}y path, {last:0.0}y still counted as left");
                    continue;
                }
                var stuck = false;
                for (var end = t + (float)w.Window.TotalSeconds + 2; t < end && !stuck; t += Dt)
                    stuck = w.Update(tracker.Remaining(pos), now.AddSeconds(t));
                ctx.Check(stuck, $"case {c}: stopped with {last:0.0}y left, never judged stuck");
            }
        }, "400 seeded paths, winding ones too, followed without knowing the follower's waypoint (MappingTheRealm doesn't say): the path left "
           + "never grows, reaches zero at the end, a steady walk is never judged stuck and one that stops always is.");

        yield return GeneralTests.T("Walk", "A walk that ends where the spot was chosen has arrived", ctx =>
        {
            var rng = new Random(2122);
            var n = 0;
            for (var c = 0; c < 5000; c++)
            {
                var target = new Vector3(Coord(rng), Coord(rng) / 10f, Coord(rng));
                var reach = 1f + (float)rng.NextDouble() * 12f;
                // A raised target (an aethernet shard on its plinth) or one below the walkable floor.
                var dy = (float)(rng.NextDouble() * 12 - 4);
                var angle = rng.NextDouble() * Math.PI * 2;
                var flat = c % 10 == 0 ? reach - 0.3f : (float)rng.NextDouble() * reach;
                var spot = target + new Vector3((float)Math.Cos(angle) * flat, -dy, (float)Math.Sin(angle) * flat);
                if (BoardWalker.SpotOutOfReach(spot, target, reach))
                    continue;
                n++;
                var path = RandomPath(rng, false, spot);
                var end = path[^1];
                var arrival = BoardWalker.ArrivalDistance(end, target);
                var what = $"case {c}: reach {reach:0.00}, spot {flat:0.00}y flat / {Vector3.Distance(spot, target):0.00}y 3D from the target";
                ctx.Equal(BoardWalker.WalkEnd.Arrived, BoardWalker.EndOfWalk(true, false, WalkMath.Remaining(end, path, 0), arrival, reach), $"{what}: the path ended at the spot");
                ctx.Equal(BoardWalker.WalkEnd.Arrived, BoardWalker.EndOfWalk(false, true, WalkMath.Remaining(end, path, 1), arrival, reach), $"{what}: stalled on the last waypoint");
                ctx.Equal(BoardWalker.WalkEnd.Arrived, BoardWalker.EndOfWalk(true, false, 0f, reach, reach), $"{what}: ended exactly at the reach");
            }
            ctx.Check(n > 1000, $"only {n} spots in reach");
        }, "5000 seeded targets (raised or sunk up to several yalms), reaches and standing spots the walker's own spot rule accepts: a path ending there, or stalling on its last waypoint, or ending at the reach boundary, is Arrived.");

        yield return GeneralTests.T("Walk", "A path that ends short or a spot out of reach is never arrived", ctx =>
        {
            var rng = new Random(2223);
            for (var c = 0; c < 5000; c++)
            {
                var reach = 1f + (float)rng.NextDouble() * 12f;
                var left = BoardWalker.AtSpotSlack + 0.01f + (float)rng.NextDouble() * 80f;
                var flat = (float)rng.NextDouble() * 200f;
                ctx.Equal(BoardWalker.WalkEnd.Stuck, BoardWalker.EndOfWalk(rng.Next(2) == 0, true, left, flat, reach), $"case {c}: {left:0.0}y of path left, {flat:0.0}y from the target");
                var far = reach + 0.01f + (float)rng.NextDouble() * 50f;
                ctx.Equal(BoardWalker.WalkEnd.SpotOutOfReach, BoardWalker.EndOfWalk(true, false, 0f, far, reach), $"case {c}: path done {far:0.0}y from the target, reach {reach:0.0}");
                ctx.Equal(BoardWalker.WalkEnd.Walking, BoardWalker.EndOfWalk(false, false, left, flat, reach), $"case {c}: still walking");
            }
        }, "The other side of the rule: path left beyond the slack is Stuck, a finished path outside the reach is SpotOutOfReach, a walk that neither ended nor stalled keeps walking.");

        yield return GeneralTests.T("Walk", "The stuck message reports the live distance to the target", ctx =>
        {
            var rng = new Random(2222);
            var labels = new[] { "the board", "your start spot", "the house door" }
                .Concat(MarketCities.All.Select(c => c.LifestreamArg)).ToList();
            for (var c = 0; c < 3000; c++)
            {
                var d = (float)(rng.NextDouble() * 2000);
                var label = labels[rng.Next(labels.Count)];
                var text = BoardWalker.Sentence(BoardWalker.StuckText(d, label));
                var m = Regex.Match(text, @"(\d+)y");
                ctx.Check(m.Success && Math.Abs(int.Parse(m.Groups[1].Value) - d) <= 0.5f + 1e-3f, $"\"{text}\" for {d:0.000}y");
                ctx.Check(text.Contains(label, StringComparison.Ordinal), $"\"{text}\" doesn't name {label}");
            }

            // Where BoardWalker decides "stuck", the distance it reports is Update's live-distance argument.
            var update = typeof(BoardWalker).GetMethod("Update")!;
            var live = update.GetParameters().Single(p => p.ParameterType == typeof(float));
            var il = new IlMethod(update);
            var calls = 0;
            for (var i = 0; i < il.Instructions.Count; i++)
            {
                if (il.Callee(il.Instructions[i]) is not MethodInfo callee || callee.DeclaringType != typeof(BoardWalker)
                    || callee.GetParameters() is not [{ ParameterType: var pt }] || pt != typeof(float) || callee.ReturnType != typeof(BoardWalker.Status))
                    continue;
                calls++;
                var prev = il.Instructions[i - 1];
                var arg = prev.Op == OpCodes.Ldarg_1 ? 1 : prev.Op == OpCodes.Ldarg_S || prev.Op == OpCodes.Ldarg ? (int)prev.Operand : -1;
                ctx.Check(arg == live.Position + 1, $"BoardWalker.Update IL_{il.Instructions[i].Offset:x4} passes {prev.Op} to {callee.Name}, not {live.Name}");
            }
            ctx.Check(calls > 0, "BoardWalker.Update has no stuck call to check (update this test)");
        }, "Over random distances and labels the message's number is the distance it was given; and in BoardWalker.Update every stuck decision (a Status method taking a distance) is given the live distance to the target, not the path left.");

        yield return GeneralTests.T("Walk", "Static place tables have no placeholder rows", ctx =>
        {
            var checkedTables = 0;
            foreach (var f in TableFields())
            {
                checkedTables++;
                var name = $"{f.DeclaringType!.Name}.{f.Name}";
                var value = f.GetValue(null)!;
                if (value is IDictionary dict)
                {
                    ctx.Check(dict.Count > 0, $"{name} is empty");
                    foreach (DictionaryEntry e in dict)
                    {
                        Cell(ctx, $"{name} key {e.Key}", e.Key);
                        Cell(ctx, $"{name}[{e.Key}]", e.Value);
                    }
                }
                else if (value is IEnumerable list and not string)
                {
                    var items = list.Cast<object>().ToList();
                    ctx.Check(items.Count > 0, $"{name} is empty");
                    var dupes = items.GroupBy(i => i).Where(g => g.Count() > 1).Select(g => g.Key).ToList();
                    ctx.Check(dupes.Count == 0, $"{name} lists {string.Join(", ", dupes)} twice");
                    for (var i = 0; i < items.Count; i++)
                        Cell(ctx, $"{name}[{i}]", items[i]);
                }
            }
            ctx.Check(checkedTables >= 8, $"only {checkedTables} tables found");

            // Tables keyed by city must cover exactly the cities; names resolve back to their own city.
            var keys = MarketCities.All.Select(c => c.Key).ToHashSet();
            ctx.Equal(MarketCities.All.Count, keys.Count, "distinct city keys");
            foreach (var f in TableFields().Where(f => f.GetValue(null) is IDictionary d && d.Keys.OfType<string>().Any(keys.Contains)))
            {
                var d = (IDictionary)f.GetValue(null)!;
                var mine = d.Keys.Cast<string>().ToHashSet();
                ctx.Check(mine.SetEquals(keys), $"{f.DeclaringType!.Name}.{f.Name} covers {string.Join(",", mine.Order())}, the cities are {string.Join(",", keys.Order())}");
            }
            foreach (var c in MarketCities.All)
                foreach (var s in c.Aliases.Append(c.Key).Append(c.Display))
                    ctx.Check(MarketCities.Resolve(s)?.Key == c.Key, $"\"{s}\" resolves to {MarketCities.Resolve(s)?.Key ?? "nothing"}, not {c.Key}");

            // Housing: every district has its linked aetheryte and every kind of interior; interiors aren't districts.
            ctx.Check(PlaceTables.DistrictByLinkedAetheryte.Values.ToHashSet().SetEquals(PlaceTables.Districts.Keys), "a district without (or an extra) linked aetheryte");
            ctx.Check(!PlaceTables.Interiors.Keys.Any(PlaceTables.Districts.ContainsKey), "a territory is both a district and an interior");
            foreach (var kind in Enum.GetValues<PlaceTables.Indoor>())
            {
                var count = PlaceTables.Interiors.Values.Count(v => v == kind);
                ctx.Check(count > 0 && count % PlaceTables.Districts.Count == 0, $"{count} {kind} interiors for {PlaceTables.Districts.Count} districts");
            }
            ctx.Note($"{checkedTables} static tables");
        }, "Reflection over every static readonly table in the plugin's game-data, planning and buying code: no empty table, no zero id or key, no empty name, no duplicate entry, no all-zero position (a record's coordinate group is either fully filled or explicitly empty with its territory); city-keyed tables cover exactly the cities; every alias resolves to its own city; every district has its aetheryte and every interior kind.");

        yield return GeneralTests.T("Walk", "A housing start returns to the nearest plot, not the ward entrance", ctx =>
        {
            var rng = new Random(2525);
            var n = 0;
            foreach (var (territory, district) in PlaceTables.Districts)
            {
                for (var c = 0; c < 400; c++)
                {
                    // A ward like Lifestream's data: main division and a subdivision far apart, some plots unknown.
                    var main = new Vector3(Coord(rng), 0, Coord(rng));
                    var sub = main + new Vector3(600 + Coord(rng) / 4, 0, 600 + Coord(rng) / 4);
                    var entrances = Enumerable.Range(0, 60).Select(i => rng.Next(12) == 0 ? (Vector3?)null
                        : (i < 30 ? main : sub) + new Vector3(Coord(rng) / 5, (float)rng.NextDouble() * 20, Coord(rng) / 5)).ToArray();
                    var known = entrances.Select((e, i) => (e, i)).Where(x => x.e is not null).ToList();
                    if (known.Count == 0)
                        continue;
                    var near = known[rng.Next(known.Count)].e!.Value;
                    var at = near + new Vector3(Coord(rng) / 30, (float)rng.NextDouble() * 10, Coord(rng) / 30);
                    var plot = StartAnchors.NearestPlot(at, i => entrances[i]);
                    var best = known.Min(x => ReturnPlanner.Flat(at, x.e!.Value));
                    ctx.Check(plot >= 1 && plot <= 60 && entrances[plot - 1] is { } e && ReturnPlanner.Flat(at, e) <= best,
                        $"{district} case {c}: plot {plot} chosen, the nearest is {best:0.0}y away");

                    var a = new StartAnchor
                    {
                        Kind = StartKind.HousingOutside, WorldName = "Gilgamesh", TerritoryId = territory, DistrictTerritoryId = territory,
                        District = district, Ward = rng.Next(1, 31), Subdivision = plot > 30, Position = at, NearestPlot = plot,
                    };
                    var first = ReturnPlanner.Plan(a, Array.Empty<AetherSpot>(), null, territory, at, new ReturnSettings()).FirstOrDefault();
                    ctx.Check(first?.LiCommand is { } cmd && Regex.IsMatch(cmd, $@"\bp{plot}\b"),
                        $"{district} case {c}: the first way back is \"{first?.LiCommand}\" ({first?.Label}), not plot {plot}");
                    n++;
                }
                ctx.Equal(0, StartAnchors.NearestPlot(Vector3.Zero, _ => null), $"{district}: no plot data gives no plot");
            }
            ctx.Note($"{n} housing starts");
        }, "Random spots near random plots of synthetic wards (main division and a far subdivision, as Lifestream lays them out) in every district: NearestPlot picks the plot whose entrance is nearest on the flat, and the first way back sends Lifestream to that plot's address, not just the ward (whose entrance can be ~1,000 y away). Real plot positions come from Lifestream in game.");
    }

    // ---- paths ----------------------------------------------------------------------

    private static float Coord(Random rng) => (float)(rng.NextDouble() * 1600 - 800);

    private static Vector3 Jitter(Random rng, float r) => new((float)(rng.NextDouble() * 2 - 1) * r, 0, (float)(rng.NextDouble() * 2 - 1) * r);

    /// <summary>A random polyline; <paramref name="detour"/> first leads 60+ y away from where it ends.</summary>
    private static List<Vector3> RandomPath(Random rng, bool detour, Vector3? end = null)
    {
        var p = new Vector3(Coord(rng), (float)rng.NextDouble() * 40, Coord(rng));
        var path = new List<Vector3> { p };
        var heading = rng.NextDouble() * Math.PI * 2;
        if (detour)
        {
            var away = 60 + rng.NextDouble() * 80;
            for (var walked = 0.0; walked < away;)
            {
                var len = 2 + rng.NextDouble() * 12;
                heading += (rng.NextDouble() - 0.5) * 0.4;
                p += new Vector3((float)(Math.Cos(heading) * len), (float)(rng.NextDouble() - 0.5), (float)(Math.Sin(heading) * len));
                path.Add(p);
                walked += len;
            }
            heading += Math.PI;
            for (var walked = 0.0; walked < away * 1.6;)
            {
                var len = 2 + rng.NextDouble() * 12;
                heading += (rng.NextDouble() - 0.5) * 0.4;
                p += new Vector3((float)(Math.Cos(heading) * len), (float)(rng.NextDouble() - 0.5), (float)(Math.Sin(heading) * len));
                path.Add(p);
                walked += len;
            }
        }
        else
        {
            var n = rng.Next(1, 25);
            for (var i = 0; i < n; i++)
            {
                var len = 0.5 + rng.NextDouble() * 15;
                heading += (rng.NextDouble() - 0.5) * 2.5;
                p += new Vector3((float)(Math.Cos(heading) * len), (float)(rng.NextDouble() * 2 - 1), (float)(Math.Sin(heading) * len));
                path.Add(p);
            }
        }
        if (end is { } e)
        {
            // Shift the path so it ends at the spot.
            var shift = e - path[^1];
            path = path.Select(q => q + shift).ToList();
        }
        return path;
    }

    /// <summary>The player following a path at a speed, frame by frame, as vnavmesh does: (position, waypoints left).</summary>
    private static IEnumerable<(Vector3 Pos, int Left)> Follow(List<Vector3> path, float speed, Random rng)
    {
        var pos = path[0];
        var next = 0;
        while (next < path.Count)
        {
            var step = speed * Dt;
            while (step > 0 && next < path.Count)
            {
                var d = Vector3.Distance(pos, path[next]);
                if (d <= step)
                {
                    pos = path[next];
                    step -= d;
                    next++; // the follower drops a waypoint it reaches
                }
                else
                {
                    pos += (path[next] - pos) / d * step;
                    step = 0;
                }
            }
            yield return (pos + Jitter(rng, 0.3f), path.Count - next);
        }
    }

    private static string Show(List<Vector3> path)
        => path.Count <= 6 ? string.Join(" ", path.Select(p => $"({p.X:0},{p.Y:0},{p.Z:0})")) : $"{path.Count} waypoints from ({path[0].X:0},{path[0].Z:0}) to ({path[^1].X:0},{path[^1].Z:0})";

    // ---- tables ---------------------------------------------------------------------

    private static IEnumerable<FieldInfo> TableFields()
        => typeof(MarketCities).Assembly.GetTypes()
            .Where(t => t.Namespace is "Emptor.GameData" or "Emptor.Planning" or "Emptor.Buying")
            .SelectMany(t => t.GetFields(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
            .Where(f => f.IsInitOnly && !f.Name.Contains('<') && IsTable(f.FieldType))
            .OrderBy(f => f.DeclaringType!.Name).ThenBy(f => f.Name);

    private static bool IsTable(Type t)
    {
        if (t == typeof(string) || !typeof(IEnumerable).IsAssignableFrom(t))
            return false;
        var element = t.IsArray ? t.GetElementType()! : t.GetGenericArguments().LastOrDefault();
        return element is not null && (element.IsPrimitive || element.IsEnum || element == typeof(string) || element == typeof(Vector3)
                                       || (element.IsClass && element.Assembly == typeof(MarketCities).Assembly));
    }

    /// <summary>One table cell: no zero ids, no empty names, no all-zero positions; records checked member by member.</summary>
    private static void Cell(TestContext ctx, string where, object? v)
    {
        switch (v)
        {
            case null:
                ctx.Check(false, $"{where} is null");
                return;
            case string s:
                ctx.Check(s.Trim().Length > 0, $"{where} is an empty name");
                return;
            case Enum:
                return;
            case Vector3 p:
                ctx.Check(p != Vector3.Zero, $"{where} is the zero vector");
                return;
            case string[] names:
                ctx.Check(names.Length > 0 && names.All(x => x.Trim().Length > 0), $"{where} has an empty name");
                ctx.Check(names.Distinct(StringComparer.OrdinalIgnoreCase).Count() == names.Length, $"{where} lists a name twice");
                return;
        }
        var t = v.GetType();
        if (t.IsPrimitive)
        {
            ctx.Check(Convert.ToDouble(v, System.Globalization.CultureInfo.InvariantCulture) != 0, $"{where} is 0");
            return;
        }
        if (!t.IsClass || t.Assembly != typeof(MarketCities).Assembly)
            return;

        // A record: strings and nested values as cells; numeric members grouped by name stem
        // ("AnchorTerritory", "AnchorX/Y/Z") are all set or all zero (= explicitly none), never a zero position.
        var props = t.GetProperties(BindingFlags.Public | BindingFlags.Instance).Where(p => p.GetIndexParameters().Length == 0).ToList();
        foreach (var p in props.Where(p => p.PropertyType == typeof(string) || p.PropertyType == typeof(string[])))
            Cell(ctx, $"{where}.{p.Name}", p.GetValue(v));
        var numeric = props.Where(p => p.PropertyType.IsPrimitive && p.PropertyType != typeof(bool)).ToList();
        foreach (var g in numeric.GroupBy(p => Stem(p.Name)).Where(g => g.Count() > 1))
        {
            var zero = g.Where(p => Convert.ToDouble(p.GetValue(v), System.Globalization.CultureInfo.InvariantCulture) == 0).Select(p => p.Name).ToList();
            var xyz = g.Where(p => p.Name.Length > 1 && p.Name[^1] is 'X' or 'Y' or 'Z').ToList();
            var allZero = zero.Count == g.Count();
            var posZero = xyz.Count == 3 && xyz.All(p => zero.Contains(p.Name));
            var idZero = g.Except(xyz).Any(p => zero.Contains(p.Name));
            ctx.Check(allZero || (!posZero && !idZero), $"{where}: {string.Join(", ", g.Select(p => $"{p.Name}={p.GetValue(v)}"))} is a placeholder (half filled or a zero position)");
        }
    }

    private static string Stem(string name)
    {
        var m = Regex.Match(name, "^[A-Z][a-z0-9]*");
        return m.Success ? m.Value : name;
    }
}
