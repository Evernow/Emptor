using System.Reflection;
using Emptor.GameData;
using Emptor.Planning;
using Emptor.Testing;
using Lumina.Excel;
using Lumina.Excel.Sheets;

namespace Emptor.Tests.General;

/// <summary>Worlds: logical data centres (issue 39) and home-region reachability (issue 40), from the World sheet.</summary>
internal static class GameDataWorlds
{
    public static IEnumerable<SelfTest> Tests()
    {
        yield return GeneralTests.T("Worlds", "Every public world reports the game's logical data centre", ctx =>
        {
            var d = GameDataHarness.Require(ctx);
            var truth = Truth(d);
            using var scope = GameDataHarness.Use(d);
            var dcs = d.Sheet<WorldDCGroupType>();
            foreach (var t in truth)
            {
                var w = Worlds.ById(t.Id);
                ctx.Check(w is not null, $"world {t.Id} {t.Name}: unknown to Worlds.ById");
                ctx.Equal(t.Dc, w!.DcName, $"{t.Name} ({t.Id}): data centre");
                ctx.Equal(t.Region, w.RegionId, $"{t.Name}: region");
                ctx.Check(ReferenceEquals(w, Worlds.ByName(t.Name)) && ReferenceEquals(w, Worlds.Resolve(t.Id.ToString())),
                    $"{t.Name}: ById, ByName and Resolve disagree");
                // Truth invariant: the logical DC is a real data centre of the world's own region.
                ctx.Check(dcs.Any(r => r.Name.ExtractText() == t.Dc && r.Region.RowId == t.Region),
                    $"{t.Name}: {t.Dc} is not a WorldDCGroupType row of region {t.Region}");
            }
            foreach (var region in truth.Select(t => t.Region).Distinct())
            {
                var want = truth.Where(t => t.Region == region).Select(t => t.Dc).Distinct().OrderBy(x => x).ToList();
                var got = Worlds.DatacentersInRegion(region).OrderBy(x => x).ToList();
                ctx.Equal(string.Join(",", want), string.Join(",", got), $"data centres of region {region}");
                foreach (var dc in want)
                    ctx.Check(Worlds.IsDatacenter(dc), $"IsDatacenter({dc})");
                if (want.Count > 1)
                    ctx.Check(got.Count > 1, $"region {region} has {want.Count} data centres, Worlds reports only {TestContext.Names(got)}");
            }
            ctx.Check(scope.Logged.Count == 0, $"Worlds logged while loading: {TestContext.Names(scope.Logged)}");
            ctx.Note($"{truth.Count} public worlds, {truth.Select(t => t.Dc).Distinct().Count()} data centres.");
        }, "Truth = the raw World byte right after World.DataCenter (that column holds each region's first DC).");

        yield return GeneralTests.T("Worlds", "Fixture still matches the game", ctx =>
        {
            var d = GameDataHarness.Require(ctx);
            var truth = Truth(d).ToDictionary(t => t.Id);
            var fixture = GameDataWorldFixture.Worlds.ToDictionary(w => w.Id);
            var missing = truth.Values.Where(t => !fixture.ContainsKey(t.Id)).Select(t => $"{t.Id} {t.Name}").ToList();
            var gone = fixture.Values.Where(f => !truth.ContainsKey(f.Id)).Select(f => $"{f.Id} {f.Name}").ToList();
            ctx.Check(missing.Count == 0 && gone.Count == 0,
                $"update GameDataWorldFixture: new public worlds {TestContext.Names(missing)}; no longer public {TestContext.Names(gone)}");
            foreach (var t in truth.Values)
                ctx.Equal((t.Name, t.Dc, t.Region), (fixture[t.Id].Name, fixture[t.Id].Dc, fixture[t.Id].Region), $"fixture world {t.Id}");
        });

        yield return GeneralTests.T("Worlds", "Reachability follows the home region (fixture)", ctx =>
        {
            using var scope = GameDataHarness.Use(null);
            InjectFixture();
            Reachability(ctx, scope, GameDataWorldFixture.Worlds.Select(w => (w.Id, w.Name, w.Dc, w.Region)).ToList());
        }, "Every home world x a current world in another region x every target: v5 and game rules follow the home region.");

        yield return GeneralTests.T("Worlds", "Reachability follows the home region (game)", ctx =>
        {
            var d = GameDataHarness.Require(ctx);
            var truth = Truth(d);
            using var scope = GameDataHarness.Use(d);
            Reachability(ctx, scope, truth);
        });

        yield return GeneralTests.T("Worlds", "No player (logged out, data-centre travel): world calls answer, never throw", ctx =>
        {
            using var scope = GameDataHarness.Use(null);
            InjectFixture();
            scope.ClearPlayer();
            var all = Worlds.AllPublic();
            var calls = typeof(Worlds).GetMethods(BindingFlags.Public | BindingFlags.Static)
                .Where(m => m.GetParameters() is var ps && (ps.Length == 0 || (ps.Length == 1 && ps[0].ParameterType == typeof(WorldInfo) && ps[0].Name == "target")))
                .ToList();
            ctx.Check(calls.Count >= 6, $"too few player-facing Worlds calls found: {TestContext.Names(calls.Select(m => m.Name))}");
            foreach (var m in calls)
            {
                foreach (var target in m.GetParameters().Length == 0 ? new WorldInfo?[] { null } : all.Cast<WorldInfo?>())
                {
                    object? r;
                    try
                    {
                        r = m.Invoke(null, target is null ? null : new object[] { target });
                    }
                    catch (TargetInvocationException e)
                    {
                        throw new TestFailedException($"Worlds.{m.Name}({target?.Name}) with no player threw {e.InnerException?.GetType().Name}: {e.InnerException?.Message}");
                    }
                    var ok = r switch
                    {
                        null => true,
                        bool b => !b,
                        System.Collections.ICollection c => c.Count == 0 || m.Name == nameof(Worlds.AllPublic),
                        _ => m.Name == nameof(Worlds.AllPublic),
                    };
                    ctx.Check(ok, $"Worlds.{m.Name}({target?.Name}) with no player answered {r}: expected nothing / false");
                }
            }
        }, "Every public Worlds call that reads the player (no parameters, or a target world) with no local player.");
    }

    /// <summary>The game's logical DC per public world, independent of Worlds' own column search.</summary>
    public static List<(uint Id, string Name, string Dc, uint Region)> Truth(Lumina.GameData d)
    {
        var worlds = d.Sheet<World>().Where(w => w.IsPublic && w.DataCenter.ValueNullable is { } dc && dc.Region.RowId is >= 1 and <= 4).ToList();
        var raw = d.Excel.GetSheet<RawRow>(null, "World");
        var cols = raw.Columns;
        uint Read(uint id, int col) => Convert.ToUInt32(raw.GetRow(id).ReadColumn(col));
        var dcCol = Enumerable.Range(0, cols.Count)
            .First(i => cols[i].Type.ToString() == "UInt8" && worlds.All(w => Read(w.RowId, i) == w.DataCenter.RowId));
        var next = Enumerable.Range(0, cols.Count).Single(i => cols[i].Offset == cols[dcCol].Offset + 1);
        var dcs = d.Sheet<WorldDCGroupType>();
        return worlds.Select(w =>
        {
            var dc = dcs.GetRow(Read(w.RowId, next));
            return (w.RowId, w.Name.ExtractText(), dc.Name.ExtractText(), w.DataCenter.Value.Region.RowId);
        }).ToList();
    }

    /// <summary>Worlds' lookup tables filled from the fixture (EnsureLoaded then skips the sheets).</summary>
    public static void InjectFixture()
    {
        var byId = new Dictionary<uint, WorldInfo>();
        var byName = new Dictionary<string, WorldInfo>(StringComparer.OrdinalIgnoreCase);
        foreach (var w in GameDataWorldFixture.Worlds)
        {
            var info = new WorldInfo(w.Id, w.Name, w.Dc, w.Region, RegionRules.NameOf(w.Region), true);
            byId[w.Id] = info;
            byName[w.Name] = info;
        }
        GameDataHarness.SetStatic(typeof(Worlds), "byName", byName);
        GameDataHarness.SetStatic(typeof(Worlds), "byId", byId);
    }

    // The travel rules as documented (1 Dec 2026): NA <-> EU, everyone -> Oceania (Materia), Oceania stays home.
    private static bool GameRule(uint home, uint target)
        => target == home || target == RegionRules.Oceania && home != 0
           || (home, target) is (RegionRules.NorthAmerica, RegionRules.Europe) or (RegionRules.Europe, RegionRules.NorthAmerica);

    // v5 calls: home region plus Oceania.
    private static bool V5Rule(uint home, uint target) => target == home || target == RegionRules.Oceania;

    private static void Reachability(TestContext ctx, GameDataHarness.Scope scope, List<(uint Id, string Name, string Dc, uint Region)> worlds)
    {
        var rng = new Random(4040);
        var checks = 0;
        foreach (var h in worlds)
        {
            var home = Worlds.ById(h.Id)!;
            var wantGame = worlds.Where(t => GameRule(h.Region, t.Region)).Select(t => t.Dc).Distinct().OrderBy(x => x).ToList();
            var wantV5 = worlds.Where(t => V5Rule(h.Region, t.Region)).Select(t => t.Dc).Distinct().OrderBy(x => x).ToList();
            ctx.Equal(string.Join(",", wantGame), string.Join(",", Worlds.ReachableDatacenters(home).OrderBy(x => x)), $"home {h.Name}: reachable data centres");
            ctx.Equal(string.Join(",", wantV5), string.Join(",", Worlds.ReachableDatacentersV5(home).OrderBy(x => x)), $"home {h.Name}: v5 reachable data centres");
            var wantRegions = worlds.Where(t => V5Rule(h.Region, t.Region)).Select(t => RegionRules.NameOf(t.Region)).Distinct().OrderBy(x => x);
            ctx.Equal(string.Join(",", wantRegions), string.Join(",", Worlds.ReachableRegionsV5(home).OrderBy(x => x)), $"home {h.Name}: v5 regions");

            // Standing elsewhere (visiting another region, or mid travel) must not change the answer.
            var away = worlds.Where(w => w.Region != h.Region).ToList();
            for (var k = 0; k < 3 && away.Count > 0; k++)
            {
                var cur = away[rng.Next(away.Count)];
                scope.SetPlayer(h.Id, cur.Id);
                foreach (var t in worlds)
                {
                    var target = Worlds.ById(t.Id)!;
                    ctx.Check(Worlds.IsReachableV5(target) == V5Rule(h.Region, t.Region),
                        $"home {h.Name} ({h.Region}) standing on {cur.Name} ({cur.Region}): IsReachableV5({t.Name}, region {t.Region}) = {!V5Rule(h.Region, t.Region)}");
                    ctx.Check(Worlds.IsReachable(target) == GameRule(h.Region, t.Region),
                        $"home {h.Name} ({h.Region}) standing on {cur.Name} ({cur.Region}): IsReachable({t.Name}, region {t.Region}) = {!GameRule(h.Region, t.Region)}");
                    checks += 2;
                }
            }
        }
        scope.ClearPlayer();
        ctx.Note($"{worlds.Count} home worlds, {checks} reachability answers.");
    }
}
