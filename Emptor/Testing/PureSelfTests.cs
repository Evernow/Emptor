using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using Emptor.Buying;
using Emptor.Planning;

namespace Emptor.Testing;

/// <summary>
/// Self-tests for the game-free logic: trip planner, list parser, region rules,
/// and the test framework itself. Synthetic data only — deterministic, instant.
/// </summary>
public static class PureSelfTests
{
    public static IEnumerable<SelfTest> All()
        => PlannerTests().Concat(EstimateTests()).Concat(WalkTests()).Concat(ReturnTests()).Concat(UniqueTests()).Concat(CompatTests()).Concat(BoardTests()).Concat(GatewayPureTests.All()).Concat(TimingTests()).Concat(ReplanTests()).Concat(LogLineTests()).Concat(ParserTests()).Concat(LogSelfTests.All()).Concat(RegionTests()).Concat(FrameworkTests());

    private static SelfTest T(string area, string name, Action<TestContext> body, string description = "")
        => new()
        {
            Area = area, Name = name, Description = description, Kind = TestKind.Offline, Pure = true,
            Body = ctx => { body(ctx); return Task.CompletedTask; },
        };

    // ---- fixtures ------------------------------------------------------------

    public static readonly DateTimeOffset Now = new(2026, 12, 4, 12, 0, 0, TimeSpan.Zero);

    public static readonly PlanWorld Gilgamesh = new(63, "Gilgamesh", "Aether", "North-America");
    public static readonly PlanWorld Jenova = new(40, "Jenova", "Aether", "North-America");
    public static readonly PlanWorld Behemoth = new(78, "Behemoth", "Primal", "North-America");
    public static readonly PlanWorld Excalibur = new(93, "Excalibur", "Primal", "North-America");
    public static readonly PlanWorld Lich = new(36, "Lich", "Light", "Europe");
    public static readonly PlanWorld Ravana = new(21, "Ravana", "Materia", "Oceania");

    public static Dictionary<uint, PlanWorld> Worlds(params PlanWorld[] ws) => ws.ToDictionary(w => w.Id);

    private static Dictionary<uint, PlanWorld> AllWorlds => Worlds(Gilgamesh, Jenova, Behemoth, Excalibur, Lich, Ravana);

    private static MarketListing L(uint item, PlanWorld w, long price, int qty, bool hq = false, double ageHours = 0.25)
        => new(item, w.Id, price, qty, hq, Now.AddHours(-ageHours).ToUnixTimeMilliseconds());

    private static PlanItem I(uint id, int qty, PlanQuality q = PlanQuality.Either, long max = 0,
        PlanOvershoot o = PlanOvershoot.Allow, int pct = 25)
        => new() { ItemId = id, Name = $"Item {id}", Quantity = qty, Quality = q, MaxUnitPrice = max, Overshoot = o, OvershootLimitPercent = pct };

    private static PlannerOptions Opt(TripPreset p = TripPreset.Balanced, Action<PlannerOptions>? tweak = null)
    {
        var o = PlannerOptions.ForPreset(p);
        o.Now = Now;
        tweak?.Invoke(o);
        return o;
    }

    private static TripPlan Plan(IEnumerable<PlanItem> items, IEnumerable<MarketListing> ls, PlannerOptions? o = null,
        PlanWorld? start = null, Dictionary<uint, PlanWorld>? worlds = null)
        => TripPlanner.Plan(items.ToList(), ls.ToList(), worlds ?? AllWorlds, start ?? Gilgamesh, o ?? Opt());

    private static int Qty(TripPlan p, PlanWorld w, uint item)
        => p.Legs.Where(l => l.World.Id == w.Id).SelectMany(l => l.Items).Where(i => i.ItemId == item).Sum(i => i.Quantity);

    // ---- estimate ------------------------------------------------------------

    private static IEnumerable<SelfTest> EstimateTests()
    {
        const string A = "Estimate";

        yield return T(A, "Splits the total into items and tax", ctx =>
        {
            var o = Opt();
            var p = Plan(new[] { I(1, 10) }, new[] { L(1, Gilgamesh, 100, 10) }, o);
            var e = TripEstimator.Estimate(p, o, Gilgamesh, endCommand: false);
            ctx.Equal(1000L, e.ItemsGil, "items");
            ctx.Equal(50L, e.TaxGil, "tax");
            ctx.Equal(p.TotalGil, e.TotalGil, "total matches the plan");
            ctx.Equal(e.TotalGil, e.HighGil, "fresh listings have no upside");
            ctx.Equal(0, e.WorldHops + e.CrossRegionHops, "no hops");
            ctx.Equal(1, e.Purchases, "purchases");
        });

        yield return T(A, "Stale listings widen the high estimate", ctx =>
        {
            var o = Opt();
            var p = Plan(new[] { I(1, 10) }, new[] { L(1, Gilgamesh, 100, 10, ageHours: 20) }, o);
            var e = TripEstimator.Estimate(p, o, Gilgamesh, endCommand: false);
            ctx.Check(e.HighGil > e.TotalGil, $"high {e.HighGil} above the total {e.TotalGil}");
            ctx.Equal((long)Math.Round(1000 * (1 + o.PriceTolerance) * (1 + o.TaxRate)), e.HighGil, "high");
            ctx.Equal(1.0, e.StaleShare, "stale share");
        });

        yield return T(A, "Counts hops by kind and the trip back", ctx =>
        {
            var o = Opt(TripPreset.Cheapest, x => x.EndWorldId = Gilgamesh.Id);
            var p = Plan(new[] { I(1, 50), I(2, 50) }, new[]
            {
                L(1, Gilgamesh, 1000, 50), L(2, Gilgamesh, 1000, 50),
                L(1, Jenova, 10, 50), L(2, Behemoth, 10, 50),
            }, o);
            var e = TripEstimator.Estimate(p, o, Gilgamesh, endCommand: false);
            ctx.Equal(2, e.WorldVisits, "boards");
            ctx.Equal(3, e.WorldHops, "Gilgamesh -> Jenova -> Behemoth -> Gilgamesh, data-centre travel counted as a world hop");
            ctx.Equal(0, e.CrossRegionHops, "cross-region");
            // 3 hops x 25 + 2 boards x (aethernet 10 + walk 5 + open 2.3) + 3.8 between + 2 x 12.5 search + 2 x 5.7 buy
            ctx.Equal(150.0, e.Duration.TotalSeconds, "duration from the measured defaults");
            var withHome = TripEstimator.Estimate(p, o, Gilgamesh, endCommand: true);
            ctx.Check(withHome.Duration > e.Duration, "an end command adds time");
        });

        yield return T(A, "Reports what the plan can't cover", ctx =>
        {
            var o = Opt();
            var p = Plan(new[] { I(1, 30) }, new[] { L(1, Gilgamesh, 100, 10) }, o);
            var e = TripEstimator.Estimate(p, o, null, endCommand: false);
            ctx.Equal(20, e.MissingUnits, "missing units");
            ctx.Equal(1, e.MissingItems, "missing items");
        });

        yield return T(A, "Max trip time leaves out worlds that don't fit", ctx =>
        {
            // Jenova (same DC) and Behemoth (other DC) both save a lot.
            var items = new[] { I(1, 50), I(2, 50) };
            var ls = new[]
            {
                L(1, Gilgamesh, 1000, 50), L(2, Gilgamesh, 1000, 50),
                L(1, Jenova, 10, 50), L(2, Behemoth, 10, 50),
            };
            var free = Opt(TripPreset.Cheapest, x => x.EndWorldId = Gilgamesh.Id);
            var unlimited = Plan(items, ls, free);
            ctx.Equal(2, unlimited.Stops, "no limit: both worlds");

            var limitSecs = TripEstimator.Estimate(unlimited, free, Gilgamesh, false).Duration.TotalSeconds - 60;
            var tight = Opt(TripPreset.Cheapest, x => { x.EndWorldId = Gilgamesh.Id; x.MaxTripMinutes = limitSecs / 60; });
            var p = Plan(items, ls, tight);
            ctx.Check(p.Stops < 2, $"stops {p.Stops} under the time limit (fewer than 2)");
            ctx.Check(TripEstimator.Estimate(p, tight, Gilgamesh, false).Duration.TotalSeconds <= limitSecs, "fits the limit");
            ctx.Check(p.Warnings.Any(w => w.Contains("max trip time", StringComparison.OrdinalIgnoreCase)), "warns that a world was left out");
        });

        yield return T(A, "A limit shorter than buying alone still plans here", ctx =>
        {
            var o = Opt(TripPreset.Cheapest, x => x.MaxTripMinutes = 0.1);
            var p = Plan(new[] { I(1, 10) }, new[] { L(1, Gilgamesh, 100, 10), L(1, Jenova, 1, 10) }, o);
            ctx.Equal(0, p.Stops, "stays put");
            ctx.Equal(10, Qty(p, Gilgamesh, 1), "still buys here");
            ctx.Check(p.Warnings.Any(w => w.Contains("longer than your max trip time", StringComparison.OrdinalIgnoreCase)), "explains");
        });

        yield return T(A, "Long lists can visit more worlds than the old fixed cap", ctx =>
        {
            var spread = new[] { Jenova, Behemoth, Excalibur, Lich, Ravana };
            var items = Enumerable.Range(1, 6).Select(i => I((uint)i, 50)).ToArray();
            var ls = new List<MarketListing>();
            for (var i = 0; i < 6; i++)
            {
                ls.Add(L((uint)(i + 1), Gilgamesh, 10_000, 50));
                ls.Add(L((uint)(i + 1), spread[i % spread.Length], 10, 50));
            }
            var o = Opt(TripPreset.Balanced, x => x.ExcludedWorldIds.Add(Lich.Id));
            var p = Plan(items, ls, o);
            ctx.Check(p.Stops >= 4, $"stops {p.Stops} (4 or more): every saving world is worth a hop");
        });

        yield return T(A, "A board teleport counts only when the cheapest board needs one", ctx =>
        {
            var t = new EstimatorTimings();
            double S(StartBoard b) => Math.Round(TripEstimator.Seconds(Gilgamesh, new[] { Gilgamesh }, null, false, 1, 1, t, null, b), 2);
            ctx.Equal(20.5, S(new StartBoard { AtBoard = true }), "standing at a board: open 2.3 + search 12.5 + buy 5.7");
            ctx.Equal(35.5, S(new StartBoard()), "in a city: + aethernet 10 + walk 5");
            ctx.Equal(49.0, S(new StartBoard { Teleport = true }), "a paid board: + teleport 13.5");
        });

        yield return T(A, "A board outside a world-change city adds the teleport before the next hop", ctx =>
        {
            var t = new EstimatorTimings();
            double S(bool gateway) => TripEstimator.Seconds(Gilgamesh, new[] { Gilgamesh, Jenova }, null, false, 0, 0, t, null,
                new StartBoard { Aethernet = false, Gateway = gateway });
            ctx.Equal(t.Teleport, Math.Round(S(false) - S(true), 2), "one teleport to Gridania, Limsa or Ul'dah");
            var last = TripEstimator.Seconds(Gilgamesh, new[] { Gilgamesh }, null, false, 0, 0, t, null,
                new StartBoard { Aethernet = false, Gateway = false });
            ctx.Equal(Math.Round(t.Walk + t.OpenBoard, 2), Math.Round(last, 2), "no hop after it: no teleport");
        });

        yield return T(A, "Time left: the stop in progress, the stops ahead and the way back", ctx =>
        {
            var t = new EstimatorTimings();
            var legs = new[] { new RemainingLeg(Jenova, 1, 2, InProgress: true), new RemainingLeg(Behemoth, 1, 1) };
            var left = TripEstimator.RemainingSeconds(Jenova, legs, Gilgamesh, false, t);
            // 2 x 12.5 + 3 x 5.7, hop 25 + board 17.3 + between 3.8, hop home 25
            ctx.Equal(113.2, Math.Round(left, 1), "seconds left");
            var lastStop = TripEstimator.RemainingSeconds(Jenova, new[] { new RemainingLeg(Jenova, 1, 1, InProgress: true) }, null, false, t);
            ctx.Equal(18.2, Math.Round(lastStop, 1), "last stop, staying: one search and one purchase");
        });

        yield return T(A, "Formats durations", ctx =>
        {
            ctx.Equal("under a minute", TripEstimator.FormatDuration(TimeSpan.FromSeconds(20)), "short");
            ctx.Equal("about 12 min", TripEstimator.FormatDuration(TimeSpan.FromMinutes(12)), "minutes");
            ctx.Equal("about 1 h 5 min", TripEstimator.FormatDuration(TimeSpan.FromMinutes(65)), "hours");
        });
    }

    // ---- walking to a board -------------------------------------------------

    private static IEnumerable<SelfTest> WalkTests()
    {
        const string A = "Walking";

        yield return T(A, "Remaining distance follows the path, not a straight line", ctx =>
        {
            // A U-shaped route: out 10, across 10, back 10. Start and end are 10 apart.
            var path = new List<System.Numerics.Vector3> { new(0, 0, 10), new(10, 0, 10), new(10, 0, 0) };
            var start = new System.Numerics.Vector3(0, 0, 0);
            ctx.Equal(30f, Emptor.GameData.WalkMath.Remaining(start, path, 3), "at the start");
            ctx.Equal(15f, Emptor.GameData.WalkMath.Remaining(new(5, 0, 10), path, 2), "halfway across");
            ctx.Equal(0f, Emptor.GameData.WalkMath.Remaining(new(10, 0, 0), path, 0), "arrived");
        });

        yield return T(A, "A winding route that moves away from the board isn't 'stuck'", ctx =>
        {
            var w = new Emptor.GameData.WalkProgress { MinProgress = 2f, Window = TimeSpan.FromSeconds(6) };
            var t0 = Now.UtcDateTime;
            w.Reset(30f, t0);
            // Walking away from the board but along the path: remaining keeps dropping.
            var stuck = false;
            for (var i = 1; i <= 10; i++)
                stuck |= w.Update(30f - i * 3f, t0.AddSeconds(i));
            ctx.Check(!stuck, "steady progress along the path");
        });

        yield return T(A, "A path that ends at its standing spot arrives; only a short stop can be the map", ctx =>
        {
            // Sapphire Avenue Exchange: the path ended 0 y from its spot, 4 y from the raised shard, reach 4.
            ctx.Equal(BoardWalker.WalkEnd.Arrived, BoardWalker.EndOfWalk(true, false, 0f, 3.6f, 4f), "at the spot, in reach flat");
            ctx.Equal(BoardWalker.WalkEnd.Arrived, BoardWalker.EndOfWalk(true, false, 0f, 4.4f, BoardChooser.ShardUseFlat), "a shard at Lifestream's range");
            ctx.Equal(BoardWalker.WalkEnd.SpotOutOfReach, BoardWalker.EndOfWalk(true, false, 0.4f, 6f, 4f), "at the spot, out of reach: no rebuild");
            ctx.Equal(BoardWalker.WalkEnd.Stuck, BoardWalker.EndOfWalk(true, false, 12f, 14f, 4f), "path ended 12 y short");
            ctx.Equal(BoardWalker.WalkEnd.Stuck, BoardWalker.EndOfWalk(false, true, 20f, 22f, 4f), "stalled mid-path");
            ctx.Equal(BoardWalker.WalkEnd.Walking, BoardWalker.EndOfWalk(false, false, 20f, 22f, 4f), "still walking");
            ctx.Check(BoardChooser.ShardUseFlat < BoardChooser.LifestreamShardRange, "inside Lifestream's range");
        });

        yield return T(A, "Shuffling in place is 'stuck' after the window", ctx =>
        {
            var w = new Emptor.GameData.WalkProgress { MinProgress = 2f, Window = TimeSpan.FromSeconds(6) };
            var t0 = Now.UtcDateTime;
            w.Reset(45f, t0);
            // The FC-yard run: 45, 44, 45, 43.5, 45 and so on, never 2 y better.
            var values = new[] { 44f, 45f, 43.5f, 45f, 44.2f, 45f, 43.9f };
            var stuckAt = -1;
            for (var i = 0; i < values.Length; i++)
                if (w.Update(values[i], t0.AddSeconds(i + 1)) && stuckAt < 0) stuckAt = i + 1;
            ctx.Equal(7, stuckAt, "seconds until stuck");
        });

        yield return T(A, "Samples cover a segment without its endpoints", ctx =>
        {
            var pts = Emptor.GameData.WalkMath.Samples(new(0, 0, 0), new(2, 0, 0), 0.5f).ToList();
            ctx.Equal(3, pts.Count, "points");
            ctx.Equal(0.5f, pts[0].X, "first");
            ctx.Equal(1.5f, pts[^1].X, "last");
            ctx.Equal(0, Emptor.GameData.WalkMath.Samples(new(0, 0, 0), new(0.3f, 0, 0), 0.5f).Count(), "short segment");
        });
    }

    // ---- going back to where the trip started ---------------------------------

    private static IEnumerable<SelfTest> ReturnTests()
    {
        const string A = "Return to start";
        static System.Numerics.Vector3 V(float x, float z) => new(x, 0, z);
        var walk = new ReturnSettings { WalkYalms = 120, Fallback = ReturnFallback.Stay };
        var prices = new List<PricedAetheryte>
        {
            new(9, 130, "Ul'dah - Steps of Nald", 300),
            new(17, 140, "Horizon", 180),
            new(24, 156, "Revenant's Toll", 0), // free destination: never "cheapest"
        };

        yield return T(A, "Places are sorted into the right kinds", ctx =>
        {
            ctx.Equal(StartKind.NoTeleport, PlaceTables.Classify(1252, 61, canTeleport: false), "a field operation");
            ctx.Equal(StartKind.HousingOutside, PlaceTables.Classify(339, 13, true), "Mist outside");
            ctx.Equal(StartKind.HouseInside, PlaceTables.Classify(650, 14, true), "a Shirogane house");
            ctx.Equal(StartKind.HouseRoom, PlaceTables.Classify(984, 14, true), "an Empyreum workshop");
            ctx.Equal(StartKind.ApartmentInside, PlaceTables.Classify(608, 14, true), "a Topmast apartment");
            ctx.Equal(StartKind.ApartmentLobby, PlaceTables.Classify(574, 14, true), "a lobby");
            ctx.Equal(StartKind.HouseInside, PlaceTables.Classify(4000, 14, true), "an unknown interior");
            ctx.Equal(StartKind.Inn, PlaceTables.Classify(178, 2, true), "the Hourglass");
            ctx.Equal(StartKind.Island, PlaceTables.Classify(1055, 49, true), "Island Sanctuary");
            ctx.Equal(StartKind.Firmament, PlaceTables.Classify(886, 21, true), "Firmament");
            ctx.Equal(StartKind.OpenWorld, PlaceTables.Classify(351, 15, true), "the Rising Stones");
            ctx.Equal(1, ReturnPlanner.InnIndexFor(130), "Ul'dah's inn index");
            ctx.Equal(-1, ReturnPlanner.InnIndexFor(140), "not an inn city");
        });

        yield return T(A, "A city start goes to the nearest shard, then walks", ctx =>
        {
            var a = new StartAnchor { WorldName = "Gilgamesh", TerritoryId = 131, ZoneName = "Steps of Thal", Position = V(100, 100), LinkedAetheryteId = 9, Prices = prices };
            var spots = new List<AetherSpot>
            {
                new(9, 9, 130, V(-140, -10), "Ul'dah - Steps of Nald", true),
                new(33, 9, 131, V(90, 80), "Sapphire Avenue Exchange", true),
                new(34, 9, 131, V(-50, 150), "Gold Court", true),
                new(35, 9, 131, V(95, 95), "Locked shard", false),
            };
            var ways = ReturnPlanner.Plan(a, spots, spots[0], currentTerritory: 0, default, walk);
            var first = ways[0];
            ctx.Equal(9u, first.TeleportTo, "teleports to Ul'dah");
            ctx.Equal(33u, first.AethernetTo, "then the nearest unlocked shard");
            ctx.Equal(ReturnTier.Exact, first.Tier, "close enough to walk");
            ctx.Check(first.WalkTo == a.Position, "walks to the exact spot");
            ctx.Check(ways.Any(w => w.Tier == ReturnTier.Linked && w.TeleportTo == 9 && w.AethernetTo == 0), "the city aetheryte is a fallback");
            ctx.Equal(17u, ways.Last().TeleportTo, "cheapest teleport last (Horizon, 180 gil; the free one is ignored)");
        });

        yield return T(A, "Too far from any aetheryte to walk: stops at the nearest one", ctx =>
        {
            var a = new StartAnchor { WorldName = "Gilgamesh", TerritoryId = 140, ZoneName = "Western Thanalan", Position = V(500, 500) };
            var spots = new List<AetherSpot> { new(17, 17, 140, V(0, 0), "Horizon", true), new(18, 18, 140, V(300, 350), "Vesper Bay", true) };
            var ways = ReturnPlanner.Plan(a, spots, null, 0, default, walk);
            ctx.Equal(18u, ways[0].TeleportTo, "the closer aetheryte");
            ctx.Equal(ReturnTier.Nearest, ways[0].Tier, "not walkable");
            ctx.Check(ways[0].WalkTo is null, "no walk");
        });

        yield return T(A, "Already in the start zone and close: just walk", ctx =>
        {
            var a = new StartAnchor { WorldName = "Gilgamesh", TerritoryId = 140, ZoneName = "Western Thanalan", Position = V(500, 500) };
            var spots = new List<AetherSpot> { new(17, 17, 140, V(0, 0), "Horizon", true) };
            var ways = ReturnPlanner.Plan(a, spots, null, currentTerritory: 140, V(450, 470), walk);
            ctx.Check(ways[0].WalkOnly, "first way is a walk");
            ctx.Check(ways.Skip(1).Any(w => w.TeleportTo == 17), "teleport is the next try");
        });

        yield return T(A, "Housing: plot address, ward, then the city", ctx =>
        {
            var a = new StartAnchor
            {
                Kind = StartKind.HousingOutside, WorldName = "Gilgamesh", TerritoryId = 641, ZoneName = "Shirogane",
                District = "shirogane", DistrictTerritoryId = 641, Ward = 5, Plot = 12, LinkedAetheryteId = 111, Position = V(10, 10),
            };
            var linked = new AetherSpot(111, 111, 628, V(0, 0), "Kugane", true);
            var ways = ReturnPlanner.Plan(a, new List<AetherSpot>(), linked, 0, default, walk);
            ctx.Equal("Gilgamesh shirogane w5 p12", ways[0].LiCommand, "plot address");
            ctx.Equal(5, ways[0].ExpectWard, "checks the ward");
            ctx.Equal("Gilgamesh shirogane w5", ways[1].LiCommand, "then the ward");
            ctx.Equal(111u, ways[2].TeleportTo, "then Kugane");
        });

        yield return T(A, "Housing, off any plot: the nearest plot's address, then a walk", ctx =>
        {
            // Ward-only addresses land at the main division's entrance, ~940 y from a subdivision spot.
            var a = new StartAnchor
            {
                Kind = StartKind.HousingOutside, WorldName = "Midgardsormr", TerritoryId = 641, ZoneName = "Shirogane",
                District = "shirogane", DistrictTerritoryId = 641, Ward = 3, Subdivision = true, NearestPlot = 45,
                LinkedAetheryteId = 111, Position = V(10, 10),
            };
            var linked = new AetherSpot(111, 111, 628, V(0, 0), "Kugane", true);
            var ways = ReturnPlanner.Plan(a, new List<AetherSpot>(), linked, 0, default, walk);
            ctx.Equal("Midgardsormr shirogane w3 p45", ways[0].LiCommand, "the nearest plot");
            ctx.Equal(ReturnTier.Exact, ways[0].Tier, "exact");
            ctx.Equal(a.Position, ways[0].WalkTo, "then walks to the spot");
            ctx.Equal("Midgardsormr shirogane w3", ways[1].LiCommand, "then the ward");
            ctx.Check(a.Describe().Contains("ward 3 (subdivision), near plot 45", StringComparison.Ordinal), a.Describe());
            a.NearestPlot = 0;
            ctx.Equal("Midgardsormr shirogane w3", ReturnPlanner.Plan(a, new List<AetherSpot>(), linked, 0, default, walk)[0].LiCommand, "unknown plot: the ward");
        });

        yield return T(A, "Inside a house: address, then in through the door", ctx =>
        {
            var hall = new StartAnchor
            {
                Kind = StartKind.HouseInside, WorldName = "Gilgamesh", TerritoryId = 283, ZoneName = "Private House - Mist",
                District = "mist", DistrictTerritoryId = 339, Ward = 3, Plot = 40, Position = V(1, 2),
            };
            var w = ReturnPlanner.Plan(hall, new List<AetherSpot>(), null, 0, default, walk)[0];
            ctx.Equal("Gilgamesh mist w3 p40", w.LiCommand, "address");
            ctx.Check(w.EnterHouse, "goes inside");
            ctx.Equal(339u, w.ExpectTerritory, "arrives outside first");
            ctx.Check(w.WalkTo is not null, "walks to the spot inside");

            hall.Kind = StartKind.HouseRoom;
            var room = ReturnPlanner.Plan(hall, new List<AetherSpot>(), null, 0, default, walk)[0];
            ctx.Check(room.EnterHouse && room.WalkTo is null, "workshop/chambers: stops in the hall");
        });

        yield return T(A, "Apartment and inn use Lifestream's own commands", ctx =>
        {
            var apt = new StartAnchor
            {
                Kind = StartKind.ApartmentInside, WorldName = "Gilgamesh", TerritoryId = 608, ZoneName = "Topmast Apartment",
                District = "mist", DistrictTerritoryId = 339, Ward = 7, Room = 21, Subdivision = true,
            };
            var w = ReturnPlanner.Plan(apt, new List<AetherSpot>(), null, 0, default, walk)[0];
            ctx.Equal("Gilgamesh mist w7 a21 sub", w.LiCommand, "apartment address");
            ctx.Equal(21, w.ExpectRoom, "checks the room");

            var inn = new StartAnchor { Kind = StartKind.Inn, WorldName = "Gilgamesh", TerritoryId = 178, ZoneName = "The Hourglass", InnIndex = 1 };
            ctx.Equal("inn 2", ReturnPlanner.Plan(inn, new List<AetherSpot>(), null, 0, default, walk)[0].LiCommand, "inn");
        });

        yield return T(A, "No aetheryte of its own: the linked one, then home point if allowed", ctx =>
        {
            var a = new StartAnchor { WorldName = "Gilgamesh", TerritoryId = 351, ZoneName = "The Rising Stones", LinkedAetheryteId = 24, Prices = prices };
            var linked = new AetherSpot(24, 24, 156, V(0, 0), "Revenant's Toll", true);
            var ways = ReturnPlanner.Plan(a, new List<AetherSpot>(), linked, 0, default,
                new ReturnSettings { WalkYalms = 120, Fallback = ReturnFallback.HomePoint });
            ctx.Equal(ReturnTier.Linked, ways[0].Tier, "linked first");
            ctx.Equal(24u, ways[0].TeleportTo, "Revenant's Toll");
            ctx.Equal(ReturnTier.Cheapest, ways[1].Tier, "then the cheapest teleport");
            ctx.Check(ways[^1].HomePoint, "home point last");
        });
    }

    // ---- unique items -----------------------------------------------------------

    private static IEnumerable<SelfTest> UniqueTests()
    {
        const string A = "Unique items";

        yield return T(A, "A unique item is capped at one, none when one is held", ctx =>
        {
            ctx.Equal(1, UniqueRules.Cap(1, 0), "wants 1, holds none");
            ctx.Equal(1, UniqueRules.Cap(5, 0), "wants 5, holds none");
            ctx.Equal(0, UniqueRules.Cap(1, 1), "wants 1, holds 1");
            ctx.Equal(0, UniqueRules.Cap(3, 2), "wants 3, holds 2 (stale count)");
            ctx.Equal(0, UniqueRules.Cap(0, 0), "a listing read stays a read");
            ctx.Equal(0, UniqueRules.Cap(0, 1), "a listing read when one is held");
        });

        yield return T(A, "The note says why the quantity changed", ctx =>
        {
            ctx.Check(UniqueRules.Note("Pince-nez", 1, 0) is null, "no note when nothing changes");
            ctx.Check(UniqueRules.Note("Pince-nez", 0, 1) is null, "no note for a listing read");
            ctx.Check(UniqueRules.Note("Pince-nez", 3, 0)?.Contains("buys 1 instead of 3") == true, "lowered to one");
            ctx.Check(UniqueRules.Note("Pince-nez", 2, 1)?.Contains("already have one") == true, "skipped");
        });
    }

    // ---- API compatibility -----------------------------------------------------

    private static IEnumerable<SelfTest> CompatTests()
    {
        const string A = "API compatibility";

        yield return T(A, "Overshoot limit counts only what's still needed", ctx =>
        {
            // 10 wanted, 6 bought, 4 left, 25% limit: cap = 4 + 3 = 7 (v5 refused 5 here: 6 + 5 > 7).
            ctx.Check(OvershootRules.LimitAllows(5, 4, 10, 25), "takes 5 after a first buy");
            ctx.Check(OvershootRules.LimitAllows(7, 4, 10, 25), "takes 7");
            ctx.Check(!OvershootRules.LimitAllows(8, 4, 10, 25), "skips 8");
            ctx.Check(OvershootRules.LimitAllows(13, 10, 10, 25) && !OvershootRules.LimitAllows(14, 10, 10, 25), "before any buy: cap is 10 + 3 = 13 (2.5 rounds up), 14 is skipped");
        });

        yield return T(A, "SubmitOrder world rule: home region + Oceania", ctx =>
        {
            ctx.Check(RegionRules.V5Allowed(RegionRules.NorthAmerica).SequenceEqual(new[] { RegionRules.NorthAmerica, RegionRules.Oceania }), "NA");
            ctx.Check(RegionRules.V5Allowed(RegionRules.Europe).SequenceEqual(new[] { RegionRules.Europe, RegionRules.Oceania }), "EU");
            ctx.Check(RegionRules.V5Allowed(RegionRules.Japan).SequenceEqual(new[] { RegionRules.Japan, RegionRules.Oceania }), "JP");
            ctx.Check(RegionRules.V5Allowed(RegionRules.Oceania).SequenceEqual(new[] { RegionRules.Oceania }), "OC");
            ctx.Check(!RegionRules.V5Allowed(RegionRules.NorthAmerica).Contains(RegionRules.Europe)
                && RegionRules.GameAllowed(RegionRules.NorthAmerica).Contains(RegionRules.Europe), "EU is v6-only for NA");
        });
    }

    // ---- planner -------------------------------------------------------------

    // ---- cheapest board ------------------------------------------------------------

    private static IEnumerable<SelfTest> BoardTests()
    {
        const string A = "Cheapest board";
        static System.Numerics.Vector3 V(float x, float z) => new(x, 0, z);
        const uint Shirogane = 641;
        var t = new EstimatorTimings();
        List<BoardOption> Boards(long kugane = 400) => new()
        {
            new("uldah", "Ul'dah", 9, 130, 131, true, 1000),
            new("limsa", "Limsa Lominsa", 8, 129, 129, false, 1100),
            new("gridania", "Gridania", 2, 132, 133, true, 1200),
            new("ishgard", "Foundation", 70, 418, 419, true, 1500),
            new("kugane", "Kugane", 111, 628, 628, true, kugane),
            new("crystarium", "The Crystarium", 133, 819, 819, true, null), // not attuned
        };

        yield return T(A, "In Ul'dah, the Ul'dah board is free", ctx =>
        {
            foreach (var terr in new uint[] { 130, 131 })
                foreach (var hops in new[] { false, true })
                {
                    var c = BoardChooser.Choose(Boards(), terr, hops, 1000, t)!;
                    ctx.Equal("uldah", c.Option.Key, $"territory {terr}, more hops {hops}");
                    ctx.Equal(0L, c.Gil, "gil");
                    ctx.Equal("Using the Ul'dah board: free from here", c.Reason, "log line");
                }
        });

        yield return T(A, "From Shirogane with hops to follow: a world-change city unless Kugane plus that teleport is cheaper", ctx =>
        {
            var c = BoardChooser.Choose(Boards(), Shirogane, true, 1000, t)!;
            ctx.Equal("uldah", c.Option.Key, "Kugane 400 + 1,000 to Ul'dah later costs more than Ul'dah now");
            var cheapGate = BoardChooser.Choose(Boards(), Shirogane, true, 300, t)!;
            ctx.Equal("kugane", cheapGate.Option.Key, "Kugane 400 + 300 beats Ul'dah 1,000");
            ctx.Equal(700L, cheapGate.Gil, "board plus the later teleport");
            ctx.Equal("Using the Kugane board: 400 gil teleport, then 300 gil to a world-change city", cheapGate.Reason, "log line");
        });

        yield return T(A, "On the last stop the plain cheapest board wins", ctx =>
        {
            var c = BoardChooser.Choose(Boards(), Shirogane, false, 1000, t)!;
            ctx.Equal("kugane", c.Option.Key, "Kugane 400 is the cheapest teleport");
            ctx.Equal("Using the Kugane board: 400 gil teleport", c.Reason, "log line");
        });

        yield return T(A, "Ties go to the quicker route; unattuned cities are skipped", ctx =>
        {
            var c = BoardChooser.Choose(Boards(kugane: 1000), Shirogane, false, 1000, t)!;
            ctx.Equal("uldah", c.Option.Key, "1,000 each: Ul'dah comes first and is no slower");
            var atKugane = BoardChooser.Choose(Boards(), 628, true, 1000, t)!;
            ctx.Equal("kugane", atKugane.Option.Key, "at the Kugane board: 0 + 1,000 later ties Ul'dah 1,000 now, and no aethernet is quicker");
            var none = BoardChooser.Choose(new List<BoardOption> { new("crystarium", "The Crystarium", 133, 819, 819, true, null) }, Shirogane, false, null, t);
            ctx.Check(none is null, "nothing attuned: no choice (falls back to \"/li mb\")");
        });

        yield return T(A, "Before a hop: the free aethernet when Lifestream would pay a teleport", ctx =>
        {
            var thal = new List<AetherSpot>
            {
                new(33, 9, 131, V(90, 80), "Sapphire Avenue Exchange", true),
                new(34, 9, 131, V(-50, 150), "Gold Court", true),
                new(35, 9, 131, V(98, 98), "Locked shard", false),
            };
            var s = BoardChooser.GatewayDetour(V(100, 100), thal)!;
            ctx.Equal(33u, s.WalkTo.Id, "the nearest unlocked shard");
            ctx.Equal(9u, s.AethernetTo, "then the aethernet to Ul'dah - Steps of Nald");

            var nald = new List<AetherSpot>
            {
                new(9, 9, 130, V(0, 0), "Ul'dah - Steps of Nald", true),
                new(36, 9, 130, V(75, 0), "Adventurers' Guild", true),
            };
            ctx.Check(BoardChooser.GatewayDetour(V(20, 0), nald) is null, "within 30 y: Lifestream walks there itself");
            var far = BoardChooser.GatewayDetour(V(80, 0), nald)!;
            ctx.Equal(36u, far.WalkTo.Id, "far side of Nald: the nearer shard");
            ctx.Equal(9u, far.AethernetTo, "aethernet back to the aetheryte");
            var near = BoardChooser.GatewayDetour(V(-40, 0), nald)!;
            ctx.Equal(9u, near.WalkTo.Id, "just out of range: walk to the aetheryte");
            ctx.Equal(0u, near.AethernetTo, "no aethernet needed");

            var kugane = new List<AetherSpot> { new(111, 111, 628, V(0, 0), "Kugane", true), new(112, 111, 628, V(90, 0), "Kogane Dori", true) };
            ctx.Check(BoardChooser.GatewayDetour(V(90, 0), kugane) is null, "not a world-change city: nothing to save");
        });
    }

    // ---- re-planning with what the boards showed ---------------------------------------

    private static IEnumerable<SelfTest> ReplanTests()
    {
        const string A = "Re-plan";
        var nowMs = Now.ToUnixTimeMilliseconds();
        MarketListing Seen(uint item, PlanWorld w, long price, int qty) => new(item, w.Id, price, qty, false, nowMs);

        yield return T(A, "An item listed only on a visited world is planned from what its board showed", ctx =>
        {
            var observed = new Dictionary<(uint World, uint Item), List<MarketListing>>
            {
                [(Gilgamesh.Id, 1)] = new() { Seen(1, Gilgamesh, 2400, 6) },
                [(Jenova.Id, 2)] = new(), // Jenova's board had none of item 2
            };
            var universalis = new[] { L(2, Jenova, 10, 5, ageHours: 0.1), L(2, Behemoth, 50, 5) };
            var ls = ObservedListings.Overlay(universalis, observed).ToList();
            ctx.Check(ls.All(l => !(l.WorldId == Jenova.Id && l.ItemId == 2)), "an empty board drops that world for the item");
            var p = Plan(new[] { I(1, 6), I(2, 5) }, ls, Opt(TripPreset.Cheapest));
            ctx.Equal(6, Qty(p, Gilgamesh, 1), "item 1 planned on the visited world");
            ctx.Equal(2640L, p.Legs.SelectMany(l => l.Items).Single(i => i.ItemId == 1).MaxUnitPrice, "limit from the observed 2,400 + 10 %");
            ctx.Equal(5, Qty(p, Behemoth, 2), "item 2 goes elsewhere");
            ctx.Equal(ListingConfidence.Fresh, p.Legs.SelectMany(l => l.Items).Single(i => i.ItemId == 1).Confidence, "observed listings count as fresh");
        });

        yield return T(A, "An item a partly successful re-plan can't place still gets its reason", ctx =>
        {
            var p = Plan(new[] { I(1, 5), I(2, 6, max: 2000) },
                new[] { L(1, Gilgamesh, 100, 5), L(2, Jenova, 2400, 6) }, Opt(TripPreset.Cheapest));
            ctx.Equal(5, Qty(p, Gilgamesh, 1), "item 1 is placed");
            ctx.Check(p.Unplannable.Any(u => u.ItemId == 2), "item 2 isn't");

            var t = new Trip { LogToFile = false };
            t.Request.Items.Add(new TripRequestItem { ItemId = 2, ItemName = "Cobalt Joint Plate", Quantity = 6, MaxUnitPrice = 2000 });
            t.Items["1:0"] = new TripItemProgress { ItemId = 1, Name = "Item 1", Key = "1:0", ToBuy = 5 };
            t.Items["2:0"] = new TripItemProgress { ItemId = 2, Name = "Cobalt Joint Plate", Key = "2:0", ToBuy = 6, CheapestSeenPrice = 2400, CheapestSeenWorld = "Balmung" };
            var said = new List<string>();
            TripRunner.ExplainShort(t, p, said.Add);
            ctx.Equal("Re-planned", t.Items["1:0"].Status, "the placed item");
            ctx.Equal("cheapest seen 2,400 on Balmung, above your limit of 2,000", t.Items["2:0"].MissingReason, "the reason");
            ctx.Equal(t.Items["2:0"].MissingReason, t.Items["2:0"].Status, "shown as its status");
            ctx.Check(said.Any(s => s.StartsWith("Cobalt Joint Plate: cheapest seen 2,400", StringComparison.Ordinal)), "said in the trip log");
            ctx.Check(t.Log.Any(l => l.Contains("Cobalt Joint Plate: cheapest seen", StringComparison.Ordinal)), "noted on the trip");
            var missing = TripRunner.Missing(t);
            ctx.Equal(2, missing.Count, "both are still short until bought");
            ctx.Check(missing.Single(m => m.Item.ItemId == 2).Reason.Contains("above your limit", StringComparison.Ordinal), "the end list carries it");
        });

        yield return T(A, "Missing reasons", ctx =>
        {
            ctx.Equal("no listings on any reachable world", ObservedListings.MissingReason(null, null, 0, null), "nothing anywhere");
            ctx.Equal("every listing is above your max of 2,000 gil", ObservedListings.MissingReason(null, null, 2000, "Every listing is above your max of 2,000 gil."), "planner reason");
            ctx.Equal("cheapest seen 1,500 on Lich, but not enough was listed", ObservedListings.MissingReason(1500, "Lich", 2000, null), "seen within the limit");
        });
    }

    // ---- listings gate and log lines -------------------------------------------------

    private static IEnumerable<SelfTest> LogLineTests()
    {
        const string A = "Log lines";
        TimeSpan Ms(int ms) => TimeSpan.FromMilliseconds(ms);

        yield return T(A, "Listings are read only once every announced page has arrived", ctx =>
        {
            // The Gridania capture: 82 announced, 20 arrived, count steady 700 ms, 870 ms in.
            ctx.Equal(ListingsDecision.Wait, ListingsGate.Decide(82, 20, Ms(700), Ms(870)), "partial pages wait");
            ctx.Equal(ListingsDecision.Wait, ListingsGate.Decide(82, 82, Ms(100), Ms(3300)), "count just changed");
            ctx.Equal(ListingsDecision.Read, ListingsGate.Decide(82, 82, Ms(700), Ms(3300)), "all arrived");
            ctx.Equal(ListingsDecision.Read, ListingsGate.Decide(81, 82, Ms(700), Ms(800)), "one bought since: still complete");
            ctx.Equal(ListingsDecision.ReadFallback, ListingsGate.Decide(82, 30, Ms(4000), Ms(5100)), "5 s fallback");
            ctx.Equal(ListingsDecision.Wait, ListingsGate.Decide(0, 0, Ms(2000), Ms(2000)), "empty, too soon");
            ctx.Equal(ListingsDecision.NoListings, ListingsGate.Decide(0, 0, Ms(700), Ms(3100)), "empty after 3 s");
        });

        yield return T(A, "Cache rows from an earlier search are never read", ctx =>
        {
            var rows = new ulong[] { 1, 2, 3, 4 };
            var kept = ListingsGate.FromThisSearch(rows, r => r, new HashSet<ulong> { 2, 4, 9 }, out var skipped);
            ctx.Equal("2,4", string.Join(",", kept), "only this search's rows");
            ctx.Equal(2, skipped, "skipped count");
            ctx.Equal(4, ListingsGate.FromThisSearch(rows, r => r, Array.Empty<ulong>(), out skipped).Count, "no event seen: every row, as before");
            ctx.Equal(0, skipped, "nothing skipped");
        });

        yield return T(A, "Stuck messages give the distance to the target", ctx =>
        {
            ctx.Equal("got stuck 60y from Shaded Bower", BoardWalker.StuckText(60.2f, "Shaded Bower"), "distance, not path left");
            ctx.Equal("Got stuck 60y from Shaded Bower", BoardWalker.Sentence(BoardWalker.StuckText(60f, "Shaded Bower")), "sentence");
            ctx.Equal("vnavmesh found no path", BoardWalker.Sentence("vnavmesh found no path"), "vnavmesh stays lower-case");
        });

        yield return T(A, "A reason that restates the state isn't repeated", ctx =>
        {
            ctx.Equal("Quantity met.", Emptor.Logging.LogText.StateAndReason("QuantityMet", "Quantity met."), "item");
            ctx.Equal("Completed.", Emptor.Logging.LogText.StateAndReason("Completed", "Completed."), "order");
            ctx.Equal("Price above the limit - No acceptable listing left to buy.",
                Emptor.Logging.LogText.StateAndReason("PriceExceeded", "No acceptable listing left to buy."), "a real reason stays");
        });

        yield return T(A, "The 'can't equip' purchase prompt gets its checkbox ticked", ctx =>
        {
            // The client's Addon rows 11502/11503 and 11504, as read from the game data; the dialog shows them on one line.
            var sheet = new[] { "You cannot currently equip this item.\nProceed with the transaction?", "You will never be able to equip this item.\nProceed with the transaction?" };
            const string box = "Purchase despite being unable to equip.";
            // (prompt, checkbox showing, checkbox label, OK enabled, looks like a purchase)
            ConfirmPrompt.Kind K(string p, bool shown, string cb, bool ok, bool buy) => ConfirmPrompt.Classify(p, shown, cb, ok, buy, sheet, box);
            const string plain = "Purchase 1 plundered cuirass for 31 gil (1 fee   included)?";
            ctx.Equal(ConfirmPrompt.Kind.Purchase, K(plain, true, "", true, true), "run 5e1e5b's plain prompt: hidden checkbox says visible, OK enabled");
            ctx.Equal(ConfirmPrompt.Kind.Purchase, K(plain, false, "", true, true), "plain prompt, no checkbox");
            ctx.Equal(ConfirmPrompt.Kind.EquipCheckBox, K("You cannot currently equip this item. Proceed with the transaction?", true, box, false, false), "the screenshot's dialog, OK greyed out");
            ctx.Equal(ConfirmPrompt.Kind.Purchase, K("You cannot currently equip this item. Proceed with the transaction?", true, box, true, false), "equip prompt already ticked: just OK");
            ctx.Equal(ConfirmPrompt.Kind.EquipCheckBox, K("Dieses Item kannst du nicht anlegen.", true, box, false, false), "another language: the checkbox label matches");
            ctx.Equal(ConfirmPrompt.Kind.EquipCheckBox, K(sheet[1].Replace("\n", " "), false, "", false, false), "the prompt text alone matches");
            ctx.Equal(ConfirmPrompt.Kind.Other, K("Dieses Item kannst du nicht anlegen.", false, box, false, false), "a label on a hidden checkbox doesn't count");
            ctx.Equal(ConfirmPrompt.Kind.Other, K("Discard this item?", true, "Do not show again", false, false), "unknown prompt, OK greyed out: cancel");
            ctx.Equal(ConfirmPrompt.Kind.Other, K("Leave the duty?", false, "", true, false), "anything else is refused, as in v0.2.14.0");
            ctx.Equal(ConfirmPrompt.Kind.Purchase, K("Purchase this?", true, "Do not show again", false, true), "any other purchase prompt: as in v0.2.14.0, whatever the checkbox");
            ctx.Equal(ConfirmPrompt.Kind.Other, ConfirmPrompt.Classify("Purchase despite being unable to equip.", true, "x", false, false, Array.Empty<string>(), ""), "no sheet text: never guesses");
            // The game asks twice: the plain prompt first, then (after its OK) the equip prompt. Only the second is the equip one.
            ctx.Check(!ConfirmPrompt.IsEquip(plain, true, "", sheet, box), "the first dialog (plain purchase) isn't the equip prompt");
            ctx.Check(ConfirmPrompt.IsEquip("You cannot currently equip this item. Proceed with the transaction?", true, box, sheet, box), "the second dialog is");
            ctx.Check(!ConfirmPrompt.IsEquip("Leave the duty?", true, "Do not show again", sheet, box), "an unrelated dialog never is");
        });

        yield return T(A, "State names read as words in log lines", ctx =>
        {
            ctx.Equal("The Crystarium Market Board", MarketBuyRunner.BoardName("The Crystarium"), "no 'the The'");
            ctx.Equal("the Ul'dah Market Board", MarketBuyRunner.BoardName("Ul'dah"), "a plain city");
            ctx.Equal("you're busy (talking to an NPC, a menu or a cutscene)", Emptor.Logging.LogText.Readable("OccupiedInEvent"), "the board window closing");
            ctx.Equal("you're in combat", Emptor.Logging.LogText.Readable("InCombat"), "combat");
            ctx.Equal("between areas", Emptor.Logging.LogText.Readable("BetweenAreas"), "an unlisted name");
            ctx.Equal("not logged in", Emptor.Logging.LogText.Readable("not logged in"), "already words");
            ctx.Equal("Unique item already held - The game refused it.", Emptor.Logging.LogText.StateAndReason("UniqueHeld", "The game refused it."), "capitalised");
            foreach (var r in Enum.GetValues<StopReason>())
                ctx.Check(!Emptor.Logging.LogText.Readable(r.ToString()).Any(char.IsUpper) || r.ToString() == "None", $"{r} reads as words");
        });

        yield return T(A, "A stop ends in one line with its board", ctx =>
        {
            var line = TripRunner.LegEndLine("Midgardsormr", LegState.Done, "Spent 2,333 gil.", "Using the Gridania board: 1,213 gil teleport.");
            ctx.Equal("Midgardsormr: Done - Spent 2,333 gil. Using the Gridania board: 1,213 gil teleport.", line, "line");
            ctx.Equal("Ultros: Failed - Couldn't travel.", TripRunner.LegEndLine("Ultros", LegState.Failed, "Couldn't travel.", null), "no board");
        });

        yield return T(A, "The time estimate and the actual time by step", ctx =>
        {
            var e = new TripEstimate();
            var total = TripEstimator.Seconds(Gilgamesh, new[] { Gilgamesh, Jenova }, Gilgamesh, false, 2, 3, new EstimatorTimings(), e);
            ctx.Check(Math.Abs(total - e.SecondsByStep.Values.Sum()) < 1e-9, "the parts add up to the total");
            ctx.Check(e.SecondsByStep.ContainsKey(TimingLearner.WorldHop) && e.SecondsByStep.ContainsKey(TimingLearner.PerPurchase), "hops and purchases listed");
            var start = TimingReport.Start(total, e.SecondsByStep);
            ctx.Check(start.StartsWith("Time estimate: ", StringComparison.Ordinal) && start.Contains("WorldHop 50s", StringComparison.Ordinal), start);
            var end = TimingReport.End(200, 160, new Dictionary<string, double> { ["WorldHop"] = 50, ["PerPurchase"] = 17 },
                new Dictionary<string, StepTally> { ["WorldHop"] = new(2, 61), ["Walk"] = new(1, 9) }, 1);
            ctx.Equal("Time: took 200s against an estimate of 160s (+25%), 1 re-plan(s) since the estimate. "
                      + "By step, estimate/measured: WorldHop 50s/61s (2), Walk 0s/9s (1), PerPurchase 17s/-; unmeasured 130s.", end, "end line");
        });
    }

    // ---- learned timings -----------------------------------------------------------

    private static IEnumerable<SelfTest> TimingTests()
    {
        const string A = "Learned timings";

        yield return T(A, "A step's median replaces the default from 5 samples", ctx =>
        {
            var store = new Dictionary<string, List<double>>();
            foreach (var s in new[] { 20.0, 22, 30, 21 })
                TimingLearner.Add(store, TimingLearner.WorldHop, s);
            ctx.Equal(25.0, TimingLearner.Apply(new EstimatorTimings(), store, out var none).WorldHop, "4 samples: default");
            ctx.Equal(0, none.Count, "nothing learned yet");
            TimingLearner.Add(store, TimingLearner.WorldHop, 23);
            var t = TimingLearner.Apply(new EstimatorTimings(), store, out var learned);
            ctx.Equal(22.0, t.WorldHop, "median of 20, 21, 22, 23, 30");
            ctx.Equal("WorldHop", string.Join(",", learned), "listed for the tooltip");
            ctx.Equal(13.5, t.Teleport, "other steps keep their defaults");
        });

        yield return T(A, "Keeps the last 50 samples and ignores stalls", ctx =>
        {
            var store = new Dictionary<string, List<double>>();
            for (var i = 1; i <= 60; i++)
                TimingLearner.Add(store, TimingLearner.PerPurchase, i);
            TimingLearner.Add(store, TimingLearner.PerPurchase, 0);
            TimingLearner.Add(store, TimingLearner.PerPurchase, 3600);
            var list = store[TimingLearner.PerPurchase];
            ctx.Equal(50, list.Count, "rolling window");
            ctx.Equal(11.0, list[0], "oldest dropped first");
            ctx.Equal(35.5, TimingLearner.Median(list), "median of 11..60");
        });

        yield return T(A, "Stored samples over the cap are dropped on load", ctx =>
        {
            // A 311 s search was stored by a timer left running from an earlier read-only order.
            var store = new Dictionary<string, List<double>>
            {
                [TimingLearner.PerItemSearch] = new() { 12.1, 16.5, 311.2 },
                [TimingLearner.WorldHop] = new() { 24.9, TimingLearner.MaxSampleSeconds },
                [TimingLearner.Walk] = new() { 900 },
            };
            ctx.Equal(2, TimingLearner.Prune(store), "samples dropped");
            ctx.Equal("12.1,16.5", string.Join(",", store[TimingLearner.PerItemSearch]), "the search keeps its real samples");
            ctx.Equal(2, store[TimingLearner.WorldHop].Count, "a sample at the cap stays");
            ctx.Check(!store.ContainsKey(TimingLearner.Walk), "a step left with no samples is removed");
            TimingLearner.Add(store, TimingLearner.PerItemSearch, TimingLearner.MaxSampleSeconds + 1);
            ctx.Equal(2, store[TimingLearner.PerItemSearch].Count, "a new sample over the cap is ignored");
        });

        yield return T("Settings", "Saving and loading keeps the self-test items as they were", ctx =>
        {
            // Newtonsoft defaults, as Dalamud loads (ObjectCreationHandling.Auto reuses the default list). No type names:
            // in game the plugin is a collectible assembly and Newtonsoft can't resolve "Emptor.Configuration, Emptor".
            var settings = new Newtonsoft.Json.JsonSerializerSettings();
            var cfg = new Configuration();
            var count = cfg.SelfTestItems.Count;
            for (var i = 0; i < 3; i++)
                cfg = (Configuration)Newtonsoft.Json.JsonConvert.DeserializeObject(Newtonsoft.Json.JsonConvert.SerializeObject(cfg, settings), typeof(Configuration), settings)!;
            ctx.Equal(count, cfg.SelfTestItems.Count, "self-test items after 3 loads");
            cfg.SelfTestItems = new List<string> { "Ice Shard", "Fire Shard" };
            cfg = (Configuration)Newtonsoft.Json.JsonConvert.DeserializeObject(Newtonsoft.Json.JsonConvert.SerializeObject(cfg, settings), typeof(Configuration), settings)!;
            ctx.Equal("Ice Shard,Fire Shard", string.Join(",", cfg.SelfTestItems), "an edited list loads as saved");
        });

        yield return T(A, "Equip rules read the right job column", ctx =>
        {
            ctx.Equal("ADV", Emptor.GameData.EquipRules.ColumnName(0), "job 0");
            ctx.Equal("GLA", Emptor.GameData.EquipRules.ColumnName(1), "gladiator");
            ctx.Equal("CRP", Emptor.GameData.EquipRules.ColumnName(8), "carpenter");
            ctx.Equal("FSH", Emptor.GameData.EquipRules.ColumnName(18), "fisher");
            ctx.Equal("PLD", Emptor.GameData.EquipRules.ColumnName(19), "paladin");
            ctx.Equal("PCT", Emptor.GameData.EquipRules.ColumnName(42), "pictomancer");
            ctx.Check(Emptor.GameData.EquipRules.CanEquip(true, 30, 30), "right job at the level");
            ctx.Check(!Emptor.GameData.EquipRules.CanEquip(true, 31, 30), "right job, too low");
            ctx.Check(!Emptor.GameData.EquipRules.CanEquip(false, 1, 100), "wrong job");
            var list = CantEquipGear.List;
            ctx.Equal(list.Length, list.Select(g => g.Id).Distinct().Count(), "no gear listed twice");
            ctx.Equal("BSM,GLA PLD", string.Join(",", list.Select(g => g.Category).Distinct().OrderBy(c => c)),
                "two jobs' gear: every job can't wear one of them");
            ctx.Check(list.Length <= 10, "a short list keeps the pre-check to one small request");

            var now = new DateTime(2026, 12, 5, 12, 0, 0, DateTimeKind.Utc);
            ctx.Equal(null, GearListings.Refuse(now, new List<DateTime>(), null), "nothing sent yet: may ask");
            ctx.Check(GearListings.Refuse(now, new List<DateTime>(), now.AddSeconds(-4)) is { } b && b.Contains("6 s"), "4 s after a failure: waits 6 s more");
            ctx.Equal(null, GearListings.Refuse(now, new List<DateTime>(), now.AddSeconds(-11)), "11 s after a failure: may ask");
            var retries = Enumerable.Range(1, 5).Select(i => now.AddSeconds(-10 * i)).ToList();
            ctx.Equal(null, GearListings.Refuse(now, retries, now.AddSeconds(-10)), "a retry every 10 s isn't blocked by the per-minute cap");
            var full = Enumerable.Range(1, GearListings.PerMinute).Select(i => now.AddSeconds(-9 * i)).ToList();
            ctx.Check(GearListings.Refuse(now, full, null) is not null, "6 requests in the last minute: no seventh");
            ctx.Equal(null, GearListings.Refuse(now.AddSeconds(55), full, null), "once they're a minute old: may ask");
        });

        yield return T(A, "The gear test finds gear the job can't wear, or names a job to switch to", ctx =>
        {
            ctx.Check(!CantEquipGear.CantWear(true, 20, 20, true), "right job, level and race: wearable");
            ctx.Check(CantEquipGear.CantWear(false, 1, 100, true), "wrong job: can't wear");
            ctx.Check(CantEquipGear.CantWear(true, 41, 40, true), "one level short: can't wear");
            ctx.Check(CantEquipGear.CantWear(true, 1, 100, false), "race or sex ruled out: can't wear");

            // Item 1 is paladin gear (job 19), item 2 is carpenter tools (job 8), level 30 both.
            bool Cant(uint job, int level, uint item) => CantEquipGear.CantWear(item == 1 ? job == 19 : job == 8, 30, level, true);
            var unlocked = new List<(uint Id, string Name, int Level)> { (19, "paladin", 100), (8, "carpenter", 50), (18, "fisher", 90), (10, "armorer", 20) };
            ctx.Equal("fisher", CantEquipGear.SuggestJob(unlocked, 19, new[] { 1u }, Cant), "only paladin gear listed: the highest other job that can't wear it");
            ctx.Equal("paladin", CantEquipGear.SuggestJob(unlocked, 8, new[] { 2u }, Cant), "only carpenter tools listed, on carpenter");
            ctx.Equal(null, CantEquipGear.SuggestJob(new List<(uint, string, int)> { (19, "paladin", 100) }, 19, new[] { 1u }, Cant), "no other job levelled: none");
            ctx.Equal(null, CantEquipGear.SuggestJob(unlocked, 19, Array.Empty<uint>(), Cant), "nothing listed: none");
            ctx.Equal(null, CantEquipGear.SuggestJob(new List<(uint, string, int)> { (19, "paladin", 100), (8, "carpenter", 0) }, 19, new[] { 1u }, Cant), "a job never levelled isn't suggested");
            ctx.Check(CantEquipGear.SwitchMessage("botanist", "paladin").StartsWith("Switch to botanist", StringComparison.Ordinal), "the message names the job");

            var buy = new CantEquipGear.ApiBuy("abc123", 2572, "Maple Fishing Rod", 1);
            ctx.Check(CantEquipGear.CanReuse(buy, "abc123"), "the API buy ticked the dialog in this run: reused");
            ctx.Check(!CantEquipGear.CanReuse(buy, "def456"), "a buy from another run isn't reused");
            ctx.Check(!CantEquipGear.CanReuse(buy with { Ticked = 0 }, "abc123"), "a buy without the dialog isn't reused");
            ctx.Check(!CantEquipGear.CanReuse(null, "abc123"), "no API buy: not reused");
            ctx.Check(!CantEquipGear.CanReuse(buy, null), "outside a run: not reused");
        });

        yield return T("Settings", "Turning off a long test keeps what rides along with it", ctx =>
        {
            var all = GameSelfTests.All().ToList();
            foreach (var id in LongTests.Ids)
                ctx.Check(all.Any(t => t.Id == id), $"{id} is a test");
            var off = new List<string> { LongTests.Tour };
            var run = LongTests.ForRun(all, off);
            ctx.Equal(all.Count(t => !LongTests.OnRequest.Contains(t.Id)), run.Count, "turned-off tests stay in the run list (on-request tests never join it)");
            ctx.Check(!LongTests.TourRuns(true, off), "with the tour off, the tour doesn't run");
            ctx.Check(LongTests.TourRuns(true, new List<string>()), "by default it does");
            ctx.Check(run.Any(t => t.Id == "In game/Board checks without the tour"), "the unique-item and LootGoblin checks run on their own");
            ctx.Check(run.Any(t => t.Id == "Spends gil/Buy one item through the API here (capped)"), "the API buy runs on its own");
            ctx.Equal(3, GameSelfTests.BuyingTestCount(true, true, off), "buying tests with the tour off: API buy, can't-equip gear, trip");
            ctx.Equal(2, GameSelfTests.BuyingTestCount(true, true, new List<string> { LongTests.Trip }), "with the trip off: API buy, can't-equip gear");
            ctx.Equal(3, GameSelfTests.BuyingTestCount(true, true), "nothing off");
            ctx.Equal(2, GameSelfTests.BuyingTestCount(false, true), "no moves: API buy, can't-equip gear");

            var tour = run.First(t => t.Id == LongTests.Tour);
            var r = new TestResult { Test = tour };
            SelfTestRunner.RunOne(r, System.Threading.CancellationToken.None).GetAwaiter().GetResult();
            ctx.Equal(TestStatus.Skipped, r.Status, "the turned-off tour reports");
            ctx.Equal(LongTests.OffReason, r.Message, "with the reason");
            ctx.Equal("about 7 min", LongTests.About(LongTests.Seconds(LongTests.Tour, null)), "the tour's label without a measured time");
            ctx.Equal("about 2 min", LongTests.About(LongTests.Seconds(LongTests.Tour, new Dictionary<string, double> { [LongTests.Tour] = 120 })), "a measured time wins");

            var settings = new Newtonsoft.Json.JsonSerializerSettings();
            var cfg = new Configuration { SelfTestLongOff = new List<string> { LongTests.Tour }, SelfTestSeconds = new Dictionary<string, double> { [LongTests.Trip] = 88 } };
            for (var i = 0; i < 3; i++)
                cfg = (Configuration)Newtonsoft.Json.JsonConvert.DeserializeObject(Newtonsoft.Json.JsonConvert.SerializeObject(cfg, settings), typeof(Configuration), settings)!;
            ctx.Equal(LongTests.Tour, string.Join(",", cfg.SelfTestLongOff), "turned-off tests after 3 loads");
            ctx.Equal(1, cfg.SelfTestSeconds.Count, "saved times after 3 loads");
            ctx.Equal(0, new Configuration().SelfTestLongOff.Count, "a new setup turns nothing off");
        });

        yield return T("Settings", "Lists saved by older builds are repaired once", ctx =>
        {
            var cfg = new Configuration();
            cfg.SelfTestItems = Enumerable.Repeat(Configuration.DefaultSelfTestItems(), 6).SelectMany(x => x).Append(" ice shard ").ToList();
            cfg.LearnedSeconds[TimingLearner.PerItemSearch] = new() { 12, 311.2 };
            var changed = cfg.Normalize();
            ctx.Equal(Configuration.DefaultSelfTestItems().Count, cfg.SelfTestItems.Count, "repeats removed");
            ctx.Equal(string.Join(",", Configuration.DefaultSelfTestItems()), string.Join(",", cfg.SelfTestItems), "order kept");
            ctx.Equal(2, changed.Count, "both repairs reported");
            ctx.Equal("12", string.Join(",", cfg.LearnedSeconds[TimingLearner.PerItemSearch]), "the 311 s sample is gone");
            ctx.Equal(0, cfg.Normalize().Count, "a second load changes nothing");
        });
    }

    private static IEnumerable<SelfTest> PlannerTests()
    {
        const string A = "Planner";

        yield return T(A, "Stays put when a hop saves less than it costs", ctx =>
        {
            var p = Plan(new[] { I(1, 10) }, new[] { L(1, Gilgamesh, 100, 10), L(1, Jenova, 95, 10) });
            ctx.Equal(1, p.Legs.Count, "legs");
            ctx.Equal(Gilgamesh.Id, p.Legs[0].World.Id, "only world");
            ctx.Equal(0, p.Stops, "stops");
        });

        yield return T(A, "Hops when the saving beats the hop cost", ctx =>
        {
            var p = Plan(new[] { I(1, 50) }, new[] { L(1, Gilgamesh, 100, 50), L(1, Jenova, 10, 50) });
            ctx.Equal(50, Qty(p, Jenova, 1), "bought on Jenova");
            ctx.Equal(0, Qty(p, Gilgamesh, 1), "bought here");
            ctx.Check(p.StayHereGil is > 0 && p.StayHereGil > p.TotalGil, "stay-here cost is higher than the plan");
        });

        yield return T(A, "Splits one item across worlds", ctx =>
        {
            var p = Plan(new[] { I(1, 40) }, new[]
            {
                L(1, Gilgamesh, 100, 20), L(1, Jenova, 110, 30), L(1, Behemoth, 500, 100),
            }, Opt(TripPreset.Cheapest));
            ctx.Equal(20, Qty(p, Gilgamesh, 1), "Gilgamesh");
            ctx.Equal(20, Qty(p, Jenova, 1), "Jenova asks only for what is still needed");
            var j = p.Legs.Single(l => l.World.Id == Jenova.Id).Items.Single();
            ctx.Equal(30, j.ExpectedUnits, "Jenova's whole stack");
            ctx.Equal(0, p.Unplannable.Count, "unplannable");
        });

        yield return T(A, "Overshoot Allow takes a big cheap stack", ctx =>
        {
            var p = Plan(new[] { I(1, 12) }, new[] { L(1, Gilgamesh, 10, 99), L(1, Gilgamesh, 50, 10), L(1, Gilgamesh, 60, 5) });
            var li = p.Legs.Single().Items.Single();
            ctx.Equal(12, li.Quantity, "asked");
            ctx.Equal(99, li.ExpectedUnits, "stack");
        });

        yield return T(A, "Overshoot Skip refuses stacks bigger than the need", ctx =>
        {
            var p = Plan(new[] { I(1, 12, o: PlanOvershoot.Skip) },
                new[] { L(1, Gilgamesh, 10, 99), L(1, Gilgamesh, 50, 10), L(1, Gilgamesh, 60, 5) },
                Opt(TripPreset.StayHere));
            var li = p.Legs.Single().Items.Single();
            ctx.Equal(10, li.ExpectedUnits, "only the 10-stack fits");
            ctx.Equal(2, p.Unplannable.Single().MissingQuantity, "missing");
        });

        yield return T(A, "Overshoot Limit allows up to the percentage", ctx =>
        {
            var ok = TripPlanner.OvershootAllows(I(1, 100, o: PlanOvershoot.Limit, pct: 25), 125, 100);
            var no = TripPlanner.OvershootAllows(I(1, 100, o: PlanOvershoot.Limit, pct: 25), 126, 100);
            var later = TripPlanner.OvershootAllows(I(1, 100, o: PlanOvershoot.Limit, pct: 25), 50, 40);
            ctx.Check(ok, "125 for 100 at 25% is allowed");
            ctx.Check(!no, "126 for 100 at 25% is refused");
            ctx.Check(later, "50 when 40 remain (10 extra, limit 25) is allowed");
        });

        yield return T(A, "HQ-only ignores NQ listings", ctx =>
        {
            var p = Plan(new[] { I(1, 5, PlanQuality.HqOnly) }, new[] { L(1, Gilgamesh, 10, 5), L(1, Gilgamesh, 40, 5, hq: true) });
            var li = p.Legs.Single().Items.Single();
            ctx.Equal(40L, li.CheapestUnitPrice, "HQ price");
            ctx.Check(li.Purchases.All(x => x.Hq), "all HQ");
        });

        yield return T(A, "NQ-only ignores HQ listings", ctx =>
        {
            var p = Plan(new[] { I(1, 5, PlanQuality.NqOnly) }, new[] { L(1, Gilgamesh, 50, 5), L(1, Gilgamesh, 10, 5, hq: true) });
            ctx.Check(p.Legs.Single().Items.Single().Purchases.All(x => !x.Hq), "all NQ");
        });

        yield return T(A, "Max price ceiling makes an item unplannable with a reason", ctx =>
        {
            var p = Plan(new[] { I(1, 5, max: 20) }, new[] { L(1, Gilgamesh, 50, 5), L(1, Jenova, 30, 5) });
            ctx.Equal(0, p.Legs.Count, "legs");
            ctx.Check(p.Unplannable.Single().Reason.Contains("above your max"), "reason mentions the max: " + p.Unplannable.Single().Reason);
        });

        yield return T(A, "Item with no listings is reported", ctx =>
        {
            var p = Plan(new[] { I(1, 5), I(2, 3) }, new[] { L(1, Gilgamesh, 50, 5) });
            ctx.Equal(2u, p.Unplannable.Single().ItemId, "unplannable item");
            ctx.Equal(3, p.Unplannable.Single().MissingQuantity, "missing");
        });

        yield return T(A, "Listings older than the age limit are dropped", ctx =>
        {
            var p = Plan(new[] { I(1, 5) }, new[] { L(1, Gilgamesh, 50, 5, ageHours: 100) });
            ctx.Equal(0, p.Legs.Count, "legs");
            ctx.Check(p.Unplannable.Single().Reason.Contains("old"), "reason mentions old data");
        });

        yield return T(A, "Staleness penalty and confidence grow with age", ctx =>
        {
            var o = Opt();
            ctx.Equal(0.0, TripPlanner.StalePenalty(1, null, o), "fresh penalty");
            ctx.Check(TripPlanner.StalePenalty(10, null, o) > 0, "10h has a penalty");
            ctx.Equal(o.MaxStalePenalty, TripPlanner.StalePenalty(1000, null, o), "capped");
            ctx.Equal(ListingConfidence.Fresh, TripPlanner.ConfidenceOf(1, null, o), "1h");
            ctx.Equal(ListingConfidence.Aging, TripPlanner.ConfidenceOf(6, null, o), "6h");
            ctx.Equal(ListingConfidence.Old, TripPlanner.ConfidenceOf(20, null, o), "20h");
            ctx.Check(TripPlanner.StalePenalty(4, 30, o) > TripPlanner.StalePenalty(4, 1, o), "fast sellers age faster");
        });

        yield return T(A, "Prefers a fresh listing over an equally priced stale one", ctx =>
        {
            var p = Plan(new[] { I(1, 50) }, new[] { L(1, Jenova, 100, 50, ageHours: 0.1), L(1, Behemoth, 100, 50, ageHours: 20) },
                Opt(TripPreset.Cheapest));
            ctx.Equal(50, Qty(p, Jenova, 1), "fresh world");
        });

        yield return T(A, "Route order: start, same region, other regions", ctx =>
        {
            var o = Opt(TripPreset.Cheapest);
            var route = TripPlanner.OrderRoute(new uint[] { Ravana.Id, Behemoth.Id, Jenova.Id, Lich.Id, Gilgamesh.Id }, Gilgamesh, AllWorlds, o);
            ctx.Equal("Gilgamesh,Behemoth,Jenova,Lich,Ravana", string.Join(',', route.Select(w => w.Name)), "route (data centres don't group)");
        });

        yield return T(A, "End world goes last on the route", ctx =>
        {
            var o = Opt(TripPreset.Cheapest, x => x.EndWorldId = Jenova.Id);
            var route = TripPlanner.OrderRoute(new uint[] { Behemoth.Id, Jenova.Id }, Gilgamesh, AllWorlds, o);
            ctx.Equal("Gilgamesh,Behemoth,Jenova", string.Join(',', route.Select(w => w.Name)), "route");
        });

        yield return T(A, "Cross-region hop costs more than a same-region hop", ctx =>
        {
            var o = Opt();
            var set = new HashSet<uint> { Gilgamesh.Id, Lich.Id };
            var cross = TripPlanner.HopCost(set, Gilgamesh, AllWorlds, o, out _, out var crossHops);
            var same = TripPlanner.HopCost(new HashSet<uint> { Gilgamesh.Id, Behemoth.Id }, Gilgamesh, AllWorlds, o, out var sameHops, out _);
            ctx.Equal(1, crossHops, "cross hops");
            ctx.Equal(1, sameHops, "same hops");
            ctx.Check(cross > same, "cross-region costs more");
        });

        yield return T(A, "Another DC in the same region is priced as a world hop", ctx =>
        {
            var o = Opt();
            var dcHop = TripPlanner.HopCost(new HashSet<uint> { Gilgamesh.Id, Behemoth.Id }, Gilgamesh, AllWorlds, o, out _, out _);
            var worldHop = TripPlanner.HopCost(new HashSet<uint> { Gilgamesh.Id, Jenova.Id }, Gilgamesh, AllWorlds, o, out _, out _);
            ctx.Equal(worldHop, dcHop, "same cost within a region");
        });

        yield return T(A, "Balanced skips a cross-region saving that Cheapest takes", ctx =>
        {
            // Saves 50 × 100 × 1.05 = 5,250: more than Cheapest's 2,000, less than Balanced's 8,000.
            var items = new[] { I(1, 50) };
            var ls = new[] { L(1, Gilgamesh, 200, 50), L(1, Lich, 100, 50) };
            var bal = Plan(items, ls, Opt(TripPreset.Balanced));
            var chp = Plan(items, ls, Opt(TripPreset.Cheapest));
            ctx.Equal(0, bal.Stops, "balanced stops");
            ctx.Equal(50, Qty(chp, Lich, 1), "cheapest goes to Lich");
        });

        yield return T(A, "Respects the stop limit", ctx =>
        {
            var items = Enumerable.Range(1, 4).Select(i => I((uint)i, 100)).ToList();
            var ls = new List<MarketListing>();
            var ws = new[] { Jenova, Behemoth, Excalibur };
            for (var i = 0; i < 4; i++)
            {
                ls.Add(L((uint)(i + 1), Gilgamesh, 1000, 100));
                ls.Add(L((uint)(i + 1), ws[i % 3], 10, 100));
            }
            var p = Plan(items, ls, Opt(TripPreset.Cheapest, o => o.MaxStops = 2));
            ctx.Check(p.Stops <= 2, $"stops {p.Stops} (at most 2)");
        });

        yield return T(A, "Stay here never leaves", ctx =>
        {
            var p = Plan(new[] { I(1, 50) }, new[] { L(1, Gilgamesh, 1000, 50), L(1, Jenova, 1, 50) }, Opt(TripPreset.StayHere));
            ctx.Equal(0, p.Stops, "stops");
            ctx.Equal(50, Qty(p, Gilgamesh, 1), "bought here");
        });

        yield return T(A, "A pinned item is bought on its world", ctx =>
        {
            var item = I(1, 5);
            item.PinnedWorldId = Behemoth.Id;
            var p = Plan(new[] { item }, new[] { L(1, Gilgamesh, 10, 5), L(1, Behemoth, 99, 5) });
            ctx.Equal(5, Qty(p, Behemoth, 1), "pinned world");
        });

        yield return T(A, "An excluded world is never used", ctx =>
        {
            var p = Plan(new[] { I(1, 50) }, new[] { L(1, Gilgamesh, 1000, 50), L(1, Jenova, 1, 50), L(1, Behemoth, 5, 50) },
                Opt(TripPreset.Cheapest, o => o.ExcludedWorldIds.Add(Jenova.Id)));
            ctx.Equal(0, Qty(p, Jenova, 1), "Jenova");
            ctx.Equal(50, Qty(p, Behemoth, 1), "Behemoth");
        });

        yield return T(A, "Worlds already on the route are free during a re-plan", ctx =>
        {
            // Saving 50 × 5 × 1.05 = 262 gil: not worth a 500 gil hop, but free if we're going anyway.
            var items = new[] { I(1, 50) };
            var ls = new[] { L(1, Gilgamesh, 100, 50), L(1, Jenova, 95, 50) };
            var normal = Plan(items, ls);
            var free = Plan(items, ls, Opt(tweak: o => o.FreeWorldIds.Add(Jenova.Id)));
            ctx.Equal(0, normal.Stops, "normal plan stays");
            ctx.Equal(50, Qty(free, Jenova, 1), "free world used");
        });

        yield return T(A, "One ceiling per item on every leg: its dearest planned price anywhere + tolerance", ctx =>
        {
            var o = Opt(TripPreset.Cheapest);
            var p = Plan(new[] { I(1, 20) }, new[] { L(1, Gilgamesh, 100, 10), L(1, Jenova, 150, 10) }, o);
            var legs = p.Legs.SelectMany(l => l.Items.Where(i => i.ItemId == 1).Select(i => (l.World.Name, i.MaxUnitPrice))).ToList();
            ctx.Equal(2, legs.Count, "bought on both worlds");
            ctx.Check(legs.All(x => x.MaxUnitPrice == 165), $"every leg may pay 150 x 1.1: {string.Join(", ", legs)}");
            var capped = Plan(new[] { I(1, 20, max: 160) }, new[] { L(1, Gilgamesh, 100, 10), L(1, Jenova, 150, 10) }, o);
            ctx.Check(capped.Legs.SelectMany(l => l.Items).All(i => i.MaxUnitPrice == 160), "capped by your max on every leg");
            ctx.Equal(165L, TripPlanner.ItemCeiling(150, 0.10, 0), "no max");
            ctx.Equal(160L, TripPlanner.ItemCeiling(150, 0.10, 160), "max below the tolerance");
            ctx.Equal(150L, TripPlanner.ItemCeiling(150, 0.10, 140), "never below the dearest planned price");
        }, "A re-plan goes through the same planner, so the rule holds there too.");

        yield return T(A, "Leg price ceiling = highest planned price + tolerance, capped by your max", ctx =>
        {
            var p = Plan(new[] { I(1, 20) }, new[] { L(1, Gilgamesh, 100, 10), L(1, Gilgamesh, 120, 10) });
            ctx.Equal(132L, p.Legs.Single().Items.Single().MaxUnitPrice, "ceiling");
            var capped = Plan(new[] { I(1, 20, max: 125) }, new[] { L(1, Gilgamesh, 100, 10), L(1, Gilgamesh, 120, 10) });
            ctx.Equal(125L, capped.Legs.Single().Items.Single().MaxUnitPrice, "capped ceiling");
        });

        yield return T(A, "Planned gil includes market tax", ctx =>
        {
            var p = Plan(new[] { I(1, 10) }, new[] { L(1, Gilgamesh, 100, 10) });
            ctx.Equal(1050L, p.TotalGil, "100 × 10 + 5 %");
        });

        yield return T(A, "The trip back to the end world is counted", ctx =>
        {
            var o = Opt(TripPreset.Cheapest, x => x.EndWorldId = Gilgamesh.Id);
            var p = Plan(new[] { I(1, 50) }, new[] { L(1, Gilgamesh, 1000, 50), L(1, Behemoth, 1, 50) }, o);
            ctx.Equal(2, p.WorldHops, "there and back");
        });

        yield return T(A, "Same input gives the same plan", ctx =>
        {
            var items = new[] { I(1, 30), I(2, 7) };
            var ls = new[] { L(1, Gilgamesh, 100, 20), L(1, Jenova, 50, 40), L(2, Behemoth, 10, 99), L(2, Gilgamesh, 15, 7) };
            var a = Plan(items, ls, Opt(TripPreset.Cheapest));
            var b = Plan(items, ls, Opt(TripPreset.Cheapest));
            ctx.Equal(Describe(a), Describe(b), "plan");
        });

        yield return T(A, "Plans a 60-item list across 70 worlds in under 2 seconds", ctx =>
        {
            var rnd = new Random(7);
            var worlds = new Dictionary<uint, PlanWorld>();
            var regions = new[] { "North-America", "Europe", "Oceania" };
            for (uint w = 1; w <= 70; w++)
                worlds[w] = new PlanWorld(w, $"W{w}", $"DC{(w - 1) / 8}", regions[(int)((w - 1) / 24)]);
            var items = Enumerable.Range(1, 60).Select(i => I((uint)i, rnd.Next(1, 200))).ToList();
            var ls = new List<MarketListing>();
            foreach (var it in items)
                for (var k = 0; k < 40; k++)
                {
                    var w = worlds[(uint)rnd.Next(1, 71)];
                    ls.Add(new MarketListing(it.ItemId, w.Id, rnd.Next(10, 5000), rnd.Next(1, 99), false,
                        Now.AddMinutes(-rnd.Next(0, 600)).ToUnixTimeMilliseconds()));
                }
            var sw = Stopwatch.StartNew();
            var p = TripPlanner.Plan(items, ls, worlds, worlds[1], Opt(TripPreset.Cheapest));
            sw.Stop();
            ctx.Note($"{p.Legs.Count} legs, {sw.ElapsedMilliseconds} ms");
            ctx.Check(sw.Elapsed < TimeSpan.FromSeconds(2), $"took {sw.ElapsedMilliseconds} ms (under 2 s)");
            ctx.Check(p.Stops <= PlannerOptions.DefaultMaxStops, "safety cap");

            sw.Restart();
            var timed = TripPlanner.Plan(items, ls, worlds, worlds[1], Opt(TripPreset.Cheapest, o => o.MaxTripMinutes = 30));
            sw.Stop();
            ctx.Note($"with a 30 min limit: {timed.Legs.Count} legs, {sw.ElapsedMilliseconds} ms");
            ctx.Check(sw.Elapsed < TimeSpan.FromSeconds(2), $"time-limited plan took {sw.ElapsedMilliseconds} ms (under 2 s)");
        });

        yield return T(A, "Presets order hop costs Cheapest < Balanced < Fewest stops", ctx =>
        {
            var c = PlannerOptions.ForPreset(TripPreset.Cheapest);
            var b = PlannerOptions.ForPreset(TripPreset.Balanced);
            var f = PlannerOptions.ForPreset(TripPreset.FewestStops);
            ctx.Check(c.HopCostSameRegion < b.HopCostSameRegion && b.HopCostSameRegion < f.HopCostSameRegion, "same-region");
            ctx.Check(c.HopCostCrossRegion < b.HopCostCrossRegion && b.HopCostCrossRegion < f.HopCostCrossRegion, "cross-region");
            ctx.Equal(0, PlannerOptions.ForPreset(TripPreset.StayHere).MaxStops, "stay here stops");
        });
    }

    private static string Describe(TripPlan p)
        => string.Join(" | ", p.Legs.Select(l => l.World.Name + ":" + string.Join(",", l.Items.Select(i => $"{i.ItemId}x{i.Quantity}@{i.MaxUnitPrice}"))));

    // ---- parser --------------------------------------------------------------

    /// <summary>A small fake item sheet for parser tests.</summary>
    public sealed class FakeLookup : IItemLookup
    {
        private readonly Dictionary<uint, (string Name, bool Marketable)> items = new()
        {
            { 5111, ("Darksteel Ore", true) },
            { 5057, ("Iron Ore", true) },
            { 2, ("Fire Shard", true) },
            { 8, ("Fire Crystal", true) },
            { 44096, ("Grade 8 Tincture of Strength", true) },
            { 5, ("Earth Shard", true) },
            { 999, ("Tradeless Thing", false) },
            { 5333, ("Mythril Ingot", true) },
            { 5334, ("Mythril Rivets", true) },
        };

        public ItemMatch ById(uint id)
            => items.TryGetValue(id, out var v)
                ? v.Marketable ? new ItemMatch(MatchStatus.Matched, id, v.Name) : new ItemMatch(MatchStatus.NotMarketable, id, v.Name)
                : ItemMatch.NotFound;

        public ItemMatch ByName(string name)
        {
            var exact = items.Where(kv => string.Equals(kv.Value.Name, name.Trim(), StringComparison.OrdinalIgnoreCase)).ToList();
            if (exact.Count == 1)
                return ById(exact[0].Key);
            var partial = items.Where(kv => kv.Value.Name.Contains(name.Trim(), StringComparison.OrdinalIgnoreCase)).ToList();
            if (partial.Count == 1 && name.Trim().Length >= 4)
                return ById(partial[0].Key);
            if (partial.Count > 1)
                return new ItemMatch(MatchStatus.Ambiguous, Candidates: partial.Select(kv => (kv.Key, kv.Value.Name)).ToList());
            return ItemMatch.NotFound;
        }
    }

    private static readonly FakeLookup Fake = new();

    private static (uint Id, int Qty, bool Hq) One(TestContext ctx, string line)
    {
        var r = ListParser.Parse(line, Fake);
        var items = r.Items();
        ctx.Check(items.Count == 1, $"\"{line}\" gives {items.Count} item(s), 1 expected ({string.Join("; ", r.Lines.Select(l => l.Text + ":" + l.Match.Status))})");
        return (items[0].ItemId, items[0].Quantity, items[0].Hq);
    }

    private static IEnumerable<SelfTest> ParserTests()
    {
        const string A = "List parser";

        yield return T(A, "Quantity-first and quantity-last shapes", ctx =>
        {
            foreach (var s in new[] { "3x Darksteel Ore", "3 x Darksteel Ore", "Darksteel Ore x3", "Darksteel Ore x 3",
                         "Darksteel Ore 3", "3 Darksteel Ore", "Darksteel Ore: 3", "Darksteel Ore\t3", "3× Darksteel Ore", "Darksteel Ore, 3" })
                ctx.Equal((5111u, 3, false), One(ctx, s), s);
        });

        yield return T(A, "Bare name means one", ctx => ctx.Equal((5111u, 1, false), One(ctx, "Darksteel Ore"), "bare"));

        yield return T(A, "Case-insensitive names", ctx => ctx.Equal((5111u, 2, false), One(ctx, "2x darksteel ORE"), "case"));

        yield return T(A, "Names that contain numbers", ctx =>
        {
            ctx.Equal((44096u, 1, false), One(ctx, "Grade 8 Tincture of Strength"), "bare");
            ctx.Equal((44096u, 3, false), One(ctx, "Grade 8 Tincture of Strength x3"), "x3");
            ctx.Equal((44096u, 3, false), One(ctx, "3x Grade 8 Tincture of Strength"), "3x");
        });

        yield return T(A, "Thousands separators", ctx => ctx.Equal((2u, 1200, false), One(ctx, "1,200x Fire Shard"), "1,200"));

        yield return T(A, "HQ markers", ctx =>
        {
            foreach (var s in new[] { "2x Mythril Ingot HQ", "2x Mythril Ingot (HQ)", "2x HQ Mythril Ingot", "2x Mythril Ingot [HQ]", "2x Mythril Ingot" })
                ctx.Equal((5333u, 2, true), One(ctx, s), s);
        });

        yield return T(A, "Item ids", ctx =>
        {
            ctx.Equal((5111u, 4, false), One(ctx, "5111 x4"), "id x qty");
            ctx.Equal((5111u, 1, false), One(ctx, "5111"), "bare id");
        });

        yield return T(A, "Bullets and checkboxes are stripped", ctx =>
        {
            foreach (var s in new[] { "- 3x Darksteel Ore", "* 3x Darksteel Ore", "• 3x Darksteel Ore", "[ ] 3x Darksteel Ore", "1. 3x Darksteel Ore" })
                ctx.Equal((5111u, 3, false), One(ctx, s), s);
        });

        yield return T(A, "Teamcraft progress \"done/total\" uses the total", ctx =>
            ctx.Equal((5111u, 10, false), One(ctx, "Darksteel Ore 3/10"), "3/10"));

        yield return T(A, "Duplicate lines are merged", ctx =>
        {
            var r = ListParser.Parse("3x Darksteel Ore\nDarksteel Ore x2\n", Fake);
            ctx.Equal(5, r.Items().Single().Quantity, "merged");
        });

        yield return T(A, "HQ and NQ of one item stay separate", ctx =>
        {
            var r = ListParser.Parse("3x Mythril Ingot\n2x Mythril Ingot HQ", Fake);
            ctx.Equal(2, r.Items().Count, "entries");
        });

        yield return T(A, "Teamcraft-style sections: crafted sections excluded by default", ctx =>
        {
            const string paste = "Final items:\n1x Mythril Rivets\n\nPre crafts:\n2x Mythril Ingot\n\nCrystals:\n30x Fire Shard\n\nGathered:\n6x Iron Ore\n";
            var r = ListParser.Parse(paste, Fake);
            ctx.Equal(4, r.Sections.Count, "sections");
            ctx.Check(!r.Sections.Single(s => s.Name == "Final items").IncludedByDefault, "final items excluded");
            ctx.Check(!r.Sections.Single(s => s.Name == "Pre crafts").IncludedByDefault, "pre crafts excluded");
            var ids = r.Items().Select(i => i.ItemId).OrderBy(x => x).ToList();
            ctx.Equal("2,5057", string.Join(',', ids), "default items");
            ctx.Equal(4, r.Items(_ => true).Count, "all sections");
        });

        yield return T(A, "Artisan-style export", ctx =>
        {
            const string paste = "Precraft Items:\n2x Mythril Ingot\nFinal Items:\n1x Mythril Rivets\n";
            var r = ListParser.Parse(paste, Fake);
            ctx.Equal(0, r.Items().Count, "both crafted sections excluded by default");
            ctx.Equal(2, r.Items(_ => true).Count, "available when included");
        });

        yield return T(A, "Markdown and bracket headers", ctx =>
        {
            var r = ListParser.Parse("## Crystals\n10x Fire Shard\n[Gathered]\n2x Iron Ore", Fake);
            ctx.Equal("Crystals,Gathered", string.Join(',', r.Sections.Select(s => s.Name)), "sections");
            ctx.Equal(2, r.Items().Count, "items");
        });

        yield return T(A, "CSV with a header row", ctx =>
        {
            var r = ListParser.Parse("name,qty,hq\nDarksteel Ore,3,no\n\"Mythril Ingot\",2,yes\n", Fake);
            ctx.Equal("csv", r.Format, "format");
            var items = r.Items();
            ctx.Equal(2, items.Count, "items");
            ctx.Check(items.Single(i => i.ItemId == 5333).Hq, "HQ column");
        });

        yield return T(A, "CSV by id, tab-separated", ctx =>
        {
            var r = ListParser.Parse("id\tquantity\n5111\t7\n", Fake);
            ctx.Equal(7, r.Items().Single().Quantity, "qty");
        });

        yield return T(A, "Teamcraft import string", ctx =>
        {
            var r = ListParser.Parse("5111,null,3;5057,1234,2", Fake);
            ctx.Equal("teamcraft-import", r.Format, "format");
            ctx.Equal(5, r.Items().Sum(i => i.Quantity), "total");
        });

        yield return T(A, "Teamcraft import link round-trips", ctx =>
        {
            var link = ListParser.ToTeamcraftLink(new[] { (5111u, 3), (2u, 500) });
            var r = ListParser.Parse(link, Fake);
            ctx.Equal("teamcraft-link", r.Format, "format");
            ctx.Equal(503, r.Items().Sum(i => i.Quantity), "total");
        });

        yield return T(A, "Unknown, ambiguous and untradeable lines are flagged, not dropped", ctx =>
        {
            var r = ListParser.Parse("3x Unobtainium\n2x Mythril\n1x Tradeless Thing\n1x Iron Ore", Fake);
            ctx.Equal(1, r.Count(MatchStatus.NotFound), "not found");
            ctx.Equal(1, r.Count(MatchStatus.Ambiguous), "ambiguous");
            ctx.Equal(1, r.Count(MatchStatus.NotMarketable), "not marketable");
            ctx.Equal(1, r.Items().Count, "usable");
            ctx.Equal(3, r.Lines.Single(l => l.Match.Status == MatchStatus.NotFound).Quantity, "quantity kept for the preview");
        });

        yield return T(A, "Blank lines and comments are ignored", ctx =>
        {
            var r = ListParser.Parse("\n# my list\n// note\n\n2x Iron Ore\n\n", Fake);
            ctx.Equal(1, r.Lines.Count, "lines");
        });

        yield return T(A, "Empty input gives an empty list", ctx => ctx.Equal(0, ListParser.Parse("   ", Fake).Items().Count, "items"));
    }

    // ---- regions -------------------------------------------------------------

    private static IEnumerable<SelfTest> RegionTests()
    {
        const string A = "Regions";

        yield return T(A, "Game travel rules by home region", ctx =>
        {
            string Names(uint r) => string.Join(',', RegionRules.GameAllowed(r).Select(RegionRules.NameOf));
            ctx.Equal("North-America,Europe,Oceania", Names(RegionRules.NorthAmerica), "NA");
            ctx.Equal("Europe,North-America,Oceania", Names(RegionRules.Europe), "EU");
            ctx.Equal("Japan,Oceania", Names(RegionRules.Japan), "JP");
            ctx.Equal("Oceania", Names(RegionRules.Oceania), "OC");
        });

        yield return T(A, "Default travel regions are your own only", ctx =>
        {
            ctx.Equal("North-America", string.Join(',', RegionRules.TravelRegions(RegionRules.NorthAmerica, null).Select(RegionRules.NameOf)), "NA");
            ctx.Equal("Oceania", string.Join(',', RegionRules.TravelRegions(RegionRules.Oceania, Array.Empty<string>()).Select(RegionRules.NameOf)), "OC");
        });

        yield return T(A, "Extra regions are added only when the game allows them", ctx =>
        {
            var jp = RegionRules.TravelRegions(RegionRules.Japan, new[] { "Europe", "Oceania" }).Select(RegionRules.NameOf);
            ctx.Equal("Japan,Oceania", string.Join(',', jp), "JP + EU + OC");
            var na = RegionRules.TravelRegions(RegionRules.NorthAmerica, new[] { "eu" }).Select(RegionRules.NameOf);
            ctx.Equal("North-America,Europe", string.Join(',', na), "NA + eu alias");
        });

        yield return T(A, "Region name aliases", ctx =>
        {
            ctx.Equal(RegionRules.Oceania, RegionRules.IdOf("Materia"), "Materia");
            ctx.Equal(RegionRules.NorthAmerica, RegionRules.IdOf("north america"), "north america");
            ctx.Equal(0u, RegionRules.IdOf("Moon"), "unknown");
        });
    }

    // ---- framework -----------------------------------------------------------

    private static IEnumerable<SelfTest> FrameworkTests()
    {
        const string A = "Self-test framework";

        yield return new SelfTest
        {
            Area = A, Name = "Failures, skips and timeouts are reported", Kind = TestKind.Offline, Pure = true,
            Body = async ctx =>
            {
                var fail = new TestResult { Test = new SelfTest { Area = "x", Name = "f", Body = c => { c.Check(false, "boom"); return Task.CompletedTask; } } };
                var skip = new TestResult { Test = new SelfTest { Area = "x", Name = "s", Body = c => { c.Skip("nope"); return Task.CompletedTask; } } };
                var slow = new TestResult { Test = new SelfTest { Area = "x", Name = "t", Timeout = TimeSpan.FromMilliseconds(100), Body = c => Task.Delay(5000, c.Token) } };
                await SelfTestRunner.RunOne(fail, ctx.Token);
                await SelfTestRunner.RunOne(skip, ctx.Token);
                await SelfTestRunner.RunOne(slow, ctx.Token);
                ctx.Equal(TestStatus.Failed, fail.Status, "fail");
                ctx.Equal("boom", fail.Message, "fail message");
                ctx.Equal(TestStatus.Skipped, skip.Status, "skip");
                ctx.Equal(TestStatus.Failed, slow.Status, "timeout");
            },
        };
    }
}
