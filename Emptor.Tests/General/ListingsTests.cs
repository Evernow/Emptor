using System.Reflection;
using System.Reflection.Emit;
using Dalamud.Game.Network.Structures;
using Emptor.Buying;
using Emptor.Capture;
using Emptor.Testing;

namespace Emptor.Tests.General;

/// <summary>Market-board listings in game: the paged read, the capture summary, and purchase confirmation ids.</summary>
internal static class ListingsTests
{
    private const string A = "Listings";
    private const BindingFlags All = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;
    private const int PageSize = 10;
    private const int CacheRows = 100;

    // The game's full item id: NQ = base, collectible = base + 500,000, HQ = base + 1,000,000.
    private const uint CollectibleOffset = 500_000;
    private const uint HqOffset = 1_000_000;

    public static IEnumerable<SelfTest> Tests()
    {
        yield return GeneralTests.T(A, "Paged listings read exactly the announced set", PagedReads,
            "Random page arrival orders and timings, duplicate and stray pages, leftover rows from the previous search: the gate "
            + "plus FromThisSearch read exactly this search's listings when complete, never leftovers, and only a complete read is kept.");
        yield return GeneralTests.T(A, "Only a complete read becomes seen listings", SeenOnlyWhenComplete,
            "IL: the runner's read stores SeenListings only behind listingsComplete, which only the gate's decision sets.");
        yield return GeneralTests.T(A, "Capture summary aggregates every page per request", CaptureAggregates,
            "Random page splits, orders, interleaved requests and resent pages: the summary's options are every listing of the chosen request.");
        yield return GeneralTests.T(A, "Purchase events match by base id and quality", PurchaseIdsNormalised,
            "Random ids x NQ / HQ listings x NQ / collectible / HQ event ids x every event the watcher compares: it confirms exactly the armed item.");
        yield return GeneralTests.T(A, "Item-id offsets appear only in the normaliser", OffsetLiteralsInOnePlace,
            "IL of every method: 1,000,000 / 500,000 used in item-id arithmetic or comparisons only inside PurchaseConfirmationWatcher.Arm.");
    }

    // ---- 9: paged reads --------------------------------------------------------------------------------------

    private sealed record Row(ulong ListingId, uint ItemId, bool Leftover);

    private static void PagedReads(TestContext ctx)
    {
        var r = new Random(901);
        int reads = 0, fallbacks = 0, empties = 0, skippedLeftovers = 0;
        var usedIds = new HashSet<ulong>();
        ulong NewId()
        {
            ulong id;
            do id = (ulong)r.NextInt64(1, long.MaxValue);
            while (!usedIds.Add(id));
            return id;
        }

        for (var c = 0; c < 3000; c++)
        {
            var item = (uint)r.Next(1, 48000);
            var n = r.Next(8) == 0 ? 0 : r.Next(1, CacheRows + 1);
            var mine = Enumerable.Range(0, n).Select(_ => new Row(NewId(), item, false)).ToList();
            var leftovers = Enumerable.Range(0, r.Next(0, CacheRows + 1))
                .Select(_ => new Row(NewId(), r.Next(2) == 0 ? item : (uint)r.Next(1, 48000), true)).ToList();
            var announce = TimeSpan.FromMilliseconds(r.Next(0, 1500));
            var late = r.Next(6) == 0;
            // page index -> arrival times (a resent page arrives twice)
            var pages = (n + PageSize - 1) / PageSize;
            var arrivals = new List<(TimeSpan At, int Page)>();
            for (var p = 0; p < pages; p++)
            {
                var at = announce + TimeSpan.FromMilliseconds(late && r.Next(3) == 0 ? r.Next(5000, 9000) : r.Next(20, 2500));
                arrivals.Add((at, p));
                if (r.Next(5) == 0)
                    arrivals.Add((at + TimeSpan.FromMilliseconds(r.Next(1, 2000)), p));
            }
            var lastArrival = arrivals.Count == 0 ? TimeSpan.Zero : arrivals.Max(a => a.At);

            var changedAt = TimeSpan.Zero;
            var seenCount = 0;
            var t = TimeSpan.Zero;
            ListingsDecision decision = ListingsDecision.Wait;
            var name = $"case {c}: {n} listings in {pages} pages, announced at {announce.TotalMilliseconds:0} ms, last page at {lastArrival.TotalMilliseconds:0} ms, {leftovers.Count} leftover rows";
            while (t < TimeSpan.FromSeconds(20))
            {
                t += TimeSpan.FromMilliseconds(r.Next(16, 120));
                var count = t >= announce ? n : 0;
                if (count != seenCount)
                {
                    seenCount = count;
                    changedAt = t;
                }
                var arrived = arrivals.Where(a => a.At <= t).Select(a => a.Page).ToHashSet();
                var received = new HashSet<ulong>(arrived.SelectMany(p => mine.Skip(p * PageSize).Take(PageSize)).Where(x => x.ItemId == item).Select(x => x.ListingId));
                decision = ListingsGate.Decide(count, received.Count, t - changedAt, t);
                if (decision == ListingsDecision.Wait)
                    continue;

                if (decision == ListingsDecision.NoListings)
                {
                    ctx.Check(n == 0, $"{name}: decided NoListings at {t.TotalMilliseconds:0} ms");
                    empties++;
                    break;
                }

                // The game's cache: this search's rows where their page has arrived, the previous search's rows elsewhere.
                var cache = new List<Row>();
                for (var i = 0; i < Math.Min(count, CacheRows); i++)
                {
                    if (i < n && arrived.Contains(i / PageSize))
                        cache.Add(mine[i]);
                    else if (i < leftovers.Count)
                        cache.Add(leftovers[i]);
                }
                var kept = ListingsGate.FromThisSearch(cache, x => x.ListingId, received, out var skipped);
                skippedLeftovers += skipped;
                var keptLeftovers = kept.Count(x => x.Leftover);
                var persisted = decision == ListingsDecision.Read;
                if (persisted)
                {
                    reads++;
                    ctx.Check(arrived.Count == pages, $"{name}: read at {t.TotalMilliseconds:0} ms with {arrived.Count} of {pages} pages");
                    ctx.Check(keptLeftovers == 0 && kept.Count == n && kept.Select(x => x.ListingId).ToHashSet().SetEquals(mine.Select(x => x.ListingId)),
                        $"{name}: a complete read kept {kept.Count} rows ({keptLeftovers} leftovers), expected exactly the {n} announced");
                }
                else
                {
                    fallbacks++;
                    ctx.Check(t > ListingsGate.Fallback, $"{name}: fell back after only {t.TotalMilliseconds:0} ms");
                    ctx.Check(received.Count == 0 || keptLeftovers == 0, $"{name}: a fallback read kept {keptLeftovers} leftover row(s)");
                }
                break;
            }

            ctx.Check(decision != ListingsDecision.Wait, $"{name}: still waiting after 20 s");
            // Every page in early enough: the read must be the complete one, not the fallback.
            if (n > 0 && !late)
            {
                var ready = (announce + ListingsGate.Stable > lastArrival ? announce + ListingsGate.Stable : lastArrival) + TimeSpan.FromMilliseconds(130);
                if (ready < ListingsGate.Fallback)
                    ctx.Check(decision == ListingsDecision.Read, $"{name}: every page was in by {lastArrival.TotalMilliseconds:0} ms, yet the decision was {decision}");
            }
        }
        ctx.Check(reads > 500 && fallbacks > 50 && empties > 50, $"weak coverage: {reads} complete reads, {fallbacks} fallbacks, {empties} empty");
        ctx.Note($"{reads} complete reads, {fallbacks} fallbacks, {empties} empty boards; {skippedLeftovers} leftover rows skipped.");
    }

    private static void SeenOnlyWhenComplete(TestContext ctx)
    {
        var runner = typeof(MarketBuyRunner);
        var complete = runner.GetField("listingsComplete", All);
        ctx.Check(complete is not null, "MarketBuyRunner.listingsComplete is gone: update this rule to the new completeness flag");
        var fromThis = typeof(ListingsGate).GetMethod(nameof(ListingsGate.FromThisSearch))!;
        var decide = typeof(ListingsGate).GetMethod(nameof(ListingsGate.Decide))!;
        var guarded = 0;
        var trueStores = new List<string>();
        foreach (var m in IlMethod.AllMethods(runner.Assembly).Where(m => m.DeclaringType == runner || m.DeclaringType?.DeclaringType == runner))
        {
            var il = new IlMethod(m);
            var ins = il.Instructions;
            for (var i = 0; i < ins.Count; i++)
            {
                if (il.Field(ins[i]) == complete && ins[i].Op == OpCodes.Stfld && i > 0 && ins[i - 1].Op == OpCodes.Ldc_I4_1)
                    trueStores.Add(IlMethod.Name(m) + (ins.Any(x => (il.Callee(x) as MethodInfo)?.GetGenericMethodDefinitionOrSelf() == decide) ? "" : " (no ListingsGate.Decide here)"));

                if ((il.Callee(ins[i]) as MethodInfo)?.GetGenericMethodDefinitionOrSelf() != fromThis)
                    continue;
                var set = Enumerable.Range(i + 1, ins.Count - i - 1).FirstOrDefault(j => il.Callee(ins[j])?.Name == "set_SeenListings", -1);
                ctx.Check(set > 0, $"{IlMethod.Name(m)}: reads listings with FromThisSearch but never stores SeenListings: update this rule");
                var guard = Enumerable.Range(i + 1, set - i - 1).Any(j =>
                    il.Field(ins[j]) == complete && ins[j].Op == OpCodes.Ldfld && j + 1 < ins.Count
                    && (ins[j + 1].Op == OpCodes.Brfalse || ins[j + 1].Op == OpCodes.Brfalse_S) && ins[j + 1].Targets[0] > ins[set].Offset);
                ctx.Check(guard, $"{IlMethod.Name(m)}: stores SeenListings after a read without checking listingsComplete first (a partial read would be kept)");
                guarded++;
            }
        }
        ctx.Check(guarded > 0, "no runner method reads listings through ListingsGate.FromThisSearch");
        ctx.Check(trueStores.Count > 0 && trueStores.All(s => !s.Contains("no ListingsGate", StringComparison.Ordinal)),
            "listingsComplete = true outside the gate's decision: " + string.Join("; ", trueStores));
    }

    private static MethodInfo GetGenericMethodDefinitionOrSelf(this MethodInfo m) => m.IsGenericMethod ? m.GetGenericMethodDefinition() : m;

    // ---- 8: capture summary ----------------------------------------------------------------------------------

    private static readonly FieldInfo SessionField = typeof(BehaviorRecorder).GetField("session", All)!;
    private static readonly MethodInfo OnOfferings = typeof(BehaviorRecorder).GetMethod("OnOfferings", All)!;
    private static readonly MethodInfo BuildSummary = typeof(BehaviorRecorder).GetMethod("BuildSummary", All)!;

    private sealed record Gen(ulong Id, ulong Retainer, string RetainerName, uint Price, uint Tax, uint Qty, bool Hq, uint Item);

    private static IMarketBoardItemListing Listing(Gen g) => Fake.Of<IMarketBoardItemListing>(new()
    {
        ["ListingId"] = g.Id, ["RetainerId"] = g.Retainer, ["RetainerName"] = g.RetainerName, ["PricePerUnit"] = g.Price,
        ["TotalTax"] = g.Tax, ["ItemQuantity"] = g.Qty, ["IsHq"] = g.Hq, ["ItemId"] = g.Item,
    });

    private static void CaptureAggregates(TestContext ctx)
    {
        var r = new Random(801);
        var multiPage = 0;
        for (var c = 0; c < 600; c++)
        {
            var rec = new BehaviorRecorder();
            var session = new CaptureSession();
            SessionField.SetValue(rec, session);

            var requests = Enumerable.Range(0, r.Next(1, 5)).Select(_ => r.Next(1, int.MaxValue)).Distinct().ToList();
            var byRequest = new Dictionary<int, List<Gen>>();
            var events = new List<(int Request, List<Gen> Page)>();
            foreach (var req in requests)
            {
                var item = (uint)r.Next(1, 48000);
                var ls = Enumerable.Range(0, r.Next(0, 101)).Select(i => new Gen((ulong)r.NextInt64(1, long.MaxValue), (ulong)r.NextInt64(1, long.MaxValue),
                    $"Ret{r.Next(1000)}", (uint)r.Next(1, 200_000), (uint)r.Next(0, 5000), (uint)r.Next(1, 100), r.Next(2) == 0, item)).ToList();
                byRequest[req] = ls;
                // the game pages 10 at a time; random page sizes cover a server that pages differently
                var size = r.Next(3) == 0 ? r.Next(1, 30) : PageSize;
                var pages = ls.Chunk(size).Select(p => p.ToList()).ToList();
                if (pages.Count == 0)
                    pages.Add(new List<Gen>());
                if (pages.Count > 1)
                    multiPage++;
                foreach (var p in pages)
                {
                    events.Add((req, p));
                    if (r.Next(6) == 0)
                        events.Add((req, p));
                }
            }
            // Random global order: pages of one request out of order and interleaved with others.
            events = events.OrderBy(_ => r.Next()).ToList();
            foreach (var (req, page) in events)
                OnOfferings.Invoke(rec, new object[] { Fake.Of<IMarketBoardCurrentOfferings>(new()
                {
                    ["RequestId"] = req, ["ItemListings"] = page.Select(Listing).ToList(),
                }) });

            var withListings = byRequest.Where(kv => kv.Value.Count > 0).ToList();
            Gen? paid = null;
            if (withListings.Count > 0 && r.Next(2) == 0)
            {
                var ls = withListings[r.Next(withListings.Count)].Value;
                paid = ls[r.Next(ls.Count)];
                session.Summary.PaidListingId = paid.Id;
            }
            session.Summary.ItemId = 1; // keeps BuildSummary off the item sheet
            BuildSummary.Invoke(rec, new object[] { session });

            var chosen = paid is not null ? byRequest.First(kv => kv.Value.Contains(paid)).Value : byRequest[events[^1].Request];
            var sum = session.Summary;
            var name = $"case {c}: {events.Count} pages over {requests.Count} request(s), chosen has {chosen.Count} listings";
            ctx.Equal(events.Count, sum.OfferingsPagesReceived, $"{name}: pages counted");
            ctx.Check(sum.OptionsAtPurchase.Count == chosen.Count && sum.OptionsAtPurchase.Select(o => o.ListingId).ToHashSet().SetEquals(chosen.Select(g => g.Id)),
                $"{name}: summary has {sum.OptionsAtPurchase.Count} options, expected every one of the request's {chosen.Count}");
            foreach (var o in sum.OptionsAtPurchase)
            {
                var g = chosen.First(x => x.Id == o.ListingId);
                ctx.Check(o.UnitPrice == g.Price && o.Quantity == g.Qty && o.Hq == g.Hq && o.TotalTax == g.Tax && o.RetainerName == g.RetainerName && o.ItemId == g.Item,
                    $"{name}: listing {g.Id} captured as {o.UnitPrice}/{o.Quantity}/{o.Hq}");
            }
            ctx.Check(sum.OptionsAtPurchase.Zip(sum.OptionsAtPurchase.Skip(1)).All(p => p.First.UnitPrice <= p.Second.UnitPrice), $"{name}: options not cheapest-first");
            if (paid is not null)
            {
                var cheaper = chosen.Count(g => g.Price < paid.Price);
                var notDearer = chosen.Count(g => g.Price <= paid.Price);
                ctx.Check(sum.ChosenRankByPrice is { } rank && rank > cheaper && rank <= notDearer,
                    $"{name}: paid listing ranked #{sum.ChosenRankByPrice}, {cheaper} were cheaper");
                ctx.Equal(paid.RetainerName, sum.PaidRetainer, $"{name}: paid retainer");
            }
        }
        ctx.Check(multiPage > 300, $"only {multiPage} multi-page requests");
    }

    // ---- 28: purchase ids --------------------------------------------------------------------------------------

    private static uint Full(uint baseId, int variant) => variant switch { 0 => baseId, 1 => baseId + CollectibleOffset, _ => baseId + HqOffset };

    private static void PurchaseIdsNormalised(TestContext ctx)
    {
        var r = new Random(2801);
        string[] variants = { "NQ", "collectible", "HQ" };
        int verified = 0, ignored = 0, conflicts = 0;
        for (var c = 0; c < 2500; c++)
        {
            var baseId = (uint)r.Next(1, (int)CollectibleOffset);
            uint other;
            do other = (uint)r.Next(1, (int)CollectibleOffset);
            while (other == baseId);
            var hq = r.Next(2) == 0;
            var listing = new CandidateListing((ulong)r.NextInt64(1, long.MaxValue), (ulong)r.NextInt64(1, long.MaxValue),
                r.Next(1, 100_000), r.Next(0, 5000), r.Next(1, 100), hq, baseId);
            var gil = r.NextInt64(listing.StackCost, 999_999_999);
            var armedVariant = hq ? 2 : 0;

            // PurchaseRequested: the client's own request names the plain base id (quality in IsHq).
            foreach (var (reqItem, reqListing, same) in new[]
                     {
                         (baseId, listing.ListingId, true), (other, listing.ListingId, false), (baseId, listing.ListingId + 1, false),
                     })
            {
                var w = new PurchaseConfirmationWatcher();
                w.Arm(listing, gil);
                w.OnPurchaseRequested(Fake.Of<IMarketBoardPurchaseHandler>(new()
                {
                    ["ListingId"] = reqListing, ["CatalogId"] = reqItem, ["IsHq"] = hq, ["ItemQuantity"] = (uint)listing.Quantity,
                    ["PricePerUnit"] = (uint)listing.UnitPrice,
                }));
                ctx.Check(w.RequestObserved && (w.Outcome == PurchaseOutcome.Conflicted) == !same,
                    $"case {c}: armed {(hq ? "HQ" : "NQ")} {baseId}/{listing.ListingId}, request for {reqItem}/{reqListing}: {w.Outcome} {w.Message}");
                if (!same)
                    conflicts++;
            }

            // ItemPurchased: the server's confirmation names the full id. Every variant of the armed and of another item.
            foreach (var b in new[] { baseId, other })
            for (var v = 0; v < 3; v++)
            {
                var w = new PurchaseConfirmationWatcher();
                w.Arm(listing, gil);
                w.OnPurchaseRequested(Fake.Of<IMarketBoardPurchaseHandler>(new()
                {
                    ["ListingId"] = listing.ListingId, ["CatalogId"] = baseId, ["IsHq"] = hq, ["ItemQuantity"] = (uint)listing.Quantity,
                }));
                w.OnItemPurchased(Fake.Of<IMarketBoardPurchase>(new() { ["CatalogId"] = Full(b, v), ["ItemQuantity"] = (uint)listing.Quantity }),
                    gil - listing.StackCost);
                var match = b == baseId && v == armedVariant;
                var what = $"case {c}: armed {(hq ? "HQ" : "NQ")} {baseId}, ItemPurchased {variants[v]} of {(b == baseId ? "it" : $"{other}")} ({Full(b, v)})";
                if (match)
                {
                    ctx.Check(w.Outcome == PurchaseOutcome.Verified && w.QuantityConfirmed == listing.Quantity && w.GilSpent == listing.StackCost,
                        $"{what}: {w.Outcome} '{w.Message}' (expected Verified)");
                    verified++;
                }
                else
                {
                    ctx.Check(w.Outcome == PurchaseOutcome.Pending && w.QuantityConfirmed == 0, $"{what}: {w.Outcome} '{w.Message}' (expected it ignored)");
                    ignored++;
                }
            }
        }
        ctx.Note($"{verified} confirmations, {ignored} other-item events ignored, {conflicts} conflicting requests.");
    }

    private static void OffsetLiteralsInOnePlace(TestContext ctx)
    {
        // An item-id offset is a literal used in arithmetic or a comparison; the same number passed as an argument (a gil cap) isn't.
        var arith = new HashSet<OpCode>
        {
            OpCodes.Add, OpCodes.Add_Ovf, OpCodes.Add_Ovf_Un, OpCodes.Sub, OpCodes.Sub_Ovf, OpCodes.Sub_Ovf_Un, OpCodes.Rem, OpCodes.Rem_Un,
            OpCodes.Div, OpCodes.Div_Un, OpCodes.Ceq, OpCodes.Cgt, OpCodes.Cgt_Un, OpCodes.Clt, OpCodes.Clt_Un,
            OpCodes.Beq, OpCodes.Beq_S, OpCodes.Bne_Un, OpCodes.Bne_Un_S, OpCodes.Bge, OpCodes.Bge_S, OpCodes.Bge_Un, OpCodes.Bge_Un_S,
            OpCodes.Bgt, OpCodes.Bgt_S, OpCodes.Bgt_Un, OpCodes.Bgt_Un_S, OpCodes.Ble, OpCodes.Ble_S, OpCodes.Ble_Un, OpCodes.Ble_Un_S,
            OpCodes.Blt, OpCodes.Blt_S, OpCodes.Blt_Un, OpCodes.Blt_Un_S,
        };
        var uses = new List<string>();
        var everywhere = new List<string>();
        foreach (var m in IlMethod.AllMethods(typeof(PurchaseConfirmationWatcher).Assembly))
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
            var ins = il.Instructions;
            for (var i = 0; i < ins.Count; i++)
            {
                var lit = ins[i].Op == OpCodes.Ldc_I4 || ins[i].Op == OpCodes.Ldc_I8 ? ins[i].Operand : -1;
                if (lit != HqOffset && lit != CollectibleOffset)
                    continue;
                // conv.* between the literal and its use doesn't change what it is
                var j = i + 1;
                while (j < ins.Count && ins[j].Op.Name!.StartsWith("conv", StringComparison.Ordinal))
                    j++;
                everywhere.Add($"{IlMethod.Owner(m)} ({lit})");
                if (j < ins.Count && arith.Contains(ins[j].Op))
                    uses.Add($"{IlMethod.Owner(m)} ({lit} {ins[j].Op.Name})");
            }
        }
        ctx.Note("1,000,000 / 500,000 literals today: " + string.Join("; ", everywhere.Distinct()));
        var allowed = $"{nameof(PurchaseConfirmationWatcher)}.{nameof(PurchaseConfirmationWatcher.Arm)}";
        ctx.Check(uses.Count > 0, "no item-id offset found at all: the normaliser moved; update this rule");
        var outside = uses.Where(u => !u.StartsWith(allowed + " ", StringComparison.Ordinal)).Distinct().ToList();
        ctx.Check(outside.Count == 0, $"item-id offset arithmetic outside {allowed}: {string.Join("; ", outside)}");
    }
}
