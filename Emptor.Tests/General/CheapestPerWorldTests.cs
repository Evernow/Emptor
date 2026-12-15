using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using System.Reflection;
using System.Text.Json;
using Emptor.GameData;
using Emptor.Planning;
using Emptor.Pricing;
using Emptor.Testing;

namespace Emptor.Tests.General;

/// <summary>Emptor.GetCheapestPerWorld (API v7): the per-world selection, the call end to end over a fake Universalis, and its input checks.</summary>
internal static class CheapestPerWorldTests
{
    private const string A = "Cheapest per world";
    private const string Gate = "Emptor.GetCheapestPerWorld";
    private const BindingFlags Any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance;

    public static IEnumerable<SelfTest> Tests()
    {
        yield return GeneralTests.T(A, "Every world gets exactly its cheapest listings", Selection,
            "Random listing sets (other regions' worlds, bad prices, repeated listing ids, ties) x perWorld 1-20 x tax rates: each world "
            + "with listings appears once with its perWorld cheapest, nothing outside the region, cheapest world first, tax rounded down exactly.");
        yield return GeneralTests.T(A, "Answers from every data centre of the region", EndToEnd,
            "Every region x random players, listings and failing data centres over a fake Universalis: one bounded request per data "
            + "centre, pending until all answer, the reply holds each world's cheapest of what Universalis sent, failures named in warnings.");
        yield return GeneralTests.T(A, "Polling with refresh refetches once", RefreshPolling,
            "Every region x random poll counts: a refresh refetches answers older than the window exactly once per data centre, "
            + "however often the same request is sent; without refresh, nothing is refetched.");
        yield return GeneralTests.T(A, "Every bad request is rejected, never thrown", BadRequests,
            "Every request field x every JSON kind, malformed bodies, perWorld -5..30, every region alias, logged out: a JSON reply "
            + "with a known state, rejections carry a message, and only invalid input is rejected.");
    }

    // ---- selection ------------------------------------------------------------------------------------------

    private static void Selection(TestContext ctx)
    {
        var r = new Random(7001);
        var checkedWorlds = 0;
        for (var c = 0; c < 3000; c++)
        {
            var worlds = Enumerable.Range(1, r.Next(1, 12)).ToDictionary(i => (uint)(i * 7), i => $"W{i:00}");
            var outside = new uint[] { 999, 1001, 0 };
            var perWorld = r.Next(1, WorldCheapest.MaxPerWorld + 1);
            var halfPercents = r.Next(4) switch { 0 => 0, 1 => 10, _ => r.Next(0, 101) };
            var tax = halfPercents / 2.0;
            var listings = new List<MarketListing>();
            for (var n = r.Next(0, 120); n > 0; n--)
            {
                var world = r.Next(8) == 0 ? outside[r.Next(outside.Length)] : worlds.Keys.ElementAt(r.Next(worlds.Count));
                var price = r.Next(10) == 0 ? r.Next(-2, 1) : r.Next(3) == 0 ? r.Next(1, 5) * 100L : r.NextInt64(1, 2_000_000);
                var qty = r.Next(10) == 0 ? r.Next(-1, 1) : r.Next(1, 1000);
                var id = r.Next(4) == 0 ? null : $"L{r.Next(0, 200)}";
                listings.Add(new MarketListing(5111, (uint)world, price, qty, r.Next(2) == 0, r.NextInt64(1, 1_800_000_000_000), id));
            }

            var got = WorldCheapest.Build(listings, worlds, perWorld, tax);
            var where = $"case {c} (perWorld {perWorld}, tax {tax}%)";

            // The listings a world may show: valid, in the region, each listing id once (its first copy).
            var seen = new HashSet<string>();
            var valid = listings.Where(l => l.UnitPrice > 0 && l.Quantity > 0 && worlds.ContainsKey(l.WorldId))
                .Where(l => l.ListingId is null || seen.Add(l.ListingId)).ToList();
            var expectWorlds = valid.Select(l => l.WorldId).Distinct().OrderBy(w => w).ToList();
            ctx.Check(got.Select(w => w.WorldId).OrderBy(w => w).SequenceEqual(expectWorlds),
                $"{where}: worlds {string.Join(",", got.Select(w => w.WorldId))}, want {string.Join(",", expectWorlds)}");
            ctx.Check(got.Select(w => w.WorldId).Distinct().Count() == got.Count, $"{where}: a world appears twice");
            for (var i = 1; i < got.Count; i++)
                ctx.Check(got[i - 1].Listings[0].UnitPrice < got[i].Listings[0].UnitPrice
                    || got[i - 1].Listings[0].UnitPrice == got[i].Listings[0].UnitPrice && string.CompareOrdinal(got[i - 1].World, got[i].World) < 0,
                    $"{where}: world order {got[i - 1].World} before {got[i].World}");

            foreach (var w in got)
            {
                checkedWorlds++;
                ctx.Equal(worlds[w.WorldId], w.World, $"{where}: name of world {w.WorldId}");
                var pool = valid.Where(l => l.WorldId == w.WorldId).ToList();
                ctx.Equal(Math.Min(perWorld, pool.Count), w.Listings.Count, $"{where}: listings on {w.World}");
                for (var i = 1; i < w.Listings.Count; i++)
                    ctx.Check(w.Listings[i - 1].UnitPrice <= w.Listings[i].UnitPrice, $"{where}: {w.World} not cheapest first");
                // Exactly the cheapest: the unit prices are the pool's smallest, and each shown listing is a real one.
                var want = pool.Select(l => l.UnitPrice).OrderBy(p => p).Take(perWorld).ToList();
                ctx.Check(w.Listings.Select(l => l.UnitPrice).SequenceEqual(want),
                    $"{where}: {w.World} shows {string.Join(",", w.Listings.Select(l => l.UnitPrice))}, cheapest are {string.Join(",", want)}");
                var left = pool.ToList();
                foreach (var l in w.Listings)
                {
                    var match = left.FirstOrDefault(p => p.UnitPrice == l.UnitPrice && p.Quantity == l.Quantity && p.Hq == l.Hq && p.LastReviewUnixMs == l.LastReviewUnixMs);
                    ctx.Check(match is not null, $"{where}: {w.World} shows a listing Universalis never sent ({l})");
                    left.Remove(match!);
                    // Tax, exactly: floor(price * qty * percent / 100), with the percent as halves.
                    var gil = new BigInteger(l.UnitPrice) * l.Quantity;
                    var expect = gil + BigInteger.Divide(gil * halfPercents, 200);
                    ctx.Check(new BigInteger(l.GilWithTax) == expect, $"{where}: gilWithTax {l.GilWithTax} for {l.UnitPrice} x {l.Quantity} at {tax}%, want {expect}");
                }
            }
        }
        ctx.Note($"{checkedWorlds} worlds checked over 3,000 listing sets.");
    }

    // ---- end to end -----------------------------------------------------------------------------------------

    /// <summary>A scripted Universalis: per data centre, random listings on its worlds, or a failure.</summary>
    private sealed class Script
    {
        public readonly ConcurrentDictionary<string, List<(uint World, long Price, int Qty, bool Hq, long ReviewedSec)>> Served = new(StringComparer.OrdinalIgnoreCase);
        public readonly HashSet<string> Failing = new(StringComparer.OrdinalIgnoreCase);
        public int Seed;

        public HttpResponseMessage Reply(Uri uri)
        {
            var dc = Uri.UnescapeDataString(uri.Segments[^2].TrimEnd('/'));
            var item = uint.Parse(uri.Segments[^1], CultureInfo.InvariantCulture);
            lock (Failing)
                if (Failing.Contains(dc))
                    return FakeUniversalis.Json("{}", System.Net.HttpStatusCode.ServiceUnavailable);
            var rng = new Random(Interlocked.Increment(ref Seed));
            var worlds = IpcHarness.WorldTable.Where(w => w.IsPublic && w.Dc.Equals(dc, StringComparison.OrdinalIgnoreCase)).ToList();
            var list = new List<(uint, long, int, bool, long)>();
            for (var n = worlds.Count == 0 ? 0 : rng.Next(0, 40); n > 0; n--)
                list.Add((worlds[rng.Next(worlds.Count)].Id, rng.Next(3) == 0 ? rng.Next(1, 4) * 1000L : rng.NextInt64(1, 900_000),
                    rng.Next(1, 99), rng.Next(2) == 0, rng.NextInt64(1_700_000_000, 1_790_000_000)));
            Served[dc] = list;
            var body = JsonSerializer.Serialize(new
            {
                itemID = item,
                listings = list.Select((l, i) => new { worldID = l.Item1, pricePerUnit = l.Item2, quantity = l.Item3, hq = l.Item4, lastReviewTime = l.Item5, listingID = $"{dc}-{i}" }),
            });
            return FakeUniversalis.Json(body);
        }
    }

    private static ListingService Inner(CheapestListingsService svc) => (ListingService)typeof(CheapestListingsService).GetField("listings", Any)!.GetValue(svc)!;

    private static void Drain(CheapestListingsService svc)
    {
        var map = (ConcurrentDictionary<string, Task>)typeof(ListingService).GetField("inflight", Any)!.GetValue(Inner(svc))!;
        var sw = Stopwatch.StartNew();
        while (!map.IsEmpty && sw.Elapsed < TimeSpan.FromSeconds(30))
            Thread.Sleep(5);
    }

    /// <summary>Calls until the reply is not pending (each call after the fetches settle), at most a few rounds.</summary>
    private static (IpcJson Reply, int PendingReplies) Poll(IpcHarness.Env env, CheapestListingsService svc, string body)
    {
        var pending = 0;
        for (var round = 0; round < 6; round++)
        {
            var reply = IpcJson.Parse(Gate, env.Call(Gate, body));
            if (reply.Str("state") != "pending")
                return (reply, pending);
            RequireBarePending(reply);
            pending++;
            Drain(svc);
        }
        throw new IpcReplyException($"{Gate} still pending after 6 rounds for {body}");
    }

    /// <summary>A pending reply is exactly {"state":"pending"}.</summary>
    private static void RequireBarePending(IpcJson reply)
    {
        if (IpcJson.Keys(reply.Root) != "state")
            throw new IpcReplyException($"a pending reply carries more than state: {IpcJson.Keys(reply.Root)}");
    }

    private static readonly uint[] Regions = { RegionRules.Japan, RegionRules.NorthAmerica, RegionRules.Europe, RegionRules.Oceania };

    private static void EndToEnd(TestContext ctx)
    {
        IpcHarness.Install();
        using var uenv = new UniversalisEnv();
        var script = new Script { Seed = 7100 };
        uenv.Server.Respond = (req, _) => Task.FromResult(script.Reply(req.RequestUri!));
        var r = new Random(7101);
        var publicWorlds = IpcHarness.WorldTable.Where(w => w.IsPublic).ToList();
        var cases = 0;
        var tax = IpcHarness.Config.MarketTaxPercent;
        foreach (var region in Regions)
        {
            for (var c = 0; c < 8; c++, cases++)
            {
                using var svc = new CheapestListingsService();
                var env = IpcHarness.NewEnv(svc);
                var player = publicWorlds[r.Next(publicWorlds.Count)];
                IpcHarness.SetPlayer(player.Id, player.Id);
                var dcs = Worlds.DatacentersInRegion(region);
                lock (script.Failing)
                {
                    script.Failing.Clear();
                    // Mostly all answer; sometimes some or all data centres fail.
                    if (c % 4 == 1) script.Failing.Add(dcs[r.Next(dcs.Count)]);
                    if (c % 4 == 3) script.Failing.UnionWith(dcs);
                }
                script.Served.Clear();
                var perWorld = r.Next(1, 6);
                var name = RegionRules.NameOf(region);
                var body = c % 3 == 0 && player.Region == region
                    ? JsonSerializer.Serialize(new { itemId = 5111, perWorld })
                    : JsonSerializer.Serialize(new { itemId = 5111, region = c % 2 == 0 ? name : name.ToLowerInvariant(), perWorld, refresh = c % 2 == 0 });
                var where = $"{name} case {c} ({body})";
                // Some worlds turned visitors away: within the hour (marked), or longer ago (not marked).
                WorldCongestion.Clear();
                var refused = new Dictionary<uint, DateTime>();
                foreach (var w in publicWorlds.Where(_ => r.Next(3) == 0))
                {
                    var at = DateTime.UtcNow - TimeSpan.FromMinutes(r.Next(0, 3) == 0 ? r.Next(61, 300) : r.Next(0, 59));
                    WorldCongestion.Refused(w.Id, at);
                    refused[w.Id] = at;
                }
                var before = uenv.Server.Seen.Count;
                var started = DateTimeOffset.UtcNow.AddSeconds(-1).ToUnixTimeMilliseconds();
                var (reply, pending) = Poll(env, svc, body);

                var seen = uenv.Server.Seen.Skip(before).ToList();
                ctx.Check(pending >= 1, $"{where}: answered before Universalis did");
                ctx.Check(seen.Select(s => Uri.UnescapeDataString(s.Location)).OrderBy(s => s).SequenceEqual(dcs.OrderBy(s => s), StringComparer.OrdinalIgnoreCase),
                    $"{where}: asked {string.Join(", ", seen.Select(s => s.Location))}, want each of {string.Join(", ", dcs)} once");
                foreach (var s in seen)
                {
                    ctx.Check(s.Query.TryGetValue("listings", out var l) && int.TryParse(l, out var li) && li is >= 1 and <= 500, $"{where}: listings parameter {s.Uri}");
                    ctx.Check(s.Query.GetValueOrDefault("entries") == "0", $"{where}: history asked for: {s.Uri}");
                    ctx.Check(s.Ids.SequenceEqual(new[] { 5111u }), $"{where}: items {s.Uri}");
                }

                if (dcs.All(script.Failing.Contains))
                {
                    ctx.Equal("rejected", reply.Str("state"), $"{where}: state when every data centre failed");
                    ctx.Check(reply.Str("message").Length > 0, $"{where}: rejection message");
                    continue;
                }
                ctx.Equal("ready", reply.Str("state"), $"{where}: state");
                ctx.Equal(5111L, reply.Long("itemId"), $"{where}: itemId");
                ctx.Equal(name, reply.Str("region"), $"{where}: region");
                var fetched = reply.Long("fetchedUnixMs");
                ctx.Check(fetched >= started && fetched <= DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), $"{where}: fetchedUnixMs {fetched} is not when Universalis answered");
                var failed = dcs.Where(script.Failing.Contains).ToList();
                ctx.Equal(failed.Count > 0, reply.Has("warnings"), $"{where}: warnings present");
                if (failed.Count > 0)
                    ctx.Check(failed.All(f => reply.Str("warnings[0]").Contains(f, StringComparison.Ordinal)), $"{where}: warning names {string.Join(", ", failed)}: {reply.Str("warnings[0]")}");

                var shown = new HashSet<uint>();
                var worlds = reply.Array("worlds");
                for (var i = 0; i < worlds.Count; i++)
                {
                    var w = reply.Sub($"worlds[{i}]");
                    var id = (uint)w.Long("worldId");
                    var fw = IpcHarness.WorldTable.FirstOrDefault(x => x.Id == id);
                    ctx.Check(fw is not null && fw.IsPublic && fw.Region == region, $"{where}: world {id} is not a public world of {name}");
                    ctx.Check(shown.Add(id), $"{where}: world {id} twice");
                    ctx.Equal(fw!.Name, w.Str("world"), $"{where}: world name");
                    var skipped = refused.TryGetValue(id, out var at) && DateTime.UtcNow - at < WorldCongestion.Remember;
                    ctx.Equal(skipped, w.Has("visitorsRefusedUntilUnixMs"), $"{where}: {fw.Name} visitorsRefusedUntilUnixMs present");
                    if (skipped)
                        ctx.Equal(new DateTimeOffset(at + WorldCongestion.Remember, TimeSpan.Zero).ToUnixTimeMilliseconds(), w.Long("visitorsRefusedUntilUnixMs"),
                            $"{where}: {fw.Name} refused until an hour after the refusal");
                    var sent = script.Served.Values.SelectMany(v => v).Where(v => v.World == id).OrderBy(v => v.Price).ToList();
                    var ls = w.Array("listings");
                    ctx.Equal(Math.Min(perWorld, sent.Count), ls.Count, $"{where}: listings on {fw.Name}");
                    for (var j = 0; j < ls.Count; j++)
                    {
                        var l = w.Sub($"listings[{j}]");
                        ctx.Equal(sent[j].Price, l.Long("unitPrice"), $"{where}: {fw.Name} listing {j} price");
                        var gil = l.Long("unitPrice") * l.Long("quantity");
                        ctx.Equal(gil + (long)Math.Floor(gil * (decimal)tax / 100m), l.Long("gilWithTax"), $"{where}: {fw.Name} listing {j} gilWithTax");
                        ctx.Check(l.Long("lastReviewUnixMs") > 1_000_000_000_000, $"{where}: lastReviewUnixMs is in milliseconds");
                        _ = l.Bool("hq");
                    }
                }
                var withListings = script.Served.Values.SelectMany(v => v).Select(v => v.World).ToHashSet();
                ctx.Check(withListings.SetEquals(shown), $"{where}: worlds shown {string.Join(",", shown)}, with listings {string.Join(",", withListings)}");
            }
        }
        uenv.StopAndReadLog();
        IpcHarness.SetPlayer(63, 63);
        ctx.Note($"{cases} lookups over {Regions.Length} regions.");
    }

    private static void RefreshPolling(TestContext ctx)
    {
        IpcHarness.Install();
        using var uenv = new UniversalisEnv();
        var script = new Script { Seed = 7200 };
        uenv.Server.Respond = (req, _) => Task.FromResult(script.Reply(req.RequestUri!));
        var r = new Random(7201);
        IpcHarness.SetPlayer(63, 63);
        foreach (var region in Regions)
        {
            using var svc = new CheapestListingsService();
            var env = IpcHarness.NewEnv(svc);
            var dcs = Worlds.DatacentersInRegion(region);
            var name = RegionRules.NameOf(region);
            var refresh = JsonSerializer.Serialize(new { itemId = 5111, region = name, perWorld = 3, refresh = true });
            var plain = JsonSerializer.Serialize(new { itemId = 5111, region = name, perWorld = 3 });

            var mark = uenv.Server.Seen.Count;
            Poll(env, svc, refresh);
            ctx.Equal(dcs.Count, uenv.Server.Seen.Count - mark, $"{name}: requests for the first refresh");

            // Fresh answers: polling with the same refresh request asks nothing more.
            mark = uenv.Server.Seen.Count;
            for (var n = r.Next(5, 25); n > 0; n--)
            {
                ctx.Equal("ready", IpcJson.Parse(Gate, env.Call(Gate, n % 2 == 0 ? refresh : plain)).Str("state"), $"{name}: state while polling fresh answers");
                Drain(svc);
            }
            ctx.Equal(0, uenv.Server.Seen.Count - mark, $"{name}: requests while polling fresh answers");

            // Answers older than the window: the next refresh refetches each data centre once, the polls after it nothing.
            Age(svc, CheapestListingsService.RefreshWindow + TimeSpan.FromSeconds(1));
            mark = uenv.Server.Seen.Count;
            for (var n = r.Next(1, 3); n > 0; n--)
                ctx.Equal("ready", IpcJson.Parse(Gate, env.Call(Gate, plain)).Str("state"), $"{name}: state without refresh on older answers");
            Drain(svc);
            ctx.Equal(0, uenv.Server.Seen.Count - mark, $"{name}: requests without refresh (the cache still holds)");
            Poll(env, svc, refresh);
            for (var n = r.Next(5, 25); n > 0; n--)
            {
                env.Call(Gate, refresh);
                Drain(svc);
            }
            ctx.Equal(dcs.Count, uenv.Server.Seen.Count - mark, $"{name}: requests over a refresh poll of older answers");
        }
        uenv.StopAndReadLog();
    }

    /// <summary>Makes every cached answer look <paramref name="by"/> older (fetch time only; it stays cached).</summary>
    private static void Age(CheapestListingsService svc, TimeSpan by)
    {
        var cache = (ConcurrentDictionary<(string Region, uint Item), (DateTimeOffset Expiry, ItemListings? Data, DateTimeOffset Fetched)>)
            typeof(ListingService).GetField("cache", Any)!.GetValue(Inner(svc))!;
        foreach (var k in cache.Keys.ToList())
            cache[k] = cache[k] with { Fetched = cache[k].Fetched - by };
    }

    // ---- bad requests ---------------------------------------------------------------------------------------

    private static void BadRequests(TestContext ctx)
    {
        IpcHarness.SetPlayer(63, 63);
        var env = IpcHarness.NewEnv();
        var kinds = new[] { "\"x\"", "\"\"", "0", "-1", "1.5", "99999999999", "true", "false", "[]", "[1]", "{}", "null" };
        var fields = new[] { "itemId", "itemName", "region", "perWorld", "refresh" };
        var total = 0;

        string Check(string? body, bool mustReject, string why)
        {
            total++;
            var raw = env.Call(Gate, body);
            ctx.Check(!raw.StartsWith("!throws", StringComparison.Ordinal), $"{why}: {body} -> {raw}");
            if (raw.StartsWith("!throws", StringComparison.Ordinal))
                return "throws";
            var reply = IpcJson.Parse(Gate, raw);
            var state = reply.Str("state");
            ctx.Check(state is "pending" or "rejected" or "ready", $"{why}: state '{state}' for {body}");
            if (state == "rejected")
                ctx.Check(reply.Str("message").Length > 0, $"{why}: a rejection without a message for {body}");
            if (mustReject)
                ctx.Equal("rejected", state, $"{why}: {body}");
            return state;
        }

        foreach (var body in new string?[] { null, "", "   ", "{oops", "[]", "123", "\"text\"", "{\"itemId\":", "{}", "{\"itemId\":0}", "{\"itemId\":1}", "{\"itemId\":4552}",
                     "{\"itemId\":424242}", "{\"itemName\":\"No Such Item\"}", "{\"itemName\":\"\"}" })
            Check(body, mustReject: true, "malformed or no marketable item");

        foreach (var field in fields)
            foreach (var k in kinds)
            {
                // The other fields are a valid request for 5111; the item fields go alone.
                var rest = field is "itemId" or "itemName" ? "" : ",\"itemId\":5111";
                var body = "{\"" + field + "\":" + k + rest + "}";
                // Valid among these: an omitted (null) optional field, an empty region (= omitted), a boolean refresh.
                var valid = (field, k) is ("region", "null") or ("region", "\"\"") or ("perWorld", "null")
                    or ("refresh", "null") or ("refresh", "true") or ("refresh", "false");
                var state = Check(body, mustReject: !valid, $"{field} = {k}");
                if (valid)
                    ctx.Check(state != "rejected", $"{field} = {k}: a valid request was rejected ({body})");
            }

        for (var n = -5; n <= 30; n++)
        {
            var state = Check($"{{\"itemId\":5111,\"region\":\"Europe\",\"perWorld\":{n}}}", mustReject: n is < 1 or > WorldCheapest.MaxPerWorld, $"perWorld {n}");
            if (n is >= 1 and <= WorldCheapest.MaxPerWorld)
                ctx.Equal("pending", state, $"perWorld {n}: accepted (offline: pending)");
        }

        foreach (var alias in new[] { "jp", "Japan", "na", "North-America", "north america", "NA", "eu", "Europe", "oce", "Oceania", "materia", " Europe " })
            ctx.Equal("pending", Check(JsonSerializer.Serialize(new { itemId = 5111, region = alias }), false, $"region {alias}"), $"region alias '{alias}' accepted");
        foreach (var bad in new[] { "Mars", "Aether", "Gilgamesh", "North_America", "5" })
            Check(JsonSerializer.Serialize(new { itemId = 5111, region = bad }), true, $"region {bad}");
        ctx.Equal("pending", Check("{\"itemName\":\"Iron Ore\"}", false, "item by name"), "item by name accepted");

        IpcHarness.SetPlayer(0, 0);
        Check("{\"itemId\":5111}", true, "logged out, no region");
        ctx.Equal("pending", Check("{\"itemId\":5111,\"region\":\"Japan\"}", false, "logged out, region named"), "logged out with a region");
        IpcHarness.SetPlayer(63, 63);
        ctx.Note($"{total} requests.");
    }
}
