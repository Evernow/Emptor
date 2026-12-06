using System.Reflection;
using System.Text.Json;
using Emptor.Buying;
using Emptor.GameData;
using Emptor.Ipc;
using Emptor.Planning;
using Emptor.Testing;

namespace Emptor.Tests.General;

/// <summary>Builds random trips, legs and estimates and runs EmptorIpc's own reply builders on them offline.</summary>
internal static class IpcTrips
{
    private const BindingFlags Any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance;

    public static JsonSerializerOptions JsonOpts => (JsonSerializerOptions)typeof(EmptorIpc).GetField("JsonOpts", Any)!.GetValue(null)!;

    private static MethodInfo Static(string name, int args)
        => typeof(EmptorIpc).GetMethods(Any).Single(m => m.Name == name && m.GetParameters().Length == args);

    public static object? LegRequestDto(TripLeg leg) => Static("LegRequestDto", 1).Invoke(null, new object[] { leg });

    public static object LegRequestBody(TripLeg leg) => Static("LegRequestBody", 1).Invoke(null, new object[] { leg })!;

    public static (BuyRequest? Request, string? Rejection) ReadOrder(string json)
        => ((BuyRequest?, string?))Static("ReadOrder", 1).Invoke(null, new object[] { json })!;

    public static string TripReply(Trip t, int? remaining, string? eta)
        => JsonSerializer.Serialize(Static("ToTripDto", 3).Invoke(null, new object?[] { t, remaining, eta }), JsonOpts);

    public static string EstimateReply(TripEstimate e) => JsonSerializer.Serialize(Static("EstimateDto", 1).Invoke(null, new object?[] { e }), JsonOpts);

    /// <summary>A world a plan can contain: the planner only ever routes through public worlds (Worlds.PlanWorlds).</summary>
    public static PlanWorld RandomWorld(Random rng)
    {
        var all = Worlds.AllPublic();
        return Worlds.ToPlanWorld(all[rng.Next(all.Count)]);
    }

    public static TripLeg RandomLeg(Random rng)
    {
        var leg = new TripLeg { World = RandomWorld(rng), PlannedGil = rng.NextInt64(0, 90_000_000) };
        var items = IpcHarness.ItemTable.Where(i => i.Marketable).ToList();
        for (var n = rng.Next(1, 6); n > 0; n--)
        {
            var it = items[rng.Next(items.Count)];
            var qty = rng.Next(0, 3) == 0 ? rng.Next(1, 10) : rng.Next(1, 9999);
            leg.Items.Add(new LegItem
            {
                ItemId = it.Id, Name = it.Name, Quantity = qty, ExpectedUnits = qty + rng.Next(0, 99),
                Quality = (PlanQuality)rng.Next(3), Overshoot = (PlanOvershoot)rng.Next(3), OvershootLimitPercent = rng.Next(0, 201),
                MaxUnitPrice = rng.Next(4) == 0 ? 0 : rng.NextInt64(1, 9_999_999), PlannedGil = rng.NextInt64(0, 99_999_999),
                CheapestUnitPrice = rng.NextInt64(1, 999_999), HighestUnitPrice = rng.NextInt64(1, 9_999_999),
                OldestAgeHours = rng.NextDouble() * 400, Confidence = (ListingConfidence)rng.Next(3),
                BackupWorldId = rng.Next(3) == 0 ? 0 : IpcHarness.WorldTable[rng.Next(IpcHarness.WorldTable.Length)].Id,
            });
        }
        return leg;
    }

    public static TripEstimate RandomEstimate(Random rng) => new()
    {
        ItemsGil = rng.NextInt64(0, 99_999_999), TaxGil = rng.NextInt64(0, 9_999_999), TotalGil = rng.NextInt64(0, 99_999_999),
        HighGil = rng.NextInt64(0, 99_999_999), StayHereGil = rng.Next(3) == 0 ? null : rng.NextInt64(0, 99_999_999),
        Savings = rng.Next(3) == 0 ? null : rng.NextInt64(-9_999_999, 99_999_999), Stops = rng.Next(0, 16), WorldVisits = rng.Next(0, 17),
        WorldHops = rng.Next(0, 20), CrossRegionHops = rng.Next(0, 5), Purchases = rng.Next(0, 300), ItemSearches = rng.Next(0, 100),
        MissingUnits = rng.Next(0, 999), MissingItems = rng.Next(0, 20), Duration = TimeSpan.FromSeconds(rng.NextDouble() * 20000),
        StaleShare = rng.NextDouble(), ReturnRoute = rng.Next(3) == 0 ? null : $"Teleport to Limsa Lominsa Lower Decks, then walk ({rng.Next(9999)})",
        ReturnGil = rng.Next(3) == 0 ? null : rng.NextInt64(0, 9999),
    };

    /// <summary>A trip with every leg state, items short and done, an anchor, a plan with unplannable items.</summary>
    public static Trip RandomTrip(Random rng, TripState state, TripEndLocation end)
    {
        var t = new Trip
        {
            ClientRequestId = rng.Next(2) == 0 ? null : $"caller-{rng.Next(999)}", State = state, Message = $"Stop {rng.Next(9)} of {rng.Next(9)}",
            EndLocation = end, Replans = rng.Next(0, 150), ReturnNote = rng.Next(2) == 0 ? string.Empty : "Back at the start.",
            StartedUtc = new DateTime(2025, 6, 1, 18, 30, rng.Next(60), DateTimeKind.Utc), FinishedUtc = rng.Next(2) == 0 ? null : new DateTime(2025, 6, 1, 19, 0, 0, DateTimeKind.Utc),
            LogToFile = false,
            Anchor = rng.Next(3) == 0 ? null : new StartAnchor
            {
                WorldName = "Gilgamesh", ZoneName = "Mist", Kind = (StartKind)rng.Next(6), Ward = rng.Next(0, 31), Plot = rng.Next(0, 61),
                Room = rng.Next(0, 91), Instance = rng.Next(0, 4), Subdivision = rng.Next(2) == 0, NearestPlot = rng.Next(0, 61),
            },
        };
        t.Plan = new TripPlan { StartWorld = RandomWorld(rng), TotalGil = rng.NextInt64(0, 99_999_999) };
        foreach (var ls in Enum.GetValues<LegState>())
        {
            var leg = RandomLeg(rng);
            t.Plan.Legs.Add(leg);
            t.Legs.Add(new TripLegRun { Leg = leg, State = ls, Message = $"Spent {rng.Next(99999)} gil.", OrderId = rng.Next(2) == 0 ? null : "order" + rng.Next(99), FromReplan = rng.Next(2) == 0 });
        }
        for (var n = rng.Next(0, 3); n > 0; n--)
            t.Plan.Unplannable.Add(new Unplannable { ItemId = 5111, Name = "Iron Ore", MissingQuantity = rng.Next(1, 999), Reason = "No listings on any reachable world." });
        foreach (var it in IpcHarness.ItemTable.Where(i => i.Marketable).Take(rng.Next(1, 6)))
        {
            var q = (QualityFilter)rng.Next(3);
            var p = new TripItemProgress
            {
                ItemId = it.Id, Name = it.Name, Quality = q, Key = $"{it.Id}:{(int)q}", Requested = rng.Next(0, 999), Owned = rng.Next(0, 99),
                ToBuy = rng.Next(0, 999), Bought = rng.Next(0, 999), GilSpent = rng.NextInt64(0, 9_999_999), PlannedGil = rng.NextInt64(0, 9_999_999),
                Status = rng.Next(2) == 0 ? "Planned" : "PriceExceeded on Jenova", MissingReason = rng.Next(3) == 0 ? "only stacks bigger than needed" : null,
                CheapestSeenPrice = rng.Next(2) == 0 ? null : rng.NextInt64(1, 9_999_999), CheapestSeenWorld = rng.Next(2) == 0 ? null : "Jenova",
                LastCeiling = rng.NextInt64(0, 99_999),
            };
            t.Items[p.Key] = p;
            t.Request.Items.Add(new TripRequestItem { ItemId = it.Id, Quality = q, MaxUnitPrice = rng.Next(2) == 0 ? 0 : rng.NextInt64(1, 999_999) });
        }
        for (var n = rng.Next(0, 4); n > 0; n--)
            t.Log.Add($"18:30:0{n}  Planned {n} stop(s).");
        return t;
    }
}

/// <summary>Issue 46: request bodies Emptor hands to callers must pass the validator of the call they are meant for.</summary>
internal static class IpcTripTests
{
    private const string A = "IPC contract";

    public static IEnumerable<SelfTest> Tests()
    {
        yield return GeneralTests.T(A, "Every generated SubmitOrder body passes SubmitOrder", ctx =>
        {
            IpcHarness.Install();
            var rng = new Random(4600);
            var homes = IpcHarness.WorldTable.Where(w => w.IsPublic).Select(w => w.Id).Append(0u).ToList();
            int ready = 0, withheld = 0;
            for (var n = 0; n < 3000; n++)
            {
                var home = homes[rng.Next(homes.Count)];
                IpcHarness.SetPlayer(home, home);
                var leg = IpcTrips.RandomLeg(rng);
                var where = $"home {home}, leg on {leg.World.Name} ({leg.World.Datacenter}, {leg.World.Region})";
                var body = IpcTrips.LegRequestDto(leg);
                if (body is null)
                {
                    // Withholding is only right when SubmitOrder would refuse the same body.
                    var (refused, why) = IpcTrips.ReadOrder(JsonSerializer.Serialize(IpcTrips.LegRequestBody(leg), IpcTrips.JsonOpts));
                    ctx.Check(refused is null, $"{where}: no ready request although SubmitOrder accepts the leg's body");
                    withheld++;
                    continue;
                }
                var json = JsonSerializer.Serialize(body, IpcTrips.JsonOpts);
                var (req, rejection) = IpcTrips.ReadOrder(json);
                ctx.Check(req is not null, $"{where}: the leg's ready-made request is rejected by SubmitOrder: {rejection} -- body {json}");
                ready++;
                ctx.Equal(leg.World.Name, req!.World, $"{where}: world");
                ctx.Equal(leg.Items.Count, req.Items.Count, $"{where}: item count");
                for (var i = 0; i < leg.Items.Count; i++)
                {
                    var (want, got) = (leg.Items[i], req.Items[i]);
                    var what = $"{where}, item {i} ({want.ItemId})";
                    ctx.Check(want.ItemId == got.ItemId && want.Quantity == got.Quantity && want.MaxUnitPrice == got.MaxUnitPrice
                        && TripPlanningService.ToBuy(want.Quality) == got.Quality && TripPlanningService.ToBuy(want.Overshoot) == got.Overshoot
                        && want.OvershootLimitPercent == got.OvershootLimitPercent,
                        $"{what}: SubmitOrder reads the body as {IpcHarness.Parsed(req)}, the leg planned {JsonSerializer.Serialize(want)}");
                }
            }
            ctx.Check(ready > 300 && withheld > 300, $"both outcomes exercised: {ready} ready, {withheld} withheld");
            ctx.Note($"{ready} ready-made bodies accepted, {withheld} withheld legs refused by SubmitOrder too");
        }, "3000 random legs on every world for every home: a ready request round-trips through SubmitOrder's own validator; a withheld one is one it refuses.");
    }
}
