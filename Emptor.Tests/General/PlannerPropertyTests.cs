using System.Numerics;
using System.Reflection;
using System.Text;
using Emptor.Buying;
using Emptor.Planning;
using Emptor.Testing;

namespace Emptor.Tests.General;

/// <summary>Trip planning properties over random worlds, lists, listings, boards and re-plans.</summary>
internal static class PlannerPropertyTests
{
    private const string A = "PlannerGeneral";

    public static IEnumerable<SelfTest> Tests()
    {
        yield return GeneralTests.T(A, "Board choice is the cheapest reachable board", BoardIsCheapest,
            "Every board set x current zone x hop-after x gateway price: the chooser returns the cheapest reachable board (ties: quickest), free in its own zone.");
        yield return GeneralTests.T(A, "Estimate charges a board's teleports exactly as the chooser does", BoardEstimateConsistent,
            "The estimate's travel seconds for the chosen board equal the chooser's own (no extra or missing gateway teleport).");
        yield return GeneralTests.T(A, "Gateway detour only walks or takes a free shard", GatewayDetourRules,
            "Random spots and positions: no detour within Lifestream's walk range, otherwise the nearest usable spot of the world-change city.");
        yield return GeneralTests.T(A, "Plans are invariant to data-centre boundaries within a region", DcInvariance,
            "Relabelling data centres within a region never changes the plan, its hop counts, cost or estimate.");
        yield return GeneralTests.T(A, "Trips with re-plans keep every item accounted for and one ceiling per item", TripConservation,
            "Random trips with failed stops and partial buys: bought + planned + missing(with reason) = wanted after every re-plan; ceilings cover every planned price and stay under the item max.");
        yield return GeneralTests.T(A, "Planner prefers fresher listings at equal price", PlannerPrefersFresh,
            "Random plans: no planned stack is older (6 h / 24 h buckets) than an unplanned identical stack on a visited world.");
        yield return GeneralTests.T(A, "Estimate covers every timed step kind", EstimateCoversSteps,
            "Every learned step and every EstimatorTimings term is charged by the estimate on some route, and the parts add up to the total.");
    }

    // ---- shared generators -----------------------------------------------------

    internal static readonly DateTimeOffset Now = new(2026, 12, 4, 12, 0, 0, TimeSpan.Zero);
    private static readonly string[] RegionNames = { "Japan", "North-America", "Europe", "Oceania" };

    internal static Dictionary<uint, PlanWorld> RandomWorlds(Random r)
    {
        var worlds = new Dictionary<uint, PlanWorld>();
        uint id = 1;
        foreach (var region in RegionNames.OrderBy(_ => r.Next()).Take(r.Next(1, 4)))
            for (int dc = 0, dcs = r.Next(1, 4); dc < dcs; dc++)
                for (var k = r.Next(1, 5); k > 0; k--, id++)
                    worlds[id] = new PlanWorld(id, $"W{id}", $"{region}-DC{dc}", region);
        return worlds;
    }

    internal static List<PlanItem> RandomItems(Random r, Dictionary<uint, PlanWorld> worlds, bool pins = true)
    {
        var items = new List<PlanItem>();
        for (uint id = 1, count = (uint)r.Next(1, 6); id <= count; id++)
        {
            items.Add(new PlanItem
            {
                ItemId = id, Name = $"Item {id}", Quantity = r.Next(1, 61),
                Quality = (PlanQuality)r.Next(3),
                MaxUnitPrice = r.Next(3) == 0 ? r.Next(50, 3000) : 0,
                Overshoot = (PlanOvershoot)r.Next(3), OvershootLimitPercent = r.Next(0, 101),
                PinnedWorldId = pins && r.Next(12) == 0 ? worlds.Keys.ElementAt(r.Next(worlds.Count)) : 0,
                SaleVelocity = r.Next(3) == 0 ? r.NextDouble() * 20 : null,
            });
        }
        return items;
    }

    internal static List<MarketListing> RandomListings(Random r, IEnumerable<PlanItem> items, Dictionary<uint, PlanWorld> worlds)
    {
        var ids = worlds.Keys.ToList();
        var ls = new List<MarketListing>();
        foreach (var it in items)
            for (var k = r.Next(0, 14); k > 0; k--)
            {
                var age = r.Next(8) == 0 ? -1 : r.NextDouble() * 60;
                ls.Add(new MarketListing(it.ItemId, ids[r.Next(ids.Count)], r.Next(10, 3000),
                    r.Next(6) == 0 ? 99 : r.Next(1, 31), r.Next(2) == 0,
                    age < 0 ? 0 : Now.AddHours(-age).ToUnixTimeMilliseconds()));
            }
        return ls;
    }

    internal static PlannerOptions RandomOptions(Random r, Dictionary<uint, PlanWorld> worlds)
    {
        var o = PlannerOptions.ForPreset((TripPreset)r.Next(3));
        o.Now = Now;
        o.PriceTolerance = r.Next(4) == 0 ? 0 : r.NextDouble() * 0.5;
        if (r.Next(3) == 0)
            o.EndWorldId = worlds.Keys.ElementAt(r.Next(worlds.Count));
        if (r.Next(5) == 0)
            o.MaxTripMinutes = r.Next(3, 40);
        o.EndCommand = r.Next(2) == 0;
        return o;
    }

    internal static string Describe(TripPlan p)
    {
        var sb = new StringBuilder();
        sb.Append($"hop={p.HopCost} wh={p.WorldHops} xr={p.CrossRegionHops} stops={p.Stops} total={p.TotalGil} stay={p.StayHereGil}\n");
        foreach (var l in p.Legs)
        {
            sb.Append($"leg {l.World.Id} {l.PlannedGil}:");
            foreach (var i in l.Items)
                sb.Append($" [{i.ItemId} q{i.Quantity} e{i.ExpectedUnits} max{i.MaxUnitPrice} g{i.PlannedGil} b{i.BackupWorldId} "
                    + string.Join(",", i.Purchases.Select(x => $"{x.UnitPrice}x{x.Quantity}")) + "]");
            sb.Append('\n');
        }
        foreach (var u in p.Unplannable)
            sb.Append($"missing {u.ItemId} {u.MissingQuantity} {u.Reason}\n");
        foreach (var w in p.Warnings)
            sb.Append($"warn {w}\n");
        return sb.ToString();
    }

    // ---- 23: cheapest board --------------------------------------------------------

    private sealed record BoardCase(List<BoardOption> Options, uint Current, bool MoreHops, long? GatewayGil, EstimatorTimings Timings);

    private static BoardCase RandomBoardCase(Random r)
    {
        var options = new List<BoardOption>();
        var gilPool = new long[] { 0, 300, 600, 999, 1500, 2684 };
        for (int i = 0, count = r.Next(1, 9); i < count; i++)
        {
            var aeTerr = (uint)(100 + 2 * i);
            var boardTerr = r.Next(2) == 0 ? aeTerr : aeTerr + 1;
            var aetheryte = r.Next(3) == 0 ? BoardChooser.Gateways.ElementAt(r.Next(3)) : (uint)r.Next(10, 200);
            long? gil = r.Next(6) == 0 ? null : r.Next(2) == 0 ? gilPool[r.Next(gilPool.Length)] : r.Next(0, 3000);
            options.Add(new BoardOption($"c{i}", $"City {i}", aetheryte, aeTerr, boardTerr,
                boardTerr != aeTerr || r.Next(3) == 0, gil));
        }
        var current = r.Next(4) switch
        {
            0 => 0u,
            1 => 999u,
            2 => options[r.Next(options.Count)].AetheryteTerritory,
            _ => options[r.Next(options.Count)].BoardTerritory,
        };
        long? gate = r.Next(5) == 0 ? null : r.Next(2) == 0 ? gilPool[r.Next(gilPool.Length)] : r.Next(0, 3000);
        var t = new EstimatorTimings
        {
            Teleport = 5 + r.NextDouble() * 15, Aethernet = 3 + r.NextDouble() * 12, Walk = 1 + r.NextDouble() * 9,
            OpenBoard = 1 + r.NextDouble() * 3, WorldHop = 15 + r.NextDouble() * 20,
        };
        return new BoardCase(options, current, r.Next(2) == 0, gate, t);
    }

    /// <summary>Gil and seconds to use a board from the rule: free in its own zone, teleport otherwise; outside a world-change city a following hop adds the teleport to one.</summary>
    private static (long Gil, double Seconds)? RuleCost(BoardOption o, BoardCase c)
    {
        var here = c.Current != 0 && (c.Current == o.AetheryteTerritory || c.Current == o.BoardTerritory);
        if (!here && o.TeleportGil is null)
            return null;
        var gil = here ? 0 : o.TeleportGil!.Value;
        var teleports = here ? 0 : 1;
        if (c.MoreHops && !new uint[] { 2, 8, 9 }.Contains(o.AetheryteId))
        {
            if (c.GatewayGil is null)
                return null;
            gil += c.GatewayGil.Value;
            teleports++;
        }
        var aethernet = o.NeedsAethernet && c.Current != o.BoardTerritory;
        return (gil, teleports * c.Timings.Teleport + (aethernet ? c.Timings.Aethernet : 0) + c.Timings.Walk);
    }

    private static string Show(BoardCase c)
        => $"current={c.Current} moreHops={c.MoreHops} gateGil={c.GatewayGil?.ToString() ?? "none"} options="
           + string.Join("; ", c.Options.Select(o => $"{o.Key}(ae{o.AetheryteId} t{o.AetheryteTerritory}/{o.BoardTerritory} net={o.NeedsAethernet} gil={o.TeleportGil?.ToString() ?? "none"})"));

    private static void BoardIsCheapest(TestContext ctx)
    {
        var r = new Random(2301);
        for (var n = 0; n < 20000; n++)
        {
            var c = RandomBoardCase(r);
            var choice = BoardChooser.Choose(c.Options, c.Current, c.MoreHops, c.GatewayGil, c.Timings);
            var costs = c.Options.Select(o => (o, cost: RuleCost(o, c))).Where(x => x.cost is not null)
                .Select(x => (x.o, x.cost!.Value.Gil, x.cost!.Value.Seconds)).ToList();
            if (costs.Count == 0)
            {
                if (choice is not null)
                    ctx.Check(false, $"case {n}: chose {choice.Option.Key} though no board is reachable. {Show(c)}");
                continue;
            }
            if (choice is null) { ctx.Check(false, $"case {n}: no board chosen though {costs.Count} are reachable. {Show(c)}"); continue; }
            var minGil = costs.Min(x => x.Gil);
            var minSec = costs.Where(x => x.Gil == minGil).Min(x => x.Seconds);
            var own = RuleCost(choice.Option, c);
            if (own is null || choice.Gil != minGil || Math.Abs(choice.Seconds - minSec) > 1e-9
                || own.Value.Gil != choice.Gil || Math.Abs(own.Value.Seconds - choice.Seconds) > 1e-9)
                ctx.Check(false, $"case {n}: chose {choice.Option.Key} for {choice.Gil} gil / {choice.Seconds:0.00}s (rule says {own?.Gil} / {own?.Seconds:0.00}s); "
                    + $"cheapest is {minGil} gil / {minSec:0.00}s. {Show(c)}");
        }
    }

    // ---- 3: estimate vs chooser ------------------------------------------------------

    private static void BoardEstimateConsistent(TestContext ctx)
    {
        var r = new Random(303);
        var start = new PlanWorld(1, "W1", "DC", "North-America");
        var next = new PlanWorld(2, "W2", "DC", "North-America");
        for (var n = 0; n < 20000; n++)
        {
            var c = RandomBoardCase(r);
            var choice = BoardChooser.Choose(c.Options, c.Current, c.MoreHops, c.GatewayGil, c.Timings);
            if (choice is null)
                continue;
            var board = BoardChooser.StartBoardFor(choice.Option, c.Current);
            var parts = new TripEstimate();
            var total = TripEstimator.Seconds(start, new[] { start }, c.MoreHops ? next : null, false, 0, 0, c.Timings, parts, board);
            var travel = total - c.Timings.OpenBoard - (c.MoreHops ? c.Timings.WorldHop : 0);
            if (Math.Abs(travel - choice.Seconds) > 1e-9)
                ctx.Check(false, $"case {n}: chooser charged {choice.Seconds:0.00}s to use {choice.Option.Key} but the estimate charges {travel:0.00}s "
                    + $"(teleports {parts.SecondsByStep.GetValueOrDefault(TimingLearner.Teleport) / c.Timings.Teleport:0.##}). {Show(c)}");
        }
    }

    // ---- gateway detour -----------------------------------------------------------------

    private static void GatewayDetourRules(TestContext ctx)
    {
        var r = new Random(89);
        for (var n = 0; n < 20000; n++)
        {
            var gatewayCity = r.Next(4) != 0;
            var master = gatewayCity ? BoardChooser.Gateways.ElementAt(r.Next(3)) : (uint)r.Next(10, 200);
            var spots = new List<AetherSpot>();
            Vector3 P() => new((float)(r.NextDouble() * 300 - 150), (float)(r.NextDouble() * 20), (float)(r.NextDouble() * 300 - 150));
            if (r.Next(6) != 0)
                spots.Add(new AetherSpot(master, master, 50, P(), "main", true));
            for (var k = r.Next(0, 6); k > 0; k--)
                spots.Add(new AetherSpot((uint)(1000 + k), master, 50, P(), $"shard{k}", r.Next(3) != 0));
            var pos = r.Next(4) == 0 && spots.Count > 0 ? spots[r.Next(spots.Count)].Position + new Vector3((float)r.NextDouble() * 40 - 20, 0, (float)r.NextDouble() * 40 - 20) : P();
            var step = BoardChooser.GatewayDetour(pos, spots);
            var where = $"case {n}: master {master}, pos {pos}, spots " + string.Join("; ", spots.Select(s => $"{s.Id}@{s.Position} u={s.Unlocked}"));

            var main = spots.FirstOrDefault(s => !s.IsShard);
            if (!gatewayCity || spots.Count == 0)
            {
                if (step is not null) ctx.Check(false, $"{where}: detour outside a world-change city");
                continue;
            }
            if (main is not null && Vector3.Distance(pos, main.Position) <= BoardChooser.GatewayWalkRange)
            {
                if (step is not null) ctx.Check(false, $"{where}: detour though Lifestream walks from here");
                continue;
            }
            var usable = spots.Where(s => s.Unlocked || !s.IsShard).ToList();
            if (usable.Count == 0)
            {
                if (step is not null) ctx.Check(false, $"{where}: detour to a locked shard");
                continue;
            }
            if (step is null) { ctx.Check(false, $"{where}: no detour though Lifestream would teleport from here"); continue; }
            if (!spots.Contains(step.WalkTo) || (step.WalkTo.IsShard && !step.WalkTo.Unlocked))
                ctx.Check(false, $"{where}: detour to {step.WalkTo.Id}, not a usable spot here");
            if (step.AethernetTo != (step.WalkTo.IsShard ? master : 0))
                ctx.Check(false, $"{where}: aethernet {step.AethernetTo} for spot {step.WalkTo.Id}");
            var best = usable.Min(s => Vector3.DistanceSquared(pos, s.Position));
            if (Vector3.DistanceSquared(pos, step.WalkTo.Position) > best + 1e-3)
                ctx.Check(false, $"{where}: detour to {step.WalkTo.Id}, not the nearest usable spot");
        }
    }

    // ---- 38/4: data-centre invariance -------------------------------------------------

    private static string DescribeEstimate(TripEstimate e)
        => $"{e.Duration} wv={e.WorldVisits} wh={e.WorldHops} xr={e.CrossRegionHops} "
           + string.Join(",", e.SecondsByStep.OrderBy(k => k.Key, StringComparer.Ordinal).Select(k => $"{k.Key}={k.Value:0.###}"));

    private static void DcInvariance(TestContext ctx)
    {
        var r = new Random(3804);
        for (var n = 0; n < 400; n++)
        {
            var worlds = RandomWorlds(r);
            var items = RandomItems(r, worlds);
            var listings = RandomListings(r, items, worlds);
            var opt = RandomOptions(r, worlds);
            var start = worlds.Values.ElementAt(r.Next(worlds.Count));
            var relabelled = worlds.ToDictionary(kv => kv.Key,
                kv => kv.Value with { Datacenter = $"{kv.Value.Region}-X{r.Next(0, 3)}" });

            var a = TripPlanner.Plan(items, listings, worlds, start, opt);
            var b = TripPlanner.Plan(items, listings, relabelled, relabelled[start.Id], opt);
            var da = Describe(a);
            var db = Describe(b);
            if (da != db)
            {
                ctx.Check(false, $"case {n}: data-centre labels changed the plan.\noriginal:\n{da}relabelled:\n{db}");
                continue;
            }
            var end = opt.EndWorldId != 0 ? worlds[opt.EndWorldId] : null;
            var ea = DescribeEstimate(TripEstimator.Estimate(a, opt, end, opt.EndCommand));
            var eb = DescribeEstimate(TripEstimator.Estimate(b, opt, end is null ? null : relabelled[end.Id], opt.EndCommand));
            if (ea != eb)
                ctx.Check(false, $"case {n}: data-centre labels changed the estimate: {ea} vs {eb}");
        }
    }

    // ---- 35/6 + 34/5: trip simulation with re-plans --------------------------------------------

    private static readonly MethodInfo Adopt = typeof(TripRunner).GetMethod("Adopt", BindingFlags.NonPublic | BindingFlags.Static)!;
    private static readonly MethodInfo PlannedLater = typeof(TripRunner).GetMethod("PlannedLater", BindingFlags.NonPublic | BindingFlags.Static)!;
    private static readonly MethodInfo Summary = typeof(TripRunner).GetMethod("Summary", BindingFlags.NonPublic | BindingFlags.Static)!;

    private static string KeyOf(uint id, PlanQuality q) => $"{id}:{(int)TripPlanningService.ToBuy(q)}";

    /// <summary>planned + unplannable = asked for every item, each shortfall with a reason; one ceiling per item covering every planned price.</summary>
    private static void CheckPlan(TestContext ctx, string where, TripPlan plan, IReadOnlyList<PlanItem> items)
    {
        foreach (var it in items)
        {
            var lis = plan.Legs.SelectMany(l => l.Items).Where(i => i.ItemId == it.ItemId).ToList();
            var planned = lis.Sum(i => i.Quantity);
            var missing = plan.Unplannable.Where(u => u.ItemId == it.ItemId).ToList();
            if (planned + missing.Sum(u => u.MissingQuantity) != it.Quantity)
                ctx.Check(false, $"{where}: item {it.ItemId} wants {it.Quantity}, planned {planned} + missing {missing.Sum(u => u.MissingQuantity)}.\n{Describe(plan)}");
            foreach (var u in missing.Where(u => string.IsNullOrWhiteSpace(u.Reason)))
                ctx.Check(false, $"{where}: item {it.ItemId} is {u.MissingQuantity} short with no reason");
            if (lis.Count == 0)
                continue;
            var highest = lis.Max(i => i.HighestUnitPrice);
            var dearest = lis.SelectMany(i => i.Purchases).Max(p => p.UnitPrice);
            foreach (var li in lis)
            {
                if (li.MaxUnitPrice < highest || li.MaxUnitPrice < dearest)
                    ctx.Check(false, $"{where}: item {it.ItemId} ceiling {li.MaxUnitPrice} on world {li.Purchases[0].WorldId} is under its highest planned price {Math.Max(highest, dearest)}.\n{Describe(plan)}");
                if (it.MaxUnitPrice > 0 && li.MaxUnitPrice > it.MaxUnitPrice)
                    ctx.Check(false, $"{where}: item {it.ItemId} ceiling {li.MaxUnitPrice} is over the caller's max {it.MaxUnitPrice}");
            }
        }
    }

    private static void TripConservation(TestContext ctx)
    {
        var r = new Random(3506);
        var replans = 0;
        for (var n = 0; n < 400; n++)
        {
            var worlds = RandomWorlds(r);
            var items = RandomItems(r, worlds, pins: false);
            var listings = RandomListings(r, items, worlds);
            var opt = RandomOptions(r, worlds);
            opt.MaxTripMinutes = 0;
            opt.EndWorldId = 0;
            var start = worlds.Values.ElementAt(r.Next(worlds.Count));
            var where = $"trip {n}";

            var t = new Trip { LogToFile = false, StartWorldId = start.Id, EndLocation = TripEndLocation.StayWhereFinished };
            foreach (var it in items)
            {
                var ri = new TripRequestItem
                {
                    ItemId = it.ItemId, ItemName = it.Name, Quantity = it.Quantity, Quality = TripPlanningService.ToBuy(it.Quality),
                    MaxUnitPrice = it.MaxUnitPrice, Overshoot = TripPlanningService.ToBuy(it.Overshoot), OvershootLimitPercent = it.OvershootLimitPercent,
                };
                t.Request.Items.Add(ri);
                t.Items[ri.Key] = new TripItemProgress { ItemId = it.ItemId, Name = it.Name, Quality = ri.Quality, Key = ri.Key, Requested = it.Quantity, ToBuy = it.Quantity };
            }

            var plan = TripPlanner.Plan(items, listings, worlds, start, opt);
            CheckPlan(ctx, where, plan, items);
            foreach (var li in plan.Legs.SelectMany(l => l.Items))
                t.Items[KeyOf(li.ItemId, li.Quality)].PlannedGil += li.PlannedGil;
            Adopt.Invoke(null, new object[] { t, new PlanOutcome { State = PlanOutcomeState.Ready, Plan = plan, Items = new(t.Items), EndLocation = t.EndLocation } });

            var here = start;
            for (var round = 0; ; round++)
            {
                // Run the pending stops: some can't be reached, some buy only part.
                foreach (var run in t.Legs.Where(l => l.State == LegState.Pending).ToList())
                {
                    if (t.BlockedWorldIds.Contains(run.Leg.World.Id))
                        continue;
                    var asks = run.Leg.Items.Select(li => (li, key: KeyOf(li.ItemId, li.Quality)))
                        .Select(x => (x.li, x.key, ask: t.Items[x.key].Remaining - (int)PlannedLater.Invoke(null, new object[] { t, run, x.key })!))
                        .Where(x => x.ask > 0).ToList();
                    if (asks.Count == 0) { run.State = LegState.Skipped; continue; }
                    if (r.Next(7) == 0 && run.Leg.World.Id != here.Id)
                    {
                        run.State = LegState.Failed;
                        if (!t.VisitedWorldIds.Contains(run.Leg.World.Id))
                            t.BlockedWorldIds.Add(run.Leg.World.Id);
                        continue;
                    }
                    here = run.Leg.World;
                    t.VisitedWorldIds.Add(here.Id);
                    foreach (var (li, key, ask) in asks)
                    {
                        var p = t.Items[key];
                        var got = r.Next(3) == 0 ? r.Next(0, ask) : ask;
                        p.Bought += got;
                        p.LastCeiling = li.MaxUnitPrice;
                        if (got < ask)
                        {
                            // The board showed less than Universalis did.
                            var seen = listings.Where(l => l.WorldId == here.Id && l.ItemId == li.ItemId && r.Next(2) == 0).ToList();
                            t.Observed[(here.Id, li.ItemId)] = seen;
                            if (seen.Count > 0 && (p.CheapestSeenPrice is null || seen.Min(s => s.UnitPrice) < p.CheapestSeenPrice))
                            {
                                p.CheapestSeenPrice = seen.Min(s => s.UnitPrice);
                                p.CheapestSeenWorld = here.Name;
                            }
                        }
                        p.Status = p.Remaining == 0 ? "Done" : $"QuantityMet on {here.Name}";
                    }
                    run.State = LegState.Done;
                }

                if (round >= 2 || !t.Items.Values.Any(i => i.Remaining > 0))
                    break;

                // Re-plan what is short, the way the runner builds the request.
                var req = TripRunner.ReplanRequest(t, id => worlds.TryGetValue(id, out var w) ? w.Name : null);
                foreach (var v in t.VisitedWorldIds.Where(v => req.ExcludeWorlds!.Contains(worlds[v].Name)))
                    ctx.Check(false, $"{where} re-plan {round}: visited world {worlds[v].Name} is excluded; its board's listings can't be used");
                foreach (var it in t.Items.Values.Where(i => i.Remaining > 0))
                    if (req.Items.Where(x => x.Key == it.Key).Sum(x => x.Quantity) != it.Remaining)
                        ctx.Check(false, $"{where} re-plan {round}: item {it.Key} is {it.Remaining} short but the re-plan asks for {req.Items.Where(x => x.Key == it.Key).Sum(x => x.Quantity)}");
                var items2 = req.Items.Select(x => new PlanItem
                {
                    ItemId = x.ItemId, Name = x.ItemName ?? "", Quantity = x.Quantity, Quality = TripPlanningService.ToPlan(x.Quality),
                    MaxUnitPrice = x.MaxUnitPrice, Overshoot = TripPlanningService.ToPlan(x.Overshoot), OvershootLimitPercent = x.OvershootLimitPercent,
                }).ToList();
                var opt2 = RandomOptions(r, worlds);
                opt2.MaxTripMinutes = 0;
                opt2.EndWorldId = 0;
                opt2.PriceTolerance = opt.PriceTolerance;
                foreach (var name in req.ExcludeWorlds!)
                    opt2.ExcludedWorldIds.Add(worlds.Values.First(w => w.Name == name).Id);
                var plan2 = TripPlanner.Plan(items2, ObservedListings.Overlay(listings, req.Observed).ToList(), worlds, here, opt2);
                CheckPlan(ctx, $"{where} re-plan {round}", plan2, items2);
                replans++;
                t.Replans++;
                TripRunner.ExplainShort(t, plan2, null);
                foreach (var p in t.Items.Values.Where(i => i.Remaining > 0))
                {
                    var planned = plan2.Legs.SelectMany(l => l.Items).Where(i => KeyOf(i.ItemId, i.Quality) == p.Key).Sum(i => i.Quantity);
                    if (planned < p.Remaining && string.IsNullOrWhiteSpace(p.MissingReason))
                        ctx.Check(false, $"{where} re-plan {round}: {p.Name} is {p.Remaining - planned} short after the re-plan with no reason.\n{Describe(plan2)}");
                }
                foreach (var leg in plan2.Legs)
                    t.Legs.Add(new TripLegRun { Leg = leg, FromReplan = true });
            }

            // The end summary names every shortfall with its reason.
            var missing = TripRunner.Missing(t);
            var summary = (string)Summary.Invoke(null, new object[] { t })!;
            foreach (var p in t.Items.Values)
            {
                if (p.Bought + p.Remaining < p.ToBuy)
                    ctx.Check(false, $"{where}: {p.Name} bought {p.Bought} + short {p.Remaining} < wanted {p.ToBuy}");
                if (p.Remaining == 0)
                    continue;
                var m = missing.FirstOrDefault(x => x.Item == p);
                if (m.Item is null || string.IsNullOrWhiteSpace(m.Reason))
                    ctx.Check(false, $"{where}: {p.Name} ends {p.Remaining} short without a listed reason");
                if (!summary.Contains($"{p.Remaining:N0}x {p.Name} (", StringComparison.Ordinal))
                    ctx.Check(false, $"{where}: the end summary doesn't list {p.Remaining}x {p.Name}: {summary}");
            }
        }
        ctx.Note($"{replans} re-plans checked.");
    }

    // ---- 52: fresher listings --------------------------------------------------------------

    /// <summary>0 = reviewed in the last 6 h, 1 = in the last 24 h, 2 = older.</summary>
    internal static int Bucket(double ageHours) => ageHours < 6 ? 0 : ageHours < 24 ? 1 : 2;

    private static void PlannerPrefersFresh(TestContext ctx)
    {
        var r = new Random(5252);
        var compared = 0;
        for (var n = 0; n < 400; n++)
        {
            var worlds = RandomWorlds(r);
            var items = RandomItems(r, worlds);
            foreach (var it in items) it.SaleVelocity = null;
            var listings = RandomListings(r, items, worlds);
            // Same price and size at a different age, so freshness alone decides.
            foreach (var l in listings.ToList())
                if (r.Next(2) == 0)
                    listings.Add(l with { LastReviewUnixMs = Now.AddHours(-r.NextDouble() * 47).ToUnixTimeMilliseconds() });
            var opt = RandomOptions(r, worlds);
            var start = worlds.Values.ElementAt(r.Next(worlds.Count));
            var plan = TripPlanner.Plan(items, listings, worlds, start, opt);

            foreach (var it in items)
            {
                var taken = plan.Legs.SelectMany(l => l.Items).Where(i => i.ItemId == it.ItemId).SelectMany(i => i.Purchases).ToList();
                var pool = listings.Where(l => l.ItemId == it.ItemId).ToList();
                foreach (var p in taken)
                {
                    // Match this purchase to one listing, then look for an identical, fresher one left unplanned.
                    var same = pool.Where(l => l.WorldId == p.WorldId && l.UnitPrice == p.UnitPrice && l.Quantity == p.Quantity && l.Hq == p.Hq).ToList();
                    var mine = same.FirstOrDefault(l => Math.Abs(TripPlanner.AgeHours(l, opt) - p.AgeHours) < 1e-9);
                    if (mine is null)
                        continue;
                    pool.Remove(mine);
                }
                foreach (var p in taken)
                {
                    var fresher = pool.FirstOrDefault(l => l.WorldId == p.WorldId && l.UnitPrice == p.UnitPrice && l.Quantity == p.Quantity
                        && l.Hq == p.Hq && Bucket(TripPlanner.AgeHours(l, opt)) < Bucket(p.AgeHours)
                        && (opt.MaxListingAgeHours <= 0 || TripPlanner.AgeHours(l, opt) <= opt.MaxListingAgeHours));
                    compared++;
                    if (fresher is not null)
                        ctx.Check(false, $"case {n}: item {it.ItemId} planned a {p.AgeHours:0.0} h old {p.UnitPrice}x{p.Quantity} on world {p.WorldId} "
                            + $"while the same stack reviewed {TripPlanner.AgeHours(fresher, opt):0.0} h ago was left.");
                }
            }
        }
        ctx.Note($"{compared} planned stacks compared.");
    }

    // ---- 36: estimate covers every step -------------------------------------------------------------

    private static void EstimateCoversSteps(TestContext ctx)
    {
        var terms = typeof(EstimatorTimings).GetProperties().Where(p => p.PropertyType == typeof(double)).Select(p => p.Name).ToHashSet();
        var learned = typeof(TimingLearner).GetFields(BindingFlags.Public | BindingFlags.Static)
            .Where(f => f.IsLiteral && f.FieldType == typeof(string)).Select(f => (string)f.GetRawConstantValue()!).ToList();

        // Every step the runner learns is an estimate term, and its learned median replaces that term.
        foreach (var step in learned)
        {
            ctx.Check(terms.Contains(step), $"learned step {step} has no EstimatorTimings term");
            var store = new Dictionary<string, List<double>> { [step] = Enumerable.Repeat(42.25, TimingLearner.MinSamples).ToList() };
            var applied = TimingLearner.Apply(new EstimatorTimings(), store, out var used);
            var prop = typeof(EstimatorTimings).GetProperty(step);
            ctx.Check(prop is not null && (double)prop.GetValue(applied)! == 42.25 && used.Contains(step), $"learned step {step} doesn't replace its estimate term");
        }
        foreach (var term in terms)
            ctx.Check(TimingReport.Order.Contains(term), $"estimate term {term} is missing from the timing report");

        // Every term is charged on some route, and the parts add up.
        var seen = new HashSet<string>();
        var r = new Random(3616);
        for (var n = 0; n < 300; n++)
        {
            var worlds = RandomWorlds(r);
            var route = worlds.Values.OrderBy(_ => r.Next()).Take(r.Next(1, 6)).ToList();
            var start = r.Next(2) == 0 ? route[0] : worlds.Values.ElementAt(r.Next(worlds.Count));
            var end = r.Next(2) == 0 ? worlds.Values.ElementAt(r.Next(worlds.Count)) : null;
            var t = new EstimatorTimings();
            foreach (var p in typeof(EstimatorTimings).GetProperties().Where(p => p.PropertyType == typeof(double)))
                p.SetValue(t, 1 + r.NextDouble() * 50);
            var board = r.Next(3) == 0 ? null : new StartBoard { AtBoard = r.Next(4) == 0, Teleport = r.Next(2) == 0, Aethernet = r.Next(2) == 0, Gateway = r.Next(2) == 0 };
            var parts = new TripEstimate();
            var total = TripEstimator.Seconds(start, route, end, r.Next(2) == 0, r.Next(0, 9), r.Next(0, 20), t, parts, board);
            var sum = parts.SecondsByStep.Values.Sum();
            if (Math.Abs(sum - total) > 1e-6)
                ctx.Check(false, $"route {n}: parts add to {sum:0.00}s, the total is {total:0.00}s");
            foreach (var k in parts.SecondsByStep.Keys)
            {
                seen.Add(k);
                if (!TimingReport.Order.Contains(k))
                    ctx.Check(false, $"route {n}: estimate charges an unreported step {k}");
            }
            var pauses = parts.SecondsByStep.GetValueOrDefault(TimingLearner.BetweenLegs);
            var expected = Math.Max(0, route.Count - 1) * t.BetweenLegs;
            if (Math.Abs(pauses - expected) > 1e-6)
                ctx.Check(false, $"route {n}: {route.Count} stops charge {pauses:0.00}s of pauses between stops, expected {expected:0.00}s");

            // A trip about to start: the remaining time equals the estimate of the same route.
            var legs = route.Select(w => new RemainingLeg(w, 1, 2)).ToList();
            var whole = TripEstimator.Seconds(start, route, end, false, route.Count, 2 * route.Count, t);
            var left = TripEstimator.RemainingSeconds(start, legs, end, false, t);
            if (Math.Abs(whole - left) > 1e-6)
                ctx.Check(false, $"route {n}: remaining time {left:0.00}s at the start differs from the estimate {whole:0.00}s");
        }
        foreach (var term in terms)
            ctx.Check(seen.Contains(term), $"estimate term {term} is never charged on any of 300 random routes");
    }
}
