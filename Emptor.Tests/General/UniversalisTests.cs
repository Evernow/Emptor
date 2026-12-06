using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Reflection;
using System.Reflection.Emit;
using System.Text.Json;
using Emptor.Pricing;
using Emptor.Testing;

namespace Emptor.Tests.General;

/// <summary>Universalis: reply parsing, failure classification, and how hard Emptor leans on it.</summary>
internal static class UniversalisTests
{
    private const string A = "Universalis";
    private const BindingFlags All = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;

    // Universalis's published limit is 25 requests/s; the user's rule is never above 70% of a published limit.
    private const double PublishedPerSecond = 25;
    private const double MaxShare = 0.7;
    // The current-data and aggregated endpoints take at most 100 items per request.
    private const int UniversalisMaxItems = 100;

    public static IEnumerable<SelfTest> Tests()
    {
        yield return GeneralTests.T(A, "Every reply shape keeps every listing with its world", EveryReplyShape,
            "World / data-centre / region x single / multi item replies, with empty listings, missing and unresolved items: every listing "
            + "comes back with its real world, nothing is dropped, over the parser and over HTTP.");
        yield return GeneralTests.T(A, "Every failure kind is classified with its cause", EveryFailureKind,
            "Every non-200 status, timeouts, caller cancels, DNS / connection failures, malformed and empty bodies: null (never an empty "
            + "'no listings'), one log line naming the cause, an outage only for Universalis's own trouble.");
        yield return GeneralTests.T(A, "Failures never read as no listings in the listing cache", FailuresNotNoListings,
            "One status per class plus every transport failure: ListingService reports the items as failed, never as ready with no listings, "
            + "and keeps the failure for a while instead of asking again.");
        yield return GeneralTests.T(A, "Every Universalis call site is driven by these tests", EveryCallSiteKnown,
            "IL: the methods that call UniversalisClient.Fetch* are exactly the ones the request-shape tests drive.");
        yield return GeneralTests.T(A, "HttpClient lives only in UniversalisClient", HttpOnlyInClient,
            "IL of every method: HttpClient / HttpMessageHandler / WebRequest construction and HttpClient requests only inside UniversalisClient.");
        yield return GeneralTests.T(A, "Listing cache: small requests, one at a time, cached", ListingServiceShape,
            "Random bursts of lookups: items per request <= the batch size and Universalis's cap, listings bounded, entries=0, one "
            + "request at a time, rate under 70% of the published limit, cache and in-flight requests reused.");
        yield return GeneralTests.T(A, "Gear check: gap, per-minute cap, cache and back-off", GearListingsThrottle,
            "Random calls over virtual time with random failures: 10 listings, no history, requests >= 2 s apart, <= 6 a minute, "
            + "answers reused for 2 minutes, nothing for 10 s after a failure, one request at a time.");
        yield return GeneralTests.T(A, "Old LookupPrices request shape unchanged since v0.2.14.0", AggregatedShapeAsReleased,
            "The aggregated request (the IPC LookupPrices path, deliberately unthrottled) builds the same URL, User-Agent and timeout as e6b2e88.");
    }

    // ---- 49: reply shapes ----------------------------------------------------------------------------------

    private static void EveryReplyShape(TestContext ctx)
    {
        using var env = new UniversalisEnv();
        using var client = new UniversalisClient();
        var cases = UniversalisReplies.All(4901, 120).ToList();
        var listings = 0;
        foreach (var c in cases)
        {
            var text = c.Json.ToJsonString();
            var parsed = UniversalisClient.ParseListings(JsonDocument.Parse(text).RootElement);
            Expect(ctx, c, parsed, "parser", text);

            env.Server.Respond = (_, _) => Task.FromResult(FakeUniversalis.Json(text));
            var loc = c.Scope switch { UScope.World => $"World{c.QueriedWorld}", UScope.Datacenter => "Aether", _ => "North-America" };
            var ids = c.Items.Select(i => i.Id).Concat(c.Missing).Concat(c.Unresolved).ToList();
            var fetched = client.FetchListings(loc, ids, 60, CancellationToken.None).GetAwaiter().GetResult();
            ctx.Check(fetched is not null, $"{c.Name}: FetchListings returned null for a 200 reply: {text}");
            Expect(ctx, c, fetched!, "HTTP", text);
            listings += c.Items.Sum(i => i.Listings.Count);
        }
        ctx.Equal(0, env.StopAndReadLog().Count, "log lines from successful replies");
        ctx.Note($"{cases.Count} replies, {listings} listings, every one with its world.");
    }

    private static void Expect(TestContext ctx, UniversalisReplies.Case c, Dictionary<uint, ItemListings> got, string via, string text)
    {
        var want = c.Items.Select(i => i.Id).OrderBy(i => i).ToList();
        ctx.Check(got.Keys.OrderBy(i => i).SequenceEqual(want),
            $"{c.Name} ({via}): items {string.Join(",", got.Keys.OrderBy(i => i))}, expected {string.Join(",", want)} (missing / unresolved are absent): {text}");
        foreach (var it in c.Items)
        {
            var ls = got[it.Id].Listings;
            ctx.Check(ls.Count == it.Listings.Count,
                $"{c.Name} ({via}): item {it.Id} kept {ls.Count} of {it.Listings.Count} listings: {text}");
            for (var i = 0; i < ls.Count; i++)
            {
                var g = it.Listings[i];
                var l = ls[i];
                var world = c.Scope == UScope.World ? c.QueriedWorld : g.World;
                ctx.Check(l.WorldId == world && l.WorldId != 0,
                    $"{c.Name} ({via}): item {it.Id} listing {g.ListingId} has world {l.WorldId}, expected {world}: {text}");
                var reviewMs = g.Review < 100_000_000_000 ? g.Review * 1000 : g.Review;
                ctx.Check(l.ItemId == it.Id && l.UnitPrice == g.Price && l.Quantity == g.Qty && l.Hq == g.Hq
                          && l.LastReviewUnixMs == reviewMs && l.ListingId == g.ListingId,
                    $"{c.Name} ({via}): item {it.Id} listing {i} read as {l}, sent {g}");
            }
            ctx.Check(got[it.Id].SaleVelocity == it.Vel && got[it.Id].NqSaleVelocity == it.NqVel && got[it.Id].HqSaleVelocity == it.HqVel,
                $"{c.Name} ({via}): item {it.Id} velocities {got[it.Id].SaleVelocity}/{got[it.Id].NqSaleVelocity}/{got[it.Id].HqSaleVelocity}");
        }
    }

    // ---- 50: failure classification -------------------------------------------------------------------------

    private sealed record Failure(string Name, Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> Respond,
        bool Outage, string Cause, bool CallerCancels = false, TimeSpan? Timeout = null);

    private static Exception Net(HttpRequestError e, string msg, SocketError s) => new HttpRequestException(e, msg, new SocketException((int)s));

    /// <summary>Every failure kind. Cause = how the log line's cause must start; Outage = Universalis's own trouble.</summary>
    private static IEnumerable<Failure> Failures(TimeSpan clientTimeout)
    {
        static bool OutageCode(int code) => code >= 500 || code == (int)HttpStatusCode.TooManyRequests;
        foreach (var code in Enumerable.Range(100, 500).Where(c => c != 200))
            yield return new($"HTTP {code}", (_, _) => Task.FromResult(new HttpResponseMessage((HttpStatusCode)code) { Content = new StringContent("err") }),
                OutageCode(code), $"HTTP {code}");
        var noAnswer = $"no answer within {clientTimeout.TotalSeconds:0} s";
        yield return new("timeout (HttpClient's own)", async (_, ct) => { await Task.Delay(Timeout.Infinite, ct); throw new InvalidOperationException(); },
            true, $"no answer within {TimeSpan.FromMilliseconds(40).TotalSeconds:0} s", Timeout: TimeSpan.FromMilliseconds(40));
        yield return new("timeout (thrown)", (_, _) => throw new TaskCanceledException("timed out", new TimeoutException()), true, noAnswer);
        yield return new("caller cancel", async (_, ct) => { await Task.Delay(Timeout.Infinite, ct); throw new InvalidOperationException(); },
            false, "", CallerCancels: true);
        yield return new("DNS", (_, _) => throw Net(HttpRequestError.NameResolutionError, "No such host is known. (universalis.app:443)", SocketError.HostNotFound),
            true, "HttpRequestException: No such host is known");
        yield return new("connection refused", (_, _) => throw Net(HttpRequestError.ConnectionError, "No connection could be made (universalis.app:443)", SocketError.ConnectionRefused),
            true, "HttpRequestException: No connection could be made");
        yield return new("connection reset", (_, _) => throw Net(HttpRequestError.ResponseEnded, "The response ended prematurely.", SocketError.ConnectionReset),
            true, "HttpRequestException: The response ended prematurely");
        yield return new("network down", (_, _) => throw Net(HttpRequestError.ConnectionError, "A socket operation was attempted to an unreachable network.", SocketError.NetworkUnreachable),
            true, "HttpRequestException: A socket operation");
        foreach (var (name, body) in new[]
                 {
                     ("empty body", ""), ("malformed JSON", "{oops"), ("truncated JSON", "{\"items\":{\"5\":{\"itemID\":5,\"listings\":["),
                     ("HTML page", "<html><body>502 Bad Gateway</body></html>"), ("whitespace body", "   \r\n"),
                 })
            yield return new(name, (_, _) => Task.FromResult(FakeUniversalis.Json(body)), false, "Json");
    }

    private static readonly MethodInfo OutageText = typeof(GameSelfTests).GetMethod("UniversalisOutage", All)!;
    private static readonly FieldInfo HttpField = typeof(UniversalisClient).GetField("http", All)!;

    private static void EveryFailureKind(TestContext ctx)
    {
        using var env = new UniversalisEnv();
        var r = new Random(5001);
        using var probe = new UniversalisClient();
        var timeout = ((HttpClient)HttpField.GetValue(probe)!).Timeout;
        var expected = new List<(string Loc, string What, int Items, Failure F, string? Outage)>();
        var n = 0;
        foreach (var f in Failures(timeout))
        foreach (var listings in new[] { true, false })
        {
            var loc = $"Loc{n++}-{(char)('A' + r.Next(26))}";
            var ids = Enumerable.Range(0, r.Next(1, 101)).Select(_ => (uint)r.Next(1, 48000)).Distinct().ToList();
            using var client = new UniversalisClient();
            if (f.Timeout is { } t)
                ((HttpClient)HttpField.GetValue(client)!).Timeout = t;
            env.Server.Respond = f.Respond;
            UniversalisEnv.ResetOutage();
            using var cts = new CancellationTokenSource();
            if (f.CallerCancels)
                cts.CancelAfter(20);
            object? result;
            try
            {
                result = listings
                    ? client.FetchListings(loc, ids, 60, cts.Token).GetAwaiter().GetResult()
                    : client.FetchAggregated(loc, ids, cts.Token).GetAwaiter().GetResult();
            }
            catch (Exception ex)
            {
                ctx.Check(false, $"{f.Name} ({(listings ? "listings" : "prices")}): threw {ex.GetType().Name}: {ex.Message}");
                return;
            }
            ctx.Check(result is null, $"{f.Name} ({(listings ? "listings" : "prices")}): returned a result (an empty one reads as 'no listings') instead of null");
            var outage = UniversalisClient.LastOutage;
            ctx.Check((outage is not null) == f.Outage,
                $"{f.Name} ({(listings ? "listings" : "prices")}): outage recorded = {outage is not null}, expected {f.Outage} ({outage?.Cause})");
            var shown = (string?)OutageText.Invoke(null, null);
            ctx.Check((shown is not null) == f.Outage,
                $"{f.Name}: the self-tests' 'Universalis is down' verdict is '{shown}', expected {(f.Outage ? "an outage" : "none (an Emptor-side failure)")}");
            expected.Add((loc, listings ? "listings" : "prices", ids.Count, f, shown));
        }

        var lines = env.StopAndReadLog();
        foreach (var (loc, what, items, f, shown) in expected)
        {
            var mine = lines.Where(l => l.Contains($" for {loc} (", StringComparison.Ordinal)).ToList();
            if (f.CallerCancels)
            {
                ctx.Check(mine.Count == 0, $"{f.Name} ({what}): a cancel by the caller logged '{mine.FirstOrDefault()}'");
                continue;
            }
            ctx.Check(mine.Count == 1, $"{f.Name} ({what}): {mine.Count} log line(s) for {loc}, expected 1: {string.Join(" | ", mine)}");
            var head = $"Universalis {what} for {loc} ({items} item(s)) failed: ";
            var at = mine[0].IndexOf(head, StringComparison.Ordinal);
            ctx.Check(at >= 0 && mine[0].EndsWith('.'), $"{f.Name} ({what}): log line '{mine[0]}' doesn't read '{head}<cause>.'");
            var cause = mine[0][(at + head.Length)..^1];
            ctx.Check(cause.StartsWith(f.Cause, StringComparison.Ordinal), $"{f.Name} ({what}): cause '{cause}', expected it to start with '{f.Cause}'");
            if (f.Outage)
                ctx.Equal($"Universalis is down ({cause} for {loc})", shown, $"{f.Name} ({what}): outage text");
        }

        // The gear check's own message: Universalis's trouble names its cause.
        var gearIds = CantEquipGear.List.Select(g => g.Id).Distinct().ToList();
        using var gear = new GearClock();
        foreach (var f in Failures(timeout).Where(f => !f.CallerCancels && f.Timeout is null))
        {
            gear.Reset();
            UniversalisEnv.ResetOutage();
            env.Server.Respond = f.Respond;
            var (data, why) = GearListings.Get("Gilgamesh", gearIds, CancellationToken.None).GetAwaiter().GetResult();
            ctx.Check(data is null && why is not null && why.StartsWith("Universalis is down (", StringComparison.Ordinal),
                $"{f.Name}: gear check got data={data is not null}, why='{why}'");
            if (f.Outage)
                ctx.Check(why!.Contains(f.Cause, StringComparison.Ordinal), $"{f.Name}: gear check message '{why}' doesn't name the cause '{f.Cause}'");
        }
        env.StopAndReadLog();
        ctx.Note($"{expected.Count} failures classified; outages: {expected.Count(e => e.F.Outage)}.");
    }

    private static void FailuresNotNoListings(TestContext ctx)
    {
        using var env = new UniversalisEnv();
        var r = new Random(5002);
        var kinds = Failures(TimeSpan.FromSeconds(20))
            .Where(f => !f.CallerCancels && f.Timeout is null)
            .Where(f => !f.Name.StartsWith("HTTP ", StringComparison.Ordinal) || int.Parse(f.Name[5..]) is 301 or 400 or 404 or 429 or 500 or 502 or 503 or 504)
            .ToList();
        foreach (var f in kinds)
        {
            using var svc = new ListingService();
            env.Server.Respond = f.Respond;
            var ids = Enumerable.Range(0, r.Next(1, 30)).Select(_ => (uint)r.Next(1, 48000)).Distinct().ToList();
            var regions = new[] { "North-America", "Europe" }.Take(r.Next(1, 3)).ToList();
            var before = env.Server.Seen.Count;
            Settle(svc, ids, regions);
            var look = svc.Get(ids, regions);
            ctx.Check(look.Ready.Count == 0 && look.Pending.Count == 0 && look.Failed.OrderBy(i => i).SequenceEqual(ids.OrderBy(i => i)),
                $"{f.Name}: ready {look.Ready.Count}, pending {look.Pending.Count}, failed {look.Failed.Count} of {ids.Count}");
            var sent = env.Server.Seen.Count - before;
            svc.Get(ids, regions);
            Drain(svc);
            ctx.Equal(sent, env.Server.Seen.Count - before, $"{f.Name}: requests after asking again (the failure is kept)");
        }
        env.StopAndReadLog();
        ctx.Note($"{kinds.Count} failure kinds through the listing cache.");
    }

    // ---- 51: request shapes and pacing ---------------------------------------------------------------------

    /// <summary>The types whose methods call UniversalisClient.Fetch*, and the test that drives each.</summary>
    private static readonly Dictionary<string, string> Drivers = new()
    {
        [nameof(ListingService)] = "Listing cache: small requests, one at a time, cached",
        [nameof(GearListings)] = "Gear check: gap, per-minute cap, cache and back-off",
        [nameof(PriceService)] = "Old LookupPrices request shape unchanged since v0.2.14.0",
    };

    private static string OuterType(MethodBase m)
    {
        var t = m.DeclaringType!;
        while (t.DeclaringType is not null && (t.Name.Contains('<') || t.Name.StartsWith("<", StringComparison.Ordinal)))
            t = t.DeclaringType;
        return t.Name;
    }

    private static IEnumerable<(MethodBase Caller, MethodBase Callee, OpCode Op)> Calls(Assembly asm)
    {
        foreach (var m in IlMethod.AllMethods(asm))
        {
            IlMethod il;
            try
            {
                il = new IlMethod(m);
            }
            catch (Exception)
            {
                continue;
            }
            foreach (var ins in il.Instructions)
                if (il.Callee(ins) is { } c)
                    yield return (m, c, ins.Op);
        }
    }

    private static void EveryCallSiteKnown(TestContext ctx)
    {
        var fetches = typeof(UniversalisClient).GetMethods(All).Where(m => m.Name.StartsWith("Fetch", StringComparison.Ordinal)).ToHashSet();
        ctx.Check(fetches.Count >= 2, $"found {fetches.Count} Fetch methods on UniversalisClient");
        var sites = Calls(typeof(UniversalisClient).Assembly)
            .Where(c => c.Callee is MethodInfo mi && fetches.Contains(mi) && OuterType(c.Caller) != nameof(UniversalisClient))
            .Select(c => (Type: OuterType(c.Caller), c.Callee.Name))
            .Distinct()
            .ToList();
        foreach (var (type, callee) in sites)
            ctx.Check(Drivers.ContainsKey(type), $"{type} calls UniversalisClient.{callee}, but no request-shape test drives {type}: add it to UniversalisTests");
        foreach (var (type, test) in Drivers)
            ctx.Check(sites.Any(s => s.Type == type), $"{type} no longer calls UniversalisClient; drop it from the drivers (test '{test}')");
        ctx.Note("Call sites: " + string.Join("; ", sites.Select(s => $"{s.Type} -> {s.Name}")));
    }

    private static void HttpOnlyInClient(TestContext ctx)
    {
        static bool IsHttpType(Type? t)
        {
            for (; t is not null; t = t.BaseType)
                if (t == typeof(HttpMessageInvoker) || t == typeof(HttpMessageHandler) || t == typeof(WebRequest)
#pragma warning disable SYSLIB0014
                    || t == typeof(WebClient))
#pragma warning restore SYSLIB0014
                    return true;
            return false;
        }

        var bad = new List<string>();
        var found = 0;
        foreach (var (caller, callee, op) in Calls(typeof(UniversalisClient).Assembly))
        {
            var http = (op == OpCodes.Newobj && IsHttpType(callee.DeclaringType))
                       || (op != OpCodes.Newobj && IsHttpType(callee.DeclaringType) && !callee.IsStatic && callee.Name is not ("Dispose" or "get_DefaultRequestHeaders" or "get_Timeout" or "set_Timeout"))
                       || (callee.DeclaringType == typeof(WebRequest) && callee.IsStatic);
            if (!http)
                continue;
            found++;
            if (OuterType(caller) != nameof(UniversalisClient))
                bad.Add($"{IlMethod.Name(caller)} -> {callee.DeclaringType!.Name}.{callee.Name}");
        }
        ctx.Check(found > 0, "found no HttpClient use at all: the scan is broken");
        ctx.Check(bad.Count == 0, "HTTP outside UniversalisClient: " + string.Join("; ", bad.Distinct()));
    }

    private static readonly FieldInfo Inflight = typeof(ListingService).GetField("inflight", All)!;
    private static readonly int BatchSize = (int)typeof(ListingService).GetField("BatchSize", All)!.GetRawConstantValue()!;

    private static void Drain(ListingService svc)
    {
        var map = (ConcurrentDictionary<string, Task>)Inflight.GetValue(svc)!;
        var sw = Stopwatch.StartNew();
        while (!map.IsEmpty && sw.Elapsed < TimeSpan.FromSeconds(30))
            Task.WaitAll(map.Values.ToArray(), TimeSpan.FromSeconds(10));
        // A finished task removes itself in its finally: wait for that too.
        while (!map.IsEmpty && sw.Elapsed < TimeSpan.FromSeconds(30))
            Thread.Yield();
    }

    private static void Settle(ListingService svc, IReadOnlyCollection<uint> ids, IReadOnlyCollection<string> regions)
    {
        svc.Get(ids, regions);
        Drain(svc);
    }

    private static void ListingServiceShape(TestContext ctx)
    {
        using var env = new UniversalisEnv();
        var r = new Random(5101);
        var replies = new Random(5102);
        env.Server.Respond = async (req, _) =>
        {
            await Task.Yield();
            string body;
            lock (replies)
                body = UniversalisReplies.ReplyFor(new SeenRequest(req.RequestUri!, req.Method, "", 0, default).Ids, replies, 1);
            return FakeUniversalis.Json(body);
        };
        using var svc = new ListingService();
        var regionsPool = new[] { "North-America", "Europe", "Gilgamesh" };
        var asked = new HashSet<(string, uint)>();
        for (var round = 0; round < 2; round++)
        {
            svc.ListingsPerItem = round == 1 ? r.Next(501, 2000) : r.Next(1, 80);
            // A burst: several overlapping lookups before anything comes back.
            for (var call = 0; call < r.Next(2, 4); call++)
            {
                var ids = Enumerable.Range(0, r.Next(1, 160)).Select(_ => (uint)r.Next(1, 400)).ToList();
                var regions = regionsPool.OrderBy(_ => r.Next()).Take(r.Next(1, 3)).ToList();
                svc.Get(ids, regions);
                foreach (var g in regions)
                foreach (var id in ids)
                    asked.Add((g, id));
            }
            Drain(svc);
            var mark = env.Server.Seen.Count;
            foreach (var g in asked.Select(a => a.Item1).Distinct())
            {
                var ids = asked.Where(a => a.Item1 == g).Select(a => a.Item2).ToList();
                var look = svc.Get(ids, new[] { g });
                ctx.Check(look.Pending.Count == 0 && look.Failed.Count == 0 && look.Ready.Count == ids.Distinct().Count(),
                    $"round {round}: {g}: ready {look.Ready.Count}, pending {look.Pending.Count}, failed {look.Failed.Count} of {ids.Distinct().Count()}");
            }
            Drain(svc);
            ctx.Equal(mark, env.Server.Seen.Count, $"round {round}: requests for listings already cached");
        }

        // refresh: asks again, still in small batches
        var some = asked.Take(120).ToList();
        foreach (var g in some.Select(a => a.Item1).Distinct())
            svc.Get(some.Where(a => a.Item1 == g).Select(a => a.Item2).ToList(), new[] { g }, refresh: true);
        Drain(svc);

        var seen = env.Server.Seen.ToList();
        ctx.Check(seen.Count > 10, $"only {seen.Count} requests: the bursts didn't exercise anything");
        var listingsCaps = new[] { 1, 500 };
        foreach (var s in seen)
        {
            var q = s.Query;
            ctx.Check(s.Method == HttpMethod.Get && s.Uri.AbsolutePath.StartsWith("/api/v2/", StringComparison.Ordinal) && !s.Uri.AbsolutePath.Contains("/aggregated/"),
                $"unexpected request {s.Uri}");
            ctx.Check(s.Ids.Length <= BatchSize && s.Ids.Length <= UniversalisMaxItems && s.Ids.Distinct().Count() == s.Ids.Length,
                $"{s.Ids.Length} items in one request (batch {BatchSize}, Universalis cap {UniversalisMaxItems}): {s.Uri}");
            ctx.Check(q.TryGetValue("listings", out var l) && int.TryParse(l, out var li) && li >= listingsCaps[0] && li <= listingsCaps[1],
                $"listings parameter unbounded: {s.Uri}");
            ctx.Check(q.TryGetValue("entries", out var e) && e == "0", $"history requested (entries != 0) though unused: {s.Uri}");
        }
        ctx.Equal(1, env.Server.MaxInFlight, "requests in flight at once");
        var minGap = TimeSpan.FromSeconds(1 / (PublishedPerSecond * MaxShare));
        var starts = seen.Select(s => s.StartTicks).OrderBy(t => t).ToList();
        for (var i = 1; i < starts.Count; i++)
        {
            var gap = Stopwatch.GetElapsedTime(starts[i - 1], starts[i]);
            ctx.Check(gap >= minGap, $"requests {i - 1} and {i} only {gap.TotalMilliseconds:0} ms apart: faster than {PublishedPerSecond * MaxShare} req/s");
        }
        env.StopAndReadLog();
        ctx.Note($"{seen.Count} requests, at most {seen.Max(s => s.Ids.Length)} items each.");
    }

    /// <summary>Puts GearListings on a virtual clock (its waits advance it) with empty state; restores on Dispose.</summary>
    private sealed class GearClock : IDisposable
    {
        private static readonly Type G = typeof(GearListings);
        private readonly object? oldNow = G.GetField("Now", All)!.GetValue(null);
        private readonly object? oldDelay = G.GetField("Delay", All)!.GetValue(null);
        private readonly object gate = new();
        private DateTime now = DateTime.UtcNow;

        public DateTime Now
        {
            get { lock (gate) return now; }
            set { lock (gate) now = value; }
        }

        public GearClock()
        {
            G.GetField("Now", All)!.SetValue(null, (Func<DateTime>)(() => Now));
            G.GetField("Delay", All)!.SetValue(null, (Func<TimeSpan, CancellationToken, Task>)((d, _) =>
            {
                lock (gate)
                    now += d;
                return Task.CompletedTask;
            }));
            Reset();
        }

        public void Reset()
        {
            Now = DateTime.UtcNow;
            ((System.Collections.IDictionary)G.GetField("Answers", All)!.GetValue(null)!).Clear();
            ((List<DateTime>)G.GetField("Sent", All)!.GetValue(null)!).Clear();
            G.GetField("failedAt", All)!.SetValue(null, null);
        }

        public void Dispose()
        {
            Reset();
            G.GetField("Now", All)!.SetValue(null, oldNow);
            G.GetField("Delay", All)!.SetValue(null, oldDelay);
        }
    }

    private static void GearListingsThrottle(TestContext ctx)
    {
        using var env = new UniversalisEnv();
        using var clock = new GearClock();
        env.Server.VirtualNow = () => clock.Now;
        var r = new Random(5103);
        var gearIds = CantEquipGear.List.Select(g => g.Id).Distinct().ToList();
        var keys = new[] { "Gilgamesh", "Aether", "Cactuar", "Primal" }
            .SelectMany(w => new[] { gearIds, gearIds.Take(3).ToList(), gearIds.Skip(2).ToList() }.Select(ids => (Where: w, Ids: ids)))
            .ToList();
        var fails = new ConcurrentDictionary<int, bool>();
        var reqIndex = 0;
        var replies = new Random(5104);
        env.Server.Respond = (req, _) =>
        {
            var i = Interlocked.Increment(ref reqIndex) - 1;
            int roll;
            lock (replies)
                roll = replies.Next(10);
            fails[i] = roll < 3;
            return roll switch
            {
                0 => Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadGateway)),
                1 => throw new TaskCanceledException("timed out", new TimeoutException()),
                2 => Task.FromResult(new HttpResponseMessage((HttpStatusCode)429)),
                _ => Task.FromResult(FakeUniversalis.Json(UniversalisReplies.ReplyFor(new SeenRequest(req.RequestUri!, req.Method, "", 0, default).Ids, new Random(i), 3))),
            };
        };

        // Sequential calls on virtual time: each must be a cache hit, a refusal, or exactly one request.
        var lastOk = new Dictionary<string, (DateTime At, Dictionary<uint, ItemListings> Data)>();
        int hits = 0, refusals = 0;
        for (var call = 0; call < 400; call++)
        {
            clock.Now += TimeSpan.FromMilliseconds(r.Next(0, r.Next(4) == 0 ? 90_000 : 9_000));
            var (where, ids) = keys[r.Next(keys.Count)];
            var key = $"{where}|{string.Join(',', ids.OrderBy(i => i))}";
            var t0 = clock.Now;
            var before = env.Server.Seen.Count;
            var (data, why) = GearListings.Get(where, ids, CancellationToken.None).GetAwaiter().GetResult();
            var sent = env.Server.Seen.Count - before;
            if (lastOk.TryGetValue(key, out var ok) && t0 - ok.At < GearListings.Reuse)
            {
                ctx.Check(sent == 0 && ReferenceEquals(data, ok.Data), $"call {call} at +{(t0 - ok.At).TotalSeconds:0} s: a cached answer sent {sent} request(s)");
                hits++;
                continue;
            }
            ctx.Check(sent <= 1, $"call {call}: {sent} requests for one call");
            if (sent == 0)
            {
                ctx.Check(data is null && why is not null, $"call {call}: no request and no cached answer, yet data={data is not null} why='{why}'");
                refusals++;
            }
            else if (data is not null)
            {
                lastOk[key] = (env.Server.Seen.Last().Virtual, data);
            }
        }

        var seen = env.Server.Seen.ToList();
        ctx.Check(seen.Count > 20 && hits > 10 && refusals > 10, $"weak run: {seen.Count} requests, {hits} cache hits, {refusals} refusals");
        for (var i = 0; i < seen.Count; i++)
        {
            var s = seen[i];
            ctx.Check(s.Query.GetValueOrDefault("listings") == GearListings.ListingsPerItem.ToString() && s.Query.GetValueOrDefault("entries") == "0"
                      && s.Ids.Length <= UniversalisMaxItems,
                $"request {i}: {s.Uri} (expected listings={GearListings.ListingsPerItem}, entries=0, <= {UniversalisMaxItems} items)");
            if (i > 0)
            {
                var gap = s.Virtual - seen[i - 1].Virtual;
                ctx.Check(gap >= GearListings.Gap, $"requests {i - 1} and {i} only {gap.TotalSeconds:0.0} s apart (gap {GearListings.Gap.TotalSeconds} s)");
                if (fails[i - 1])
                    ctx.Check(gap >= GearListings.BackOff, $"request {i} {gap.TotalSeconds:0.0} s after a failure (back-off {GearListings.BackOff.TotalSeconds} s)");
            }
            if (i >= GearListings.PerMinute)
            {
                var span = s.Virtual - seen[i - GearListings.PerMinute].Virtual;
                ctx.Check(span >= TimeSpan.FromMinutes(1), $"{GearListings.PerMinute + 1} requests within {span.TotalSeconds:0} s (cap {GearListings.PerMinute}/minute)");
            }
        }
        // The gear check only needs the cheapest few: it must ask for fewer listings than the shared cache keeps.
        using (var shared = new ListingService())
            ctx.Check(GearListings.ListingsPerItem < shared.ListingsPerItem,
                $"the gear check asks {GearListings.ListingsPerItem} listings per item, no fewer than the shared cache's {shared.ListingsPerItem}");
        var perSecond = GearListings.PerMinute / 60.0;
        ctx.Check(perSecond <= PublishedPerSecond * MaxShare && 1 / GearListings.Gap.TotalSeconds <= PublishedPerSecond * MaxShare, "the gear check's own caps exceed 70% of Universalis's limit");

        // Concurrent callers: still one request at a time.
        clock.Reset();
        env.Server.Respond = async (req, _) =>
        {
            await Task.Delay(5);
            return FakeUniversalis.Json(UniversalisReplies.ReplyFor(new SeenRequest(req.RequestUri!, req.Method, "", 0, default).Ids, new Random(1), 1));
        };
        env.Server.MaxInFlight = 0;
        var tasks = keys.Select(k => GearListings.Get(k.Where, k.Ids, CancellationToken.None)).ToArray();
        Task.WaitAll(tasks, TimeSpan.FromSeconds(20));
        ctx.Equal(1, env.Server.MaxInFlight, "gear requests in flight at once");
        env.StopAndReadLog();
        ctx.Note($"{seen.Count} requests over {(seen[^1].Virtual - seen[0].Virtual).TotalMinutes:0} virtual minutes; {hits} cache hits, {refusals} refusals.");
    }

    private static void AggregatedShapeAsReleased(TestContext ctx)
    {
        using var env = new UniversalisEnv();
        env.Server.Respond = (_, _) => Task.FromResult(FakeUniversalis.Json("{\"results\":[]}"));
        var r = new Random(5105);
        var names = new[] { "Gilgamesh", "Aether", "North-America", "Materia", "Japan", "Crystal", "Light", "Chaos", "Hades", "Oceania" };
        using var client = new UniversalisClient();
        var timeout = ((HttpClient)HttpField.GetValue(client)!).Timeout;
        ctx.Equal(TimeSpan.FromSeconds(20), timeout, "client timeout (v0.2.14.0: 20 s)");
        var version = typeof(UniversalisClient).Assembly.GetName().Version;
        var ua = $"Emptor/{version} ({Environment.OSVersion})";
        for (var i = 0; i < 300; i++)
        {
            var loc = i % 5 == 4 ? names[r.Next(names.Length)] + " " + (char)r.Next(0x21, 0x7f) + "é" : names[r.Next(names.Length)];
            // Unthrottled and unbatched as released: any number of items in one request.
            var ids = Enumerable.Range(0, r.Next(1, 250)).Select(_ => (uint)r.Next(1, 48000)).ToList();
            var before = env.Server.Seen.Count;
            var map = client.FetchAggregated(loc, ids, CancellationToken.None).GetAwaiter().GetResult();
            ctx.Check(map is not null, $"{loc}: an empty results list came back null");
            var seen = env.Server.Seen.ToList();
            ctx.Equal(before + 1, seen.Count, $"{loc}: requests for one lookup");
            var s = seen[^1];
            // v0.2.14.0 (e6b2e88) FetchAggregated: GET https://universalis.app/api/v2/aggregated/{escaped location}/{ids joined by ','}
            var released = $"https://universalis.app/api/v2/aggregated/{Uri.EscapeDataString(loc)}/" + string.Join(',', ids);
            ctx.Equal(new Uri(released).AbsoluteUri, s.Uri.AbsoluteUri, $"{loc}: aggregated request");
            ctx.Equal(HttpMethod.Get, s.Method, "method");
            ctx.Equal(ua, s.UserAgent, "User-Agent");
        }
        ctx.Equal(0, env.StopAndReadLog().Count, "log lines from successful replies");
    }
}
